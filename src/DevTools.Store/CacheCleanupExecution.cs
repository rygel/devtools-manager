using DevTools.Providers;

namespace DevTools.Store;

/// <summary>
/// Applies a reviewed package-cache cleanup through the <see cref="ActionExecutor"/>. Documented clean
/// commands run as commands; other caches go to the trash; everything else is recorded as manual or refused.
/// Each entry is rechecked against the known cache locations before anything runs.
/// </summary>
public static class CacheCleanupExecution
{
    public static CacheCleanupResult Apply(SqliteStore store, bool confirmed, string? planToken,
        CacheCleanupContext? context = null, ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        context ??= new CacheCleanupContext();
        IReadOnlyList<CachePlanEntry> entries = [];
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "cache cleanup",
            Token = planToken,
            Confirmed = confirmed,
            Plan = _ =>
            {
                var plan = CacheCleanup.Plan(context, cancellationToken);
                entries = plan.Entries;
                return new ActionPlan
                {
                    Token = plan.Token,
                    StopOnFailure = false,
                    Steps = entries.Select(entry => Step(entry, context)).ToList()
                };
            }
        }, ports, cancellationToken);

        var items = run.Items.Select((item, index) =>
        {
            var entry = entries[index];
            var executed = item.Step is CommandStep or TrashStep && item.Outcome != ActionOutcomes.Refused;
            var succeeded = item.Outcome is ActionOutcomes.Ok or ActionOutcomes.Trashed or ActionOutcomes.Skipped or ActionOutcomes.Manual;
            return new CacheCleanupStepResult(entry.Tool, entry.Path, entry.Action, executed, succeeded, item.Outcome, item.Message);
        }).ToList();
        return new(run.Succeeded, run.Token, items, run.Error);
    }

    private static ActionStep Step(CachePlanEntry entry, CacheCleanupContext context)
    {
        RecordStep Record(string outcome, string message) => new()
        {
            Action = "cache-clean", Target = entry.Path, Detail = entry.Tool + ": " + entry.DisplayCommand,
            Outcome = outcome, Message = message
        };

        if (!CacheCleanup.IsKnownCachePath(entry.Path, context))
            return Record(ActionOutcomes.Refused, "Refused: path is outside the known cache locations.");
        if (!entry.Present)
        {
            var refused = !entry.Safe || entry.Action == CacheCleanupAction.Refused;
            return Record(refused ? ActionOutcomes.Refused : ActionOutcomes.Skipped, entry.SafetyError ?? "Not present.");
        }
        if (!entry.Safe || entry.Action == CacheCleanupAction.Refused)
            return Record(ActionOutcomes.Refused, entry.SafetyError ?? "Refused: unsafe cache location.");

        switch (entry.Action)
        {
            case CacheCleanupAction.Manual:
                return Record(ActionOutcomes.Manual, entry.Instruction);
            case CacheCleanupAction.Command when entry.FileName is null:
                return Record(ActionOutcomes.Refused, "Refused: the planned command is missing.");
            case CacheCleanupAction.Command:
                return new CommandStep
                {
                    Action = "cache-clean", Target = entry.Path, Detail = entry.Tool + ": " + entry.DisplayCommand,
                    FileName = entry.FileName, Arguments = entry.Arguments
                };
            case CacheCleanupAction.Trash:
                return new TrashStep
                {
                    Action = "cache-clean", Target = entry.Path, Detail = entry.Tool + ": move cache root to trash",
                    Reversible = true,
                    Guard = () => PathSafety.HasLinkAllowMissing(entry.Path, context.FileSystem.GetAttributes)
                        ? "Refused: cache root is a symbolic link or reparse point."
                        : null
                };
            default:
                return Record(ActionOutcomes.Refused, "Refused: unsupported cache action.");
        }
    }
}
