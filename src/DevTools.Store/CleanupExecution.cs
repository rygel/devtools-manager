using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

public sealed record CleanupItemResult(string Path, bool Moved, string Message);
public sealed record CleanupResult(bool Succeeded, IReadOnlyList<CleanupItemResult> Items, string? Error = null);

/// <summary>Applies a reviewed artifact cleanup through the <see cref="ActionExecutor"/>: every target goes to the trash.</summary>
public static class CleanupExecution
{
    public static CleanupResult Apply(SqliteStore store, string? projectPath, DateTimeOffset? olderThan,
        string? artifactName, bool confirmed, string? fingerprint, ActionPorts? ports = null)
    {
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "cleanup",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var targets = ArtifactCleanup.Plan(snapshot.Projects, projectPath, olderThan, artifactName: artifactName);
                return new ActionPlan
                {
                    Token = ArtifactCleanup.Fingerprint(targets),
                    StopOnFailure = false,
                    Prepare = () => InvalidateMeasurements(store, snapshot, targets),
                    Steps = targets.Select(target => (ActionStep)new TrashStep
                    {
                        Action = "prune",
                        Target = target.Directory,
                        Detail = target.Project.DisplayName,
                        Reversible = true,
                        Guard = () => PathSafety.HasLink(target.Directory) || ArtifactCleanup.HasChanged(target)
                            ? "Unsafe, changed, or unavailable path."
                            : null
                    }).ToList()
                };
            }
        }, ports);
        return new(run.Succeeded,
            run.Items.Select(item => new CleanupItemResult(item.Step.Target, item.Outcome == ActionOutcomes.Trashed, item.Message)).ToList(),
            run.Error);
    }

    /// <summary>Measured sizes stop being true once targets move; clear them before anything moves.</summary>
    private static string? InvalidateMeasurements(SqliteStore store, IndexSnapshot snapshot, IReadOnlyList<ArtifactTarget> targets)
    {
        if (!targets.Any(target => target.Project.SizeBytes is not null || target.Project.ArtifactBytes is not null)) return null;
        foreach (var target in targets)
        {
            target.Project.SizeBytes = null;
            target.Project.ArtifactBytes = null;
        }
        try
        {
            store.Save(snapshot);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Disk measurements could not be invalidated; no targets were moved: " + ex.Message;
        }
    }
}
