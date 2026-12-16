using System.Text;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class UndoTests
{
    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));

    private static AuditEntry Entry(string planId, string action, string target, string outcome,
        string? detail = null, string? rollback = null, bool reversible = false, DateTimeOffset? timestamp = null) => new()
    {
        Timestamp = timestamp ?? DateTimeOffset.Now,
        PlanId = planId,
        Action = action,
        Target = target,
        Detail = detail,
        Outcome = outcome,
        Reversible = reversible,
        Rollback = rollback
    };

    private static (SqliteStore Store, ProjectRecord Project, string File, byte[] Original, string After) ForwardMigration(string root)
    {
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(project);
        var file = Path.Combine(project, ".nvmrc");
        var originalBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("18.20.2\r\n")).ToArray();
        File.WriteAllBytes(file, originalBytes);

        var store = new SqliteStore(Path.Combine(root, "store"));
        var record = new ProjectRecord
        {
            Key = "project",
            Name = "project",
            Path = project,
            State = ProjectState.Active
        };
        var snapshot = new IndexSnapshot { Projects = [record] };
        store.Save(snapshot);
        var options = new MigrationOptions { Tool = ToolKind.Node, Target = "24" };
        var plan = MigrationPlanner.Plan(snapshot.Projects, options);
        var edit = Assert.Single(plan.Edits);
        var applied = MigrationExecution.Apply(store, options, confirmed: true, plan.Fingerprint);
        Assert.True(applied.Succeeded, applied.Error);
        Assert.False(originalBytes.AsSpan().SequenceEqual(File.ReadAllBytes(file)));
        return (store, record, file, originalBytes, edit.After);
    }

    [Fact]
    public void MigrationUndoRestoresByteExactBackupAndAuditsTheAttempt()
    {
        var root = TempRoot();
        try
        {
            var (store, _, file, originalBytes, _) = ForwardMigration(root);
            var planId = Assert.Single(store.ReadAudit(), entry => entry.Action == "migrate" && entry.Outcome == "ok").PlanId;

            var plan = UndoPlanner.Plan(store, planId);

            Assert.Null(plan.Error);
            Assert.Equal(16, plan.Token.Length);
            var step = Assert.Single(plan.Steps);
            Assert.Equal(UndoStepKind.RestoreFile, step.Kind);
            Assert.Equal("planned", step.Outcome);
            Assert.NotNull(step.BackupPath);
            Assert.True(File.Exists(step.BackupPath));

            var result = UndoExecution.Apply(store, planId, confirmed: true, plan.Token);

            Assert.True(result.Succeeded, result.Error);
            Assert.True(originalBytes.AsSpan().SequenceEqual(File.ReadAllBytes(file)));
            var appliedItem = Assert.Single(result.Items);
            Assert.Equal("ok", appliedItem.Outcome);

            var audit = store.ReadAudit();
            Assert.Contains(audit, entry => entry.Action == "undo" && entry.Outcome == "started" && entry.PlanId == planId);
            Assert.Contains(audit, entry => entry.Action == "undo" && entry.Outcome == "ok" &&
                                           entry.PlanId == planId && entry.Target == file);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ChangedFileIsRefusedAndEveryRefusalIsAudited()
    {
        var root = TempRoot();
        try
        {
            var (store, _, file, _, _) = ForwardMigration(root);
            var planId = Assert.Single(store.ReadAudit(), entry => entry.Action == "migrate" && entry.Outcome == "ok").PlanId;
            File.WriteAllText(file, "24.1.0\n");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(30));

            var plan = UndoPlanner.Plan(store, planId);

            var step = Assert.Single(plan.Steps);
            Assert.Equal("refused", step.Outcome);
            Assert.Contains("changed", step.Message, StringComparison.OrdinalIgnoreCase);

            var result = UndoExecution.Apply(store, planId, confirmed: true, plan.Token);

            Assert.False(result.Succeeded);
            Assert.Equal("24.1.0\n", File.ReadAllText(file));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "refused" &&
                                                        entry.Target == file &&
                                                        entry.Message!.Contains("changed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MissingYesWrongTokenAndChangedPlanAfterReviewAreAuditedWithoutWriting()
    {
        var root = TempRoot();
        try
        {
            var (store, _, file, _, after) = ForwardMigration(root);
            var planId = Assert.Single(store.ReadAudit(), entry => entry.Action == "migrate" && entry.Outcome == "ok").PlanId;
            var plan = UndoPlanner.Plan(store, planId);
            Assert.Null(plan.Error);

            var noYes = UndoExecution.Apply(store, planId, confirmed: false, plan.Token);
            Assert.False(noYes.Succeeded);
            Assert.Contains("--yes", noYes.Error!);
            Assert.Equal(after, File.ReadAllText(file));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "refused" &&
                                                        entry.Detail!.Contains("--yes", StringComparison.Ordinal));

            var wrong = UndoExecution.Apply(store, planId, confirmed: true, "0000000000000000");
            Assert.False(wrong.Succeeded);
            Assert.Contains("plan", wrong.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(after, File.ReadAllText(file));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "refused" &&
                                                        entry.Detail!.Contains("plan", StringComparison.OrdinalIgnoreCase));

            File.WriteAllText(file, "edited after review\n");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(30));
            var changed = UndoExecution.Apply(store, planId, confirmed: true, plan.Token);
            Assert.False(changed.Succeeded);
            Assert.Empty(changed.Items);
            Assert.Contains("changed", changed.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("edited after review\n", File.ReadAllText(file));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "refused");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PinCreatedFileUndoRemovesAnUnchangedFile()
    {
        var root = TempRoot();
        try
        {
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(project);
            var file = Path.Combine(project, ".nvmrc");
            File.WriteAllText(file, "24\n");
            var store = new SqliteStore(Path.Combine(root, "store"));
            var forwardAt = DateTimeOffset.UtcNow.AddSeconds(5);
            store.AppendAudit(Entry("pin00001", "pin", file, "created", "create .nvmrc → 24", reversible: true, timestamp: forwardAt));

            var plan = UndoPlanner.Plan(store, "pin00001");

            var step = Assert.Single(plan.Steps);
            Assert.Equal(UndoStepKind.RemoveCreatedFile, step.Kind);
            Assert.Equal("planned", step.Outcome);

            var result = UndoExecution.Apply(store, "pin00001", confirmed: true, plan.Token);

            Assert.True(result.Succeeded, result.Error);
            Assert.False(File.Exists(file));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "ok" &&
                                                        entry.Target == file);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TrashUndoRestoresWhereModeledAndExplainsManualRestoreOtherwise()
    {
        var root = TempRoot();
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(project);
            var original = Path.Combine(project, "node_modules");
            var trashed = Path.Combine(root, "trash", "node_modules");
            Directory.CreateDirectory(trashed);
            File.WriteAllText(Path.Combine(trashed, "package.txt"), "restored-content");
            var manualOriginal = Path.Combine(root, "local", "npm-cache");
            var now = DateTimeOffset.Now;

            store.AppendAudit(Entry("prune0000001", "prune", original, "trashed", "project", reversible: true, timestamp: now));
            store.AppendAudit(Entry("cacheplan1234567", "cache-clean", manualOriginal, "trashed", "npm: moved to trash",
                reversible: true, timestamp: now));

            var fake = new FakeTrash();
            fake.Map(original, trashed);
            fake.Manual(manualOriginal, "Restore " + manualOriginal + " manually from the test trash.");
            var ports = new ActionPorts { Trash = fake };

            var summaries = UndoPlanner.ListPlans(store);
            Assert.Contains(summaries, item => item.PlanId == "prune0000001" && item.Undoable);
            Assert.Contains(summaries, item => item.PlanId == "cacheplan1234567" && item.Undoable);

            var prunePlan = UndoPlanner.Plan(store, "prune0000001", fake);
            Assert.Null(prunePlan.Error);
            var restore = Assert.Single(prunePlan.Steps);
            Assert.Equal(UndoStepKind.RestoreTrash, restore.Kind);
            Assert.Equal("planned", restore.Outcome);
            Assert.Equal(trashed, restore.TrashedPath);

            var restored = UndoExecution.Apply(store, "prune0000001", confirmed: true, prunePlan.Token,
                ports: ports);

            Assert.True(restored.Succeeded, $"{restored.Error} | {string.Join("; ", restored.Items.Select(item => item.Outcome + ":" + item.Message))}");
            Assert.True(Directory.Exists(original));
            Assert.Equal("restored-content", File.ReadAllText(Path.Combine(original, "package.txt")));
            Assert.Equal([original], fake.Restored);
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "ok" &&
                                                        entry.Target == original);

            var cachePlan = UndoPlanner.Plan(store, "cacheplan1234567", fake);
            Assert.Null(cachePlan.Error);
            var manual = Assert.Single(cachePlan.Steps);
            Assert.Equal(UndoStepKind.Manual, manual.Kind);
            Assert.Equal("manual", manual.Outcome);
            Assert.Contains("manually", manual.Instruction!, StringComparison.OrdinalIgnoreCase);

            var manualResult = UndoExecution.Apply(store, "cacheplan1234567", confirmed: true, cachePlan.Token,
                ports: ports);

            Assert.True(manualResult.Succeeded, manualResult.Error);
            var manualItem = Assert.Single(manualResult.Items);
            Assert.Equal("manual", manualItem.Outcome);
            Assert.Contains("manually", manualItem.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(manualOriginal));
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "manual" &&
                                                        entry.Target == manualOriginal);
            Assert.Equal([original], fake.Restored);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void InstallUpdateAndPruneToolchainUndoRunsTheReverseCommandsRecordedWhenTheyRan()
    {
        var root = TempRoot();
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            var runner = new RecordingRunner();
            var ports = new ActionPorts { Runner = runner };

            var install = Forward(store, ports, ToolchainSteps.Install(
                InstallPlanner.BuildStep(new MissingToolchain { Tool = ToolKind.Node, SuggestedVersion = "20.11.0" }, "fnm")));
            var voltaInstall = Forward(store, ports, ToolchainSteps.Install(
                InstallPlanner.BuildStep(new MissingToolchain { Tool = ToolKind.Node, SuggestedVersion = "20.11.0" }, "volta")));
            var previous = Toolchain(ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0");
            var update = Forward(store, ports, ToolchainSteps.Update(
                Assert.Single(UpdatePlanner.Build([previous], null, _ => true).Steps)));
            store.Save(new IndexSnapshot { Toolchains = [previous] });
            var prunePlan = ToolchainPrunePlanner.Build(MachineView.Build(store.Load()!));
            var prune = ToolchainPruneExecution.Apply(store, null, confirmed: true, prunePlan.Plan, ports);
            Assert.True(prune.Succeeded, prune.Error);
            var pruneId = Assert.Single(store.ReadAudit(), entry => entry.Action == "prune-toolchain" && entry.Outcome == "ok").PlanId;
            runner.Calls.Clear();

            var installPlan = UndoPlanner.Plan(store, install);
            var uninstall = Assert.Single(installPlan.Steps);
            Assert.Equal((UndoStepKind.RunCommand, "fnm"), (uninstall.Kind, uninstall.FileName));
            Assert.Equal(["uninstall", "20.11.0"], uninstall.Arguments);

            var applied = UndoExecution.Apply(store, install, confirmed: true, installPlan.Token, ports);
            Assert.True(applied.Succeeded, applied.Error);
            var call = Assert.Single(runner.Calls);
            Assert.Equal("fnm", call.File);
            Assert.Equal(["uninstall", "20.11.0"], call.Arguments);
            Assert.Contains(store.ReadAudit(), entry => entry.Action == "undo" && entry.Outcome == "ok" &&
                                                        entry.Target == "node@20.11.0");

            var manualPlan = UndoPlanner.Plan(store, voltaInstall);
            var manualStep = Assert.Single(manualPlan.Steps);
            Assert.Equal(UndoStepKind.Manual, manualStep.Kind);
            Assert.Contains("volta uninstall node", manualStep.Instruction!);
            var manualResult = UndoExecution.Apply(store, voltaInstall, confirmed: true, manualPlan.Token, ports);
            Assert.True(manualResult.Succeeded, manualResult.Error);
            Assert.Equal("manual", Assert.Single(manualResult.Items).Outcome);
            Assert.Single(runner.Calls);

            var reinstall = Assert.Single(UndoPlanner.Plan(store, update).Steps);
            Assert.Equal((UndoStepKind.RunCommand, "fnm"), (reinstall.Kind, reinstall.FileName));
            Assert.Equal(["install", "20.11.0"], reinstall.Arguments);

            var pruneUndo = Assert.Single(UndoPlanner.Plan(store, pruneId).Steps);
            Assert.Equal((UndoStepKind.RunCommand, "fnm"), (pruneUndo.Kind, pruneUndo.FileName));
            Assert.Equal(["install", "20.11.0"], pruneUndo.Arguments);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RecordedBackupOutsideTheStoreIsRefused()
    {
        var root = TempRoot();
        try
        {
            var (store, _, file, _, _) = ForwardMigration(root);
            var forward = Assert.Single(store.ReadAudit(), entry => entry.Action == "migrate" && entry.Outcome == "ok");
            Assert.StartsWith(Path.Combine(store.Root, "backups", forward.PlanId), forward.BackupPath);
            var outside = Path.Combine(root, "elsewhere.bak");
            File.Copy(forward.BackupPath!, outside);
            store.AppendAudit(new AuditEntry
            {
                PlanId = "tampered01", Action = "migrate", Target = file, Outcome = "ok", BackupPath = outside
            });

            var step = Assert.Single(UndoPlanner.Plan(store, "tampered01").Steps);

            Assert.Equal("refused", step.Outcome);
            Assert.Contains("outside", step.Message);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>Runs one forward step through the executor, as the install and update commands do, and returns its plan id.</summary>
    private static string Forward(SqliteStore store, ActionPorts ports, ActionStep step)
    {
        var run = ActionExecutor.Apply(store, new ActionRequest
        {
            Title = "forward",
            Token = "T",
            Plan = _ => new ActionPlan { Token = "T", Steps = [step] }
        }, ports);
        Assert.True(run.Succeeded, run.Error);
        return run.PlanId;
    }

    private static Toolchain Toolchain(ToolKind tool, string version, string manager, string path, string? rawVersion = null) => new()
    {
        Tool = tool,
        Version = version,
        RawVersion = rawVersion ?? version,
        Manager = manager,
        Path = path,
        Health = ToolchainHealth.Ok
    };

    private sealed class FakeTrash : ITrash
    {
        public bool Available => true;

        public void Move(string path) => throw new IOException("The fake trash only restores.");

        private readonly Dictionary<string, string> _found = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _manual = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Restored { get; } = [];

        public void Map(string original, string trashed) => _found[original] = trashed;

        public void Manual(string original, string instruction) => _manual[original] = instruction;

        public TrashLookupResult Find(string originalPath, DateTimeOffset trashedAt)
        {
            if (_found.TryGetValue(originalPath, out var trashed)) return TrashLookupResult.At(trashed);
            if (_manual.TryGetValue(originalPath, out var instruction)) return TrashLookupResult.Manual(instruction);
            return TrashLookupResult.NotFound("No fake trash entry was modeled for " + originalPath);
        }

        public string Restore(TrashLookupResult lookup, string originalPath)
        {
            if (lookup.TrashedPath is null) throw new IOException("No trash path.");
            if (Directory.Exists(lookup.TrashedPath)) Directory.Move(lookup.TrashedPath, originalPath);
            else File.Move(lookup.TrashedPath, originalPath);
            Restored.Add(originalPath);
            return "Restored from the test trash.";
        }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return new ProcessResult { ExitCode = 0, StdOut = "ok" };
        }
    }
}
