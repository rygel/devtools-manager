using DevTools.Providers;

namespace DevTools.Store;

public sealed record MigrationItemResult(string Path, bool Succeeded, string Message);
public sealed record MigrationResult(bool Succeeded, IReadOnlyList<MigrationItemResult> Items, string? Error = null, string? BackupDirectory = null);

/// <summary>Applies a reviewed migration through the <see cref="ActionExecutor"/>.</summary>
public static class MigrationExecution
{
    /// <summary>
    /// Apply a reviewed migration. When <paramref name="projectPaths"/> is given, only those
    /// projects participate in planning and changing files; null keeps the CLI-wide behavior.
    /// </summary>
    public static MigrationResult Apply(SqliteStore store, MigrationOptions options, bool confirmed, string? fingerprint,
        IReadOnlyCollection<string>? projectPaths = null)
    {
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "migration",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var projects = snapshot.Projects.Where(project => !project.Stale);
                if (projectPaths is not null)
                {
                    var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var selected = new HashSet<string>(projectPaths, comparison);
                    projects = projects.Where(project => selected.Contains(project.Path));
                }
                var plan = MigrationPlanner.Plan(projects, options);
                return new ActionPlan { Token = plan.Fingerprint, Steps = plan.Edits.Select(Edit).ToList() };
            }
        });
        return new(run.Succeeded,
            run.Items.Select(item => new MigrationItemResult(item.Step.Target, !item.Failed, item.Message)).ToList(),
            run.Error, run.BackupDirectory);
    }

    public static ActionStep Edit(FileEdit edit) => new EditFileStep
    {
        Action = "migrate",
        Target = edit.FullPath,
        Detail = edit.Change,
        Reversible = true,
        Edit = edit
    };
}
