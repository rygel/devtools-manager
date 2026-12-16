using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class ToolchainPruneTests
{
    private static Toolchain Installed(ToolKind tool, string version, string manager, string? path = null,
        bool globalDefault = false, ToolchainHealth health = ToolchainHealth.Ok, bool stale = false,
        long? diskBytes = null, string? rawVersion = null) => new()
    {
        Tool = tool,
        Version = version,
        RawVersion = rawVersion,
        Path = path ?? $"/machines/{manager}/{tool}/{version}",
        Manager = manager,
        IsGlobalDefault = globalDefault,
        Health = health,
        Stale = stale,
        DiskBytes = diskBytes,
        VerifiedAt = DateTimeOffset.Now
    };

    private static ProjectRecord Project(string name, params Requirement[] requirements) => new()
    {
        Key = "key-" + name,
        Name = name,
        Path = "/projects/" + name,
        State = ProjectState.Active,
        Requirements = requirements.ToList()
    };

    private static Requirement Node(string raw) =>
        Requirement.Declared(ToolKind.Node, raw, Provenance.FileOf(".nvmrc"));

    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void UnusedHealthyNonStaleToolchainIsPlannedWithManagerPathDiskAndCommand()
    {
        var toolchain = Installed(ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0", diskBytes: 123456789L);
        var view = MachineView.Build(new IndexSnapshot { Toolchains = [toolchain] });

        var plan = ToolchainPrunePlanner.Build(view);
        var step = Assert.Single(plan.Steps);

        Assert.False(plan.IsEmpty);
        Assert.Equal("node", step.Tool);
        Assert.Equal("20.11.0", step.Version);
        Assert.Equal("fnm", step.Manager);
        Assert.Equal(toolchain.Path, step.Path);
        Assert.Equal(123456789L, step.DiskBytes);
        Assert.False(step.Manual);
        Assert.Equal("fnm", step.FileName);
        Assert.Equal(["uninstall", "20.11.0"], step.Arguments);
        Assert.Null(step.Hint);
        Assert.Empty(step.AffectedProjects);
        Assert.Empty(plan.Refused);
        Assert.Equal("fnm", step.Reinstall.FileName);
        Assert.Equal(["install", "20.11.0"], step.Reinstall.Arguments);
        Assert.Contains("Reinstall with: fnm install 20.11.0", step.Rollback);
        Assert.Equal(plan.Plan, ToolchainPrunePlanner.Build(view).Plan);
    }

    [Fact]
    public void StaleOrUnhealthyToolchainsAreNotPlanned()
    {
        var snapshot = new IndexSnapshot
        {
            Toolchains =
            [
                Installed(ToolKind.Node, "18.0.0", "fnm", health: ToolchainHealth.MissingBinary),
                Installed(ToolKind.Node, "20.0.0", "fnm", stale: true)
            ]
        };

        var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot));

        Assert.True(plan.IsEmpty);
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Refused);
        Assert.Equal("Nothing to prune", plan.Title);
    }

    [Fact]
    public void GlobalDefaultIsRefusedEvenWithAForcedProjectOverride()
    {
        var toolchain = Installed(ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0", globalDefault: true);
        var app = Project("app", Node("20.11.0"));
        var view = MachineView.Build(new IndexSnapshot { Projects = [app], Toolchains = [toolchain] });

        var normal = ToolchainPrunePlanner.Build(view);
        Assert.Empty(normal.Steps);
        var refusal = Assert.Single(normal.Refused);
        Assert.Equal("global default", refusal.Reason);
        Assert.Equal(["app"], refusal.AffectedProjects);

        var forced = ToolchainPrunePlanner.Build(view, ["app"]);
        Assert.Empty(forced.Steps);
        var forcedRefusal = Assert.Single(forced.Refused);
        Assert.Equal("global default", forcedRefusal.Reason);
        Assert.Equal(["app"], forcedRefusal.AffectedProjects);
    }

    [Fact]
    public void ReferencedToolchainIsRefusedUntilEveryAffectedProjectIsExplicitlyForced()
    {
        var toolchain = Installed(ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0");
        var app = Project("app", Node("20.11.0"));
        var api = Project("api", Node(">=20 <22"));
        var view = MachineView.Build(new IndexSnapshot { Projects = [app, api], Toolchains = [toolchain] });

        var plan = ToolchainPrunePlanner.Build(view);
        Assert.Empty(plan.Steps);
        var refusal = Assert.Single(plan.Refused);
        Assert.Equal("referenced by active project", refusal.Reason);
        Assert.Equal(["api", "app"], refusal.AffectedProjects);

        var partial = ToolchainPrunePlanner.Build(view, ["app"]);
        Assert.Empty(partial.Steps);
        var partialRefusal = Assert.Single(partial.Refused);
        Assert.Equal("referenced by active project", partialRefusal.Reason);
        Assert.Equal(["api", "app"], partialRefusal.AffectedProjects);

        var forced = ToolchainPrunePlanner.Build(view, ["app", "api"]);
        var step = Assert.Single(forced.Steps);
        Assert.Equal(["api", "app"], step.AffectedProjects);
        Assert.NotEqual(plan.Plan, forced.Plan);
        Assert.Empty(forced.Refused);
    }

    [Fact]
    public void IgnoredProjectDoesNotBlockPruning()
    {
        var toolchain = Installed(ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0");
        var ignored = Project("old", Node("20.11.0"));
        ignored.State = ProjectState.Ignored;
        var view = MachineView.Build(new IndexSnapshot { Projects = [ignored], Toolchains = [toolchain] });

        var step = Assert.Single(ToolchainPrunePlanner.Build(view).Steps);
        Assert.Empty(step.AffectedProjects);
    }

    [Fact]
    public void DocumentedManagersUseTheirNonInteractiveUninstallCommands()
    {
        var cases = new (ToolKind Tool, string Version, string Manager, string Path, string File, string[] Arguments)[]
        {
            (ToolKind.Node, "20.11.0", "fnm", "/fnm/node/20.11.0", "fnm", ["uninstall", "20.11.0"]),
            (ToolKind.Node, "20.11.0", "mise", "/mise/installs/node/20.11.0", "mise", ["uninstall", "node@20.11.0"]),
            (ToolKind.Jdk, "21.0.2", "mise", "/mise/installs/java/21.0.2", "mise", ["uninstall", "java@21.0.2"]),
            (ToolKind.Node, "20.11.0", "asdf", "/asdf/installs/nodejs/20.11.0", "asdf", ["uninstall", "nodejs", "20.11.0"]),
            (ToolKind.Rustc, "1.80.0", "rustup", "/rustup/toolchains/stable-x86_64-unknown-linux-gnu", "rustup",
                ["toolchain", "uninstall", "stable-x86_64-unknown-linux-gnu"]),
            (ToolKind.Python, "3.12.4", "pyenv", "/pyenv/versions/3.12.4", "pyenv", ["uninstall", "-f", "3.12.4"]),
            (ToolKind.Ruby, "3.2.0", "rbenv", "/rbenv/versions/3.2.0", "rbenv", ["uninstall", "--force", "3.2.0"]),
            (ToolKind.Deno, "1.0.0", "dvm", "/dvm/versions/1.0.0", "dvm", ["uninstall", "1.0.0"]),
            (ToolKind.Terraform, "1.2.3", "tfenv", "/tfenv/versions/1.2.3", "tfenv", ["uninstall", "1.2.3"]),
            (ToolKind.Julia, "1.11.0", "juliaup", "/juliaup/1.11.0", "juliaup", ["remove", "1.11.0"])
        };

        foreach (var item in cases)
        {
            var snapshot = new IndexSnapshot
            {
                Toolchains = [Installed(item.Tool, item.Version, item.Manager, item.Path)]
            };
            var step = Assert.Single(ToolchainPrunePlanner.Build(MachineView.Build(snapshot)).Steps);

            Assert.False(step.Manual, $"{item.Manager} should be runnable");
            Assert.Equal(item.File, step.FileName);
            Assert.Equal(item.Arguments, step.Arguments);
            Assert.Null(step.Hint);
            Assert.False(string.IsNullOrWhiteSpace(step.Rollback));
        }
    }

    [Fact]
    public void ManagersWithoutADocumentedVersionScopedUninstallAreManualWithTheirDocumentedHint()
    {
        var cases = new (ToolKind Tool, string Version, string Manager, string ExpectedHint, string? RawVersion)[]
        {
            (ToolKind.Node, "20.11.0", "volta", "volta uninstall node", null),
            (ToolKind.Node, "20.11.0", "nvm", "nvm uninstall 20.11.0", null),
            (ToolKind.Node, "20.11.0", "nvm-windows", "nvm uninstall 20.11.0", null),
            (ToolKind.Jdk, "21.0.2", "sdkman", "sdk uninstall java 21.0.2-tem", "21.0.2-tem"),
            (ToolKind.Python, "3.12.4", "uv", "uv python uninstall 3.12.4", null),
            (ToolKind.Pnpm, "10.0.0", "corepack", "No documented per-version uninstall command", null),
            (ToolKind.Node, "20.11.0", "system", "No documented per-version uninstall command", null)
        };

        foreach (var item in cases)
        {
            var toolchain = Installed(item.Tool, item.Version, item.Manager, rawVersion: item.RawVersion);
            var snapshot = new IndexSnapshot { Toolchains = [toolchain] };
            var step = Assert.Single(ToolchainPrunePlanner.Build(MachineView.Build(snapshot)).Steps);

            Assert.True(step.Manual, $"{item.Manager} should be manual");
            Assert.Null(step.FileName);
            Assert.Empty(step.Arguments);
            Assert.NotNull(step.Hint);
            Assert.Contains(item.ExpectedHint, step.Hint);
            Assert.False(string.IsNullOrWhiteSpace(step.Rollback));
        }
    }

    [Fact]
    public void ReinstallCommandIsRecordedOnlyWhereKnown()
    {
        var uv = Assert.Single(ToolchainPrunePlanner.Build(MachineView.Build(new IndexSnapshot
        {
            Toolchains = [Installed(ToolKind.Python, "3.12.4", "uv")]
        })).Steps);
        Assert.Equal("uv", uv.Reinstall.FileName);
        Assert.Equal(["python", "install", "3.12.4"], uv.Reinstall.Arguments);
        Assert.Contains("Reinstall with: uv python install 3.12.4", uv.Rollback);

        var system = Assert.Single(ToolchainPrunePlanner.Build(MachineView.Build(new IndexSnapshot
        {
            Toolchains = [Installed(ToolKind.Node, "20.11.0", "system")]
        })).Steps);
        Assert.False(system.Reinstall.Runnable);
        Assert.Contains("No documented reinstall command", system.Reinstall.Instruction);
        Assert.Contains("No documented reinstall command", system.Rollback);

        var sdkman = Assert.Single(ToolchainPrunePlanner.Build(MachineView.Build(new IndexSnapshot
        {
            Toolchains = [Installed(ToolKind.Jdk, "21.0.2", "sdkman", rawVersion: "21.0.2-tem")]
        })).Steps);
        Assert.False(sdkman.Reinstall.Runnable);
        Assert.StartsWith("sdk install java 21.0.2-tem", sdkman.Reinstall.Instruction);
    }

    [Fact]
    public void ChangedOrMissingPlanTokenIsRejectedBeforeAuditOrExecution()
    {
        var root = TempRoot();
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            store.Save(new IndexSnapshot
            {
                Toolchains = [Installed(ToolKind.Python, "3.12.4", "uv", "/uv/python/3.12.4")]
            });

            var result = ToolchainPruneExecution.Apply(store, null, confirmed: true, "stale-token");

            Assert.False(result.Succeeded);
            Assert.Contains("changed", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(result.Items);
            Assert.Empty(store.ReadAudit());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManualStepIsAuditedWithItsRollbackNoteAndNeverExecuted()
    {
        var root = TempRoot();
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            var snapshot = new IndexSnapshot
            {
                Toolchains = [Installed(ToolKind.Python, "3.12.4", "uv", "/uv/python/3.12.4")]
            };
            store.Save(snapshot);
            var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot));
            var step = Assert.Single(plan.Steps);
            Assert.True(step.Manual);

            var result = ToolchainPruneExecution.Apply(store, null, confirmed: true, plan.Plan);

            Assert.True(result.Succeeded);
            var item = Assert.Single(result.Items);
            Assert.Equal("manual", item.Outcome);
            Assert.Contains("uv python uninstall 3.12.4", item.Message);
            var audit = Assert.Single(store.ReadAudit());
            Assert.Equal("prune-toolchain", audit.Action);
            Assert.Equal("manual", audit.Outcome);
            Assert.Contains("uv python uninstall 3.12.4", audit.Detail);
            Assert.Contains("/uv/python/3.12.4", audit.Target);
            Assert.Contains("Reinstall with: uv python install 3.12.4", audit.Rollback);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void EmptyPlanHasAStableTokenAndApplyIsANoOp()
    {
        var emptyView = MachineView.Build(new IndexSnapshot { Toolchains = [] });
        var plan = ToolchainPrunePlanner.Build(emptyView);

        Assert.True(plan.IsEmpty);
        Assert.Equal("Nothing to prune", plan.Title);
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Refused);
        Assert.Equal(plan.Plan, ToolchainPrunePlanner.Build(emptyView).Plan);
        Assert.NotEqual(plan.Plan, ToolchainPrunePlanner.Build(MachineView.Build(new IndexSnapshot
        {
            Toolchains = [Installed(ToolKind.Node, "20.11.0", "fnm")]
        })).Plan);

        var root = TempRoot();
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            store.Save(new IndexSnapshot { Toolchains = [] });

            var wrongToken = ToolchainPruneExecution.Apply(store, null, confirmed: true, "not-the-empty-plan-token");
            Assert.False(wrongToken.Succeeded);
            Assert.Contains("changed", wrongToken.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(store.ReadAudit());

            var result = ToolchainPruneExecution.Apply(store, null, confirmed: true, plan.Plan);
            Assert.True(result.Succeeded);
            Assert.Empty(result.Items);
            Assert.Null(result.Error);
            Assert.Empty(store.ReadAudit());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
