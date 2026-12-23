using DevTools.Providers;

namespace DevTools.Store;

/// <summary>
/// Applies a reviewed Action Plan. This is the one place that enforces the safety rules of
/// DESIGN.md §10.3 for every mutation, in this order:
/// <list type="number">
/// <item>take the store lock, so no scan or other apply runs at the same time;</item>
/// <item>rebuild the plan from the current index and refuse unless it was confirmed and its token
/// still equals the reviewed one, so only what the user saw can run;</item>
/// <item>refuse trash steps when recoverable deletion is unavailable;</item>
/// <item>for each step: recheck its guard, write a "started" audit entry, run it through the ports,
/// write the final audit entry. A step whose audit entry cannot be written does not run, and nothing
/// after it runs.</item>
/// </list>
/// </summary>
public static class ActionExecutor
{
    public const string Locked = "Another operation is using this index.";
    public const string AuditUnavailable = "Audit log unavailable; nothing further was changed.";
    public const string FinalAuditFailed = "A step ran, but its final audit entry could not be written; nothing further was changed.";
    public const string StoppedAfterFailure = "Stopped after a failed step; nothing further was changed.";
    public const string Cancelled = "Cancelled; nothing further was changed.";
    public const string NoTrash = "Recoverable deletion is unavailable on this platform.";

    public static string NotConfirmed(string title) => $"Refusing to apply the {title} plan without --yes.";

    public static string Changed(string title) => $"The {title} plan is missing or has changed. Review it again and use its new plan token.";

    public static ActionRun Apply(SqliteStore store, ActionRequest request, ActionPorts? ports = null,
        CancellationToken cancellationToken = default)
    {
        ports ??= ActionPorts.Platform;
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return Refuse(store, request, "", Locked);

        var plan = request.Plan(store.Load());
        if (!request.Confirmed) return Refuse(store, request, plan.Token, NotConfirmed(request.Title));
        if (plan.Refusal is not null) return Refuse(store, request, plan.Token, plan.Refusal);
        if (string.IsNullOrWhiteSpace(request.Token) ||
            !string.Equals(request.Token, plan.Token, StringComparison.OrdinalIgnoreCase))
            return Refuse(store, request, plan.Token, Changed(request.Title));
        if (plan.Steps.Any(step => step is TrashStep) && !ports.Trash.Available)
            return Refuse(store, request, plan.Token, NoTrash);

        var planId = request.PlanId ?? Guid.NewGuid().ToString("N")[..12];
        if (plan.Prepare?.Invoke() is { } prepareError)
            return new(false, planId, plan.Token, [], prepareError, null);

        var context = new RunContext(store, ports, planId, cancellationToken);
        var items = new List<ActionStepResult>();
        string? error = null;
        foreach (var step in plan.Steps)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                error = Cancelled;
                break;
            }

            if (step is RecordStep record)
            {
                items.Add(new(step, record.Outcome, record.Message));
                if (!context.Audit(step, record.Outcome, record.Message)) { error = AuditUnavailable; break; }
                continue;
            }

            if (step.Guard?.Invoke() is { } refusal)
            {
                items.Add(new(step, ActionOutcomes.Refused, refusal));
                if (!context.Audit(step, ActionOutcomes.Refused, refusal)) { error = AuditUnavailable; break; }
                continue;
            }

            if (!context.Audit(step, ActionOutcomes.Started, null)) { error = AuditUnavailable; break; }
            var (outcome, message, backupPath) = Run(step, context);
            items.Add(new(step, outcome, message));
            if (!context.Audit(step, outcome, message, backupPath)) { error = FinalAuditFailed; break; }
            if (outcome == ActionOutcomes.Failed && plan.StopOnFailure) { error = StoppedAfterFailure; break; }
        }

        var succeeded = error is null &&
                        items.All(item => item.Outcome is not (ActionOutcomes.Failed or ActionOutcomes.Refused));
        return new(succeeded, planId, plan.Token, items, error, context.BackupDirectoryIfUsed);
    }

    private static ActionRun Refuse(SqliteStore store, ActionRequest request, string token, string message)
    {
        if (request.AuditRefusalsAs is { } action)
        {
            var id = request.PlanId ?? "";
            store.AppendAudit(new AuditEntry
            {
                PlanId = id,
                Action = action,
                Target = id.Length == 0 ? "(none)" : id,
                Detail = message,
                Outcome = ActionOutcomes.Refused
            });
        }

        return new(false, request.PlanId ?? "", token, [], message, null);
    }

    /// <summary>What one step did. <see cref="BackupPath"/> is the byte-exact backup an edit wrote, recorded so undo can find it.</summary>
    private readonly record struct StepResult(string Outcome, string Message, string? BackupPath = null)
    {
        public static implicit operator StepResult((string Outcome, string Message) result) => new(result.Outcome, result.Message);
    }

    private static StepResult Run(ActionStep step, RunContext context)
    {
        try
        {
            return step switch
            {
                CommandStep command => RunCommand(command, context),
                EditFileStep edit => EditFile(edit, context),
                TrashStep => MoveToTrash(step, context),
                RestoreBackupStep restore => RestoreBackup(restore),
                RemoveCreatedFileStep remove => RemoveCreatedFile(remove),
                RestoreTrashStep restore => RestoreTrash(restore, context),
                _ => (ActionOutcomes.Failed, "Unsupported step.")
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return (ActionOutcomes.Failed, ex.Message);
        }
    }

    private static (string, string) RunCommand(CommandStep step, RunContext context)
    {
        var result = context.Ports.Runner.Run(step.FileName, step.Arguments, step.Timeout,
            cancellationToken: context.CancellationToken);
        var output = Summary(result.Combined);
        if (result.Succeeded)
            return (ActionOutcomes.Ok, step.SuccessMessage ?? (output.Length > 0 ? output : "Command completed."));
        return (ActionOutcomes.Failed, result.Error ?? (output.Length > 0 ? output : "exit code " + result.ExitCode));
    }

    private static StepResult EditFile(EditFileStep step, RunContext context)
    {
        if (!step.Edit.CreatesFile) context.BackupDirectoryUsed = true;
        var (ok, message, backupPath) = MigrationExecutor.Apply(step.Edit, context.BackupRoot, context.PlanId);
        if (!ok) return new(ActionOutcomes.Failed, message, backupPath);
        return new(step.Edit.CreatesFile ? ActionOutcomes.Created : ActionOutcomes.Ok, message, backupPath);
    }

    private static (string, string) MoveToTrash(ActionStep step, RunContext context)
    {
        context.Ports.Trash.Move(step.Target);
        return (ActionOutcomes.Trashed, "Moved to trash.");
    }

    private static (string, string) RestoreBackup(RestoreBackupStep step)
    {
        if (!File.Exists(step.BackupPath)) return (ActionOutcomes.Failed, "The byte-exact backup is missing.");
        if (PathSafety.HasLinkAllowMissing(step.Target))
            return (ActionOutcomes.Refused, "Refused: the target path contains a symbolic link or is unavailable.");
        if (!File.Exists(step.Target))
            return (ActionOutcomes.Refused, $"Refused: the target file is missing; restore it manually from {step.BackupPath} if needed.");

        var backupBytes = File.ReadAllBytes(step.BackupPath);
        if (File.ReadAllBytes(step.Target).AsSpan().SequenceEqual(backupBytes))
            return (ActionOutcomes.Skipped, "The file already matches the backup.");
        if (File.GetLastWriteTimeUtc(step.Target) > step.ForwardAt.UtcDateTime)
            return (ActionOutcomes.Refused, "Refused: the file changed since the forward action.");

        var directory = Path.GetDirectoryName(Path.GetFullPath(step.Target))
            ?? throw new IOException("The target directory is unavailable.");
        var temporary = Path.Combine(directory,
            "." + Path.GetFileName(step.Target) + ".undo-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            File.WriteAllBytes(temporary, backupBytes);
            if (PathSafety.HasLinkAllowMissing(step.Target))
                return (ActionOutcomes.Refused, "Refused: the target path contains a symbolic link or is unavailable.");
            File.Move(temporary, step.Target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        if (!File.Exists(step.Target) || !File.ReadAllBytes(step.Target).AsSpan().SequenceEqual(backupBytes))
            return (ActionOutcomes.Failed, "The restored file could not be verified against the backup.");
        return (ActionOutcomes.Ok, "Restored byte-exact backup.");
    }

    private static (string, string) RemoveCreatedFile(RemoveCreatedFileStep step)
    {
        if (PathSafety.HasLinkAllowMissing(step.Target))
            return (ActionOutcomes.Refused, "Refused: the target path contains a symbolic link or is unavailable.");
        if (Directory.Exists(step.Target)) return (ActionOutcomes.Refused, "Refused: the target path is now a directory.");
        if (!File.Exists(step.Target)) return (ActionOutcomes.Skipped, "The created file is already absent.");
        if (File.GetLastWriteTimeUtc(step.Target) > step.ForwardAt.UtcDateTime)
            return (ActionOutcomes.Refused, "Refused: the created file changed since the forward action.");

        File.Delete(step.Target);
        return File.Exists(step.Target)
            ? (ActionOutcomes.Failed, "The created file still exists after removal.")
            : (ActionOutcomes.Ok, "Removed the created file.");
    }

    private static (string, string) RestoreTrash(RestoreTrashStep step, RunContext context)
    {
        var trash = context.Ports.Trash;
        var lookup = trash.Find(step.Target, step.ForwardAt);
        if (!lookup.Found || string.IsNullOrEmpty(lookup.TrashedPath))
        {
            var instruction = string.IsNullOrWhiteSpace(lookup.ManualInstruction)
                ? $"Restore {step.Target} manually from the trash."
                : lookup.ManualInstruction!;
            return (ActionOutcomes.Manual, instruction);
        }

        if (File.Exists(step.Target) || Directory.Exists(step.Target))
            return (ActionOutcomes.Refused, "Refused: the target path already exists; move or remove it before restoring from trash.");
        if (PathSafety.HasLinkAllowMissing(step.Target))
            return (ActionOutcomes.Refused, "Refused: the target path contains a symbolic link or is unavailable.");

        var message = trash.Restore(lookup, step.Target);
        if (!File.Exists(step.Target) && !Directory.Exists(step.Target))
            return (ActionOutcomes.Failed, "The trash reported success but the target path is missing.");
        return (ActionOutcomes.Ok, message);
    }

    private static string Summary(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "…";
    }

    private sealed class RunContext(SqliteStore store, ActionPorts ports, string planId, CancellationToken cancellationToken)
    {
        public ActionPorts Ports { get; } = ports;
        public string PlanId { get; } = planId;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public string BackupRoot { get; } = Path.Combine(store.Root, "backups");
        public bool BackupDirectoryUsed { get; set; }

        public string? BackupDirectoryIfUsed => BackupDirectoryUsed ? Path.Combine(BackupRoot, PlanId) : null;

        public bool Audit(ActionStep step, string outcome, string? message, string? backupPath = null)
        {
            var final = outcome != ActionOutcomes.Started;
            return store.AppendAudit(new AuditEntry
            {
                PlanId = PlanId,
                Action = step.Action,
                Target = step.Target,
                Detail = step.Detail,
                Outcome = outcome,
                Reversible = step.Reversible,
                Rollback = step.Rollback,
                Message = message,
                BackupPath = backupPath,
                Reverse = final && step.Reverse is { Count: > 0 } reverse ? reverse.ToList() : null
            });
        }
    }
}
