using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

public enum UndoStepKind
{
    RestoreFile,
    RemoveCreatedFile,
    RestoreTrash,
    RunCommand,
    Manual
}

/// <summary>One step in a reviewed undo plan. Planning never changes anything.</summary>
public sealed class UndoStep
{
    public string Action { get; init; } = "";

    public string Target { get; init; } = "";

    public string Description { get; init; } = "";

    public UndoStepKind Kind { get; init; }

    public string? BackupPath { get; init; }

    public string? TrashedPath { get; init; }

    public string? FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string? Instruction { get; init; }

    /// <summary>planned, refused, skipped, manual.</summary>
    public string Outcome { get; init; } = "planned";

    public string Message { get; init; } = "";

    [JsonIgnore]
    public DateTimeOffset ForwardTimestamp { get; init; }

    [JsonIgnore]
    public string ObservedState { get; init; } = "";

    public string Command => FileName is null
        ? Instruction ?? Message
        : FileName + (Arguments.Count == 0 ? "" : " " + string.Join(' ', Arguments));

    public bool Runnable => Outcome == "planned";
}

public sealed class UndoPlan
{
    public string PlanId { get; init; } = "";

    public string Token { get; init; } = "";

    public IReadOnlyList<UndoStep> Steps { get; init; } = [];

    public string? Error { get; init; }

    public bool IsEmpty => Steps.Count == 0;

    public bool HasRefusals => Steps.Any(step => step.Outcome == "refused");
}

public sealed record UndoPlanSummary(
    string PlanId,
    string Actions,
    int Steps,
    DateTimeOffset LastAt,
    bool Undoable,
    string Summary);

/// <summary>
/// Builds a read-only undo plan from the typed fields of a plan's audit entries: the outcome, the
/// recorded backup path of each edit, the recorded reverse commands of each install, update and
/// toolchain prune, and the platform trash. Nothing is changed here, and no text field is parsed.
/// </summary>
public static class UndoPlanner
{
    public const int RecentAuditLimit = 5000;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static UndoPlan Plan(SqliteStore store, string? requestedPlanId, ITrash? trash = null)
    {
        var planId = (requestedPlanId ?? "").Trim();
        if (planId.Length == 0)
            return new UndoPlan { Error = "A plan id is required." };

        var entries = store.ReadAudit(RecentAuditLimit)
            .Where(entry => string.Equals(entry.PlanId, planId, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(entry.Action, "undo", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (entries.Count == 0)
            return new UndoPlan { PlanId = planId, Error = $"No audit records were found for plan '{planId}'." };

        trash ??= PlatformTrash.Shared;
        var steps = new List<UndoStep>();

        foreach (var entry in entries)
        {
            var action = entry.Action.ToLowerInvariant();
            switch (action)
            {
                case "migrate":
                case "pin":
                    AddFileStep(steps, entry, store.Root);
                    break;
                case "prune":
                case "cache-clean":
                    if (IsTrashed(entry))
                        steps.Add(BuildTrashStep(entry, trash));
                    break;
                case "install":
                case "update":
                case "prune-toolchain":
                case "global-default":
                    if (IsOk(entry))
                        AddReverseCommands(steps, entry);
                    break;
            }
        }

        if (steps.Count == 0)
        {
            return new UndoPlan
            {
                PlanId = planId,
                Steps = [],
                Error = "The approved plan has no reversible steps to undo."
            };
        }

        var ordered = steps
            .OrderBy(step => step.Action, StringComparer.Ordinal)
            .ThenBy(step => step.Target, StringComparer.Ordinal)
            .ThenBy(step => step.Kind)
            .ToList();

        return new UndoPlan
        {
            PlanId = planId,
            Steps = ordered,
            Token = Fingerprint(planId, ordered)
        };
    }

    /// <summary>Recent plan ids from the audit log, newest first.</summary>
    public static IReadOnlyList<UndoPlanSummary> ListPlans(SqliteStore store)
    {
        var audit = store.ReadAudit(RecentAuditLimit);
        var groups = new Dictionary<string, List<AuditEntry>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var entry in audit)
        {
            if (string.Equals(entry.Action, "undo", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(entry.PlanId)) continue;
            if (!groups.TryGetValue(entry.PlanId, out var list))
            {
                list = [];
                groups[entry.PlanId] = list;
                order.Add(entry.PlanId);
            }
            list.Add(entry);
        }

        var summaries = new List<UndoPlanSummary>();
        foreach (var id in order)
        {
            var entries = groups[id];
            var relevant = entries.Where(IsUndoRelevantFinal).ToList();
            if (relevant.Count == 0) continue;
            var actions = string.Join(", ", relevant
                .Select(entry => ActionLabel(entry.Action))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.Ordinal));
            var last = entries.Max(entry => entry.Timestamp);
            summaries.Add(new UndoPlanSummary(
                id,
                actions,
                relevant.Count,
                last,
                true,
                $"{relevant.Count} reversible step{(relevant.Count == 1 ? "" : "s")} ({actions})"));
        }

        return summaries
            .OrderByDescending(summary => summary.LastAt)
            .Take(50)
            .ToList();
    }

    internal static string Fingerprint(string planId, IReadOnlyList<UndoStep> steps)
    {
        return PlanToken.Compute(writer =>
        {
            writer.Write(planId);
            writer.Write(steps.Count);
            foreach (var step in steps)
            {
                writer.Write(step.Action);
                writer.Write(step.Target);
                writer.Write(step.Description);
                writer.Write((int)step.Kind);
                writer.Write(step.BackupPath ?? "");
                writer.Write(step.TrashedPath ?? "");
                writer.Write(step.FileName ?? "");
                writer.Write(step.Arguments.Count);
                foreach (var argument in step.Arguments) writer.Write(argument);
                writer.Write(step.Instruction ?? "");
                writer.Write(step.Outcome);
                writer.Write(step.Message);
                writer.Write(step.ObservedState);
                writer.Write(step.ForwardTimestamp.UtcTicks);
            }
        });
    }

    private static bool IsOk(AuditEntry entry) =>
        string.Equals(entry.Outcome, "ok", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrashed(AuditEntry entry) =>
        string.Equals(entry.Outcome, "trashed", StringComparison.OrdinalIgnoreCase) && entry.Reversible;

    private static bool IsUndoRelevantFinal(AuditEntry entry)
    {
        var action = entry.Action.ToLowerInvariant();
        var outcome = entry.Outcome.ToLowerInvariant();
        return action switch
        {
            "migrate" => outcome == "ok",
            "pin" => outcome is "ok" or "created",
            "prune" or "cache-clean" => outcome == "trashed" && entry.Reversible,
            "install" or "update" or "prune-toolchain" or "global-default" => outcome == "ok",
            _ => false
        };
    }

    private static string ActionLabel(string action) => action.ToLowerInvariant() switch
    {
        "migrate" => "migration",
        "pin" => "pin",
        "prune" => "prune",
        "cache-clean" => "cache-clean",
        "install" => "install",
        "update" => "update",
        "prune-toolchain" => "prune-toolchain",
        var other => other
    };

    private static void AddFileStep(List<UndoStep> steps, AuditEntry entry, string storeRoot)
    {
        var action = entry.Action.ToLowerInvariant();
        var outcome = entry.Outcome.ToLowerInvariant();
        if (action == "migrate" && outcome != "ok") return;
        if (action == "pin" && outcome is not ("ok" or "created")) return;

        var target = NormalizePath(entry.Target);
        var description = $"{ActionLabel(action)} {entry.Detail ?? entry.Target}";
        var forwardAt = entry.Timestamp;

        if (outcome == "created")
        {
            TryBuildCreatedFileRemoval(steps, entry, target, description, forwardAt);
            return;
        }

        steps.Add(BuildFileRestore(entry, target, description, forwardAt, storeRoot));
    }

    private static UndoStep BuildFileRestore(AuditEntry entry, string target, string description,
        DateTimeOffset forwardAt, string storeRoot)
    {
        UndoStep Refused(string message, string? backupPath = null) => new()
        {
            Action = entry.Action.ToLowerInvariant(),
            Target = target,
            Description = description,
            Kind = UndoStepKind.RestoreFile,
            BackupPath = backupPath,
            Outcome = "refused",
            Message = message,
            ForwardTimestamp = forwardAt,
            ObservedState = message
        };

        if (string.IsNullOrWhiteSpace(entry.BackupPath))
            return Refused($"Refused: no byte-exact backup was recorded for {target}.");

        // The audit log is only read here, but a backup path must still point into this store's backups.
        var backupRoot = NormalizePath(Path.Combine(storeRoot, "backups")) + Path.DirectorySeparatorChar;
        var backupPath = NormalizePath(entry.BackupPath);
        if (!backupPath.StartsWith(backupRoot, PathComparison))
            return Refused($"Refused: the recorded backup {entry.BackupPath} is outside {backupRoot}.");
        if (!File.Exists(backupPath))
            return Refused($"Refused: the recorded backup {backupPath} is missing.");

        if (PathSafety.HasLinkAllowMissing(target))
            return Refused("Refused: the target path contains a symbolic link or is unavailable.", backupPath);

        if (!File.Exists(target))
            return Refused($"Refused: the target file is missing; restore it manually from {backupPath} if needed.", backupPath);

        byte[] backupBytes;
        byte[] currentBytes;
        try
        {
            backupBytes = File.ReadAllBytes(backupPath);
            currentBytes = File.ReadAllBytes(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Refused("Refused: the backup or current file could not be read: " + ex.Message, backupPath);
        }

        var state = $"{Convert.ToHexString(SHA256.HashData(currentBytes))}|{LastWriteTicks(target)}|{Convert.ToHexString(SHA256.HashData(backupBytes))}";
        if (currentBytes.AsSpan().SequenceEqual(backupBytes))
        {
            return new UndoStep
            {
                Action = entry.Action.ToLowerInvariant(),
                Target = target,
                Description = description,
                Kind = UndoStepKind.RestoreFile,
                BackupPath = backupPath,
                Outcome = "skipped",
                Message = "The file already matches the backup.",
                ForwardTimestamp = forwardAt,
                ObservedState = state
            };
        }

        if (ChangedSinceForward(target, forwardAt, out var changedDetail))
        {
            return new UndoStep
            {
                Action = entry.Action.ToLowerInvariant(),
                Target = target,
                Description = description,
                Kind = UndoStepKind.RestoreFile,
                BackupPath = backupPath,
                Outcome = "refused",
                Message = "Refused: " + changedDetail,
                ForwardTimestamp = forwardAt,
                ObservedState = state
            };
        }

        return new UndoStep
        {
            Action = entry.Action.ToLowerInvariant(),
            Target = target,
            Description = description,
            Kind = UndoStepKind.RestoreFile,
            BackupPath = backupPath,
            Instruction = $"Restore byte-exact backup {backupPath}",
            Outcome = "planned",
            Message = "Restore byte-exact backup.",
            ForwardTimestamp = forwardAt,
            ObservedState = state
        };
    }

    private static void TryBuildCreatedFileRemoval(List<UndoStep> steps, AuditEntry entry, string target,
        string description, DateTimeOffset forwardAt)
    {
        UndoStep Step(UndoStepKind kind, string outcome, string message) => new()
        {
            Action = entry.Action.ToLowerInvariant(),
            Target = target,
            Description = description,
            Kind = kind,
            Outcome = outcome,
            Message = message,
            ForwardTimestamp = forwardAt,
            ObservedState = outcome + "|" + message
        };

        if (PathSafety.HasLinkAllowMissing(target))
        {
            steps.Add(Step(UndoStepKind.RemoveCreatedFile, "refused", "Refused: the target path contains a symbolic link or is unavailable."));
            return;
        }

        if (Directory.Exists(target))
        {
            steps.Add(Step(UndoStepKind.RemoveCreatedFile, "refused", "Refused: the target path is now a directory."));
            return;
        }

        if (!File.Exists(target))
        {
            steps.Add(Step(UndoStepKind.RemoveCreatedFile, "skipped", "The created file is already absent."));
            return;
        }

        if (ChangedSinceForward(target, forwardAt, out var changedDetail))
        {
            steps.Add(Step(UndoStepKind.RemoveCreatedFile, "refused", "Refused: " + changedDetail));
            return;
        }

        var state = LastWriteTicks(target).ToString(CultureInfo.InvariantCulture);
        steps.Add(new UndoStep
        {
            Action = entry.Action.ToLowerInvariant(),
            Target = target,
            Description = description,
            Kind = UndoStepKind.RemoveCreatedFile,
            Outcome = "planned",
            Instruction = $"Remove the created file {target}",
            Message = "Remove the file created by the pin.",
            ForwardTimestamp = forwardAt,
            ObservedState = state
        });
    }

    private static UndoStep BuildTrashStep(AuditEntry entry, ITrash trash)
    {
        var target = NormalizePath(entry.Target);
        var action = entry.Action.ToLowerInvariant();
        var description = $"{ActionLabel(entry.Action)} {entry.Target}";

        TrashLookupResult lookup;
        try
        {
            lookup = trash.Find(entry.Target, entry.Timestamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            lookup = TrashLookupResult.Manual("Trash lookup failed: " + ex.Message +
                ". Restore the path manually if you need it back.");
        }

        if (!lookup.Found || string.IsNullOrEmpty(lookup.TrashedPath))
        {
            var instruction = string.IsNullOrWhiteSpace(lookup.ManualInstruction)
                ? DefaultManualTrashInstruction(target)
                : lookup.ManualInstruction!;
            return new UndoStep
            {
                Action = action,
                Target = target,
                Description = description,
                Kind = UndoStepKind.Manual,
                Instruction = instruction,
                Outcome = "manual",
                Message = instruction,
                ForwardTimestamp = entry.Timestamp,
                ObservedState = "manual|" + instruction
            };
        }

        if (PathExists(target))
        {
            const string message = "Refused: the target path already exists; move or remove it before restoring from trash.";
            return new UndoStep
            {
                Action = action,
                Target = target,
                Description = description,
                Kind = UndoStepKind.RestoreTrash,
                TrashedPath = lookup.TrashedPath,
                Outcome = "refused",
                Message = message,
                ForwardTimestamp = entry.Timestamp,
                ObservedState = "refused|" + target
            };
        }

        if (!PathExists(lookup.TrashedPath))
        {
            var instruction = $"Restore {target} manually; the recorded trash entry {lookup.TrashedPath} is no longer present.";
            return new UndoStep
            {
                Action = action,
                Target = target,
                Description = description,
                Kind = UndoStepKind.Manual,
                Instruction = instruction,
                Outcome = "manual",
                Message = instruction,
                ForwardTimestamp = entry.Timestamp,
                ObservedState = "manual|missing|" + lookup.TrashedPath
            };
        }

        return new UndoStep
        {
            Action = action,
            Target = target,
            Description = description,
            Kind = UndoStepKind.RestoreTrash,
            TrashedPath = lookup.TrashedPath,
            Instruction = $"Restore {lookup.TrashedPath} to {target}",
            Outcome = "planned",
            Message = "Restore from trash.",
            ForwardTimestamp = entry.Timestamp,
            ObservedState = "trash|" + lookup.TrashedPath + "|" + LastWriteTicks(lookup.TrashedPath)
        };
    }

    private static string DefaultManualTrashInstruction(string target)
    {
        if (OperatingSystem.IsWindows())
            return $"Restore {target} manually from the Recycle Bin (open the Recycle Bin, select the item deleted from this path, and choose Restore).";
        if (OperatingSystem.IsMacOS())
            return $"Restore {target} manually from ~/.Trash; devtools could not verify which Trash entry came from this action.";
        return $"Restore {target} manually from your desktop Trash; 'gio trash' does not expose the moved location reliably to devtools.";
    }

    private static void AddReverseCommands(List<UndoStep> steps, AuditEntry entry)
    {
        var action = entry.Action.ToLowerInvariant();
        if (entry.Reverse is not { Count: > 0 } reverse)
        {
            var instruction = action switch
            {
                "update" => $"No previous version was recorded for this update ({entry.Detail ?? entry.Target}); review the change manually.",
                "install" => $"No uninstall command was recorded for {entry.Target}; remove it with the manager that installed it.",
                "global-default" => $"No previous default was recorded for {entry.Target}; set the default you want with its manager.",
                _ => $"No reinstall command was recorded for {entry.Target}; reinstall it with the manager that installed it."
            };
            steps.Add(ManualStep(entry, action, entry.Target, instruction));
            return;
        }

        foreach (var command in reverse)
        {
            steps.Add(command.Runnable
                ? CommandStep(entry, action, entry.Target, command.Description, command.FileName!, command.Arguments.ToList(), command.Display)
                : ManualStep(entry, action, entry.Target, command.Instruction ?? command.Description));
        }
    }

    private static UndoStep ManualStep(AuditEntry entry, string action, string target, string instruction) => new()
    {
        Action = action,
        Target = target,
        Description = $"{ActionLabel(action)} {entry.Detail ?? entry.Target}",
        Kind = UndoStepKind.Manual,
        Instruction = instruction,
        Outcome = "manual",
        Message = instruction,
        ForwardTimestamp = entry.Timestamp,
        ObservedState = "manual|" + instruction
    };

    private static UndoStep CommandStep(AuditEntry entry, string action, string target, string description,
        string fileName, List<string> arguments, string instruction)
    {
        var command = fileName + (arguments.Count == 0 ? "" : " " + string.Join(' ', arguments));
        return new UndoStep
        {
            Action = action,
            Target = target,
            Description = description,
            Kind = UndoStepKind.RunCommand,
            FileName = fileName,
            Arguments = arguments.ToArray(),
            Instruction = instruction,
            Outcome = "planned",
            Message = "Run documented command: " + command,
            ForwardTimestamp = entry.Timestamp,
            ObservedState = "command|" + command
        };
    }

    private static bool ChangedSinceForward(string path, DateTimeOffset forwardAt, out string detail)
    {
        try
        {
            var last = File.GetLastWriteTimeUtc(path);
            if (last > forwardAt.UtcDateTime)
            {
                detail = $"the file changed since the forward action (last write {last:O} is after the audit entry {forwardAt.UtcDateTime:O}).";
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            detail = "the file could not be inspected: " + ex.Message;
            return true;
        }

        detail = "";
        return false;
    }

    private static long LastWriteTicks(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? Directory.GetLastWriteTimeUtc(path).Ticks
                : File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('/', '\\');
        }
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);
}
