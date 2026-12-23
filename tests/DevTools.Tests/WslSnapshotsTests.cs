using System.Text;
using System.Text.Json;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Store;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class WslSnapshotsTests
{
    [Fact]
    public void ListsDistributionsAsUnicodeWithoutStartingThem()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "Debian\r\n开发\r\n" } };
        var (names, error) = new WslSnapshots(runner).List();
        Assert.Null(error);
        Assert.Collection(names, name => Assert.Equal("Debian", name), name => Assert.Equal("开发", name));
        Assert.Equal(Encoding.Unicode, runner.Encoding);
    }

    [Fact]
    public void LoadsOnlyAnIndexMatchingTheSelectedDistribution()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "{\"environmentName\":\"WSL: Debian\",\"projects\":[],\"toolchains\":[]}" } };
        var service = new WslSnapshots(runner);
        Assert.NotNull(service.Load("Debian").Snapshot);
        Assert.Null(service.Load("Other").Snapshot);
        Assert.Equal("Other", runner.Arguments![1]);
    }

    [Fact]
    public void EnvironmentPassesProjectPathAsAnArgumentRatherThanShellCode()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "export X=1" } };
        var (script, error) = new WslSnapshots(runner).Environment("Debian", "/home/user/project $(touch unsafe)");
        Assert.Null(error);
        Assert.Equal("export X=1", script);
        Assert.Contains("/home/user/project $(touch unsafe)", runner.Arguments!);
        Assert.DoesNotContain("touch unsafe", runner.Arguments![5]);
    }

    [Fact]
    public void CleanupUsesTheSelectedTargetsReviewedToken()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0,
            StdOut = "{\"targets\":[{\"path\":\"/project/node_modules\",\"sizeBytes\":7,\"plan\":\"ABC\",\"available\":true}]}" } };
        var service = new WslSnapshots(runner);
        var (targets, error) = service.CleanupPlan("Debian", "/project");
        Assert.Null(error);
        var target = Assert.Single(targets);
        Assert.Equal(7, target.SizeBytes);
        var applying = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "{\"succeeded\":true,\"items\":[{}]}" } };
        var result = new WslSnapshots(applying).Cleanup("Debian", "/project", target);
        Assert.True(result.Succeeded);
        Assert.Contains("--artifact", applying.Arguments!);
        Assert.Contains("node_modules", applying.Arguments!);
        Assert.Contains("ABC", applying.Arguments!);
        Assert.Contains("--json", applying.Arguments!);
    }

    [Fact]
    public void WslScanUsesConfiguredRootsAndPassesMeasurementOption()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "{}" } };
        var result = new WslSnapshots(runner).Scan("Debian", measure: true);
        Assert.True(result.Succeeded);
        Assert.Contains("scan", runner.Arguments!);
        Assert.Contains("--measure", runner.Arguments!);
        Assert.Contains("--json", runner.Arguments!);
    }

    [Fact]
    public void VerificationReturnsTheVersionProbeResult()
    {
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "Verified jdk 21.0.3" } };
        var result = new WslSnapshots(runner).Verify("Debian", "/jdk");
        Assert.True(result.Succeeded);
        Assert.Equal("Verified jdk 21.0.3", result.Message);
    }

    [Fact]
    public void WslInstallUsesTheReviewedSingleOptionToken()
    {
        var original = new PlannedStep { Tool = "node", Version = "20", FileName = "fnm",
            Arguments = ["install", "20"], RequiresNetwork = true, Projects = ["example"] };
        var runner = new FakeRunner { Result = new ProcessResult { ExitCode = 0,
            StdOut = JsonSerializer.Serialize(new InstallPlan { Steps = [original] }) } };
        var service = new WslSnapshots(runner);
        var plan = service.InstallationPlan("Debian").Plan;
        var step = Assert.Single(Assert.IsType<InstallPlan>(plan).Steps);
        Assert.Equal(original.Plan, step.Plan);
        var applying = new FakeRunner { Result = new ProcessResult { ExitCode = 0, StdOut = "{\"succeeded\":true,\"items\":[{}]}" } };
        Assert.True(new WslSnapshots(applying).Install("Debian", step).Succeeded);
        Assert.Contains(original.Plan, applying.Arguments!);
        Assert.Contains("--yes", applying.Arguments!);
    }

    [Fact]
    public void WslMigrationDisplaysChangesAndAppliesReviewedToken()
    {
        var options = new MigrationOptions { Tool = ToolKind.Node, Target = "24", IncludeRanges = true };
        var planningRunner = new FakeRunner { Result = new ProcessResult { ExitCode = 0,
            StdOut = "{\"plan\":\"TOKEN\",\"edits\":[{\"project\":\"app\",\"path\":\"/app/.nvmrc\",\"change\":\"20 to 24\",\"before\":\"20\\n\",\"after\":\"24\\n\"}],\"skipped\":[]}" } };
        var plan = new WslSnapshots(planningRunner).MigrationPlan("Debian", options).Plan;
        var edit = Assert.Single(Assert.IsType<CliMigrationPlan>(plan).Edits);
        Assert.Equal("20\n", edit.Before);
        Assert.Equal("24\n", edit.After);
        var applyingRunner = new FakeRunner { Result = new ProcessResult { ExitCode = 0,
            StdOut = "{\"succeeded\":true,\"items\":[{}],\"backupDirectory\":\"/backups/id\"}" } };
        var result = new WslSnapshots(applyingRunner).Migrate("Debian", options, plan.Plan);
        Assert.True(result.Succeeded);
        Assert.Contains("/backups/id", result.Message);
        Assert.Contains("TOKEN", applyingRunner.Arguments!);
        Assert.Contains("--include-ranges", applyingRunner.Arguments!);
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public ProcessResult Result { get; init; } = new();
        public Encoding? Encoding { get; private set; }
        public IReadOnlyList<string>? Arguments { get; private set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, Encoding? outputEncoding = null,
            CancellationToken cancellationToken = default)
        {
            Encoding = outputEncoding;
            Arguments = arguments;
            return Result;
        }
    }
}

/// <summary>
/// Joins the producer and the reader of the CLI's JSON: <see cref="WslSnapshots"/> builds the
/// command, the real CLI runs it in-process against a temporary index, and the reader parses
/// exactly what the CLI printed.
/// </summary>
[Collection("Console output")]
public sealed class CliRoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-roundtrip-tests", Guid.NewGuid().ToString("n"));
    private readonly string _projectPath;
    private readonly InProcessCli _cli;

    public CliRoundTripTests()
    {
        _projectPath = Path.Combine(_root, "api");
        Directory.CreateDirectory(Path.Combine(_projectPath, "node_modules"));
        File.WriteAllText(Path.Combine(_projectPath, "node_modules", "index.js"), "x");
        File.WriteAllText(Path.Combine(_projectPath, ".nvmrc"), "18.20.2\n");
        var store = new SqliteStore(Path.Combine(_root, "store"));
        store.Save(new IndexSnapshot
        {
            Projects =
            [
                new ProjectRecord
                {
                    Key = _projectPath, Path = _projectPath, Name = "api", State = ProjectState.Active,
                    Requirements = [Requirement.Pinned(ToolKind.Node, "18.20.2", Provenance.FileOf(".nvmrc", 1))]
                }
            ]
        });
        _cli = new InProcessCli(store.Root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void CleanupPlanWrittenByTheCliIsReadByTheWslReader()
    {
        var (targets, error) = new WslSnapshots(_cli).CleanupPlan("Debian", _projectPath);

        Assert.Null(error);
        var target = Assert.Single(targets);
        Assert.Equal("api", target.Project);
        Assert.Equal(Path.Combine(_projectPath, "node_modules"), target.Path);
        Assert.Equal(1, target.SizeBytes);
        Assert.True(target.Available);
        Assert.Matches("^[0-9A-Fa-f]{16}$", target.Plan);
    }

    [Fact]
    public void RefusedCleanupCarriesTheCliErrorAndKeepsTheDirectory()
    {
        var target = new CliCleanupTarget("api", _projectPath + "/node_modules", null, "0000000000000000", true);

        var (succeeded, message) = new WslSnapshots(_cli).Cleanup("Debian", _projectPath, target);

        Assert.False(succeeded);
        Assert.Equal(2, _cli.LastExit);
        Assert.Contains("missing or has changed", message);
        Assert.True(Directory.Exists(Path.Combine(_projectPath, "node_modules")));
    }

    [Fact]
    public void MigrationPlanAndApplyRoundTripThroughTheCli()
    {
        var service = new WslSnapshots(_cli);
        var options = new MigrationOptions { Tool = ToolKind.Node, Target = "24" };

        var (plan, error) = service.MigrationPlan("Debian", options);
        Assert.Null(error);
        var edit = Assert.Single(plan!.Edits);
        Assert.Equal("api", edit.Project);
        Assert.Equal(Path.Combine(_projectPath, ".nvmrc"), edit.Path);
        Assert.Equal("18.20.2\n", edit.Before);
        Assert.Equal("24\n", edit.After);

        var (succeeded, message) = service.Migrate("Debian", options, plan.Plan);
        Assert.True(succeeded, message);
        Assert.Equal(0, _cli.LastExit);
        Assert.StartsWith("Updated 1 WSL files", message, StringComparison.Ordinal);
        Assert.Contains("Backups: ", message);
        Assert.Equal("24\n", File.ReadAllText(Path.Combine(_projectPath, ".nvmrc")));
    }

    [Fact]
    public void RefusedMigrationCarriesTheCliErrorAndChangesNothing()
    {
        var options = new MigrationOptions { Tool = ToolKind.Node, Target = "24" };

        var (succeeded, message) = new WslSnapshots(_cli).Migrate("Debian", options, "0000000000000000");

        Assert.False(succeeded);
        Assert.Equal(2, _cli.LastExit);
        Assert.Contains("missing or has changed", message);
        Assert.Equal("18.20.2\n", File.ReadAllText(Path.Combine(_projectPath, ".nvmrc")));
    }

    [Fact]
    public void InstallPlanRoundTripsAndAnApplyPrintsOnlyJson()
    {
        var service = new WslSnapshots(_cli);
        var (plan, error) = service.InstallationPlan("Debian");
        Assert.Null(error);
        Assert.NotNull(plan);

        var stale = new PlannedStep { Tool = "node", Version = "18.20.2", FileName = "fnm", Arguments = ["install", "18.20.2"] };
        var (succeeded, message) = service.Install("Debian", stale);

        Assert.False(succeeded);
        Assert.Equal(2, _cli.LastExit);
        Assert.Contains("missing or has changed", message);
        var applied = CliJson.Read<CliApplied<JsonElement>>(_cli.LastOutput);
        Assert.NotNull(applied);
        Assert.True(applied.Refused);
    }

    [Theory]
    [InlineData("migrate")]
    [InlineData("pin")]
    [InlineData("default")]
    [InlineData("sync", "missing.lock")]
    [InlineData("undo")]
    public void ArgumentErrorsOfAReviewedCommandAreJsonRefusals(params string[] command)
    {
        var (exit, output) = _cli.Invoke([.. command, "--json"]);

        Assert.Equal(2, exit);
        var refusal = CliJson.Read<CliApplied<JsonElement>>(output);
        Assert.NotNull(refusal);
        Assert.True(refusal.Refused);
        Assert.False(string.IsNullOrWhiteSpace(refusal.Error));
    }

    private sealed class InProcessCli(string home) : IProcessRunner
    {
        public int LastExit { get; private set; }

        public string LastOutput { get; private set; } = "";

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, Encoding? outputEncoding = null,
            CancellationToken cancellationToken = default)
        {
            // --distribution D --exec /bin/sh -c SCRIPT devtools SECONDS, then the CLI arguments.
            Assert.Equal("wsl.exe", fileName);
            Assert.Equal("devtools", arguments[6]);
            var (exit, output) = Invoke([.. arguments.Skip(8)]);
            return new ProcessResult { ExitCode = exit, StdOut = output };
        }

        public (int Exit, string Output) Invoke(string[] arguments)
        {
            var originalOut = Console.Out;
            var originalError = Console.Error;
            var previousHome = Environment.GetEnvironmentVariable("DEVTOOLS_HOME");
            var output = new StringWriter();
            Console.SetOut(output);
            Console.SetError(TextWriter.Null);
            Environment.SetEnvironmentVariable("DEVTOOLS_HOME", home);
            try
            {
                LastExit = Program.Main(arguments).GetAwaiter().GetResult();
                LastOutput = output.ToString();
                return (LastExit, LastOutput);
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalError);
                Environment.SetEnvironmentVariable("DEVTOOLS_HOME", previousHome);
            }
        }
    }
}
