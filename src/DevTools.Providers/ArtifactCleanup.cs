using DevTools.Core.Model;
using System.Security.Cryptography;
using System.Text;

namespace DevTools.Providers;

public sealed record ArtifactTarget(ProjectRecord Project, string Directory, long? SizeBytes, DateTime CreatedUtc, DateTime ModifiedUtc);

/// <summary>
/// Moves one reviewed directory into the macOS user Trash (<c>~/.Trash</c>) without a shell.
/// Uses a same-volume directory rename and picks a unique name ("name", "name 2", ...) so existing
/// Trash entries are never overwritten. Limitations: Finder "Put Back" metadata is not recorded,
/// and a target on a different volume fails without changing the original. If the user Trash is
/// missing, is not a real directory, or is a symbolic link, cleanup reports unavailable and moves
/// nothing.
/// </summary>
public sealed class MacTrash
{
    internal const int MaxNameAttempts = 10_000;

    private readonly Func<string?> _homeDirectory;
    private readonly Func<string, FileAttributes?> _attributes;
    private readonly Func<string, bool> _entryExists;
    private readonly Action<string, string> _moveDirectory;

    public static MacTrash Shared { get; } = new();

    public MacTrash() : this(
        () => PlatformPaths.Home,
        RealAttributes,
        RealEntryExists,
        static (source, destination) => Directory.Move(source, destination))
    { }

    internal MacTrash(Func<string?> homeDirectory, Func<string, FileAttributes?> attributes,
        Func<string, bool> entryExists, Action<string, string> moveDirectory)
    {
        _homeDirectory = homeDirectory;
        _attributes = attributes;
        _entryExists = entryExists;
        _moveDirectory = moveDirectory;
    }

    public string? ResolveDirectory()
    {
        try
        {
            var home = _homeDirectory();
            if (string.IsNullOrWhiteSpace(home)) return null;
            var trash = Path.Combine(home, ".Trash");
            var attributes = _attributes(trash);
            if (attributes is null || (attributes.Value & FileAttributes.Directory) == 0) return null;
            if ((attributes.Value & FileAttributes.ReparsePoint) != 0) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Move(string sourceDirectory)
    {
        var trash = ResolveDirectory()
            ?? throw new IOException("The user Trash is unavailable; the target was not moved.");
        Move(sourceDirectory, trash);
    }

    public void Move(string sourceDirectory, string trashDirectory)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var sourceName = Path.GetFileName(source);
        if (!IsSafeEntryName(sourceName))
            throw new IOException("The cleanup target has no safe name for Trash.");
        for (var attempt = 0; attempt < MaxNameAttempts; attempt++)
        {
            var destination = SelectDestination(trashDirectory, sourceName, _entryExists)
                ?? throw new IOException("The Trash has no available name for the cleanup target.");
            try
            {
                _moveDirectory(source, destination);
                return;
            }
            catch (IOException) when (_entryExists(destination))
            {
                // Another process claimed this name between selection and the move; try the next one.
            }
        }
        throw new IOException("The Trash has no available name for the cleanup target.");
    }

    internal static string EntryName(string sourceName, int attempt) =>
        attempt <= 1 ? sourceName : sourceName + " " + attempt;

    internal static bool IsSafeEntryName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." &&
        !name.Contains('/') && !name.Contains('\\') && !name.Contains('\0');

    internal static string? SelectDestination(string? trashDirectory, string? sourceName, Func<string, bool> entryExists,
        int maxAttempts = MaxNameAttempts)
    {
        if (maxAttempts < 1 || sourceName is null || !IsSafeEntryName(sourceName) ||
            string.IsNullOrWhiteSpace(trashDirectory) || !Path.IsPathFullyQualified(trashDirectory))
            return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trashDirectory));
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var candidate = Path.Combine(root, EntryName(sourceName, attempt));
                if (!entryExists(candidate)) return candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        return null;
    }

    private static FileAttributes? RealAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool RealEntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fail closed: an uncertain existence check must not lead to overwriting a Trash entry.
            return true;
        }
    }
}

/// <summary>Builds a cleanup plan without changing project files.</summary>
public static class ArtifactCleanup
{
    private static readonly string[] Names = ["node_modules", "target", "obj", "dist"];

    public static bool IsKnownName(string name) => Names.Contains(name, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static string Fingerprint(IEnumerable<ArtifactTarget> targets)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            foreach (var target in targets.OrderBy(t => t.Directory, StringComparer.Ordinal))
            {
                writer.Write(target.Directory);
                writer.Write(target.CreatedUtc.Ticks);
                writer.Write(target.ModifiedUtc.Ticks);
            }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()))[..16];
    }

    public static bool HasUnsafePath(string path)
    {
        try
        {
            var current = Path.GetFullPath(path);
            while (true)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || parent == current) return false;
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    public static bool HasChanged(ArtifactTarget target)
    {
        var info = new DirectoryInfo(target.Directory);
        return !info.Exists || info.CreationTimeUtc != target.CreatedUtc || info.LastWriteTimeUtc != target.ModifiedUtc;
    }

    public static IReadOnlyList<ArtifactTarget> Plan(IEnumerable<ProjectRecord> projects, string? projectPath = null,
        DateTimeOffset? olderThan = null, bool measure = false, string? artifactName = null, CancellationToken cancellationToken = default)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var selectedPath = projectPath is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        var results = new List<ArtifactTarget>();
        foreach (var project in projects.Where(p => p.State == ProjectState.Active && !p.Stale))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Path));
            if (selectedPath is not null && !path.Equals(selectedPath, comparison)) continue;
            if (olderThan is not null && (project.LastActivityAt is null || project.LastActivityAt >= olderThan)) continue;
            foreach (var name in Names)
            {
                if (artifactName is not null && !name.Equals(artifactName, comparison)) continue;
                var target = Path.Combine(path, name);
                if (!Directory.Exists(target)) continue;
                var info = new DirectoryInfo(target);
                var created = info.CreationTimeUtc;
                var modified = info.LastWriteTimeUtc;
                results.Add(new ArtifactTarget(project, target, measure ? Measure(target, cancellationToken) : null, created, modified));
            }
        }
        return results;
    }

    private static long? Measure(string root, CancellationToken cancellationToken)
    {
        try
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return null;
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else if (entry is FileInfo file) total = checked(total + file.Length);
                }
            }
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }
}
