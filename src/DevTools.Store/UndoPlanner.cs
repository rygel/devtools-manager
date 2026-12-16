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
    public string? Manager { get; init; }

    [JsonIgnore]
    public string? Tool { get; init; }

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

/// <summary>Inputs to undo planning and execution. Tests inject a fake trash service and command resolver.</summary>
public sealed class UndoContext
{
    public IUndoTrash? Trash { get; init; }

    public Func<string, IReadOnlyList<string>, (string File, IReadOnlyList<string> Arguments)>? ResolveCommand { get; init; }
}

/// <summary>
/// Builds a read-only undo plan from the audit log, the byte-exact backups under
/// <c>&lt;store&gt;/backups/&lt;plan-id&gt;</c>, and the platform trash. Nothing is changed here.
/// </summary>
public static class UndoPlanner
{
    public const int RecentAuditLimit = 5000;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static UndoPlan Plan(SqliteStore store, string? requestedPlanId, UndoContext? context = null)
    {
        var planId = (requestedPlanId ?? "").Trim();
        if (planId.Length == 0)
            return new UndoPlan { Error = "A plan id is required." };

        var audit = store.ReadAudit(RecentAuditLimit);
        var (entries, error) = SelectPlanEntries(audit, planId);
        if (error is not null)
            return new UndoPlan { PlanId = planId, Error = error };

        context ??= new UndoContext();
        var snapshot = store.Load();
        var steps = new List<UndoStep>();

        foreach (var entry in entries)
        {
            var action = entry.Action.ToLowerInvariant();
            switch (action)
            {
                case "migrate":
                case "pin":
                    AddFileStep(steps, entry, store.Root, snapshot);
                    break;
                case "prune":
                case "cache-clean":
                    if (IsTrashed(entry))
                        steps.Add(BuildTrashStep(entry, context));
                    break;
                case "install":
                    if (IsOk(entry))
                        AddInstallUndo(steps, entry);
                    break;
                case "update":
                    if (IsOk(entry))
                        AddUpdateUndo(steps, entry);
                    break;
                case "prune-toolchain":
                    if (IsOk(entry))
                        AddToolchainPruneUndo(steps, entry);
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

        foreach (var group in BuildPruneGroups(audit))
        {
            if (!groups.TryGetValue(group.Id, out var list))
            {
                list = [];
                groups[group.Id] = list;
                order.Add(group.Id);
            }
            else
            {
                list.Clear();
            }
            list.AddRange(group.Entries);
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
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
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
        }

        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()))[..16];
    }

    internal static bool IsSafeBackupPlanId(string planId) =>
        !string.IsNullOrWhiteSpace(planId) &&
        planId is not "." and not ".." &&
        planId.IndexOfAny(['/', '\\', '\0']) < 0 &&
        !planId.Contains("..", StringComparison.Ordinal);

    internal static string BackupName(string projectPath, string relativePath)
    {
        var safe = relativePath.Replace('/', '_').Replace('\\', '_');
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(projectPath)))[..12].ToLowerInvariant();
        return $"{hash}-{safe}";
    }

    private static (List<AuditEntry> Entries, string? Error) SelectPlanEntries(IReadOnlyList<AuditEntry> audit, string planId)
    {
        var direct = audit
            .Where(entry => entry.PlanId.Length > 0 &&
                            string.Equals(entry.PlanId, planId, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(entry.Action, "undo", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (direct.Count > 0) return (direct, null);

        foreach (var group in BuildPruneGroups(audit).AsEnumerable().Reverse())
        {
            if (string.Equals(group.Id, planId, StringComparison.OrdinalIgnoreCase))
                return (group.Entries.ToList(), null);
        }

        return ([], $"No audit records were found for plan '{planId}'.");
    }

    private static List<(string Id, List<AuditEntry> Entries)> BuildPruneGroups(IReadOnlyList<AuditEntry> audit)
    {
        var groups = new List<(string Id, List<AuditEntry> Entries)>();
        string? currentId = null;
        List<AuditEntry>? current = null;

        void Flush()
        {
            if (currentId is not null && current is { Count: > 0 })
                groups.Add((currentId, current));
            current = null;
            currentId = null;
        }

        foreach (var entry in audit)
        {
            if (string.Equals(entry.Action, "prune-plan", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.Outcome, "started", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                var token = string.IsNullOrWhiteSpace(entry.Detail)
                    ? entry.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture)
                    : entry.Detail.Trim();
                currentId = "prune-" + token;
                current = [];
                continue;
            }

            if (string.Equals(entry.Action, "prune", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(entry.PlanId) && IsTrashed(entry))
            {
                current ??= [];
                currentId ??= "prune-audit-" + entry.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture);
                current.Add(entry);
            }
        }

        Flush();
        return groups;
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
            "install" or "update" or "prune-toolchain" => outcome == "ok",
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

    private static void AddFileStep(List<UndoStep> steps, AuditEntry entry, string storeRoot, IndexSnapshot? snapshot)
    {
        var action = entry.Action.ToLowerInvariant();
        var outcome = entry.Outcome.ToLowerInvariant();
        if (action == "migrate" && outcome != "ok") return;
        if (action == "pin" && outcome is not ("ok" or "created")) return;

        var target = NormalizePath(entry.Target);
        var description = $"{ActionLabel(action)} {entry.Detail ?? entry.Target}";
        var forwardAt = entry.Timestamp;

        if (outcome == "created" || string.Equals(entry.Detail, "created", StringComparison.OrdinalIgnoreCase))
        {
            TryBuildCreatedFileRemoval(steps, entry, target, description, forwardAt);
            return;
        }

        steps.Add(BuildFileRestore(entry, target, description, forwardAt, storeRoot, snapshot));
    }

    private static UndoStep BuildFileRestore(AuditEntry entry, string target, string description,
        DateTimeOffset forwardAt, string storeRoot, IndexSnapshot? snapshot)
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

        if (!IsSafeBackupPlanId(entry.PlanId))
            return Refused("Refused: the audit entry's plan id cannot name a backup directory.");

        var backupDirectory = Path.Combine(storeRoot, "backups", entry.PlanId);
        var backupPath = FindBackup(backupDirectory, target, snapshot);
        if (backupPath is null)
            return Refused($"Refused: no byte-exact backup for {target} was found under {backupDirectory}.");

        if (HasUnsafePathAllowMissing(target))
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

        if (HasUnsafePathAllowMissing(target))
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

    private static UndoStep BuildTrashStep(AuditEntry entry, UndoContext context)
    {
        var target = NormalizePath(entry.Target);
        var action = entry.Action.ToLowerInvariant();
        var description = $"{ActionLabel(entry.Action)} {entry.Target}";
        var trash = context.Trash ?? PlatformUndoTrash.Shared;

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

    private static void AddInstallUndo(List<UndoStep> steps, AuditEntry entry)
    {
        var target = entry.Target;
        var at = target.LastIndexOf('@');
        if (at <= 0 || at == target.Length - 1)
        {
            steps.Add(ManualStep(entry, "install", target, $"No tool and version could be read from '{target}'; review the installation manually."));
            return;
        }

        var toolText = target[..at];
        var version = target[(at + 1)..];
        if (!ToolKinds.TryParse(toolText, out var tool))
        {
            steps.Add(ManualStep(entry, "install", target, $"No documented uninstall command is recorded for tool '{toolText}'; remove {target} with the manager that installed it."));
            return;
        }

        var detail = entry.Detail ?? "";
        var manager = FirstToken(detail).ToLowerInvariant();
        if (manager.Length == 0)
        {
            steps.Add(ManualStep(entry, "install", target, $"No manager command was recorded for {target}; remove it with the manager that installed it."));
            return;
        }

        var synthetic = SyntheticToolchain(tool, version, manager, SyntheticPath(manager, tool, version));
        var pruneStep = PruneStepFor(synthetic);
        if (pruneStep is null)
        {
            steps.Add(ManualStep(entry, "install", target,
                $"No documented per-version uninstall command for {ToolKinds.Display(tool)} {version} via {manager}; remove it with the manager that installed it."));
            return;
        }

        if (pruneStep.Manual)
        {
            var instruction = pruneStep.Hint ?? pruneStep.Description;
            steps.Add(ManualStep(entry, "install", target, instruction, manager, ToolKinds.Display(tool)));
            return;
        }

        steps.Add(CommandStep(entry, "install", target,
            $"Undo install of {ToolKinds.Display(tool)} {version} (manager {manager})",
            pruneStep.FileName!, pruneStep.Arguments, pruneStep.Display, manager, ToolKinds.Display(tool)));
    }

    private static void AddUpdateUndo(List<UndoStep> steps, AuditEntry entry)
    {
        var target = entry.Target;
        var toolText = FirstToken(target);
        var toolKnown = ToolKinds.TryParse(toolText, out var tool);
        var rollback = entry.Rollback ?? "";
        var previous = ParseRollback(rollback);
        if (previous.Count == 0)
        {
            var message = string.IsNullOrWhiteSpace(rollback)
                ? $"No previous version was recorded for this update ({entry.Detail ?? target}); review the change manually."
                : rollback;
            steps.Add(ManualStep(entry, "update", target, message));
            return;
        }

        foreach (var install in previous)
        {
            if (!toolKnown)
            {
                steps.Add(ManualStep(entry, "update", target,
                    $"No documented rollback command for tool '{toolText}'; reinstall {install.Version} from {install.Path} (manager {install.Manager}) manually."));
                continue;
            }

            var synthetic = SyntheticToolchain(tool, install.Version, install.Manager, install.Path);
            var pruneStep = PruneStepFor(synthetic);
            var reinstall = pruneStep?.ReinstallCommand;
            if (string.IsNullOrWhiteSpace(reinstall))
            {
                steps.Add(ManualStep(entry, "update", target,
                    $"No documented reinstall command for {ToolKinds.Display(tool)} {install.Version} (manager {install.Manager}); reinstall it with the manager that installed it. {rollback}"));
                continue;
            }

            var parts = SplitCommand(reinstall);
            if (parts.Count == 0)
            {
                steps.Add(ManualStep(entry, "update", target, reinstall));
                continue;
            }

            if (IsShellManager(install.Manager))
            {
                steps.Add(ManualStep(entry, "update", target, reinstall, install.Manager, ToolKinds.Display(tool)));
                continue;
            }

            steps.Add(CommandStep(entry, "update", target,
                $"Roll back update of {ToolKinds.Display(tool)} to {install.Version} (manager {install.Manager})",
                parts[0], parts.Skip(1).ToList(), reinstall, install.Manager, ToolKinds.Display(tool)));
        }
    }

    private static void AddToolchainPruneUndo(List<UndoStep> steps, AuditEntry entry)
    {
        var target = entry.Target;
        var manager = ParseManagerFromPruneTarget(target);
        var rollback = entry.Rollback ?? "";
        const string Marker = "Reinstall with: ";
        var markerAt = rollback.IndexOf(Marker, StringComparison.Ordinal);
        if (markerAt < 0)
        {
            var message = string.IsNullOrWhiteSpace(rollback)
                ? $"No documented reinstall command was recorded for {target}; reinstall it with the manager that installed it."
                : rollback;
            steps.Add(ManualStep(entry, "prune-toolchain", target, message, manager));
            return;
        }

        var command = rollback[(markerAt + Marker.Length)..].Trim();
        if (command.Length == 0)
        {
            steps.Add(ManualStep(entry, "prune-toolchain", target, rollback, manager));
            return;
        }

        var parts = SplitCommand(command);
        if (parts.Count == 0)
        {
            steps.Add(ManualStep(entry, "prune-toolchain", target, rollback, manager));
            return;
        }

        if (IsShellManager(manager))
        {
            steps.Add(ManualStep(entry, "prune-toolchain", target, command, manager));
            return;
        }

        steps.Add(CommandStep(entry, "prune-toolchain", target,
            $"Reinstall pruned toolchain {target}", parts[0], parts.Skip(1).ToList(), command, manager));
    }

    private static UndoStep ManualStep(AuditEntry entry, string action, string target, string instruction,
        string? manager = null, string? tool = null) => new()
    {
        Action = action,
        Target = target,
        Description = $"{ActionLabel(action)} {entry.Detail ?? entry.Target}",
        Kind = UndoStepKind.Manual,
        Instruction = instruction,
        Outcome = "manual",
        Message = instruction,
        ForwardTimestamp = entry.Timestamp,
        Manager = manager,
        Tool = tool,
        ObservedState = "manual|" + instruction
    };

    private static UndoStep CommandStep(AuditEntry entry, string action, string target, string description,
        string fileName, List<string> arguments, string instruction, string? manager = null, string? tool = null)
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
            Manager = manager,
            Tool = tool,
            ObservedState = "command|" + command
        };
    }

    private static Toolchain SyntheticToolchain(ToolKind tool, string version, string manager, string path) => new()
    {
        Tool = tool,
        Version = version,
        RawVersion = version,
        Manager = manager,
        Path = path,
        Health = ToolchainHealth.Ok
    };

    private static ToolchainPruneStep? PruneStepFor(Toolchain toolchain)
    {
        try
        {
            var view = MachineView.Build(new IndexSnapshot { Toolchains = [toolchain] });
            return ToolchainPrunePlanner.Build(view).Steps.FirstOrDefault();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string SyntheticPath(string manager, ToolKind tool, string version)
    {
        var safeTool = ToolKinds.Display(tool);
        return manager == "rustup"
            ? "/synthetic/toolchains/" + version
            : "/synthetic/" + manager + "/" + safeTool + "/" + version;
    }

    private static bool IsShellManager(string? manager) =>
        (manager ?? "").Trim().ToLowerInvariant() is "sdkman" or "nvm" or "nvm-windows";

    private static List<string> SplitCommand(string command) =>
        command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string FirstToken(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.Length == 0) return "";
        var space = trimmed.IndexOfAny([' ', '\t']);
        return space < 0 ? trimmed : trimmed[..space];
    }

    private static List<(string Version, string Path, string Manager)> ParseRollback(string rollback)
    {
        var result = new List<(string, string, string)>();
        const string Start = "Before: ";
        var start = rollback.IndexOf(Start, StringComparison.Ordinal);
        if (start < 0) return result;
        start += Start.Length;
        var end = rollback.IndexOf(". To roll back", start, StringComparison.Ordinal);
        var segment = end > start ? rollback[start..end] : rollback[start..];

        foreach (var part in segment.Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            const string ManagerMarker = " (manager ";
            var managerAt = part.LastIndexOf(ManagerMarker, StringComparison.Ordinal);
            if (managerAt < 0) continue;
            var manager = part[(managerAt + ManagerMarker.Length)..].Trim().TrimEnd(')');
            var rest = part[..managerAt];
            var at = rest.LastIndexOf(" at ", StringComparison.Ordinal);
            if (at <= 0) continue;
            var version = rest[..at].Trim();
            var path = rest[(at + 4)..].Trim();
            if (version.Length == 0 || path.Length == 0) continue;
            result.Add((version, path, manager));
        }

        return result;
    }

    private static string ParseManagerFromPruneTarget(string target)
    {
        const string Marker = "(manager ";
        var at = target.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return "";
        var start = at + Marker.Length;
        var close = target.IndexOf(')', start);
        if (close < 0) return "";
        var manager = target[start..close].Trim();
        return manager.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? "" : manager;
    }

    private static string? FindBackup(string backupDirectory, string target, IndexSnapshot? snapshot)
    {
        if (!Directory.Exists(backupDirectory) || !Path.IsPathFullyQualified(target)) return null;

        var roots = new List<string>();
        void AddRoot(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!roots.Contains(path, StringComparer.Ordinal)) roots.Add(path);
            var normalized = NormalizePath(path);
            if (!roots.Contains(normalized, StringComparer.Ordinal)) roots.Add(normalized);
        }

        if (snapshot is not null)
        {
            foreach (var project in snapshot.Projects)
                AddRoot(project.Path);
        }

        AddRoot(Path.GetDirectoryName(target));

        var candidates = new HashSet<string>(PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var separator = Path.DirectorySeparatorChar;
        foreach (var root in roots)
        {
            if (root.Length == 0) continue;
            var trimmedRoot = root.TrimEnd('/', '\\');
            var prefix = trimmedRoot + separator;
            if (!target.StartsWith(prefix, PathComparison) &&
                !target.StartsWith(trimmedRoot + "/", PathComparison))
                continue;
            var relative = target[prefix.Length..];
            if (relative.Length == 0) continue;
            var candidate = Path.Combine(backupDirectory, BackupName(root, relative));
            if (File.Exists(candidate)) candidates.Add(candidate);
        }

        return candidates.Count == 1 ? candidates.First() : null;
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

    internal static bool HasUnsafePathAllowMissing(string path)
    {
        try
        {
            var current = Path.GetFullPath(path);
            while (true)
            {
                FileAttributes? attributes = null;
                try { attributes = File.GetAttributes(current); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                if (attributes is { } value && (value & FileAttributes.ReparsePoint) != 0) return true;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || parent == current) return false;
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }
}
