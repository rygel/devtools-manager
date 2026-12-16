using System.Text.RegularExpressions;
using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// The declarative provider plugins found in the plugins directory. Invalid manifests are
/// skipped with diagnostics so one bad file never prevents the built-in providers from running.
/// </summary>
public sealed class PluginCatalog
{
    private PluginCatalog(IReadOnlyList<PluginManifest> manifests, IReadOnlyList<Diagnostic> diagnostics)
    {
        Manifests = manifests;
        Diagnostics = diagnostics;
    }

    public static PluginCatalog Empty { get; } = new([], []);

    public IReadOnlyList<PluginManifest> Manifests { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public IReadOnlyCollection<ToolKind> Tools => Manifests.Select(manifest => manifest.Tool).Distinct().ToList();

    /// <summary>
    /// The plugins directory under the application data directory. <c>DEVTOOLS_PLUGINS</c>
    /// overrides it for tests and portable installs.
    /// </summary>
    public static string DefaultDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("DEVTOOLS_PLUGINS");
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                try { return Path.GetFullPath(PlatformPaths.Expand(overridden)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return overridden;
                }
            }

            return Path.Combine(PlatformPaths.ApplicationData, "plugins");
        }
    }

    public static PluginCatalog LoadDefault() => Load(DefaultDirectory);

    public static PluginCatalog Load(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return Empty;

        string root;
        try
        {
            root = Path.GetFullPath(PlatformPaths.Expand(directory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new PluginCatalog([], [DirectoryDiagnostic(root: directory, message: "plugins directory path is invalid: " + exception.Message)]);
        }

        if (!Directory.Exists(root)) return Empty;

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.toml", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return new PluginCatalog([], [DirectoryDiagnostic(root, "plugins directory could not be read: " + exception.Message)]);
        }

        var manifests = new List<PluginManifest>();
        var diagnostics = new List<Diagnostic>();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                diagnostics.Add(new Diagnostic
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "plugin-unreadable",
                    Message = "plugin manifest skipped: " + exception.Message,
                    FilePath = file
                });
                continue;
            }

            var result = PluginManifestParser.Parse(text, file);
            diagnostics.AddRange(result.Diagnostics);
            if (result.Manifest is not { } manifest) continue;

            if (ids.TryGetValue(manifest.Id, out var existing))
            {
                diagnostics.Add(new Diagnostic
                {
                    Severity = DiagnosticSeverity.Warning,
                    Code = "plugin-duplicate-id",
                    Message = $"plugin manifest skipped: id '{manifest.Id}' is already declared by {existing}",
                    FilePath = file
                });
                continue;
            }

            ids[manifest.Id] = file;
            manifests.Add(manifest);
        }

        return new PluginCatalog(manifests, diagnostics);
    }

    public IEnumerable<PluginManifest> ForTool(ToolKind tool) =>
        Manifests.Where(manifest => manifest.Tool == tool);

    public PluginManifest? InstallManifestFor(ToolKind tool) =>
        Manifests.FirstOrDefault(manifest => manifest.Tool == tool && manifest.Install is not null);

    private static Diagnostic DirectoryDiagnostic(string root, string message) => new()
    {
        Severity = DiagnosticSeverity.Warning,
        Code = "plugin-unreadable",
        Message = "plugin directory skipped: " + message,
        FilePath = root
    };
}

/// <summary>
/// Discovers toolchains from one declarative manifest by listing version directories under the
/// manifest's root globs and reading each version from the directory name or a probe argv.
/// </summary>
public sealed class DeclarativeProvider : IToolchainProvider
{
    public DeclarativeProvider(PluginManifest manifest)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
    }

    public PluginManifest Manifest { get; }

    public ToolKind Tool => Manifest.Tool;

    public IEnumerable<Toolchain> Discover(ProviderContext context)
    {
        var results = new List<Toolchain>();
        if (Manifest.UsesProbe && !context.AllowProbing) return results;

        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenDirectories = new HashSet<string>(comparison);

        foreach (var rootPattern in Manifest.Roots)
        {
            foreach (var root in ExpandRootGlob(rootPattern))
            {
                foreach (var directory in CandidateVersionDirectories(root))
                {
                    string canonical;
                    try { canonical = Path.GetFullPath(directory); }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        continue;
                    }

                    if (!seenDirectories.Add(canonical)) continue;

                    if (Manifest.DirnamePattern is not null)
                    {
                        var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
                        var version = Manifest.VersionFromDirectoryName(directoryName);
                        if (version is null) continue;

                        results.Add(InventoryHelpers.Create(
                            Manifest.Tool, version, directory, Manifest.Manager, rawVersion: directoryName));
                        continue;
                    }

                    if (Manifest.Probe is null || Manifest.ProbePattern is null) continue;

                    IReadOnlyList<string> argv;
                    try { argv = Manifest.RenderProbe(directory); }
                    catch (InvalidOperationException) { continue; }

                    ProcessResult probe;
                    try
                    {
                        probe = context.Runner.Run(
                            argv[0],
                            argv.Skip(1).ToArray(),
                            context.ProbeTimeout,
                            directory);
                    }
                    catch (Exception)
                    {
                        // A broken probe for one directory must not abort the rest of the scan.
                        continue;
                    }

                    if (!probe.Succeeded) continue;

                    var probed = Manifest.VersionFromProbeOutput(probe.Combined);
                    if (probed is null) continue;

                    results.Add(InventoryHelpers.Create(
                        Manifest.Tool, probed, directory, Manifest.Manager, rawVersion: null,
                        healthDetail: $"version reported by probe: {string.Join(' ', argv)}"));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Expands a root pattern into existing directories. Each path segment may contain '*' and
    /// '?' wildcards; there is no recursive '**'. Relative or malformed patterns yield no roots.
    /// </summary>
    internal static IReadOnlyList<string> ExpandRootGlob(string pattern)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(pattern)) return [];
            if (!pattern.Contains('*', StringComparison.Ordinal) && !pattern.Contains('?', StringComparison.Ordinal))
                return Directory.Exists(pattern) ? [pattern] : [];
            if (!Path.IsPathFullyQualified(pattern)) return [];

            var pathRoot = Path.GetPathRoot(pattern);
            if (string.IsNullOrEmpty(pathRoot)) return [];

            var rest = pattern[pathRoot.Length..];
            var segments = rest.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            var candidates = new List<string> { pathRoot };
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            foreach (var segment in segments)
            {
                var next = new List<string>();
                if (segment.Contains('*', StringComparison.Ordinal) || segment.Contains('?', StringComparison.Ordinal))
                {
                    var matcher = WildcardMatcher(segment);
                    foreach (var candidate in candidates)
                    {
                        if (!Directory.Exists(candidate)) continue;
                        IEnumerable<string> children;
                        try { children = Directory.EnumerateDirectories(candidate); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                        {
                            continue;
                        }

                        foreach (var child in children)
                        {
                            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(child));
                            if (matcher.IsMatch(name)) next.Add(child);
                        }
                    }
                }
                else
                {
                    foreach (var candidate in candidates)
                    {
                        var combined = Path.Combine(candidate, segment);
                        if (Directory.Exists(combined)) next.Add(combined);
                    }
                }

                candidates = next;
                if (candidates.Count == 0) break;
            }

            return candidates
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .OrderBy(path => path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [];
        }
    }

    private static Regex WildcardMatcher(string segment)
    {
        var escaped = Regex.Escape(segment)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal);
        return new Regex(
            "^" + escaped + "$",
            RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None),
            TimeSpan.FromMilliseconds(250));
    }

    private static IEnumerable<string> CandidateVersionDirectories(string root)
    {
        List<string> directories;
        try
        {
            if (!Directory.Exists(root)) return [];
            directories = Directory.EnumerateDirectories(root).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return [];
        }

        return directories
            .OrderBy(path => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal);
    }
}
