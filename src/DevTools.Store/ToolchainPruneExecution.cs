using DevTools.Providers;

namespace DevTools.Store;

public sealed record ToolchainPruneItemResult(
    string Tool,
    string Version,
    string Manager,
    string Path,
    string Outcome,
    string Message,
    string Rollback);

public sealed record ToolchainPruneResult(
    bool Succeeded,
    IReadOnlyList<ToolchainPruneItemResult> Items,
    string? Error = null);

/// <summary>
/// Applies a reviewed toolchain prune plan through the <see cref="ActionExecutor"/>. A failed
/// command stops the run; manual steps are only recorded, never run.
/// </summary>
public static class ToolchainPruneExecution
{
    public static ToolchainPruneResult Apply(SqliteStore store, IReadOnlyCollection<string>? forceProjects,
        bool confirmed, string? fingerprint, ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        List<ToolchainPruneStep> steps = [];
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "toolchain prune",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot), forceProjects);
                steps = plan.Steps;
                return new ActionPlan { Token = plan.Plan, Steps = steps.Select(Step).ToList() };
            }
        }, ports, cancellationToken);
        return new(run.Succeeded,
            run.Items.Select((item, index) =>
            {
                var step = steps[index];
                return new ToolchainPruneItemResult(step.Tool, step.Version, step.Manager, step.Path,
                    item.Outcome, item.Message, step.Rollback);
            }).ToList(),
            run.Error);
    }

    private static ActionStep Step(ToolchainPruneStep step)
    {
        var target = $"{step.Tool} {step.Version} (manager {(string.IsNullOrWhiteSpace(step.Manager) ? "unknown" : step.Manager)}) at {step.Path}";
        return step.Manual || step.FileName is null
            ? new RecordStep
            {
                Action = "prune-toolchain", Target = target, Detail = step.Display, Rollback = step.Rollback,
                Outcome = ActionOutcomes.Manual, Message = step.Hint ?? step.Description
            }
            : new CommandStep
            {
                Action = "prune-toolchain", Target = target, Detail = step.Display, Rollback = step.Rollback,
                FileName = step.FileName, Arguments = step.Arguments,
                SuccessMessage = "Uninstalled; rescan to refresh the inventory.",
                Reverse = [step.Reinstall]
            };
    }
}
