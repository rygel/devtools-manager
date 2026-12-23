using System.Text;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

/// <summary>
/// The safety rules every mutation shares (DESIGN.md §10.3), tested once at the Action Plan interface:
/// lock, confirmation, token recheck, guards, audit ordering, stop-on-failure and the ports.
/// </summary>
public sealed class ActionExecutorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteStore _store;
    private readonly FakeRunner _runner = new();
    private readonly FakeTrash _trash = new();

    public ActionExecutorTests()
    {
        _store = new SqliteStore(Path.Combine(_root, "store"));
    }

    public void Dispose()
    {
        if (File.Exists(_store.DatabasePath)) File.SetAttributes(_store.DatabasePath, FileAttributes.Normal);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void CommandStepsRunThroughTheRunnerPortAndAreAuditedStartedThenFinal()
    {
        var run = Apply(Plan(Command("one"), Command("two")));

        Assert.True(run.Succeeded, run.Error);
        Assert.Equal(["one", "two"], _runner.Calls);
        Assert.Equal(["ok", "ok"], run.Items.Select(item => item.Outcome));
        var audit = _store.ReadAudit();
        Assert.Equal(["started", "ok", "started", "ok"], audit.Select(entry => entry.Outcome));
        Assert.Equal(["one", "one", "two", "two"], audit.Select(entry => entry.Target));
        Assert.All(audit, entry => Assert.Equal(run.PlanId, entry.PlanId));
        Assert.Equal("done", audit[1].Message);
    }

    [Fact]
    public void ChangedTokenRefusesBeforeAnythingRunsOrIsAudited()
    {
        var run = Apply(Plan(Command("one")), token: "stale");

        Assert.False(run.Succeeded);
        Assert.Contains("changed", run.Error);
        Assert.Equal("T", run.Token);
        Assert.Empty(_runner.Calls);
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void MissingConfirmationRefuses()
    {
        var run = Apply(Plan(Command("one")), confirmed: false);

        Assert.False(run.Succeeded);
        Assert.Contains("--yes", run.Error);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void HeldLockRefuses()
    {
        using var held = _store.TryAcquireScanLock();
        Assert.NotNull(held);

        var run = Apply(Plan(Command("one")));

        Assert.False(run.Succeeded);
        Assert.Equal(ActionExecutor.Locked, run.Error);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void PlanningRefusalStopsTheRun()
    {
        var run = Apply(ActionPlan.Refused("nothing to do here"));

        Assert.False(run.Succeeded);
        Assert.Equal("nothing to do here", run.Error);
    }

    [Fact]
    public void RefusalsAreAuditedOnlyWhenTheRequestAsks()
    {
        Apply(Plan(Command("one")), token: "stale");
        Assert.Empty(_store.ReadAudit());

        ActionExecutor.Apply(_store, new ActionRequest
        {
            Title = "undo",
            Token = "stale",
            PlanId = "forward1",
            AuditRefusalsAs = "undo",
            Plan = _ => Plan(Command("one"))
        }, Ports());

        var entry = Assert.Single(_store.ReadAudit());
        Assert.Equal(("undo", "forward1", "forward1", "refused"), (entry.Action, entry.PlanId, entry.Target, entry.Outcome));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void FailedStepStopsThePlanByDefault()
    {
        _runner.Fail.Add("one");

        var run = Apply(Plan(Command("one"), Command("two")));

        Assert.False(run.Succeeded);
        Assert.Equal(ActionExecutor.StoppedAfterFailure, run.Error);
        Assert.Equal(["one"], _runner.Calls);
        Assert.Equal("failed", Assert.Single(run.Items).Outcome);
    }

    [Fact]
    public void FailedStepLetsUnrelatedStepsContinueWhenThePlanSaysSo()
    {
        _runner.Fail.Add("one");

        var run = Apply(new ActionPlan { Token = "T", StopOnFailure = false, Steps = [Command("one"), Command("two")] });

        Assert.False(run.Succeeded);
        Assert.Null(run.Error);
        Assert.Equal(["one", "two"], _runner.Calls);
        Assert.Equal(["failed", "ok"], run.Items.Select(item => item.Outcome));
    }

    [Fact]
    public void GuardRefusalIsRecordedAndTheStepDoesNotRun()
    {
        var guarded = Command("one") with { Guard = () => "the path changed" };

        var run = Apply(Plan(guarded, Command("two")));

        Assert.False(run.Succeeded);
        Assert.Equal(["two"], _runner.Calls);
        Assert.Equal(("refused", "the path changed"), (run.Items[0].Outcome, run.Items[0].Message));
        Assert.DoesNotContain(_store.ReadAudit(), entry => entry.Target == "one" && entry.Outcome == "started");
    }

    [Fact]
    public void RecordStepsAreAuditedButNeverRun()
    {
        var manual = new RecordStep { Action = "install", Target = "manual", Outcome = "manual", Message = "do it yourself" };

        var run = Apply(Plan(manual));

        Assert.True(run.Succeeded, run.Error);
        Assert.Empty(_runner.Calls);
        var entry = Assert.Single(_store.ReadAudit());
        Assert.Equal(("manual", "do it yourself"), (entry.Outcome, entry.Message));
    }

    [Fact]
    public void TrashStepsMoveThroughTheTrashPortAndAreRefusedWhenTrashIsUnavailable()
    {
        var target = Path.Combine(_root, "node_modules");
        var step = new TrashStep { Action = "prune", Target = target, Reversible = true };

        _trash.IsAvailable = false;
        var refused = Apply(Plan(step));
        Assert.False(refused.Succeeded);
        Assert.Equal(ActionExecutor.NoTrash, refused.Error);
        Assert.Empty(_trash.Moved);

        _trash.IsAvailable = true;
        var run = Apply(Plan(step));
        Assert.True(run.Succeeded, run.Error);
        Assert.Equal([target], _trash.Moved);
        Assert.Contains(_store.ReadAudit(), entry => entry.Target == target && entry.Outcome == "trashed" && entry.Reversible);
    }

    [Fact]
    public void UnwritableAuditLogStopsBeforeTheStepRuns()
    {
        _store.Save(new IndexSnapshot());
        File.SetAttributes(_store.DatabasePath, FileAttributes.ReadOnly);

        var run = Apply(Plan(Command("one")));

        Assert.False(run.Succeeded);
        Assert.Equal(ActionExecutor.AuditUnavailable, run.Error);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public void EditStepsKeepAByteExactBackupAndCreatedFilesNeedNone()
    {
        var project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        var existing = Path.Combine(project, ".nvmrc");
        File.WriteAllText(existing, "20\n");
        var update = new EditFileStep
        {
            Action = "migrate",
            Target = existing,
            Edit = new FileEdit { ProjectPath = project, RelativePath = ".nvmrc", Before = "20\n", After = "22\n" }
        };

        var run = Apply(Plan(update));

        Assert.True(run.Succeeded, run.Error);
        Assert.Equal("22\n", File.ReadAllText(existing));
        Assert.NotNull(run.BackupDirectory);
        Assert.Equal("20\n", File.ReadAllText(Assert.Single(Directory.GetFiles(run.BackupDirectory!))));

        var created = new EditFileStep
        {
            Action = "pin",
            Target = Path.Combine(project, ".python-version"),
            Edit = new FileEdit { ProjectPath = project, RelativePath = ".python-version", Before = "", After = "3.12\n", CreatesFile = true }
        };
        var createdRun = Apply(Plan(created));
        Assert.True(createdRun.Succeeded, createdRun.Error);
        Assert.Equal("created", Assert.Single(createdRun.Items).Outcome);
        Assert.Null(createdRun.BackupDirectory);
    }

    [Fact]
    public void CancellationStopsBeforeTheNextStep()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var run = ActionExecutor.Apply(_store, Request(Plan(Command("one"))), Ports(), cancellation.Token);

        Assert.False(run.Succeeded);
        Assert.Equal(ActionExecutor.Cancelled, run.Error);
        Assert.Empty(_runner.Calls);
    }

    private ActionRun Apply(ActionPlan plan, string token = "T", bool confirmed = true) =>
        ActionExecutor.Apply(_store, Request(plan, token, confirmed), Ports());

    private static ActionRequest Request(ActionPlan plan, string token = "T", bool confirmed = true) => new()
    {
        Title = "test",
        Token = token,
        Confirmed = confirmed,
        Plan = _ => plan
    };

    private ActionPorts Ports() => new() { Runner = _runner, Trash = _trash };

    private static ActionPlan Plan(params ActionStep[] steps) => new() { Token = "T", Steps = steps };

    private static CommandStep Command(string name) => new() { Action = "install", Target = name, FileName = name };

    private sealed class FakeRunner : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public HashSet<string> Fail { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(fileName);
            return Fail.Contains(fileName)
                ? new ProcessResult { ExitCode = 1, StdErr = "boom" }
                : new ProcessResult { ExitCode = 0, StdOut = "done" };
        }
    }

    private sealed class FakeTrash : ITrash
    {
        public bool IsAvailable { get; set; } = true;

        public List<string> Moved { get; } = [];

        public bool Available => IsAvailable;

        public void Move(string path) => Moved.Add(path);

        public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt) => TrashLookupResult.NotFound("not modeled");

        public string Restore(TrashLookupResult lookup, string originalPath) => throw new IOException("not modeled");
    }
}
