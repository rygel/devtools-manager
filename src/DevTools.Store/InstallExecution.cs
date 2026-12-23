using DevTools.Providers;

namespace DevTools.Store;

public sealed record InstallItemResult(string Tool, string Version, string Outcome, string Message);
public sealed record InstallResult(bool Succeeded, IReadOnlyList<InstallItemResult> Items, string? Error = null);

/// <summary>Applies a reviewed installation plan through the <see cref="ActionExecutor"/>.</summary>
public static class InstallExecution
{
    public static InstallResult Apply(SqliteStore store, string? tool, string? version, bool confirmed, string? fingerprint,
        ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PlannedStep> steps = [];
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "installation",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var plan = InstallPlanner.Build(MachineView.Build(snapshot), tool, version);
                steps = plan.Steps;
                return new ActionPlan { Token = plan.Plan, Steps = steps.Select(ToolchainSteps.Install).ToList() };
            }
        }, ports, cancellationToken);
        return new(run.Succeeded, ToolchainSteps.Results(run, steps), run.Error);
    }
}

/// <summary>How toolchain install and update steps become Action Plan steps, and their results back.</summary>
public static class ToolchainSteps
{
    public static ActionStep Install(PlannedStep step) => Command(step, "install", step.Tool + "@" + step.Version,
        TimeSpan.FromMinutes(10), "Installed; rescan to refresh the inventory.");

    public static ActionStep Update(PlannedStep step) => Command(step, "update", step.Tool + " " + step.Version,
        TimeSpan.FromMinutes(15), "Updated; rescan to refresh the inventory.") with { Rollback = UpdateExecution.RollbackNote(step) };

    public static IReadOnlyList<InstallItemResult> Results(ActionRun run, IReadOnlyList<PlannedStep> steps) =>
        run.Items.Select((item, index) => new InstallItemResult(steps[index].Tool, steps[index].Version, item.Outcome, item.Message)).ToList();

    private static ActionStep Command(PlannedStep step, string action, string target, TimeSpan timeout, string success) =>
        step.Manual || step.FileName is null
            ? new RecordStep
            {
                Action = action, Target = target, Detail = step.Display,
                Outcome = ActionOutcomes.Manual, Message = step.Hint ?? step.Description
            }
            : new CommandStep
            {
                Action = action, Target = target, Detail = step.Display,
                FileName = step.FileName, Arguments = step.Arguments, Timeout = timeout, SuccessMessage = success,
                Reverse = step.Reverse
            };
}
