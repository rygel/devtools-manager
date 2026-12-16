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
/// Rechecks an approved toolchain prune plan under the store lock and records every manual or
/// executed step in the audit log. A failed executable command stops the run; manual steps are
/// only recorded, never run.
/// </summary>
public static class ToolchainPruneExecution
{
    public static ToolchainPruneResult Apply(SqliteStore store, IReadOnlyCollection<string>? forceProjects,
        string fingerprint, CancellationToken cancellationToken = default)
    {
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return new(false, [], "Another operation is using this index.");
        var snapshot = store.Load();
        if (snapshot is null) return new(false, [], "The index is unavailable.");
        var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot), forceProjects);
        if (!string.Equals(plan.Plan, fingerprint, StringComparison.OrdinalIgnoreCase))
            return new(false, [], "The toolchain prune plan changed. Review it again.");
        if (plan.IsEmpty) return new(true, []);

        var results = new List<ToolchainPruneItemResult>();
        var planId = Guid.NewGuid().ToString("N")[..8];
        foreach (var step in plan.Steps)
        {
            if (cancellationToken.IsCancellationRequested)
                return new(false, results, "Toolchain pruning cancelled.");

            var target = $"{step.Tool} {step.Version} (manager {(string.IsNullOrWhiteSpace(step.Manager) ? "unknown" : step.Manager)}) at {step.Path}";
            if (step.Manual)
            {
                if (!store.AppendAudit(new AuditEntry
                    {
                        PlanId = planId,
                        Action = "prune-toolchain",
                        Target = target,
                        Detail = step.Display,
                        Outcome = "manual",
                        Reversible = false,
                        Rollback = step.Rollback
                    }))
                    return new(false, results, "Audit log unavailable; no further steps were recorded.");
                results.Add(new(step.Tool, step.Version, step.Manager, step.Path, "manual",
                    step.Hint ?? step.Description, step.Rollback));
                continue;
            }

            if (!store.AppendAudit(new AuditEntry
                {
                    PlanId = planId,
                    Action = "prune-toolchain",
                    Target = target,
                    Detail = step.Display,
                    Outcome = "started",
                    Reversible = false,
                    Rollback = step.Rollback
                }))
                return new(false, results, "Audit log unavailable; no further commands were run.");

            var executable = new PlannedStep
            {
                Tool = step.Tool,
                Version = step.Version,
                Description = step.Description,
                FileName = step.FileName,
                Arguments = step.Arguments.ToList(),
                RequiresNetwork = false
            };
            var execution = InstallExecutor.Execute(executable, TimeSpan.FromMinutes(10),
                cancellationToken: cancellationToken);
            var detail = execution.Combined.Trim();
            var message = execution.Succeeded
                ? "Uninstalled; rescan to refresh the inventory."
                : execution.Error ?? (detail.Length > 0 ? detail : "exit code " + execution.ExitCode);
            results.Add(new(step.Tool, step.Version, step.Manager, step.Path,
                execution.Succeeded ? "ok" : "failed", message, step.Rollback));

            if (!store.AppendAudit(new AuditEntry
                {
                    PlanId = planId,
                    Action = "prune-toolchain",
                    Target = target,
                    Detail = step.Display,
                    Outcome = execution.Succeeded ? "ok" : "failed",
                    Reversible = false,
                    Rollback = step.Rollback
                }))
                return new(false, results, "A command ran, but its final audit entry could not be written.");

            if (cancellationToken.IsCancellationRequested)
                return new(false, results, "Toolchain pruning cancelled.");
            if (!execution.Succeeded)
                return new(false, results, "Toolchain pruning stopped after a failed command.");
        }

        return new(true, results);
    }
}
