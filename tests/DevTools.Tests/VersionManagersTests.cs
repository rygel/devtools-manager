using System.Text;
using System.Text.Json;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

/// <summary>The version-manager Provider module: every verb of one manager agrees with the others.</summary>
public sealed class VersionManagersTests
{
    public static TheoryData<ToolKind, string> InstallableToolManagers()
    {
        var data = new TheoryData<ToolKind, string>();
        foreach (var (tool, managers) in InstallPlanner.Managers)
        {
            foreach (var manager in managers)
            {
                if (VersionManagers.Find(manager) is { Install: not null } found && found.Handles(tool))
                    data.Add(tool, manager);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InstallableToolManagers))]
    public void ReinstallRunsTheSameCommandAsInstallAndAnUninstallCanBeTakenBack(ToolKind tool, string manager)
    {
        var version = tool == ToolKind.Jdk ? "21.0.2-tem" : "1.2.3";
        var install = VersionManagers.Install(manager, tool, version)!;
        // The path stands in for rustup's toolchain directory name, which is the installed version.
        var installed = new Toolchain { Tool = tool, Version = version, RawVersion = version, Manager = manager, Path = version };

        var reinstall = VersionManagers.Reinstall(installed);
        var uninstall = VersionManagers.Uninstall(installed);

        Assert.Equal(install.CommandLine, reinstall.CommandLine);
        Assert.Equal(install.Runnable, reinstall.Runnable);
        Assert.False(string.IsNullOrWhiteSpace(uninstall.Display));
        if (uninstall.Runnable) Assert.True(reinstall.Runnable, $"{manager} can uninstall {tool} but not put it back");
    }

    [Theory]
    [InlineData(ToolKind.Node, true)]
    [InlineData(ToolKind.Jdk, true)]
    [InlineData(ToolKind.Python, true)]
    [InlineData(ToolKind.Scala, false)]
    [InlineData(ToolKind.Cmake, false)]
    [InlineData(ToolKind.Bun, false)]
    [InlineData(ToolKind.Go, false)]
    [InlineData(ToolKind.DotNetSdk, false)]
    public void InstallableMeansAPreferredManagerDocumentsAnInstallCommand(ToolKind tool, bool installable) =>
        Assert.Equal(installable, VersionManagers.IsInstallable(tool));

    [Fact]
    public void MiseInstallsTheJdkUnderItsMiseNameJava()
    {
        var step = InstallPlanner.BuildStep(new MissingToolchain { Tool = ToolKind.Jdk, SuggestedVersion = "21" }, "mise");

        Assert.Equal("mise", step.FileName);
        Assert.Equal(["install", "java@21"], step.Arguments);
        var reverse = Assert.Single(step.Reverse);
        Assert.Equal(["uninstall", "java@21"], reverse.Arguments);
    }

    [Fact]
    public void ShellFunctionManagersKeepTheirArgvButAreNeverRunnable()
    {
        var nvm = VersionManagers.Install("nvm", ToolKind.Node, "20.11.0")!;

        Assert.False(nvm.Runnable);
        Assert.Equal("nvm install 20.11.0", nvm.CommandLine);
        Assert.StartsWith("nvm install 20.11.0   (", nvm.Instruction);
    }

    [Fact]
    public void PluginTemplatesExtendUpdateUninstallReinstallAndDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var plugins = Path.Combine(root, "plugins");
            Directory.CreateDirectory(plugins);
            File.WriteAllText(Path.Combine(plugins, "mytool.toml"), string.Join("\n",
                "schema = 1",
                "id = \"mytool-julia\"",
                "tool = \"julia\"",
                "manager = \"mytool\"",
                $"roots = [{JsonSerializer.Serialize(Path.Combine(root, "versions"))}]",
                "dirname_pattern = '^(?<version>[0-9]+(?:\\.[0-9]+)+)$'",
                "install = [\"mytool\", \"add\", \"{version}\"]",
                "update = [\"mytool\", \"update\", \"{version}\"]",
                "uninstall = [\"mytool\", \"remove\", \"{version}\"]",
                "default = [\"mytool\", \"default\", \"{version}\"]"));
            var catalog = PluginCatalog.Load(plugins);
            var installed = new Toolchain { Tool = ToolKind.Julia, Version = "1.10.4", Manager = "mytool", Path = "/x", Health = ToolchainHealth.Ok };

            Assert.Equal("mytool update 1.10.4", Assert.Single(VersionManagers.Update(installed, catalog)).CommandLine);
            Assert.Equal("mytool remove 1.10.4", VersionManagers.Uninstall(installed, catalog).CommandLine);
            Assert.Equal("mytool add 1.10.4", VersionManagers.Reinstall(installed, catalog).CommandLine);
            var setDefault = GlobalDefaultPlanner.Plan(installed, catalog);
            Assert.True(setDefault.Runnable);
            Assert.Equal("mytool default 1.10.4", setDefault.Display);
            Assert.False(VersionManagers.Uninstall(installed).Runnable);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void GlobalDefaultRecordsThePreviousDefaultSoUndoCanRestoreIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(Path.Combine(root, "store"));
            store.Save(new IndexSnapshot { Toolchains = [Fnm("20.11.0", isDefault: true), Fnm("22.1.0")] });
            var plan = GlobalDefaultPlanner.Plan(Fnm("22.1.0"));
            var runner = new RecordingRunner();
            var ports = new ActionPorts { Runner = runner };

            var run = GlobalDefaultExecution.Apply(store, ToolKind.Node, "/fnm/node/22.1.0", confirmed: true, plan.Token, ports);

            Assert.True(run.Succeeded, run.Error);
            Assert.Equal("fnm default 22.1.0", Assert.Single(runner.Calls));
            var undo = Assert.Single(UndoPlanner.Plan(store, run.PlanId).Steps);
            Assert.Equal((UndoStepKind.RunCommand, "fnm"), (undo.Kind, undo.FileName));
            Assert.Equal(["default", "20.11.0"], undo.Arguments);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static Toolchain Fnm(string version, bool isDefault = false) => new()
    {
        Tool = ToolKind.Node,
        Version = version,
        RawVersion = version,
        Manager = "fnm",
        Path = "/fnm/node/" + version,
        Health = ToolchainHealth.Ok,
        IsGlobalDefault = isDefault
    };

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(fileName + " " + string.Join(' ', arguments));
            return new ProcessResult { ExitCode = 0 };
        }
    }
}

[Collection("Console output")]
public sealed class DefaultCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-default-command-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteStore _store;

    public DefaultCommandTests()
    {
        _store = new SqliteStore(Path.Combine(_root, "store"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void DryRunShowsTheManagerCommandAndItsPlanTokenWithoutRunningIt()
    {
        _store.Save(new IndexSnapshot { Toolchains = [Toolchain("fnm", "20.11.0", "/fnm/node/20.11.0")] });

        var (exit, output) = Run("default", "--tool", "node", "--version", "20.11.0", "--json");

        Assert.Equal(0, exit);
        using var json = JsonDocument.Parse(output);
        Assert.True(json.RootElement.GetProperty("runnable").GetBoolean());
        Assert.Equal("fnm default 20.11.0", json.RootElement.GetProperty("command").GetString());
        Assert.Equal(GlobalDefaultPlanner.Plan(Toolchain("fnm", "20.11.0", "/fnm/node/20.11.0")).Token,
            json.RootElement.GetProperty("plan").GetString());
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void ManualManagerPrintsTheManualRouteAndNoToken()
    {
        _store.Save(new IndexSnapshot { Toolchains = [Toolchain("nvm", "20.11.0", "/nvm/v20.11.0")] });

        var (exit, output) = Run("default", "--tool", "node", "--version", "20.11.0", "--json");

        Assert.Equal(0, exit);
        using var json = JsonDocument.Parse(output);
        Assert.False(json.RootElement.GetProperty("runnable").GetBoolean());
        Assert.Contains("nvm alias default 20.11.0", json.RootElement.GetProperty("manual").GetString());
        Assert.False(json.RootElement.TryGetProperty("plan", out _));
    }

    [Fact]
    public void AmbiguousOrMissingToolchainIsRefusedAndApplyNeedsTheReviewedToken()
    {
        _store.Save(new IndexSnapshot
        {
            Toolchains = [Toolchain("fnm", "20.11.0", "/fnm/node/20.11.0"), Toolchain("volta", "20.11.0", "/volta/node/20.11.0")]
        });

        var ambiguous = Run("default", "--tool", "node", "--version", "20.11.0");
        Assert.Equal(2, ambiguous.Exit);
        Assert.Contains("choose one with --path", ambiguous.Output);

        var missing = Run("default", "--tool", "node", "--version", "18.0.0");
        Assert.Equal(2, missing.Exit);
        Assert.Contains("No indexed node 18.0.0", missing.Output);

        var noToken = Run("default", "--tool", "node", "--version", "20.11.0", "--path", "/fnm/node/20.11.0", "--apply", "--yes");
        Assert.Equal(2, noToken.Exit);
        var wrongToken = Run("default", "--tool", "node", "--version", "20.11.0", "--path", "/fnm/node/20.11.0",
            "--apply", "--yes", "--plan", "0000000000000000");
        Assert.Equal(2, wrongToken.Exit);
        Assert.Contains("changed", wrongToken.Output);
        Assert.Empty(_store.ReadAudit());
    }

    private static Toolchain Toolchain(string manager, string version, string path) => new()
    {
        Tool = ToolKind.Node,
        Version = version,
        RawVersion = version,
        Manager = manager,
        Path = path,
        Health = ToolchainHealth.Ok
    };

    private (int Exit, string Output) Run(params string[] arguments)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var previousHome = Environment.GetEnvironmentVariable("DEVTOOLS_HOME");
        var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        Environment.SetEnvironmentVariable("DEVTOOLS_HOME", _store.Root);
        try
        {
            return (Program.Main(arguments).GetAwaiter().GetResult(), output.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("DEVTOOLS_HOME", previousHome);
        }
    }
}
