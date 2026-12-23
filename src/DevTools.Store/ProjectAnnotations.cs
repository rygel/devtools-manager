using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

public sealed record ProjectEditResult(bool Succeeded, string Message);

/// <summary>
/// User-owned project annotations (tags, note) and manual toolchain overrides. Every edit runs
/// under the store's scan lock, writes the changed snapshot back, and records a started/final
/// pair in the audit log. Stored in the snapshot JSON next to the project record, so
/// <see cref="DevTools.Scan.ProjectScanner"/> carries the fields across rescans and moves by
/// stable project identity the same way it carries the ignored state.
/// </summary>
public static class ProjectAnnotations
{
    public static ProjectEditResult AddTag(SqliteStore store, string path, string tag)
    {
        tag = tag.Trim();
        if (tag.Length == 0) return new(false, "A tag cannot be empty.");
        return Save(store, path, "tag", "add " + tag, project =>
        {
            if (project.Tags.Any(existing => string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)))
                return (false, "Already tagged " + tag + ": " + project.Path);
            project.Tags.Add(tag);
            return (true, "Tagged " + project.Path + " with " + tag + ".");
        });
    }

    public static ProjectEditResult RemoveTag(SqliteStore store, string path, string tag)
    {
        tag = tag.Trim();
        if (tag.Length == 0) return new(false, "A tag cannot be empty.");
        return Save(store, path, "tag", "remove " + tag, project =>
        {
            var removed = project.Tags.RemoveAll(existing => string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase));
            return removed == 0
                ? (false, "Tag not present: " + tag)
                : (true, "Removed tag " + tag + " from " + project.Path + ".");
        });
    }

    public static ProjectEditResult SetTags(SqliteStore store, string path, IEnumerable<string> tags)
    {
        var normalized = NormalizeTags(tags);
        var detail = normalized.Count == 0 ? "cleared" : string.Join(", ", normalized);
        return Save(store, path, "tag", detail, project =>
        {
            if (project.Tags.SequenceEqual(normalized, StringComparer.OrdinalIgnoreCase))
                return (false, "Tags are unchanged for " + project.Path + ".");
            project.Tags = normalized;
            return (true, normalized.Count == 0 ? "Cleared tags for " + project.Path + "." : "Tags saved for " + project.Path + ".");
        });
    }

    public static ProjectEditResult SetNote(SqliteStore store, string path, string? note)
    {
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var detail = note is null ? "cleared" : "set: " + (note.Length <= 200 ? note : note[..200] + "...");
        return Save(store, path, "note", detail, project =>
        {
            if (string.Equals(project.Note, note, StringComparison.Ordinal))
                return (false, "The note is unchanged for " + project.Path + ".");
            project.Note = note;
            return (true, note is null ? "Cleared note for " + project.Path + "." : "Note saved for " + project.Path + ".");
        });
    }

    public static ProjectEditResult SetOverride(SqliteStore store, string path, ToolKind tool, string version)
    {
        version = version.Trim();
        if (version.Length == 0) return new(false, "An override version cannot be empty.");
        var label = ToolKinds.Display(tool);
        return Save(store, path, "override", label + " " + version, project =>
        {
            if (project.ToolOverrides.TryGetValue(tool, out var existing) && string.Equals(existing, version, StringComparison.Ordinal))
                return (false, "Override unchanged: " + label + " " + version + ".");
            project.ToolOverrides[tool] = version;
            return (true, "Override set: " + label + " " + version + " for " + project.Path + ".");
        });
    }

    public static ProjectEditResult ClearOverride(SqliteStore store, string path, ToolKind tool)
    {
        var label = ToolKinds.Display(tool);
        return Save(store, path, "override", "cleared " + label, project =>
        {
            if (!project.ToolOverrides.Remove(tool))
                return (false, "No override set for " + label + " on " + project.Path + ".");
            return (true, "Override cleared: " + label + " for " + project.Path + ".");
        });
    }

    /// <summary>Trims, drops empty entries and removes case-insensitive duplicates while keeping order.</summary>
    public static List<string> NormalizeTags(IEnumerable<string> tags)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var tag = raw.Trim();
            if (tag.Length == 0 || !seen.Add(tag)) continue;
            result.Add(tag);
        }
        return result;
    }

    private static ProjectEditResult Save(SqliteStore store, string path, string action, string detail,
        Func<ProjectRecord, (bool Changed, string Message)> mutate)
    {
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return new(false, "Another operation is using this index.");

        IndexSnapshot? snapshot;
        try { snapshot = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { return new(false, "The index could not be read: " + ex.Message); }
        if (snapshot is null) return new(false, "The index is unavailable; run a scan first.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PlatformPaths.Expand(path)));
        var project = snapshot.Projects.FirstOrDefault(p =>
            string.Equals(Path.TrimEndingDirectorySeparator(p.Path), full, comparison));
        if (project is null) return new(false, "No indexed project at " + full + ".");

        var (changed, message) = mutate(project);
        if (!changed) return new(true, message);

        if (!store.AppendAudit(new AuditEntry { Action = action, Target = project.Path, Detail = detail, Outcome = "started" }))
            return new(false, "Audit log unavailable; the index was not changed.");
        try { store.Save(snapshot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(false, "The index could not be saved: " + ex.Message); }
        if (!store.AppendAudit(new AuditEntry { Action = action, Target = project.Path, Detail = detail, Outcome = "indexed" }))
            return new(false, "The index was updated but the final audit record could not be written.");
        return new(true, message);
    }
}
