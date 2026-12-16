using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

public sealed record PinItemResult(string Path, bool Succeeded, bool Created, string Message);
public sealed record PinApplyResult(bool Succeeded, IReadOnlyList<PinItemResult> Items, string? Error, string? BackupDirectory);

/// <summary>Applies a reviewed pin through the <see cref="ActionExecutor"/>: one native pin file is created or updated.</summary>
public static class PinExecution
{
    public static PinApplyResult Apply(SqliteStore store, ToolKind tool, string target, string? requestedPath, bool confirmed, string? fingerprint)
    {
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "pin",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var project = PinPlanner.FindProject(snapshot, requestedPath, out var lookupError);
                if (project is null) return ActionPlan.Refused(lookupError);
                var plan = PinPlanner.Plan(project, tool, target);
                if (plan.IsRefused) return ActionPlan.Refused(plan.Error);
                if (plan.IsUnchanged || plan.Edit is not { } edit) return new ActionPlan { Token = plan.Fingerprint };
                return new ActionPlan
                {
                    Token = plan.Fingerprint,
                    Steps =
                    [
                        new EditFileStep
                        {
                            Action = "pin",
                            Target = edit.FullPath,
                            Detail = edit.CreatesFile ? edit.Change : $"{edit.RelativePath}: {edit.Change}",
                            Reversible = true,
                            Edit = edit
                        }
                    ]
                };
            }
        });
        var items = run.Items.Select(item => new PinItemResult(item.Step.Target, !item.Failed,
            item.Outcome == ActionOutcomes.Created, item.Message)).ToList();
        return new(run.Succeeded, items, run.Error, run.BackupDirectory);
    }
}
