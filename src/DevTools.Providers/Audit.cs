using System.Text;
using System.Text.Json;

namespace DevTools.Providers;

/// <summary>One resolved package, in the ecosystem naming OSV uses ("npm", "crates.io").</summary>
public sealed record Dependency(string Ecosystem, string Name, string Version);

public sealed record DependencyRead(IReadOnlyList<Dependency> Dependencies, IReadOnlyList<string> Files, IReadOnlyList<string> Errors);

/// <summary>
/// Reads resolved dependency versions from lockfiles. Only lockfiles are used because a manifest range
/// ("^4.17.0") does not say which version is installed, and a vulnerability check on a guess is worse than none.
/// </summary>
public static class DependencyReader
{
    private const string NpmLockFile = "package-lock.json";
    private const string PnpmLockFile = "pnpm-lock.yaml";
    private const string YarnLockFile = "yarn.lock";
    private const string CargoLockFile = "Cargo.lock";
    private const string UvLockFile = "uv.lock";
    private const string PoetryLockFile = "poetry.lock";
    private const string PipfileLockFile = "Pipfile.lock";
    private const string GemfileLockFile = "Gemfile.lock";
    private const string ComposerLockFile = "composer.lock";
    private const string NuGetLockFile = "packages.lock.json";
    private const int MaxLockfileBytes = 64 * 1024 * 1024;

    public static DependencyRead Read(string projectDirectory)
    {
        var dependencies = new List<Dependency>();
        var files = new List<string>();
        var errors = new List<string>();

        foreach (var (name, parse) in new (string, Func<string, IReadOnlyList<Dependency>>)[]
                 {
                     (NpmLockFile, ParseNpmLock),
                     (PnpmLockFile, ParsePnpmLock),
                     (YarnLockFile, ParseYarnLock),
                     (CargoLockFile, ParseCargoLock),
                     (UvLockFile, ParseUvLock),
                     (PoetryLockFile, ParsePoetryLock),
                     (PipfileLockFile, ParsePipfileLock),
                     (GemfileLockFile, ParseGemfileLock),
                     (ComposerLockFile, ParseComposerLock),
                     (NuGetLockFile, ParsePackagesLock)
                 })
        {
            var path = Path.Combine(projectDirectory, name);
            if (!File.Exists(path)) continue;

            try
            {
                if (new FileInfo(path).Length > MaxLockfileBytes) throw new InvalidDataException("file is larger than 64 MiB");
                dependencies.AddRange(parse(File.ReadAllText(path)));
                files.Add(name);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {ex.Message}");
            }
        }

        return new DependencyRead(dependencies.Distinct().ToList(), files, errors);
    }

    /// <summary>The <c>packages</c> map of lockfile versions 2 and 3. Older lockfiles have no such map and give nothing.</summary>
    public static IReadOnlyList<Dependency> ParseNpmLock(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidDataException("not JSON: " + ex.Message, ex); }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("packages", out var packages) ||
                packages.ValueKind != JsonValueKind.Object)
                return [];

            const string Marker = "node_modules/";
            var result = new List<Dependency>();
            foreach (var entry in packages.EnumerateObject())
            {
                var at = entry.Name.LastIndexOf(Marker, StringComparison.Ordinal);
                if (at < 0 || entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (entry.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True) continue;
                if (!entry.Value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String) continue;

                result.Add(new Dependency("npm", entry.Name[(at + Marker.Length)..], version.GetString()!));
            }

            return result.Distinct().ToList();
        }
    }

    /// <summary>Registry crates from <c>Cargo.lock</c>. Workspace and path crates have no <c>source</c> and are not published packages.</summary>
    public static IReadOnlyList<Dependency> ParseCargoLock(string text)
    {
        var result = new List<Dependency>();
        string? name = null, version = null, source = null;

        void Flush()
        {
            if (name is not null && version is not null && source is not null && source.Contains("crates.io", StringComparison.Ordinal))
                result.Add(new Dependency("crates.io", name, version));
            name = version = source = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line == "[[package]]") { Flush(); continue; }
            if (line.StartsWith('['))
            {
                Flush();
                continue;
            }

            var value = ValueOf(line, "name") ?? ValueOf(line, "version") ?? ValueOf(line, "source");
            if (value is null) continue;
            if (line.StartsWith("name", StringComparison.Ordinal)) name = value;
            else if (line.StartsWith("version", StringComparison.Ordinal)) version = value;
            else source = value;
        }

        Flush();
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Packages from <c>uv.lock</c> that come from the PyPI index. Local, editable, git and path sources are not published
    /// releases, so they are skipped. Names are PEP 503 normalised, which is the form OSV uses for PyPI.
    /// </summary>
    public static IReadOnlyList<Dependency> ParseUvLock(string text)
    {
        var result = new List<Dependency>();
        string? name = null, version = null, registry = null;
        var inPackage = false;
        var inSubtable = false;

        void Flush()
        {
            if (inPackage && name is not null && version is not null && registry is not null && IsPyPiIndex(registry))
                result.Add(new Dependency("PyPI", NormalizePyPiName(name), version));
            name = version = registry = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line == "[[package]]")
            {
                Flush();
                inPackage = true;
                inSubtable = false;
                continue;
            }

            if (line.StartsWith('['))
            {
                // Sub-tables such as [package.optional-dependencies] hold keys that are not the package's own.
                inSubtable = true;
                continue;
            }

            if (!inPackage || inSubtable) continue;
            var key = UvKeyLine.Match(line);
            if (key.Success)
            {
                if (key.Groups[1].Value == "name") name = key.Groups[2].Value;
                else version = key.Groups[2].Value;
                continue;
            }

            var source = UvRegistryLine.Match(line);
            if (source.Success) registry = source.Groups[1].Value;
        }

        Flush();
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Gems from the <c>GEM</c> sections whose remote is rubygems.org. Platform builds such as
    /// <c>nokogiri (1.13.0-x86_64-linux)</c> are reduced to their version. Git, path and private-source sections are skipped.
    /// </summary>
    public static IReadOnlyList<Dependency> ParseGemfileLock(string text)
    {
        var result = new List<Dependency>();
        var inRubygems = false;
        var inSpecs = false;
        string? section = null;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0) continue;
            if (!char.IsWhiteSpace(raw[0]))
            {
                section = raw.Trim();
                inRubygems = false;
                inSpecs = false;
                continue;
            }

            if (section != "GEM") continue;
            var trimmed = raw.Trim();
            if (raw.StartsWith("  remote:", StringComparison.Ordinal))
            {
                inRubygems = IsRubygemsRemote(trimmed["remote:".Length..].Trim());
                continue;
            }

            if (raw == "  specs:")
            {
                inSpecs = inRubygems;
                continue;
            }

            if (!inSpecs || !raw.StartsWith("    ", StringComparison.Ordinal) || raw.StartsWith("     ", StringComparison.Ordinal)) continue;
            var spec = GemSpecLine.Match(raw.TrimEnd());
            if (!spec.Success) continue;
            var version = spec.Groups[2].Value;
            var dash = version.IndexOf('-');
            if (dash > 0) version = version[..dash];
            result.Add(new Dependency("RubyGems", spec.Groups[1].Value, version));
        }

        return result.Distinct().ToList();
    }

    /// <summary>
    /// Published npm packages from <c>pnpm-lock.yaml</c> (lockfile versions 5, 6 and 9). Git, directory, tarball,
    /// named-registry and file resolutions are not default-registry packages and are skipped. Peer suffixes and
    /// platform variant segments are not part of the package version.
    /// </summary>
    public static IReadOnlyList<Dependency> ParsePnpmLock(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        string? lockfileVersion = null;
        foreach (var raw in lines)
        {
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0])) continue;
            var trimmed = raw.Trim();
            if (!trimmed.StartsWith("lockfileVersion:", StringComparison.Ordinal)) continue;
            var value = trimmed["lockfileVersion:".Length..].Trim();
            lockfileVersion = YamlScalar(value) ?? value;
            break;
        }

        if (lockfileVersion is null) throw new InvalidDataException("not a pnpm lockfile: no lockfileVersion");
        var majorText = lockfileVersion.Split('.')[0];
        if (!int.TryParse(majorText, out var major) || major is not (5 or 6 or 9))
            throw new InvalidDataException($"unsupported pnpm lockfile version '{lockfileVersion}'");

        var result = new List<Dependency>();
        var inPackages = false;
        string? currentKey = null;
        var resolution = new StringBuilder();
        var inResolutionBlock = false;
        var resolutionIndent = -1;

        void Flush()
        {
            if (currentKey is not null && IsPnpmRegistryResolution(resolution.ToString()) &&
                TryParsePnpmPackageKey(currentKey, major, out var name, out var version))
                result.Add(new Dependency("npm", name, version));
            currentKey = null;
            resolution.Clear();
            inResolutionBlock = false;
            resolutionIndent = -1;
        }

        foreach (var raw in lines)
        {
            var trimmedLine = raw.Trim();
            if (trimmedLine.Length == 0 || trimmedLine.StartsWith('#')) continue;
            var indented = char.IsWhiteSpace(raw[0]);
            if (!indented)
            {
                if (trimmedLine == "packages:")
                {
                    Flush();
                    inPackages = true;
                }
                else if (inPackages)
                {
                    Flush();
                    inPackages = false;
                }
                continue;
            }

            if (!inPackages) continue;
            var indent = raw.Length - raw.TrimStart().Length;
            if (indent == 2 && trimmedLine.EndsWith(':'))
            {
                Flush();
                currentKey = UnquoteYamlScalar(trimmedLine[..^1].Trim());
                continue;
            }

            if (currentKey is null) continue;
            if (inResolutionBlock)
            {
                if (indent > resolutionIndent)
                {
                    resolution.Append(' ').Append(trimmedLine);
                    continue;
                }
                inResolutionBlock = false;
                resolutionIndent = -1;
            }

            if (!trimmedLine.StartsWith("resolution:", StringComparison.Ordinal)) continue;
            var rest = trimmedLine["resolution:".Length..].Trim();
            if (rest.Length > 0) resolution.Append(rest);
            else
            {
                inResolutionBlock = true;
                resolutionIndent = indent;
            }
        }

        Flush();
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Published npm packages from both Yarn lockfile formats: classic v1 and Berry (v2+) YAML. Workspaces, local
    /// file/link/portal dependencies, patches, git and URL resolutions are skipped.
    /// </summary>
    public static IReadOnlyList<Dependency> ParseYarnLock(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Any(line => line.StartsWith("__metadata:", StringComparison.Ordinal))) return ParseYarnBerryLock(text);
        if (!text.Contains("yarn lockfile v1", StringComparison.Ordinal))
            throw new InvalidDataException("not a yarn.lock: neither the Yarn 1 header nor __metadata is present");
        return ParseYarnClassicLock(text);
    }

    private static List<Dependency> ParseYarnClassicLock(string text)
    {
        var result = new List<Dependency>();
        string? version = null, resolved = null;
        var sawEntry = false;

        void Flush()
        {
            if (version is not null && resolved is not null && TryNpmRegistryUrl(resolved, out var name))
                result.Add(new Dependency("npm", name, version));
            version = resolved = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var indent = line.Length - line.TrimStart().Length;
            if (indent == 0)
            {
                if (!line.EndsWith(':')) throw new InvalidDataException($"not a yarn.lock: line '{trimmed}' is not an entry header");
                Flush();
                sawEntry = true;
                continue;
            }

            if (!sawEntry) throw new InvalidDataException("not a yarn.lock: indented line before the first entry");
            if (indent != 2) continue;
            if (TryYarnClassicField(trimmed, "version", out var value)) version = value;
            else if (TryYarnClassicField(trimmed, "resolved", out var resolvedUrl)) resolved = resolvedUrl;
        }

        Flush();
        return result.Distinct().ToList();
    }

    private static List<Dependency> ParseYarnBerryLock(string text)
    {
        var result = new List<Dependency>();
        string? currentKey = null, resolution = null, linkType = null;

        void Flush()
        {
            if (currentKey is null) return;
            if (currentKey != "__metadata")
            {
                if (resolution is null)
                    throw new InvalidDataException($"not a yarn.lock: entry '{currentKey}' has no resolution");
                if (!string.Equals(linkType, "soft", StringComparison.Ordinal) &&
                    TryParseYarnBerryResolution(resolution, out var name, out var version))
                    result.Add(new Dependency("npm", name, version));
            }
            currentKey = null;
            resolution = null;
            linkType = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var indent = line.Length - line.TrimStart().Length;
            if (indent == 0)
            {
                if (!line.EndsWith(':')) throw new InvalidDataException($"not a yarn.lock: line '{trimmed}' is not an entry header");
                Flush();
                currentKey = UnquoteYamlScalar(trimmed[..^1].Trim());
                continue;
            }

            if (currentKey is null) throw new InvalidDataException("not a yarn.lock: indented line before the first entry");
            if (indent != 2) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var value = YamlScalar(trimmed[(colon + 1)..]);
            if (key == "resolution") resolution = value;
            else if (key == "linkType") linkType = value;
        }

        Flush();
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Packages from <c>poetry.lock</c> with no source, or a legacy source pointing at pypi.org. Git, directory,
    /// file, direct URL and private legacy index packages are skipped. Names are PEP 503 normalised.
    /// </summary>
    public static IReadOnlyList<Dependency> ParsePoetryLock(string text)
    {
        var result = new List<Dependency>();
        string? name = null, version = null, sourceType = null, sourceUrl = null;
        var inPackage = false;
        var section = "";
        var sawPackage = false;
        var sawMetadata = false;

        void Flush()
        {
            if (!inPackage) return;
            if (name is not null && version is not null &&
                (sourceType is null ||
                 (sourceType == "legacy" && sourceUrl is not null && IsPyPiIndex(sourceUrl))))
                result.Add(new Dependency("PyPI", NormalizePyPiName(name), version));
            name = version = sourceType = sourceUrl = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line == "[[package]]")
            {
                Flush();
                inPackage = true;
                section = "package";
                sawPackage = true;
                continue;
            }

            if (line == "[package.source]")
            {
                section = "source";
                continue;
            }

            if (line.StartsWith('['))
            {
                if (line == "[metadata]" || line.StartsWith("[metadata.", StringComparison.Ordinal)) Flush();
                if (line.StartsWith("[package.", StringComparison.Ordinal))
                {
                    section = "other";
                    continue;
                }
                if (line.StartsWith("[metadata", StringComparison.Ordinal))
                {
                    inPackage = false;
                    sawMetadata = true;
                    section = "metadata";
                    continue;
                }
                section = "other";
                continue;
            }

            if (!inPackage) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var key = line[..equals].Trim();
            var value = ParseTomlString(line[(equals + 1)..].Trim());
            if (value is null) continue;
            if (section == "package")
            {
                if (key == "name") name = value;
                else if (key == "version") version = value;
            }
            else if (section == "source")
            {
                if (key == "type") sourceType = value;
                else if (key == "url") sourceUrl = value;
            }
        }

        Flush();
        if (!sawPackage && !sawMetadata) throw new InvalidDataException("not a poetry.lock");
        return result.Distinct().ToList();
    }

    /// <summary>
    /// Exact-pinned PyPI packages from <c>Pipfile.lock</c> that are not git, path, file, editable or private-index
    /// entries. Names are PEP 503 normalised.
    /// </summary>
    public static IReadOnlyList<Dependency> ParsePipfileLock(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidDataException("not JSON: " + ex.Message, ex); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("default", out var defaultPackages) || defaultPackages.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("develop", out var developPackages) || developPackages.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("not a Pipfile.lock");

            var pypiSources = new HashSet<string>(StringComparer.Ordinal);
            if (meta.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
            {
                foreach (var source in sources.EnumerateArray())
                {
                    if (source.ValueKind != JsonValueKind.Object ||
                        !source.TryGetProperty("name", out var sourceName) || sourceName.ValueKind != JsonValueKind.String ||
                        !source.TryGetProperty("url", out var sourceUrl) || sourceUrl.ValueKind != JsonValueKind.String)
                        continue;
                    if (IsPyPiIndex(sourceUrl.GetString()!)) pypiSources.Add(sourceName.GetString()!);
                }
            }

            var result = new List<Dependency>();
            foreach (var category in root.EnumerateObject())
            {
                if (category.Name == "_meta") continue;
                if (category.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"not a Pipfile.lock: category '{category.Name}' is not an object");

                foreach (var entry in category.Value.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException($"not a Pipfile.lock: entry '{entry.Name}' is not an object");
                    if (HasPipfileNonRegistrySource(entry.Value)) continue;
                    if (entry.Value.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.String)
                    {
                        if (!pypiSources.Contains(index.GetString()!)) continue;
                    }
                    if (!entry.Value.TryGetProperty("version", out var versionValue) || versionValue.ValueKind != JsonValueKind.String)
                        continue;
                    var pinned = versionValue.GetString()!;
                    if (!pinned.StartsWith("==", StringComparison.Ordinal) || pinned.Length <= 2) continue;
                    var version = pinned[2..].Trim();
                    if (version.Length == 0 || version == "*") continue;
                    result.Add(new Dependency("PyPI", NormalizePyPiName(entry.Name), version));
                }
            }

            return result.Distinct().ToList();
        }
    }

    /// <summary>
    /// Published Packagist packages from <c>composer.lock</c>, including dev packages. Path repository packages are
    /// skipped. Names are lowercased as Composer/OSV Packagist expect.
    /// </summary>
    public static IReadOnlyList<Dependency> ParseComposerLock(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidDataException("not JSON: " + ex.Message, ex); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("not a composer.lock");

            var result = new List<Dependency>();
            ReadComposerPackages(packages, result);
            if (root.TryGetProperty("packages-dev", out var packagesDev) && packagesDev.ValueKind != JsonValueKind.Null)
            {
                if (packagesDev.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("not a composer.lock: packages-dev is not an array");
                ReadComposerPackages(packagesDev, result);
            }

            return result.Distinct().ToList();
        }
    }

    /// <summary>
    /// Resolved registry packages from NuGet's <c>packages.lock.json</c>. Project references are local and skipped.
    /// </summary>
    public static IReadOnlyList<Dependency> ParsePackagesLock(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidDataException("not JSON: " + ex.Message, ex); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("dependencies", out var frameworks) || frameworks.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("not a packages.lock.json");

            var result = new List<Dependency>();
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (framework.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"not a packages.lock.json: framework '{framework.Name}' is not an object");

                foreach (var package in framework.Value.EnumerateObject())
                {
                    if (package.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!package.Value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) continue;
                    var typeName = type.GetString()!;
                    if (!string.Equals(typeName, "Direct", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(typeName, "Transitive", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!package.Value.TryGetProperty("resolved", out var resolved) || resolved.ValueKind != JsonValueKind.String) continue;
                    var version = resolved.GetString()!;
                    if (version.Length == 0) continue;
                    result.Add(new Dependency("NuGet", package.Name, version));
                }
            }

            return result.Distinct().ToList();
        }
    }

    private static readonly System.Text.RegularExpressions.Regex PnpmRegistryVersion =
        new(@"^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.+-]+)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex PnpmIntegrity =
        new(@"\bintegrity\s*:", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex PnpmNonRegistryResolution =
        new(@"\b(?:type|tarball|directory|repo|commit|variants)\s*:", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsPnpmRegistryResolution(string resolution) =>
        PnpmIntegrity.IsMatch(resolution) && !PnpmNonRegistryResolution.IsMatch(resolution);

    private static bool TryParsePnpmPackageKey(string key, int major, out string name, out string version)
    {
        name = version = "";
        if (major is 5 or 6)
        {
            if (!key.StartsWith('/')) return false;
            var withoutSlash = key[1..];
            if (major == 5)
            {
                var slash = withoutSlash.LastIndexOf('/');
                if (slash <= 0) return false;
                name = withoutSlash[..slash];
                version = withoutSlash[(slash + 1)..];
            }
            else
            {
                if (!TrySplitPackageAtVersion(withoutSlash, out name, out version)) return false;
            }
        }
        else
        {
            if (key.StartsWith('/')) return false;
            if (!TrySplitPackageAtVersion(key, out name, out version)) return false;
        }

        var variants = version.IndexOf("/variants/", StringComparison.Ordinal);
        if (variants >= 0) version = version[..variants];
        var peer = version.IndexOf('(');
        if (peer > 0) version = version[..peer];
        return name.Length > 0 && version.Length > 0 && PnpmRegistryVersion.IsMatch(version);
    }

    private static bool TrySplitPackageAtVersion(string text, out string name, out string version)
    {
        name = version = "";
        var at = text.StartsWith('@') ? text.IndexOf('@', 1) : text.IndexOf('@');
        if (at <= 0 || at == text.Length - 1) return false;
        name = text[..at];
        version = text[(at + 1)..];
        return true;
    }

    private static bool TryYarnClassicField(string line, string key, out string value)
    {
        value = "";
        if (!line.StartsWith(key, StringComparison.Ordinal)) return false;
        var rest = line[key.Length..];
        if (rest.Length == 0 || !char.IsWhiteSpace(rest[0])) return false;
        rest = rest.Trim();
        if (rest.Length < 2 || rest[0] != '"' || rest[^1] != '"') return false;
        value = rest[1..^1];
        return true;
    }

    private static bool TryParseYarnBerryResolution(string resolution, out string name, out string version)
    {
        name = version = "";
        var at = resolution.StartsWith('@') ? resolution.IndexOf('@', 1) : resolution.IndexOf('@');
        if (at <= 0 || at == resolution.Length - 1) return false;
        name = resolution[..at];
        var rest = resolution[(at + 1)..];
        const string NpmProtocol = "npm:";
        if (!rest.StartsWith(NpmProtocol, StringComparison.Ordinal)) return false;
        version = rest[NpmProtocol.Length..];
        var archive = version.IndexOf("::", StringComparison.Ordinal);
        if (archive >= 0) version = version[..archive];
        return name.Length > 0 && version.Length > 0 && PnpmRegistryVersion.IsMatch(version);
    }

    private static bool TryNpmRegistryUrl(string url, out string name)
    {
        name = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.Equals(uri.Host, "registry.yarnpkg.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "registry.npmjs.org", StringComparison.OrdinalIgnoreCase)) return false;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var marker = path.IndexOf("/-/", StringComparison.Ordinal);
        if (marker <= 1) return false;
        name = path[1..marker];
        return name.Length > 0;
    }

    private static bool HasPipfileNonRegistrySource(JsonElement entry)
    {
        foreach (var property in entry.EnumerateObject())
        {
            if (property.Name is "git" or "hg" or "svn" or "bzr" or "path" or "file")
                return property.Value.ValueKind != JsonValueKind.Null && property.Value.ValueKind != JsonValueKind.False;
            if (property.Name == "editable" && property.Value.ValueKind == JsonValueKind.True) return true;
        }
        return false;
    }

    private static void ReadComposerPackages(JsonElement packages, List<Dependency> result)
    {
        foreach (var package in packages.EnumerateArray())
        {
            if (package.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("not a composer.lock: a package entry is not an object");
            if (!package.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
                !package.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String)
                continue;
            if (IsComposerPathSource(package, "source") || IsComposerPathSource(package, "dist")) continue;
            var name = nameElement.GetString()!.Trim().ToLowerInvariant();
            var version = versionElement.GetString()!.Trim();
            if (name.Length == 0 || version.Length == 0) continue;
            result.Add(new Dependency("Packagist", name, version));
        }
    }

    private static bool IsComposerPathSource(JsonElement package, string propertyName)
    {
        if (!package.TryGetProperty(propertyName, out var source) || source.ValueKind != JsonValueKind.Object) return false;
        if (!source.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return false;
        return string.Equals(type.GetString(), "path", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ParseTomlString(string raw)
    {
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"') return null;
        return raw[1..^1];
    }

    private static string? YamlScalar(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return null;
        var scalar = UnquoteYamlScalar(raw);
        return scalar.Length == 0 ? null : scalar;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        raw = raw.Trim();
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'') return raw[1..^1].Replace("''", "'");
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            return raw[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return raw;
    }

    private static readonly System.Text.RegularExpressions.Regex UvKeyLine =
        new(@"^(name|version)\s*=\s*""([^""]+)""$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex UvRegistryLine =
        new(@"^source\s*=\s*\{.*\bregistry\s*=\s*""([^""]+)""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex GemSpecLine =
        new(@"^    ([^\s(]+) \(([^)]+)\)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsPyPiIndex(string registry) =>
        Uri.TryCreate(registry, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "pypi.org", StringComparison.OrdinalIgnoreCase);

    private static bool IsRubygemsRemote(string remote) =>
        Uri.TryCreate(remote, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "rubygems.org", StringComparison.OrdinalIgnoreCase);

    private static string NormalizePyPiName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), @"[-_.]+", "-");

    private static string? ValueOf(string line, string key)
    {
        if (!line.StartsWith(key, StringComparison.Ordinal)) return null;
        var rest = line[key.Length..].TrimStart();
        if (!rest.StartsWith('=')) return null;
        rest = rest[1..].Trim();
        return rest.Length >= 2 && rest[0] == '"' && rest[^1] == '"' ? rest[1..^1] : null;
    }
}

public sealed record Vulnerability(string Id, string? Summary, string? Severity);

public sealed record DependencyFinding(Dependency Dependency, IReadOnlyList<Vulnerability> Vulnerabilities);

/// <param name="Checked">How many distinct packages were sent.</param>
/// <param name="Complete">False when anything failed, so an empty list must not be read as "clean".</param>
public sealed record AuditResult(IReadOnlyList<DependencyFinding> Vulnerable, IReadOnlyList<string> Errors, int Checked)
{
    public bool Complete => Errors.Count == 0;
}

/// <summary>
/// Looks up known vulnerabilities on osv.dev. The only data sent is each package's ecosystem, name and version.
/// Callers decide when to run it; nothing here runs on its own.
/// </summary>
public sealed class OsvClient
{
    public const string BaseUrl = "https://api.osv.dev/v1/";
    public const int BatchSize = 500;
    public const int MaxDetailLookups = 200;
    private const int BodyPreviewLength = 300;

    private readonly HttpMessageHandler? _handler;

    public OsvClient(HttpMessageHandler? handler = null) => _handler = handler;

    public AuditResult Audit(IReadOnlyList<Dependency> dependencies, CancellationToken cancellationToken = default)
    {
        var distinct = dependencies.Distinct().ToList();
        var errors = new List<string>();
        var hits = new List<(Dependency Dependency, List<string> Ids)>();
        if (distinct.Count == 0) return new AuditResult([], errors, 0);

        using var client = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("devtools-manager");

        foreach (var chunk in distinct.Chunk(BatchSize))
        {
            if (cancellationToken.IsCancellationRequested) { errors.Add("cancelled"); break; }
            QueryBatch(client, chunk, hits, errors, cancellationToken);
        }

        var ids = hits.SelectMany(hit => hit.Ids).Distinct().ToList();
        var details = new Dictionary<string, Vulnerability>();
        foreach (var id in ids.Take(MaxDetailLookups))
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (FetchDetail(client, id, errors, cancellationToken) is { } detail) details[id] = detail;
        }

        if (ids.Count > MaxDetailLookups)
            errors.Add($"details for {ids.Count - MaxDetailLookups} more vulnerabilities were not fetched; their identifiers are listed without a summary");

        var findings = hits.Select(hit => new DependencyFinding(hit.Dependency,
            hit.Ids.Select(id => details.GetValueOrDefault(id) ?? new Vulnerability(id, null, null)).ToList())).ToList();
        return new AuditResult(findings, errors, distinct.Count);
    }

    private static void QueryBatch(HttpClient client, Dependency[] chunk, List<(Dependency, List<string>)> hits, List<string> errors, CancellationToken token)
    {
        var url = BaseUrl + "querybatch";
        var payload = JsonSerializer.Serialize(new
        {
            queries = chunk.Select(d => new { package = new { name = d.Name, ecosystem = d.Ecosystem }, version = d.Version })
        });

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            using var response = client.Send(request, token);
            var body = ReadBody(response, token);
            if (!response.IsSuccessStatusCode)
            {
                errors.Add($"OSV batch: HTTP {(int)response.StatusCode} from {url}: {Preview(body)}");
                return;
            }

            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() != chunk.Length)
            {
                errors.Add($"OSV batch: expected {chunk.Length} results from {url} but the response was: {Preview(body)}");
                return;
            }

            var position = 0;
            foreach (var result in results.EnumerateArray())
            {
                var dependency = chunk[position++];
                if (result.TryGetProperty("next_page_token", out _))
                    errors.Add($"OSV returned more vulnerabilities for {dependency.Name} {dependency.Version} than one page; the list is truncated");
                if (!result.TryGetProperty("vulns", out var vulns) || vulns.ValueKind != JsonValueKind.Array) continue;

                var ids = vulns.EnumerateArray()
                    .Select(vuln => vuln.TryGetProperty("id", out var id) ? id.GetString() : null)
                    .OfType<string>().ToList();
                if (ids.Count > 0) hits.Add((dependency, ids));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            errors.Add($"OSV batch: {ex.Message} ({url})");
        }
    }

    private static Vulnerability? FetchDetail(HttpClient client, string id, List<string> errors, CancellationToken token)
    {
        var url = BaseUrl + "vulns/" + Uri.EscapeDataString(id);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = client.Send(request, token);
            var body = ReadBody(response, token);
            if (!response.IsSuccessStatusCode)
            {
                errors.Add($"OSV {id}: HTTP {(int)response.StatusCode} from {url}: {Preview(body)}");
                return null;
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string? severity = null;
            if (root.TryGetProperty("database_specific", out var specific) && specific.ValueKind == JsonValueKind.Object &&
                specific.TryGetProperty("severity", out var level) && level.ValueKind == JsonValueKind.String)
                severity = level.GetString();
            return new Vulnerability(id, summary, severity);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            errors.Add($"OSV {id}: {ex.Message} ({url})");
            return null;
        }
    }

    private static string ReadBody(HttpResponseMessage response, CancellationToken token)
    {
        using var reader = new StreamReader(response.Content.ReadAsStream(token));
        return reader.ReadToEnd();
    }

    private static string Preview(string body) => body.Length <= BodyPreviewLength ? body : body[..BodyPreviewLength] + "…";
}
