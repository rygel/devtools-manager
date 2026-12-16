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
/// Rebuilds the reviewed undo plan under the store lock and applies it. Every attempt, including
/// refusals, is recorded in the audit log; a missing --yes or changed plan token changes nothing.
/// </summary>
public static class UndoExecution
{
    public static UndoResult Apply(SqliteStore store, string? planId, bool confirmed, string? planToken,
        IProcessRunner? runner = null, UndoContext? context = null, CancellationToken cancellationToken = default)
    {
        var requested = (planId ?? "").Trim();
        context ??= new UndoContext();
        var effectiveRunner = runner ?? ProcessRunner.Shared;

        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null)
        {
            const string locked = "Another operation is using this index.";
            Audit(store, requested, requested, locked, "refused");
            return new(false, requested, planToken ?? "", [], locked);
        }

        var plan = UndoPlanner.Plan(store, requested, context);
        if (!confirmed)
        {
            const string notConfirmed = "Refusing to undo without --yes.";
            Audit(store, requested, requested, notConfirmed, "refused");
            return new(false, plan.PlanId, plan.Token, [], notConfirmed);
        }

        if (plan.Error is not null)
        {
            Audit(store, requested, requested, plan.Error, "refused");
            return new(false, plan.PlanId, plan.Token, [], plan.Error);
        }

        if (string.IsNullOrWhiteSpace(planToken) ||
            !string.Equals(planToken, plan.Token, StringComparison.OrdinalIgnoreCase))
        {
            const string changed = "The undo plan is missing or has changed. Review it again and provide --plan TOKEN.";
            Audit(store, requested, requested, changed, "refused");
            return new(false, plan.PlanId, plan.Token, [], changed);
        }

        if (!store.AppendAudit(new AuditEntry
            {
                PlanId = requested,
                Action = "undo",
                Target = requested,
                Detail = plan.Token,
                Outcome = "started",
                Reversible = false
            }))
            return new(false, plan.PlanId, plan.Token, [], "Audit log unavailable; nothing was undone.");

        var trash = context.Trash ?? PlatformUndoTrash.Shared;
        var items = new List<UndoItemResult>();
        string? operationError = null;

        foreach (var step in plan.Steps)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                operationError = "Undo cancelled.";
                break;
            }

            if (step.Outcome is "refused" or "skipped" or "manual")
            {
                if (!Audit(store, requested, step.Target, $"{step.Action}: {step.Message}", step.Outcome, false))
                {
                    operationError = "Audit log unavailable; no further undo steps were run.";
                    break;
                }
                items.Add(new(step.Action, step.Target, step.Kind, step.Outcome, step.Message));
                continue;
            }

            switch (step.Kind)
            {
                case UndoStepKind.RestoreFile:
                {
                    var item = RestoreFile(step);
                    items.Add(item);
                    if (!Audit(store, requested, step.Target,
                            $"{step.Action}: restore byte-exact backup {step.BackupPath}: {item.Message}",
                            item.Outcome, false))
                    {
                        operationError = "A file was restored, but its result could not be recorded.";
                        break;
                    }
                    if (item.Outcome == "failed") operationError = "Undo stopped after a failed file restore.";
                    break;
                }
                case UndoStepKind.RemoveCreatedFile:
                {
                    var item = RemoveCreatedFile(step);
                    items.Add(item);
                    if (!Audit(store, requested, step.Target,
                            $"{step.Action}: remove created file: {item.Message}", item.Outcome, false))
                    {
                        operationError = "A created file was removed, but its result could not be recorded.";
                        break;
                    }
                    if (item.Outcome == "failed") operationError = "Undo stopped after a failed file removal.";
                    break;
                }
                case UndoStepKind.RestoreTrash:
                {
                    var item = RestoreTrash(step, trash);
                    items.Add(item);
                    if (!Audit(store, requested, step.Target,
                            $"{step.Action}: restore from trash: {item.Message}", item.Outcome, false))
                    {
                        operationError = "Trash restore finished, but its result could not be recorded.";
                        break;
                    }
                    if (item.Outcome == "failed") operationError = "Undo stopped after a failed trash restore.";
                    break;
                }
                case UndoStepKind.RunCommand:
                {
                    if (string.IsNullOrWhiteSpace(step.FileName))
                    {
                        const string missing = "No command is recorded for this undo step.";
                        var item = new UndoItemResult(step.Action, step.Target, step.Kind, "failed", missing);
                        items.Add(item);
                        Audit(store, requested, step.Target, $"{step.Action}: {missing}", "failed", false);
                        operationError = missing;
                        break;
                    }

                    if (!store.AppendAudit(new AuditEntry
                        {
                            PlanId = requested,
                            Action = "undo",
                            Target = step.Target,
                            Detail = $"{step.Action}: run {step.Command}",
                            Outcome = "started",
                            Reversible = false
                        }))
                    {
                        operationError = "Audit log unavailable; no further commands were run.";
                        break;
                    }

                    var execution = Execute(step, effectiveRunner, context, cancellationToken);
                    var detail = execution.Combined.Trim();
                    var message = execution.Succeeded
                        ? (detail.Length > 0 ? Truncate(detail, 300) : "Command completed.")
                        : execution.Error ?? (detail.Length > 0 ? Truncate(detail, 300) : "exit code " + execution.ExitCode);
                    var outcome = execution.Succeeded ? "ok" : "failed";
                    items.Add(new(step.Action, step.Target, step.Kind, outcome, message));

                    if (!Audit(store, requested, step.Target,
                            $"{step.Action}: run {step.Command}: {message}", outcome, false))
                    {
                        operationError = "A command ran, but its final audit entry could not be written.";
                        break;
                    }

                    if (!execution.Succeeded)
                    {
                        operationError = "Undo stopped after a failed command.";
                        break;
                    }
                    break;
                }
                default:
                {
                    const string unsupported = "Unsupported undo step.";
                    items.Add(new(step.Action, step.Target, step.Kind, "failed", unsupported));
                    Audit(store, requested, step.Target, unsupported, "failed", false);
                    operationError = unsupported;
                    break;
                }
            }

            if (operationError is not null) break;
        }

        var succeeded = operationError is null &&
                        items.All(item => item.Outcome is "ok" or "skipped" or "manual");
        return new(succeeded, plan.PlanId, plan.Token, items, operationError);
    }

    private static UndoItemResult RestoreFile(UndoStep step)
    {
        if (step.BackupPath is null || !File.Exists(step.BackupPath))
            return Failed(step, "The byte-exact backup is missing.");
        if (UndoPlanner.HasUnsafePathAllowMissing(step.Target))
            return Refused(step, "Refused: the target path contains a symbolic link or is unavailable.");
        if (!File.Exists(step.Target))
            return Refused(step, $"Refused: the target file is missing; restore it manually from {step.BackupPath} if needed.");

        byte[] backupBytes;
        try { backupBytes = File.ReadAllBytes(step.BackupPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Failed(step, "The backup could not be read: " + ex.Message);
        }

        try
        {
            var currentBytes = File.ReadAllBytes(step.Target);
            if (currentBytes.AsSpan().SequenceEqual(backupBytes))
                return new(step.Action, step.Target, step.Kind, "skipped", "The file already matches the backup.");

            if (File.GetLastWriteTimeUtc(step.Target) > step.ForwardTimestamp.UtcDateTime)
                return Refused(step, "Refused: the file changed since the forward action.");

            var directory = Path.GetDirectoryName(Path.GetFullPath(step.Target))
                ?? throw new IOException("The target directory is unavailable.");
            var temporary = Path.Combine(directory,
                "." + Path.GetFileName(step.Target) + ".undo-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                File.WriteAllBytes(temporary, backupBytes);
                if (UndoPlanner.HasUnsafePathAllowMissing(step.Target))
                    return Refused(step, "Refused: the target path contains a symbolic link or is unavailable.");
                File.Move(temporary, step.Target, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            if (!File.Exists(step.Target) ||
                !File.ReadAllBytes(step.Target).AsSpan().SequenceEqual(backupBytes))
                return Failed(step, "The restored file could not be verified against the backup.");

            return new(step.Action, step.Target, step.Kind, "ok", "Restored byte-exact backup.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Failed(step, "Restore failed: " + ex.Message);
        }
    }

    private static UndoItemResult RemoveCreatedFile(UndoStep step)
    {
        if (UndoPlanner.HasUnsafePathAllowMissing(step.Target))
            return Refused(step, "Refused: the target path contains a symbolic link or is unavailable.");
        if (Directory.Exists(step.Target))
            return Refused(step, "Refused: the target path is now a directory.");
        if (!File.Exists(step.Target))
            return new(step.Action, step.Target, step.Kind, "skipped", "The created file is already absent.");

        try
        {
            if (File.GetLastWriteTimeUtc(step.Target) > step.ForwardTimestamp.UtcDateTime)
                return Refused(step, "Refused: the created file changed since the forward action.");
            File.Delete(step.Target);
            if (File.Exists(step.Target))
                return Failed(step, "The created file still exists after removal.");
            return new(step.Action, step.Target, step.Kind, "ok", "Removed the file created by the pin.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Failed(step, "Remove failed: " + ex.Message);
        }
    }

    private static UndoItemResult RestoreTrash(UndoStep step, IUndoTrash trash)
    {
        try
        {
            TrashLookupResult lookup;
            try { lookup = trash.Find(step.Target, step.ForwardTimestamp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return Failed(step, "Trash lookup failed: " + ex.Message);
            }

            if (!lookup.Found || string.IsNullOrEmpty(lookup.TrashedPath))
            {
                var instruction = string.IsNullOrWhiteSpace(lookup.ManualInstruction)
                    ? $"Restore {step.Target} manually from the trash."
                    : lookup.ManualInstruction!;
                return new(step.Action, step.Target, step.Kind, "manual", instruction);
            }

            if (File.Exists(step.Target) || Directory.Exists(step.Target))
                return Refused(step, "Refused: the target path already exists; move or remove it before restoring from trash.");

            if (UndoPlanner.HasUnsafePathAllowMissing(step.Target))
                return Refused(step, "Refused: the target path contains a symbolic link or is unavailable.");

            var message = trash.Restore(lookup, step.Target);
            if (!File.Exists(step.Target) && !Directory.Exists(step.Target))
                return Failed(step, "The trash service reported success but the target path is missing.");
            return new(step.Action, step.Target, step.Kind, "ok", message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return Failed(step, "Restore from trash failed: " + ex.Message);
        }
    }

    private static ProcessResult Execute(UndoStep step, IProcessRunner runner, UndoContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (context.ResolveCommand is { } resolve)
            {
                var (file, arguments) = resolve(step.FileName!, step.Arguments);
                return runner.Run(file, arguments, TimeSpan.FromMinutes(10), cancellationToken: cancellationToken);
            }

            var planned = new PlannedStep
            {
                Tool = step.Tool ?? "",
                Version = "",
                Description = step.Description,
                FileName = step.FileName,
                Arguments = step.Arguments.ToList(),
                RequiresNetwork = true
            };
            return InstallExecutor.Execute(planned, TimeSpan.FromMinutes(10), runner, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return new ProcessResult { ExitCode = -1, Error = ex.Message };
        }
    }

    private static UndoItemResult Failed(UndoStep step, string message) =>
        new(step.Action, step.Target, step.Kind, "failed", message);

    private static UndoItemResult Refused(UndoStep step, string message) =>
        new(step.Action, step.Target, step.Kind, "refused", message);

    private static bool Audit(SqliteStore store, string planId, string target, string detail, string outcome, bool reversible = false) =>
        store.AppendAudit(new AuditEntry
        {
            PlanId = planId,
            Action = "undo",
            Target = string.IsNullOrWhiteSpace(target) ? "(none)" : target,
            Detail = detail,
            Outcome = outcome,
            Reversible = reversible
        });

    private static string Truncate(string text, int maximum) =>
        text.Length <= maximum ? text : text[..maximum] + "…";
}
