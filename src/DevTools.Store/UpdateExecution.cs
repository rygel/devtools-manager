using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

/// <summary>Applies a reviewed update plan through the <see cref="ActionExecutor"/>. One failed manager does not stop unrelated ones.</summary>
public static class UpdateExecution
{
    /// <param name="stepToken">When set, only the step with this single-step token runs (the fingerprint then covers that step).</param>
    /// <param name="releases">The release data the plan was built with. It and <paramref name="outdatedOnly"/> must match the dry run, or the token will not.</param>
    public static InstallResult Apply(SqliteStore store, string? tool, bool confirmed, string? fingerprint, string? stepToken = null,
        IReadOnlyDictionary<ToolKind, IReadOnlyList<EolCycle>>? releases = null, bool outdatedOnly = false,
        ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        List<PlannedStep> steps = [];
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "update",
            Token = fingerprint,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var plan = UpdatePlanner.Build(MachineView.Build(snapshot), tool, releases, outdatedOnly);
                steps = stepToken is null
                    ? plan.Steps
                    : plan.Steps.Where(step => string.Equals(step.Plan, stepToken, StringComparison.OrdinalIgnoreCase)).ToList();
                if (steps.Count == 0) return ActionPlan.Refused(ActionExecutor.Changed("update"));
                return new ActionPlan
                {
                    Token = stepToken is null ? plan.Plan : InstallPlanner.Fingerprint(steps),
                    Steps = steps.Select(ToolchainSteps.Update).ToList(),
                    StopOnFailure = false
                };
            }
        }, ports, cancellationToken);

        var failed = run.Items.Count(item => item.Failed);
        var error = run.Error ?? (failed == 0 ? null : $"{failed} update{(failed == 1 ? "" : "s")} failed.");
        return new(run.Succeeded, ToolchainSteps.Results(run, steps), error);
    }

    /// <summary>
    /// What was installed before this step ran, so the audit log can say what to reinstall. The app does not
    /// reinstall anything itself: rolling back is a manual step with the manager named here.
    /// </summary>
    public static string? RollbackNote(PlannedStep step) =>
        step.Installs.Count == 0
            ? null
            : "Before: " + string.Join("; ", step.Installs) + ". To roll back, reinstall the old version with the manager it came from.";
}
