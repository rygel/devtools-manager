using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

/// <summary>
/// Runs a manager's documented set-default command for one indexed toolchain through the
/// <see cref="ActionExecutor"/>. The toolchain is looked up again under the lock, so a toolchain
/// that disappeared from the index, or a command that changed, is refused.
/// </summary>
public static class GlobalDefaultExecution
{
    public static ActionRun Apply(SqliteStore store, ToolKind tool, string toolchainPath, bool confirmed, string? token, ActionPorts? ports = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "global default",
            Token = token,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                var toolchain = snapshot.Toolchains.FirstOrDefault(candidate =>
                    candidate.Tool == tool && string.Equals(candidate.Path, toolchainPath, comparison));
                if (toolchain is null) return ActionPlan.Refused("The toolchain is no longer in the index; rescan and try again.");
                var plan = GlobalDefaultPlanner.Plan(toolchain);
                // Taking this back means making the previous default the default again.
                var previous = snapshot.Toolchains.FirstOrDefault(candidate =>
                    candidate.Tool == tool && candidate.IsGlobalDefault && !string.Equals(candidate.Path, toolchainPath, comparison));
                if (!plan.Runnable || plan.FileName is null)
                    return ActionPlan.Refused(plan.ManualHint ?? "No documented set-default command for this toolchain.");
                return new ActionPlan
                {
                    Token = plan.Token,
                    Steps =
                    [
                        new CommandStep
                        {
                            Action = "global-default",
                            Target = ToolKinds.Display(toolchain.Tool) + " " + toolchain.Version,
                            Detail = plan.Display,
                            FileName = plan.FileName,
                            Arguments = plan.Arguments,
                            Timeout = TimeSpan.FromMinutes(2),
                            SuccessMessage = $"Ran {plan.Display}. Rescan to refresh the default marker.",
                            Reverse = previous is null ? null : [VersionManagers.SetDefault(previous)]
                        }
                    ]
                };
            }
        }, ports);
    }
}
