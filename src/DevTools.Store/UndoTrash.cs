using System.Globalization;
using System.Text;
using DevTools.Providers;

namespace DevTools.Store;

public sealed record TrashLookupResult(
    bool Found,
    string? TrashedPath,
    string? SidecarPath,
    string? ManualInstruction)
{
    public static TrashLookupResult NotFound(string instruction) => new(false, null, null, instruction);
    public static TrashLookupResult Manual(string instruction) => new(false, null, null, instruction);
    public static TrashLookupResult At(string trashedPath, string? sidecarPath = null) => new(true, trashedPath, sidecarPath, null);
}

/// <summary>
/// Platform seam for locating and restoring items moved to trash. Implementations must return
/// a manual instruction instead of guessing when the trashed location cannot be identified reliably.
/// </summary>
public interface IUndoTrash
{
    TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt);

    /// <summary>Moves the located trash entry back to <paramref name="originalPath"/>.</summary>
    string Restore(TrashLookupResult lookup, string originalPath);
}

public static class PlatformUndoTrash
{
    public static IUndoTrash Shared { get; } = Create();

    private static IUndoTrash Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsRecycleBinUndoTrash();
        if (OperatingSystem.IsMacOS()) return new MacUndoTrash(PlatformPaths.Home);
        return new LinuxManualUndoTrash();
    }
}

internal sealed class LinuxManualUndoTrash : IUndoTrash
{
    public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt) =>
        TrashLookupResult.NotFound(
            $"Restore {originalPath} manually from your desktop Trash or file manager; 'gio trash' does not expose the moved location reliably to devtools.");

    public string Restore(TrashLookupResult lookup, string originalPath) =>
        throw new IOException("The trashed location is unavailable; restore the path manually.");
}

/// <summary>
/// Restores entries which this app moved into <c>~/.Trash</c> under the original name or the
/// unique numbered variant MacTrash chose. More than one matching candidate is treated as ambiguous.
/// </summary>
internal sealed class MacUndoTrash : IUndoTrash
{
    private readonly string? _home;

    public MacUndoTrash(string? home) => _home = home;

    public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt)
    {
        if (string.IsNullOrWhiteSpace(_home))
            return TrashLookupResult.NotFound($"Restore {originalPath} manually from ~/.Trash; the home directory is unavailable.");

        var trash = Path.Combine(_home, ".Trash");
        try
        {
            if (!Directory.Exists(trash))
                return TrashLookupResult.NotFound($"Restore {originalPath} manually from ~/.Trash; the Trash directory is unavailable.");
            var attributes = File.GetAttributes(trash);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                return TrashLookupResult.NotFound($"Restore {originalPath} manually from ~/.Trash; the Trash directory is not a real directory.");

            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(originalPath));
            if (string.IsNullOrWhiteSpace(name))
                return TrashLookupResult.NotFound($"Restore {originalPath} manually from ~/.Trash; the original name is unavailable.");

            var candidates = new List<string>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(trash))
            {
                var entryName = Path.GetFileName(entry);
                if (!string.Equals(entryName, name, StringComparison.Ordinal) &&
                    !IsNumberedVariant(entryName, name))
                    continue;
                candidates.Add(entry);
            }

            if (candidates.Count == 1) return TrashLookupResult.At(candidates[0]);
            if (candidates.Count > 1)
                return TrashLookupResult.NotFound(
                    $"Restore {originalPath} manually from ~/.Trash; multiple entries ({candidates.Count}) may match and devtools will not guess which one to move back.");
            return TrashLookupResult.NotFound(
                $"Restore {originalPath} manually from ~/.Trash; no matching Trash entry was found.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return TrashLookupResult.NotFound($"Restore {originalPath} manually from ~/.Trash; inspecting Trash failed: {ex.Message}");
        }
    }

    public string Restore(TrashLookupResult lookup, string originalPath)
    {
        if (lookup.TrashedPath is null) throw new IOException("No trash entry was located.");
        if (PathExists(originalPath))
            throw new IOException("The target path already exists; nothing was restored.");

        if (Directory.Exists(lookup.TrashedPath)) Directory.Move(lookup.TrashedPath, originalPath);
        else File.Move(lookup.TrashedPath, originalPath);
        return "Restored from ~/.Trash.";
    }

    private static bool IsNumberedVariant(string entryName, string originalName)
    {
        var prefix = originalName + " ";
        if (!entryName.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var suffix = entryName[prefix.Length..];
        return int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 2;
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);
}

/// <summary>
/// Locates the matching pair of <c>$I</c> metadata and <c>$R</c> payload files in the Windows
/// Recycle Bin by original path and deletion time, then moves the payload back.
/// </summary>
internal sealed class WindowsRecycleBinUndoTrash : IUndoTrash
{
    private readonly Func<IEnumerable<string>> _roots;
    private static readonly TimeSpan MatchWindow = TimeSpan.FromMinutes(10);

    public WindowsRecycleBinUndoTrash() : this(DefaultRoots) { }

    internal WindowsRecycleBinUndoTrash(Func<IEnumerable<string>> roots) => _roots = roots;

    public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt)
    {
        var normalized = Normalize(originalPath);
        (string Info, string Payload, double DeltaSeconds)? best = null;
        var manualReason = "";

        try
        {
            foreach (var root in _roots())
            {
                if (!Directory.Exists(root)) continue;
                IEnumerable<string> bins;
                try { bins = Directory.EnumerateDirectories(root); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var bin in bins)
                {
                    IEnumerable<string> infoFiles;
                    try { infoFiles = Directory.EnumerateFiles(bin, "$I*"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                    foreach (var info in infoFiles)
                    {
                        try
                        {
                            var length = new FileInfo(info).Length;
                            if (length <= 0 || length > 1024 * 1024) continue;
                            var bytes = File.ReadAllBytes(info);
                            if (!TryParseInfo(bytes, out var recordedPath, out var deletedAt)) continue;
                            if (!string.Equals(Normalize(recordedPath), normalized, StringComparison.OrdinalIgnoreCase)) continue;
                            var delta = Math.Abs((deletedAt - trashedAt.UtcDateTime).TotalSeconds);
                            if (delta > MatchWindow.TotalSeconds) continue;
                            var payload = Path.Combine(bin, "$R" + Path.GetFileName(info)[2..]);
                            if (!File.Exists(payload) && !Directory.Exists(payload))
                            {
                                manualReason = "the Recycle Bin metadata matched but the $R payload is missing";
                                continue;
                            }

                            if (best is null || delta < best.Value.DeltaSeconds)
                                best = (info, payload, delta);
                            else if (Math.Abs(delta - best.Value.DeltaSeconds) < 0.001)
                            {
                                return TrashLookupResult.NotFound(
                                    $"Restore {originalPath} manually from the Recycle Bin; more than one matching Recycle Bin entry was found for this path and time.");
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            // Skip unreadable metadata entries; another entry may still match.
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return TrashLookupResult.NotFound($"Restore {originalPath} manually from the Recycle Bin; inspecting the Recycle Bin failed: {ex.Message}");
        }

        if (best is { } match)
            return TrashLookupResult.At(match.Payload, match.Info);

        var detail = manualReason.Length > 0 ? " (" + manualReason + ")" : "";
        return TrashLookupResult.NotFound(
            $"Restore {originalPath} manually from the Recycle Bin; no matching deleted entry with the original path and deletion time near the audit record was found{detail}.");
    }

    public string Restore(TrashLookupResult lookup, string originalPath)
    {
        if (lookup.TrashedPath is null) throw new IOException("No Recycle Bin entry was located.");
        if (File.Exists(originalPath) || Directory.Exists(originalPath))
            throw new IOException("The target path already exists; nothing was restored.");

        if (UndoPlanner.HasUnsafePathAllowMissing(originalPath))
            throw new IOException("The target path contains a symbolic link or is unavailable.");

        var parent = Path.GetDirectoryName(Path.GetFullPath(originalPath));
        if (parent is not null && !Directory.Exists(parent))
            Directory.CreateDirectory(parent);

        if (Directory.Exists(lookup.TrashedPath)) Directory.Move(lookup.TrashedPath, originalPath);
        else File.Move(lookup.TrashedPath, originalPath);

        var sidecarNote = "";
        if (lookup.SidecarPath is not null)
        {
            try { File.Delete(lookup.SidecarPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sidecarNote = $" The Recycle Bin metadata file could not be removed: {ex.Message}";
            }
        }

        return "Restored from the Recycle Bin." + sidecarNote;
    }

    /// <summary>Parses the fixed header plus the v1 fixed-width or v2 length-prefixed original path of a $I file.</summary>
    internal static bool TryParseInfo(byte[] bytes, out string originalPath, out DateTime deletedAtUtc)
    {
        originalPath = "";
        deletedAtUtc = default;
        if (bytes.Length < 28) return false;

        var version = BitConverter.ToInt64(bytes, 0);
        var filetime = BitConverter.ToInt64(bytes, 16);
        if (version is not (1 or 2)) return false;
        if (filetime <= 0) return false;
        try { deletedAtUtc = DateTime.FromFileTimeUtc(filetime); }
        catch (ArgumentOutOfRangeException) { return false; }

        if (version == 1)
        {
            if (bytes.Length < 24 + 520) return false;
            originalPath = DecodeUtf16(bytes, 24, 520);
            return originalPath.Length > 0;
        }

        var characters = BitConverter.ToInt32(bytes, 24);
        if (characters <= 0 || characters > 32767) return false;
        var byteCount = characters * 2;
        if (bytes.Length < 28 + byteCount) return false;
        originalPath = DecodeUtf16(bytes, 28, byteCount);
        return originalPath.Length > 0;
    }

    private static string DecodeUtf16(byte[] bytes, int offset, int length)
    {
        var text = Encoding.Unicode.GetString(bytes, offset, length);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().TrimEnd('/', '\\');
        }
    }

    private static IEnumerable<string> DefaultRoots()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (var drive in drives)
        {
            string root;
            try
            {
                if (!drive.IsReady) continue;
                root = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            yield return root;
        }
    }
}
