using System.Security.Cryptography;
using System.Text;

namespace DevTools.Providers;

/// <summary>One entry returned by the cache filesystem seam.</summary>
public sealed record CacheFileSystemItem(string Name, bool IsDirectory, long Length, FileAttributes Attributes);

/// <summary>Read-only filesystem operations needed to plan and check package-cache cleanup.</summary>
public interface ICacheFileSystem
{
    /// <summary>Returns the attributes of a path, or null when the path does not exist.</summary>
    FileAttributes? GetAttributes(string path);

    /// <summary>Lists one directory, or returns null when it cannot be read.</summary>
    IReadOnlyList<CacheFileSystemItem>? Enumerate(string directory);

    DateTime? GetLastWriteTimeUtc(string path);
}

public sealed class PhysicalCacheFileSystem : ICacheFileSystem
{
    public static PhysicalCacheFileSystem Shared { get; } = new();

    public FileAttributes? GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public IReadOnlyList<CacheFileSystemItem>? Enumerate(string directory)
    {
        try
        {
            var items = new List<CacheFileSystemItem>();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var length = entry is FileInfo file ? file.Length : 0;
                items.Add(new CacheFileSystemItem(entry.Name, entry is DirectoryInfo, length, entry.Attributes));
            }
            return items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public DateTime? GetLastWriteTimeUtc(string path)
    {
        try
        {
            if (Directory.Exists(path)) return Directory.GetLastWriteTimeUtc(path);
            if (File.Exists(path)) return File.GetLastWriteTimeUtc(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Platform trash seam used by cache cleanup execution.</summary>
public interface ICacheTrash
{
    void Move(string path);
}

public enum CacheCleanupAction
{
    Command,
    Trash,
    Manual,
    Refused
}

/// <summary>One cache location in a reviewed cleanup plan.</summary>
public sealed record CachePlanEntry(
    string Tool,
    string Label,
    string Path,
    bool Present,
    bool Safe,
    long? SizeBytes,
    string SizeStatus,
    CacheCleanupAction Action,
    string Instruction,
    string? FileName,
    IReadOnlyList<string> Arguments,
    string? SafetyError,
    DateTime ModifiedUtc)
{
    /// <summary>True when apply may run this entry without user action.</summary>
    public bool Runnable => Present && Safe && Action is CacheCleanupAction.Command or CacheCleanupAction.Trash;

    public bool IsManual => Action == CacheCleanupAction.Manual;

    public string DisplayCommand => FileName is null ? Instruction : FileName + " " + string.Join(' ', Arguments);
}

public sealed record CacheCleanupPlan(IReadOnlyList<CachePlanEntry> Entries, string Token);

public sealed record CacheCleanupStepResult(
    string Tool,
    string Path,
    CacheCleanupAction Action,
    bool Executed,
    bool Succeeded,
    string Outcome,
    string Message);

public sealed record CacheCleanupResult(
    bool Succeeded,
    string PlanToken,
    IReadOnlyList<CacheCleanupStepResult> Items,
    string? Error = null);

/// <summary>Writes one append-only audit record; returns false when the log is unavailable.</summary>
public delegate bool CacheAuditWriter(string action, string target, string detail, string outcome, bool reversible);

/// <summary>Inputs to cache planning and execution. Tests override the root paths, filesystem and trash availability.</summary>
public sealed class CacheCleanupContext
{
    public bool Windows { get; init; } = OperatingSystem.IsWindows();

    public bool MacOS { get; init; } = OperatingSystem.IsMacOS();

    public string Home { get; init; } = PlatformPaths.Home;

    public string LocalAppData { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public string XdgCacheHome { get; init; } = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ?? "";

    public string XdgDataHome { get; init; } = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? "";

    public Func<string, string?> EnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    public ICacheFileSystem FileSystem { get; init; } = PhysicalCacheFileSystem.Shared;

    public bool TrashAvailable { get; init; } = DefaultTrashAvailable();

    public Func<string, IReadOnlyList<string>, (string File, IReadOnlyList<string> Arguments)> ResolveCommand { get; init; } =
        InstallExecutor.Resolve;

    private static bool DefaultTrashAvailable()
    {
        if (OperatingSystem.IsWindows()) return true;
        if (OperatingSystem.IsMacOS()) return MacTrash.Shared.ResolveDirectory() is not null;
        return PathSolver.Which("gio") is not null;
    }
}

/// <summary>
/// Plans and executes opt-in package-cache cleanup. Planning only reads metadata and sizes; apply
/// requires the exact reviewed plan token. Documented clean commands are run only for npm, pnpm
/// and the Go module cache (the commands recorded in DESIGN.md §10.2; npm additionally requires
/// its documented --force flag). Other caches are moved to the platform trash when available and
/// otherwise shown as manual steps. Runs nothing while planning and is never called by artifact prune.
/// </summary>
public static class CacheCleanup
{
    private sealed record CacheLocation(
        string Tool,
        string Label,
        string Path,
        string? FileName,
        IReadOnlyList<string> Arguments);

    private static readonly string[] NpmCacheClean = ["cache", "clean", "--force"];
    private static readonly string[] PnpmStorePrune = ["store", "prune"];
    private static readonly string[] GoCleanModCache = ["clean", "-modcache"];

    public static CacheCleanupPlan Plan(CacheCleanupContext? context = null, CancellationToken cancellationToken = default)
    {
        context ??= new CacheCleanupContext();
        var entries = new List<CachePlanEntry>();
        foreach (var location in Locations(context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(Inspect(location, context, cancellationToken));
        }
        return new CacheCleanupPlan(entries, Fingerprint(entries));
    }

    public static string Fingerprint(IEnumerable<CachePlanEntry> entries)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var entry in entries
                         .OrderBy(e => e.Tool, StringComparer.Ordinal)
                         .ThenBy(e => e.Label, StringComparer.Ordinal)
                         .ThenBy(e => e.Path, StringComparer.Ordinal))
            {
                writer.Write(entry.Tool);
                writer.Write(entry.Label);
                writer.Write(entry.Path);
                writer.Write(entry.Present);
                writer.Write(entry.Safe);
                writer.Write(entry.SizeBytes ?? -1);
                writer.Write(entry.SizeStatus);
                writer.Write((int)entry.Action);
                writer.Write(entry.Instruction);
                writer.Write(entry.FileName ?? "");
                writer.Write(entry.Arguments.Count);
                foreach (var argument in entry.Arguments) writer.Write(argument);
                writer.Write(entry.SafetyError ?? "");
                writer.Write(entry.ModifiedUtc.Ticks);
            }
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()))[..16];
    }

    /// <summary>True only for an exact cache location in the known catalogue for this context.</summary>
    public static bool IsKnownCachePath(string path, CacheCleanupContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        context ??= new CacheCleanupContext();
        string candidate;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            candidate = TrimFull(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        var comparison = context.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Locations(context).Any(location => string.Equals(location.Path, candidate, comparison));
    }

    /// <summary>Rechecks that a path and every existing ancestor is free of symlink/reparse points.</summary>
    public static bool HasUnsafePath(string path, ICacheFileSystem? fileSystem = null)
    {
        fileSystem ??= PhysicalCacheFileSystem.Shared;
        try
        {
            var current = TrimFull(path);
            while (true)
            {
                var attributes = fileSystem.GetAttributes(current);
                if (attributes is { } value && (value & FileAttributes.ReparsePoint) != 0) return true;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || parent == current) return false;
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    public static CacheCleanupResult Apply(string? planToken, CacheCleanupContext? context = null,
        IProcessRunner? runner = null, ICacheTrash? trash = null, CacheAuditWriter? audit = null,
        CancellationToken cancellationToken = default)
    {
        context ??= new CacheCleanupContext();
        var plan = Plan(context, cancellationToken);
        if (string.IsNullOrWhiteSpace(planToken) || !string.Equals(planToken, plan.Token, StringComparison.OrdinalIgnoreCase))
            return new(false, plan.Token, [],
                "The cache cleanup plan is missing or has changed. Review the current list and repeat with its --plan value.");

        if (audit is not null && !audit("cache-clean-plan", "package caches", plan.Token, "started", false))
            return new(false, plan.Token, [], "Audit log unavailable; no caches were cleaned.");

        var items = new List<CacheCleanupStepResult>();
        string? operationError = null;
        foreach (var entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsKnownCachePath(entry.Path, context))
            {
                var message = "Refused: path is outside the known cache locations.";
                items.Add(new(entry.Tool, entry.Path, CacheCleanupAction.Refused, false, false, "refused", message));
                if (!WriteAudit(audit, entry.Tool, entry.Path, message, "refused", false, ref operationError)) break;
                continue;
            }

            if (!entry.Present)
            {
                var refused = !entry.Safe || entry.Action == CacheCleanupAction.Refused;
                var message = entry.SafetyError ?? "Not present.";
                items.Add(new(entry.Tool, entry.Path, entry.Action, false, !refused,
                    refused ? "refused" : "skipped", message));
                if (!WriteAudit(audit, entry.Tool, entry.Path, message, refused ? "refused" : "skipped", false, ref operationError)) break;
                continue;
            }

            if (!entry.Safe || entry.Action == CacheCleanupAction.Refused)
            {
                var message = entry.SafetyError ?? "Refused: unsafe cache location.";
                items.Add(new(entry.Tool, entry.Path, entry.Action, false, false, "refused", message));
                if (!WriteAudit(audit, entry.Tool, entry.Path, message, "refused", false, ref operationError)) break;
                continue;
            }

            if (entry.Action == CacheCleanupAction.Manual)
            {
                items.Add(new(entry.Tool, entry.Path, entry.Action, false, true, "manual", entry.Instruction));
                if (!WriteAudit(audit, entry.Tool, entry.Path, entry.Instruction, "manual", false, ref operationError)) break;
                continue;
            }

            if (entry.Action == CacheCleanupAction.Command)
            {
                if (entry.FileName is null)
                {
                    const string missing = "Refused: the planned command is missing.";
                    items.Add(new(entry.Tool, entry.Path, entry.Action, false, false, "failed", missing));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, missing, "failed", false, ref operationError)) break;
                    continue;
                }

                if (audit is not null && !audit("cache-clean", entry.Path,
                        entry.Tool + ": " + entry.DisplayCommand, "started", false))
                {
                    operationError = "Audit log unavailable; no further cache steps were run.";
                    break;
                }

                var (file, arguments) = context.ResolveCommand(entry.FileName, entry.Arguments);
                var result = (runner ?? ProcessRunner.Shared).Run(file, arguments, TimeSpan.FromMinutes(10),
                    ProcessRunner.NeutralWorkingDirectory, cancellationToken: cancellationToken);
                if (result.Succeeded)
                {
                    var message = Summary(result.Combined, "Cache cleaned.");
                    items.Add(new(entry.Tool, entry.Path, entry.Action, true, true, "completed", message));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, entry.Tool + ": " + message, "completed", false, ref operationError)) break;
                }
                else
                {
                    var message = result.Error ?? Summary(result.Combined,
                        "Command failed with exit code " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                    items.Add(new(entry.Tool, entry.Path, entry.Action, true, false, "failed", message));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, entry.Tool + ": " + message, "failed", false, ref operationError)) break;
                }
                continue;
            }

            if (entry.Action == CacheCleanupAction.Trash)
            {
                if (trash is null)
                {
                    const string message = "No trash service is available; the cache was not moved.";
                    items.Add(new(entry.Tool, entry.Path, entry.Action, false, false, "failed", message));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, message, "failed", false, ref operationError)) break;
                    continue;
                }

                if (HasUnsafePath(entry.Path, context.FileSystem))
                {
                    const string message = "Refused: cache root is a symbolic link or reparse point.";
                    items.Add(new(entry.Tool, entry.Path, entry.Action, false, false, "refused", message));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, message, "refused", false, ref operationError)) break;
                    continue;
                }

                if (audit is not null && !audit("cache-clean", entry.Path,
                        entry.Tool + ": move cache root to trash", "started", true))
                {
                    operationError = "Audit log unavailable; no further cache steps were run.";
                    break;
                }

                try
                {
                    trash.Move(entry.Path);
                    items.Add(new(entry.Tool, entry.Path, entry.Action, true, true, "trashed", "Moved to trash."));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, entry.Tool + ": moved to trash", "trashed", true, ref operationError)) break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    items.Add(new(entry.Tool, entry.Path, entry.Action, true, false, "failed", ex.Message));
                    if (!WriteAudit(audit, entry.Tool, entry.Path, entry.Tool + ": " + ex.Message, "failed", true, ref operationError)) break;
                }
                continue;
            }

            var unknown = "Refused: unsupported cache action.";
            items.Add(new(entry.Tool, entry.Path, entry.Action, false, false, "refused", unknown));
            if (!WriteAudit(audit, entry.Tool, entry.Path, unknown, "refused", false, ref operationError)) break;
        }

        var succeeded = operationError is null && items.All(item => item.Succeeded);
        return new(succeeded, plan.Token, items, operationError);
    }

    private static bool WriteAudit(CacheAuditWriter? audit, string tool, string path, string detail,
        string outcome, bool reversible, ref string? operationError)
    {
        if (audit is null) return true;
        if (audit("cache-clean", path, tool + ": " + detail, outcome, reversible)) return true;
        operationError = "Audit log unavailable; no further cache steps were run.";
        return false;
    }

    private static string Summary(string combined, string fallback)
    {
        var text = combined.Trim();
        if (text.Length == 0) return fallback;
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    private static CachePlanEntry Inspect(CacheLocation location, CacheCleanupContext context,
        CancellationToken cancellationToken)
    {
        var path = location.Path;
        var hasCommand = location.FileName is not null;
        var defaultAction = hasCommand ? CacheCleanupAction.Command
            : context.TrashAvailable ? CacheCleanupAction.Trash : CacheCleanupAction.Manual;
        var instruction = hasCommand
            ? location.FileName + " " + string.Join(' ', location.Arguments)
            : context.TrashAvailable
                ? "Move the cache root to trash (no documented clean command is recorded for " + location.Tool + ")."
                : "No documented clean command is recorded for " + location.Tool +
                  "; move the cache root to trash or remove it manually with your file manager.";

        bool safe = true;
        string? safetyError = null;
        DateTime modified = DateTime.MinValue;
        FileAttributes? attributes = null;
        string? attributeError = null;
        try
        {
            attributes = context.FileSystem.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            attributeError = ex.Message;
        }
        if (attributeError is not null)
        {
            return new(location.Tool, location.Label, path, false, false, null,
                "unavailable: " + attributeError, CacheCleanupAction.Refused,
                "Refused: the cache location could not be inspected.", location.FileName,
                location.Arguments, "Cache location could not be inspected: " + attributeError, modified);
        }
        if (attributes is not null && HasUnsafePath(path, context.FileSystem))
        {
            safe = false;
            safetyError = "Refused: cache root or an ancestor is a symbolic link or reparse point.";
        }

        if (!safe)
        {
            return new(location.Tool, location.Label, path, false, false, null,
                "unavailable: symbolic link or reparse point", CacheCleanupAction.Refused,
                "Refused: symlinked or reparse-point cache roots are never cleaned.", location.FileName,
                location.Arguments, safetyError, modified);
        }

        if (attributes is null)
        {
            return new(location.Tool, location.Label, path, false, true, null, "not present",
                defaultAction, instruction, location.FileName, location.Arguments, null, modified);
        }

        if ((attributes.Value & FileAttributes.Directory) == 0)
        {
            return new(location.Tool, location.Label, path, false, false, null,
                "unavailable: not a directory", CacheCleanupAction.Refused,
                "Refused: the cache location is not a directory.", location.FileName,
                location.Arguments, "Cache location is not a directory.", modified);
        }

        try
        {
            modified = context.FileSystem.GetLastWriteTimeUtc(path) ?? DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            modified = DateTime.MinValue;
        }

        var (size, status, containsReparse) = Measure(path, context.FileSystem, cancellationToken);
        if (containsReparse && defaultAction == CacheCleanupAction.Trash)
        {
            return new(location.Tool, location.Label, path, true, false, size, status,
                CacheCleanupAction.Refused,
                "Refused: the cache contains a symbolic link or reparse point; move it manually after checking its contents.",
                location.FileName, location.Arguments,
                "Refused: the cache contains a symbolic link or reparse point.", modified);
        }

        return new(location.Tool, location.Label, path, true, true, size, status,
            defaultAction, instruction, location.FileName, location.Arguments, null, modified);
    }

    private static (long? Bytes, string Status, bool ContainsReparse) Measure(string root, ICacheFileSystem fileSystem,
        CancellationToken cancellationToken)
    {
        try
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entries = fileSystem.Enumerate(directory);
                if (entries is null) return (null, "unavailable: directory could not be read", false);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        return (null, "unavailable: contains a symbolic link or reparse point", true);
                    if (entry.IsDirectory) pending.Push(Path.Combine(directory, entry.Name));
                    else total = checked(total + entry.Length);
                }
            }
            return (total, "measured", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return (null, "unavailable: " + ex.Message, false);
        }
    }

    private static List<CacheLocation> Locations(CacheCleanupContext context)
    {
        var locations = new List<CacheLocation>();
        var home = CleanBase(context.Home);
        var local = CleanBase(context.LocalAppData);
        var xdgCache = Absolute(context.XdgCacheHome) ?? Child(home, ".cache");
        var xdgData = Absolute(context.XdgDataHome) ?? Child(home, ".local", "share");

        // npm: Posix ~/.npm, Windows %LocalAppData%\npm-cache; npm_config_cache overrides both.
        var npmCache = Override(context, "npm_config_cache")
                       ?? (context.Windows ? Child(local, "npm-cache") : Child(home, ".npm"));
        Add(locations, "npm", "npm cache", npmCache, "npm", NpmCacheClean);

        // pnpm store: platform pnpm home + /store.
        var pnpmStore = context.Windows
            ? Child(local, "pnpm", "store")
            : context.MacOS
                ? Child(home, "Library", "pnpm", "store")
                : Child(xdgData, "pnpm", "store");
        Add(locations, "pnpm", "pnpm store", pnpmStore, "pnpm", PnpmStorePrune);

        // Yarn Classic cache and Yarn Berry global cache (~/.yarn/berry/cache).
        var yarnCache = Override(context, "YARN_CACHE_FOLDER")
                        ?? (context.Windows
                            ? Child(local, "Yarn", "Cache")
                            : context.MacOS
                                ? Child(home, "Library", "Caches", "Yarn")
                                : Child(xdgCache, "yarn"));
        Add(locations, "yarn", "Yarn Classic cache", yarnCache, null, []);
        Add(locations, "yarn", "Yarn Berry cache", Child(home, ".yarn", "berry", "cache"), null, []);

        // Go module cache: GOMODCACHE, else first GOPATH entry + pkg/mod, else ~/go/pkg/mod.
        var goModuleCache = Override(context, "GOMODCACHE");
        if (goModuleCache is null)
        {
            var goPath = context.EnvironmentVariable("GOPATH");
            var firstGoPath = goPath?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Absolute).FirstOrDefault(path => path is not null);
            goModuleCache = firstGoPath is not null ? Child(firstGoPath, "pkg", "mod") : Child(home, "go", "pkg", "mod");
        }
        Add(locations, "go", "Go module cache", goModuleCache, "go", GoCleanModCache);

        // Maven repository (~/.m2/repository) and Gradle caches (~/.gradle/caches or GRADLE_USER_HOME/caches).
        Add(locations, "maven", "Maven repository", Child(home, ".m2", "repository"), null, []);
        var gradleHome = Override(context, "GRADLE_USER_HOME");
        var gradleCaches = gradleHome is not null ? Child(gradleHome, "caches") : Child(home, ".gradle", "caches");
        Add(locations, "gradle", "Gradle caches", gradleCaches, null, []);

        // NuGet global packages folder (NUGET_PACKAGES overrides ~/.nuget/packages).
        var nugetPackages = Override(context, "NUGET_PACKAGES") ?? Child(home, ".nuget", "packages");
        Add(locations, "nuget", "NuGet global packages", nugetPackages, null, []);

        // pip and uv caches, with their documented directory overrides.
        var pipCache = Override(context, "PIP_CACHE_DIR")
                       ?? (context.Windows
                           ? Child(local, "pip", "cache")
                           : context.MacOS
                               ? Child(home, "Library", "Caches", "pip")
                               : Child(xdgCache, "pip"));
        Add(locations, "pip", "pip cache", pipCache, null, []);

        var uvCache = Override(context, "UV_CACHE_DIR")
                      ?? (context.Windows
                          ? Child(local, "uv", "cache")
                          : context.MacOS
                              ? Child(home, "Library", "Caches", "uv")
                              : Child(xdgCache, "uv"));
        Add(locations, "uv", "uv cache", uvCache, null, []);

        return locations;
    }

    private static void Add(List<CacheLocation> locations, string tool, string label, string? path,
        string? fileName, IReadOnlyList<string> arguments)
    {
        if (path is null) return;
        locations.Add(new CacheLocation(tool, label, path, fileName, arguments));
    }

    private static string? Absolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            return TrimFull(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? CleanBase(string? path) => Absolute(path);

    private static string? Override(CacheCleanupContext context, string variable) =>
        Absolute(context.EnvironmentVariable(variable));

    private static string? Child(string? root, params string[] parts)
    {
        if (root is null) return null;
        try
        {
            var combined = root;
            foreach (var part in parts) combined = Path.Combine(combined, part);
            return TrimFull(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string TrimFull(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
