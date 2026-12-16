namespace DevTools.Providers;

/// <summary>Symlink discipline (DESIGN.md §10.3 rule 3): a mutating step never goes through a link or reparse point.</summary>
public static class PathSafety
{
    /// <summary>
    /// True when <paramref name="path"/> or any existing ancestor is a link or reparse point, or cannot be
    /// inspected. Missing entries are allowed, so a path that is about to be created or restored can be checked.
    /// </summary>
    public static bool HasLinkAllowMissing(string path)
    {
        try
        {
            var current = Path.GetFullPath(path);
            while (true)
            {
                FileAttributes? attributes = null;
                try { attributes = File.GetAttributes(current); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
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
}
