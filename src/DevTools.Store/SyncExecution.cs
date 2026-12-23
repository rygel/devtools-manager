using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

public sealed record SyncItemResult(string Kind, string Tool, string Version, string Outcome, string Message, string? Path = null);
public sealed record SyncApplyResult(bool Succeeded, IReadOnlyList<SyncItemResult> Items, string? Error = null, string? BackupDirectory = null);

/// <summary>
/// Applies a reviewed <c>devtools.lock</c> sync through the <see cref="ActionExecutor"/> as one plan:
/// the missing toolchains are installed first, then the existing native pins are edited.
/// </summary>
public static class SyncExecution
{
    public static SyncApplyResult Apply(SqliteStore store, SyncLockfile lockfile, bool confirmed, string? token,
        ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        SyncPlan? sync = null;
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "sync",
            Token = token,
            Confirmed = confirmed,
            Plan = snapshot =>
            {
                if (snapshot is null) return ActionPlan.IndexUnavailable();
                sync = SyncPlanner.Build(snapshot, lockfile);
                return new ActionPlan
                {
                    Token = sync.Token,
                    Steps = sync.InstallSteps.Select(ToolchainSteps.Install)
                        .Concat(sync.ProjectEdits.Select(edit => MigrationExecution.Edit(edit.Edit)))
                        .ToList()
                };
            }
        }, ports, cancellationToken);

        var items = run.Items.Select((item, index) =>
        {
            if (index < sync!.InstallSteps.Count)
            {
                var step = sync.InstallSteps[index];
                return new SyncItemResult("install", step.Tool, step.Version, item.Outcome, item.Message);
            }
            var edit = sync.ProjectEdits[index - sync.InstallSteps.Count];
            return new SyncItemResult("migrate", ToolKinds.Display(edit.Tool), edit.Target, item.Outcome, item.Message, edit.FullPath);
        }).ToList();
        return new(run.Succeeded, items, run.Error, run.BackupDirectory);
    }
}
