using System.Text;
using System.Text.Json;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

/// <summary>
/// The success path of every execution that runs a command or moves a path, through its public entry point,
/// with the process runner and the trash replaced at the <see cref="ActionPorts"/> seam.
/// </summary>
public sealed class ExecutionPortsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteStore _store;
    private readonly RecordingRunner _runner = new();
    private readonly RecordingTrash _trash = new();

    public ExecutionPortsTests()
    {
        _store = new SqliteStore(Path.Combine(_root, "store"));
    }

    private ActionPorts Ports => new() { Runner = _runner, Trash = _trash };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void InstallRunsTheManagerCommandAndRecordsItsUninstall()
    {
        var snapshot = new IndexSnapshot
        {
            Toolchains = [Fnm("18.20.0")],
            Projects = [new ProjectRecord
            {
                Key = "api", Path = Path.Combine(_root, "api"), State = ProjectState.Active,
                Requirements = [Requirement.Pinned(ToolKind.Node, "20.11.0", Provenance.FileOf(".nvmrc", 1))]
            }]
        };
        _store.Save(snapshot);
        var plan = InstallPlanner.Build(MachineView.Build(snapshot));

        var result = InstallExecution.Apply(_store, null, null, confirmed: true, plan.Plan, Ports);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("ok", Assert.Single(result.Items).Outcome);
        var call = Assert.Single(_runner.Calls);
        Assert.Equal("fnm", call.File);
        Assert.Equal(["install", "20.11.0"], call.Arguments);
        var reverse = Assert.Single(Final("install").Reverse!);
        Assert.Equal("fnm", reverse.FileName);
        Assert.Equal(["uninstall", "20.11.0"], reverse.Arguments);
    }

    [Fact]
    public void UpdateRunsTheManagerCommandAndRecordsTheReinstallOfTheReplacedVersion()
    {
        var snapshot = new IndexSnapshot { Toolchains = [Fnm("20.11.0")] };
        _store.Save(snapshot);
        var plan = UpdatePlanner.Build(MachineView.Build(snapshot));

        var result = UpdateExecution.Apply(_store, null, confirmed: true, plan.Plan, ports: Ports);

        Assert.True(result.Succeeded, result.Error);
        var call = Assert.Single(_runner.Calls);
        Assert.Equal("fnm", call.File);
        Assert.Equal(["install", "20"], call.Arguments);
        var entry = Final("update");
        Assert.Contains("20.11.0", entry.Rollback);
        var reverse = Assert.Single(entry.Reverse!);
        Assert.Equal("fnm", reverse.FileName);
        Assert.Equal(["install", "20.11.0"], reverse.Arguments);
    }

    [Fact]
    public void ToolchainPruneRunsTheUninstallAndRecordsTheReinstall()
    {
        var snapshot = new IndexSnapshot { Toolchains = [Fnm("20.11.0")] };
        _store.Save(snapshot);
        var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot));

        var result = ToolchainPruneExecution.Apply(_store, null, confirmed: true, plan.Plan, Ports);

        Assert.True(result.Succeeded, result.Error);
        var call = Assert.Single(_runner.Calls);
        Assert.Equal("fnm", call.File);
        Assert.Equal(["uninstall", "20.11.0"], call.Arguments);
        var reverse = Assert.Single(Final("prune-toolchain").Reverse!);
        Assert.Equal(["install", "20.11.0"], reverse.Arguments);
    }

    [Fact]
    public void SyncInstallsAMissingLockedToolchainThroughTheRunner()
    {
        var snapshot = new IndexSnapshot { Toolchains = [Fnm("18.20.0")] };
        _store.Save(snapshot);
        var lockfile = LockfileReader.Parse(JsonSerializer.Serialize(new
        {
            schema = 1,
            toolchains = new Dictionary<string, string> { ["node"] = "20.11.0" },
            projects = Array.Empty<object>()
        }));
        var token = SyncPlanner.Build(snapshot, lockfile).Token;

        var result = SyncExecution.Apply(_store, lockfile, confirmed: true, token, Ports);

        Assert.True(result.Succeeded, result.Error);
        var item = Assert.Single(result.Items);
        Assert.Equal(("install", "node", "20.11.0", "ok"), (item.Kind, item.Tool, item.Version, item.Outcome));
        var call = Assert.Single(_runner.Calls);
        Assert.Equal("fnm", call.File);
        Assert.Equal(["install", "20.11.0"], call.Arguments);
        Assert.Equal("fnm", Assert.Single(Final("install").Reverse!).FileName);
    }

    [Fact]
    public void ArtifactCleanupMovesTheReviewedTargetToTheTrashPort()
    {
        var projectPath = Path.Combine(_root, "web");
        var target = Path.Combine(projectPath, "node_modules");
        Directory.CreateDirectory(target);
        var project = new ProjectRecord { Key = "web", Path = projectPath, State = ProjectState.Active };
        _store.Save(new IndexSnapshot { Projects = [project] });
        var fingerprint = ArtifactCleanup.Fingerprint(ArtifactCleanup.Plan([project], projectPath));

        var result = CleanupExecution.Apply(_store, projectPath, null, null, confirmed: true, fingerprint, Ports);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(Assert.Single(result.Items).Moved);
        Assert.Equal([target], _trash.Moved);
        var entry = Final("prune");
        Assert.Equal(("trashed", true), (entry.Outcome, entry.Reversible));
    }

    private AuditEntry Final(string action) =>
        Assert.Single(_store.ReadAudit(), entry => entry.Action == action && entry.Outcome != "started");

    private static Toolchain Fnm(string version) => new()
    {
        Tool = ToolKind.Node,
        Version = version,
        RawVersion = version,
        Path = $"/machines/fnm/node/{version}",
        Manager = "fnm",
        Health = ToolchainHealth.Ok
    };

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return new ProcessResult { ExitCode = 0, StdOut = "done" };
        }
    }

    private sealed class RecordingTrash : ITrash
    {
        public List<string> Moved { get; } = [];

        public bool Available => true;

        public void Move(string path) => Moved.Add(path);

        public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt) => TrashLookupResult.NotFound("not modeled");

        public string Restore(TrashLookupResult lookup, string originalPath) => throw new IOException("not modeled");
    }
}
