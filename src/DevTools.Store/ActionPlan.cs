using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

/// <summary>
/// One step of an Action Plan (DESIGN.md §10.1). A step says what to change; the
/// <see cref="ActionExecutor"/> decides when, under which lock, and how it is audited.
/// </summary>
public abstract record ActionStep
{
    /// <summary>Audit action name: install, update, migrate, pin, prune, cache-clean, prune-toolchain, global-default, undo.</summary>
    public required string Action { get; init; }

    /// <summary>What the step changes, as shown to the user and written to the audit log.</summary>
    public required string Target { get; init; }

    public string Detail { get; init; } = "";

    public bool Reversible { get; init; }

    /// <summary>For steps that replace or remove a toolchain: what existed before and how to get it back, in words.</summary>
    public string? Rollback { get; init; }

    /// <summary>The commands that reverse this step once it ran, written to its final audit entry for undo.</summary>
    public IReadOnlyList<ManagerCommand>? Reverse { get; init; }

    /// <summary>
    /// Rechecked under the lock immediately before the step runs. A returned message refuses the step:
    /// it is recorded as refused and nothing runs.
    /// </summary>
    public Func<string?>? Guard { get; init; }
}

/// <summary>Recorded, never run: a manual instruction, or a refusal or skip decided while planning.</summary>
public sealed record RecordStep : ActionStep
{
    /// <summary>manual, refused or skipped.</summary>
    public required string Outcome { get; init; }

    public required string Message { get; init; }
}

/// <summary>Runs one documented command as an argv array. Never a shell string (DESIGN.md §10.3 rule 9).</summary>
public sealed record CommandStep : ActionStep
{
    public required string FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Shown when the command succeeds; null shows the command's own output.</summary>
    public string? SuccessMessage { get; init; }
}

/// <summary>Writes a reviewed text edit, keeping a byte-exact backup of an existing file under the plan's backup directory.</summary>
public sealed record EditFileStep : ActionStep
{
    public required FileEdit Edit { get; init; }
}

/// <summary>Moves <see cref="ActionStep.Target"/> to the platform trash.</summary>
public sealed record TrashStep : ActionStep;

/// <summary>Restores <see cref="ActionStep.Target"/> from a byte-exact backup, unless the file changed after <see cref="ForwardAt"/>.</summary>
public sealed record RestoreBackupStep : ActionStep
{
    public required string BackupPath { get; init; }

    public required DateTimeOffset ForwardAt { get; init; }
}

/// <summary>Removes a file an earlier plan created, unless it changed after <see cref="ForwardAt"/>.</summary>
public sealed record RemoveCreatedFileStep : ActionStep
{
    public required DateTimeOffset ForwardAt { get; init; }
}

/// <summary>Moves <see cref="ActionStep.Target"/> back out of the platform trash, where the trash can say where it went.</summary>
public sealed record RestoreTrashStep : ActionStep
{
    public required DateTimeOffset ForwardAt { get; init; }
}

/// <summary>A plan rebuilt from the current index. Its token must equal the one the user reviewed.</summary>
public sealed class ActionPlan
{
    public string Token { get; init; } = "";

    public IReadOnlyList<ActionStep> Steps { get; init; } = [];

    /// <summary>Set when planning refused. Nothing runs and this becomes the run's error.</summary>
    public string? Refusal { get; init; }

    /// <summary>True stops the run after the first failed step. False lets unrelated steps continue.</summary>
    public bool StopOnFailure { get; init; } = true;

    /// <summary>Runs after the token matched and before the first step. A returned message stops the run.</summary>
    public Func<string?>? Prepare { get; init; }

    public static ActionPlan Refused(string error) => new() { Refusal = error };

    public static ActionPlan IndexUnavailable() => Refused("The index is unavailable.");
}

public sealed class ActionRequest
{
    /// <summary>The plan in words, for messages: "installation", "migration", "undo".</summary>
    public required string Title { get; init; }

    /// <summary>The token of the plan the user reviewed.</summary>
    public required string? Token { get; init; }

    /// <summary>Rebuilds the plan from the current index (null when there is none) while the lock is held.</summary>
    public required Func<IndexSnapshot?, ActionPlan> Plan { get; init; }

    /// <summary>False refuses the run: the user did not confirm.</summary>
    public bool Confirmed { get; init; } = true;

    /// <summary>The audit plan id. Undo records against the plan it reverses; everything else gets a new id.</summary>
    public string? PlanId { get; init; }

    /// <summary>When set, every refused attempt is also audited under this action name.</summary>
    public string? AuditRefusalsAs { get; init; }
}

/// <summary>The adapters an Action Plan runs against. Production uses the machine; tests pass fakes.</summary>
public sealed class ActionPorts
{
    public static ActionPorts Platform { get; } = new();

    public IProcessRunner Runner { get; init; } = ShimResolvingRunner.Shared;

    public ITrash Trash { get; init; } = PlatformTrash.Shared;
}

/// <summary>Outcome of one step: ok, created, trashed, failed, refused, skipped or manual.</summary>
public sealed record ActionStepResult(ActionStep Step, string Outcome, string Message)
{
    public bool Failed => Outcome == ActionOutcomes.Failed;
}

/// <summary>
/// The result of an apply. <see cref="Items"/>[i] is the result of the plan's step i; steps after
/// a stop have no item.
/// </summary>
public sealed record ActionRun(
    bool Succeeded,
    string PlanId,
    string Token,
    IReadOnlyList<ActionStepResult> Items,
    string? Error,
    string? BackupDirectory);

public static class ActionOutcomes
{
    public const string Ok = "ok";
    public const string Created = "created";
    public const string Trashed = "trashed";
    public const string Failed = "failed";
    public const string Refused = "refused";
    public const string Skipped = "skipped";
    public const string Manual = "manual";
    public const string Started = "started";
}
