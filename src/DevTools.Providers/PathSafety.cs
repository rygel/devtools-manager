namespace DevTools.Providers;

/// <summary>Symlink discipline (DESIGN.md §10.3 rule 3): a mutating step never goes through a link or reparse point.</summary>
public static class PathSafety
{
    /// <summary>
    /// True when <paramref name="path"/> or any ancestor is a link or reparse point, is missing, or cannot be
    /// inspected. For paths that must exist: a directory about to be trashed, a file about to be edited.
    /// </summary>
    public static bool HasLink(string path) => Walk(path, ReadAttributes, allowMissing: false);

    /// <summary>
    /// True when <paramref name="path"/> or any existing ancestor is a link or reparse point, or cannot be
    /// inspected. Missing entries are allowed, so a path that is about to be created or restored can be checked.
    /// </summary>
    /// <param name="attributes">Reads one entry's attributes, null when it does not exist. Defaults to the real file system.</param>
    public static bool HasLinkAllowMissing(string path, Func<string, FileAttributes?>? attributes = null) =>
        Walk(path, attributes ?? ReadAttributes, allowMissing: true);

    private static bool Walk(string path, Func<string, FileAttributes?> attributes, bool allowMissing)
    {
        try
        {
            var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            while (true)
            {
                var value = attributes(current);
                if (value is null && !allowMissing) return true;
                if (value is { } found && (found & FileAttributes.ReparsePoint) != 0) return true;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || parent == current) return false;
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static FileAttributes? ReadAttributes(string path)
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
}
