using DevTools.Providers;

namespace DevTools.Store;

public sealed record UndoItemResult(
    string Action,
    string Target,
    UndoStepKind Kind,
    string Outcome,
    string Message);

public sealed record UndoResult(
    bool Succeeded,
    string PlanId,
    string PlanToken,
    IReadOnlyList<UndoItemResult> Items,
    string? Error = null);

/// <summary>
/// Applies a reviewed undo plan through the <see cref="ActionExecutor"/>. Every attempt, including
/// refusals, is recorded in the audit log under the plan being undone; a missing --yes or a changed
/// plan token changes nothing.
/// </summary>
public static class UndoExecution
{
    public static UndoResult Apply(SqliteStore store, string? planId, bool confirmed, string? planToken,
        ActionPorts? ports = null, CancellationToken cancellationToken = default)
    {
        ports ??= ActionPorts.Platform;
        var requested = (planId ?? "").Trim();
        IReadOnlyList<UndoStep> steps = [];
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "undo",
            Token = planToken,
            Confirmed = confirmed,
            PlanId = requested,
            AuditRefusalsAs = "undo",
            Plan = _ =>
            {
                var plan = UndoPlanner.Plan(store, requested, ports.Trash);
                steps = plan.Steps;
                return plan.Error is not null
                    ? new ActionPlan { Token = plan.Token, Refusal = plan.Error }
                    : new ActionPlan { Token = plan.Token, Steps = steps.Select(Step).ToList() };
            }
        }, ports, cancellationToken);

        var items = run.Items.Select((item, index) =>
            new UndoItemResult(steps[index].Action, steps[index].Target, steps[index].Kind, item.Outcome, item.Message)).ToList();
        return new(run.Succeeded, run.PlanId, run.Token, items, run.Error);
    }

    private static ActionStep Step(UndoStep step)
    {
        var detail = step.Action + ": " + step.Description;
        if (step.Outcome is ActionOutcomes.Refused or ActionOutcomes.Skipped or ActionOutcomes.Manual)
            return new RecordStep { Action = "undo", Target = step.Target, Detail = detail, Outcome = step.Outcome, Message = step.Message };

        return step.Kind switch
        {
            UndoStepKind.RestoreFile when step.BackupPath is not null => new RestoreBackupStep
            {
                Action = "undo", Target = step.Target, Detail = step.Action + ": restore byte-exact backup " + step.BackupPath,
                BackupPath = step.BackupPath, ForwardAt = step.ForwardTimestamp
            },
            UndoStepKind.RemoveCreatedFile => new RemoveCreatedFileStep
            {
                Action = "undo", Target = step.Target, Detail = step.Action + ": remove created file", ForwardAt = step.ForwardTimestamp
            },
            UndoStepKind.RestoreTrash => new RestoreTrashStep
            {
                Action = "undo", Target = step.Target, Detail = step.Action + ": restore from trash", ForwardAt = step.ForwardTimestamp
            },
            UndoStepKind.RunCommand when !string.IsNullOrWhiteSpace(step.FileName) => new CommandStep
            {
                Action = "undo", Target = step.Target, Detail = step.Action + ": run " + step.Command,
                FileName = step.FileName!, Arguments = step.Arguments
            },
            _ => new RecordStep
            {
                Action = "undo", Target = step.Target, Detail = detail,
                Outcome = ActionOutcomes.Refused, Message = "No runnable undo is recorded for this step."
            }
        };
    }
}
