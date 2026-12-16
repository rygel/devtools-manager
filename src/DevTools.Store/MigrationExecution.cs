using DevTools.Providers;

namespace DevTools.Store;

public sealed record MigrationItemResult(string Path, bool Succeeded, string Message);
public sealed record MigrationResult(bool Succeeded, IReadOnlyList<MigrationItemResult> Items, string? Error = null, string? BackupDirectory = null);

/// <summary>Applies a reviewed migration through the <see cref="ActionExecutor"/>.</summary>
public static class MigrationExecution
{
    /// <summary>
    /// Apply a reviewed migration. The plan is rebuilt from the saved index with the same options,
    /// including <see cref="MigrationOptions.ProjectPaths"/>, so a selection is planned and applied alike.
    /// </summary>
    public static MigrationResult Apply(SqliteStore store, MigrationOptions options, bool confirmed, string? fingerprint)
    {
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "migration",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var plan = MigrationPlanner.Plan(snapshot.Projects, options);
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
