using System.Text.Json;
using System.Text.RegularExpressions;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class SyncLockfileTests
{
    private static string LockJson(object? toolchains, params object[] projects) =>
        JsonSerializer.Serialize(new { schema = 1, toolchains, projects });

    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));

    private static Toolchain Installed(ToolKind tool, string version, string manager) => new()
    {
        Tool = tool,
        Version = version,
        Path = $"/machines/{manager}/{tool}/{version}",
        Manager = manager,
        Health = ToolchainHealth.Ok
    };

    private static Requirement Pin(ToolKind tool, string version, string file = ".nvmrc") =>
        Requirement.Pinned(tool, version, Provenance.FileOf(file, 1));

    [Fact]
    public void ParsesCurrentExportShapeIncludingLtsDisplayConstraints()
    {
        var lockfile = LockfileReader.Parse("""
            {
              "schema": 1,
              "generatedAt": "2026-12-16T10:00:00+00:00",
              "toolchains": { "node": "20.11.0", "dotnet": "8.0.100" },
              "projects": [
                {
                  "name": "api",
                  "path": "/code/api",
                  "requires": { "node": "20.11.0", "python": ">= 3.12 < 3.13", "deno": "any LTS" }
                }
              ]
            }
            """);

        Assert.Equal(1, lockfile.Schema);
        Assert.Equal("20.11.0", lockfile.Toolchains[ToolKind.Node]);
        Assert.Equal("8.0.100", lockfile.Toolchains[ToolKind.DotNetSdk]);
        var project = Assert.Single(lockfile.Projects);
        Assert.Equal("api", project.Name);
        Assert.Equal("/code/api", project.Path);
        Assert.Equal("20.11.0", project.Requires[ToolKind.Node]);
        Assert.Equal(">= 3.12 < 3.13", project.Requires[ToolKind.Python]);
        Assert.Equal("any LTS", project.Requires[ToolKind.Deno]);
    }

    [Fact]
    public void ToleratesMissingSchemaAndNullToolchainsFromCurrentExporter()
    {
        var lockfile = LockfileReader.Parse("""{ "toolchains": null, "projects": [] }""");

        Assert.Equal(1, lockfile.Schema);
        Assert.Empty(lockfile.Toolchains);
        Assert.Empty(lockfile.Projects);
    }

    [Theory]
    [InlineData("{", "not valid JSON")]
    [InlineData("[]", "JSON object")]
    [InlineData("{\"schema\":2}", "unsupported lockfile schema 2")]
    [InlineData("{\"schema\":0}", "unsupported lockfile schema 0")]
    [InlineData("{\"schema\":\"1\"}", "must be an integer")]
    [InlineData("{\"generatedAt\":\"yesterday\"}", "generatedAt")]
    [InlineData("{\"toolchains\":[]}", "toolchains")]
    [InlineData("{\"toolchains\":{\"node\":\"not-a-version\"}}", "invalid version")]
    [InlineData("{\"toolchains\":{\"wut\":\"1.0.0\"}}", "unknown tool")]
    [InlineData("{\"toolchains\":{\"node\":1}}", "version string")]
    [InlineData("{\"toolchains\":{\"node\":\"20.11.0\",\"Node\":\"20.11.0\"}}", "more than once")]
    [InlineData("{\"projects\":{}}", "projects")]
    [InlineData("{\"projects\":[{\"requires\":{}}]}", "name or path")]
    [InlineData("{\"projects\":[{\"name\":\"api\",\"requires\":{\"node\":\"not-a-version\"}}]}", "invalid version")]
    [InlineData("{\"projects\":[{\"name\":\"api\",\"requires\":{\"node\":\"\"}}]}", "must not be empty")]
    public void MalformedOrUnsupportedLockfilesAreRejectedWithClearErrors(string json, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => LockfileReader.Parse(json));
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DriftReportsMissingToolchainVersionMismatchAndUnindexedProject()
    {
        var snapshot = new IndexSnapshot
        {
            Toolchains =
            [
                Installed(ToolKind.Node, "20.11.0", "fnm"),
                Installed(ToolKind.Python, "3.11.9", "pyenv")
            ],
            Projects =
            [
                new ProjectRecord
                {
                    Key = "/code/api",
                    Path = "/code/api",
                    Name = "api",
                    State = ProjectState.Active,
                    Requirements = [Pin(ToolKind.Node, "20.11.0")]
                }
            ]
        };
        var lockfile = LockfileReader.Parse(LockJson(
            new Dictionary<string, string>
            {
                ["node"] = "20.11.0",
                ["python"] = "3.12.4",
                ["go"] = "1.22.0"
            },
            new { name = "api", path = "/code/api", requires = new Dictionary<string, string> { ["node"] = "20.11.0" } },
            new { name = "gone", path = "/code/gone", requires = new Dictionary<string, string> { ["node"] = "20.11.0" } }));

        var plan = SyncPlanner.Build(snapshot, lockfile);

        Assert.True(plan.HasDrift);
        Assert.Contains(plan.Drift, item => item.Kind == SyncDriftKind.ToolchainVersionMismatch &&
                                            item.Tool == ToolKind.Python && item.Expected == "3.12.4" && item.Actual == "3.11.9");
        Assert.Contains(plan.Drift, item => item.Kind == SyncDriftKind.MissingToolchain &&
                                            item.Tool == ToolKind.Go && item.Expected == "1.22.0");
        Assert.Contains(plan.Drift, item => item.Kind == SyncDriftKind.ProjectNotIndexed &&
                                            item.ProjectName == "gone" && item.ProjectPath == "/code/gone");
        Assert.DoesNotContain(plan.Drift, item => item.Tool == ToolKind.Node);
        Assert.Equal(2, plan.InstallSteps.Count);
    }

    [Fact]
    public void ProjectPinDriftIsReportedButOnlyPlannedWhenNativePinFileExists()
    {
        var root = TempRoot();
        try
        {
            var projectPath = Path.Combine(root, "api");
            Directory.CreateDirectory(projectPath);
            var snapshot = new IndexSnapshot
            {
                Projects =
                [
                    new ProjectRecord
                    {
                        Key = projectPath,
                        Path = projectPath,
                        Name = "api",
                        State = ProjectState.Active,
                        Requirements = [Pin(ToolKind.Node, "18.20.0")]
                    }
                ]
            };
            var lockfile = LockfileReader.Parse(LockJson(
                null,
                new { name = "api", path = projectPath, requires = new Dictionary<string, string> { ["node"] = "24" } }));

            var withoutFile = SyncPlanner.Build(snapshot, lockfile);
            var drift = Assert.Single(withoutFile.Drift);
            Assert.Equal(SyncDriftKind.ProjectRequirementMismatch, drift.Kind);
            Assert.Equal("24", drift.Expected);
            Assert.Equal("18.20.0", drift.Actual);
            Assert.Empty(withoutFile.ProjectEdits);
            Assert.Contains(withoutFile.ReportedOnly, note => note.Contains("no existing native pin file", StringComparison.Ordinal));

            var pinPath = Path.Combine(projectPath, ".nvmrc");
            File.WriteAllText(pinPath, "18.20.0\n");
            var withFile = SyncPlanner.Build(snapshot, lockfile);
            var edit = Assert.Single(withFile.ProjectEdits);
            Assert.Equal(ToolKind.Node, edit.Tool);
            Assert.Equal("24", edit.Target);
            Assert.Equal(".nvmrc", edit.RelativePath);
            Assert.Equal("18.20.0\n", edit.Edit.Before);
            Assert.Equal("24\n", edit.Edit.After);
            Assert.NotEqual(withoutFile.Token, withFile.Token);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProjectToolThatIsNoLongerDeclaredIsReportedAndNeverMigrated()
    {
        var root = TempRoot();
        try
        {
            var projectPath = Path.Combine(root, "api");
            Directory.CreateDirectory(projectPath);
            File.WriteAllText(Path.Combine(projectPath, ".python-version"), "3.11.4\n");
            var snapshot = new IndexSnapshot
            {
                Projects = [new ProjectRecord { Key = projectPath, Path = projectPath, Name = "api", State = ProjectState.Active }]
            };
            var lockfile = LockfileReader.Parse(LockJson(
                null,
                new { name = "api", path = projectPath, requires = new Dictionary<string, string> { ["python"] = "3.12.4" } }));

            var plan = SyncPlanner.Build(snapshot, lockfile);

            Assert.Equal(SyncDriftKind.ProjectRequirementMissing, Assert.Single(plan.Drift).Kind);
            Assert.Empty(plan.ProjectEdits);
            Assert.Contains(plan.ReportedOnly, note => note.Contains("is not declared", StringComparison.Ordinal));
            Assert.Equal("3.11.4\n", File.ReadAllText(Path.Combine(projectPath, ".python-version")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManualVersusRunnableStepsFollowInstalledManagers()
    {
        var snapshot = new IndexSnapshot
        {
            Toolchains = [Installed(ToolKind.Node, "18.20.0", "fnm")]
        };
        var lockfile = LockfileReader.Parse(LockJson(new Dictionary<string, string>
        {
            ["node"] = "20.11.0",
            ["dotnet"] = "8.0.100"
        }));

        var plan = SyncPlanner.Build(snapshot, lockfile);

        var node = Assert.Single(plan.InstallSteps, step => step.Tool == "node");
        Assert.False(node.Manual);
        Assert.Equal("fnm", node.FileName);
        Assert.Equal(["install", "20.11.0"], node.Arguments);

        var dotnet = Assert.Single(plan.InstallSteps, step => step.Tool == "dotnet");
        Assert.True(dotnet.Manual);
        Assert.Null(dotnet.FileName);
        Assert.Equal("8.0.100", dotnet.Version);
        Assert.Contains("dotnet-install --version 8.0.100", dotnet.Hint);
    }

    [Fact]
    public void ManualFallbackContainsExactVersionCommands()
    {
        var snapshot = new IndexSnapshot();
        var lockfile = LockfileReader.Parse(LockJson(new Dictionary<string, string>
        {
            ["node"] = "20.11.0",
            ["ruby"] = "3.4.1"
        }));

        var plan = SyncPlanner.Build(MachineView.Build(snapshot), lockfile, (_, _) => "manual");

        Assert.All(plan.InstallSteps, step => Assert.True(step.Manual));
        var node = Assert.Single(plan.InstallSteps, step => step.Tool == "node");
        Assert.Contains("20.11.0", node.Description);
        Assert.Equal("20.11.0", node.Version);
        var ruby = Assert.Single(plan.InstallSteps, step => step.Tool == "ruby");
        Assert.Contains("rbenv install 3.4.1", ruby.Hint);
        Assert.DoesNotContain("<version>", ruby.Hint);
    }

    [Fact]
    public void PlanTokenChangesWhenPinContentChanges()
    {
        var root = TempRoot();
        try
        {
            var projectPath = Path.Combine(root, "api");
            Directory.CreateDirectory(projectPath);
            var snapshot = new IndexSnapshot
            {
                Projects =
                [
                    new ProjectRecord
                    {
                        Key = projectPath,
                        Path = projectPath,
                        Name = "api",
                        State = ProjectState.Active,
                        Requirements = [Pin(ToolKind.Node, "18.20.0")]
                    }
                ]
            };
            var lockfile = LockfileReader.Parse(LockJson(
                null,
                new { name = "api", path = projectPath, requires = new Dictionary<string, string> { ["node"] = "24" } }));

            var pinPath = Path.Combine(projectPath, ".nvmrc");
            File.WriteAllText(pinPath, "18.20.0\n");
            var first = SyncPlanner.Build(snapshot, lockfile);
            Assert.Equal(first.Token, SyncPlanner.Build(snapshot, lockfile).Token);
            File.WriteAllText(pinPath, "18.19.0\n");
            var second = SyncPlanner.Build(snapshot, lockfile);

            Assert.NotEqual(first.Token, second.Token);
            Assert.Matches("^[0-9A-F]{16}$", first.Token);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

[Collection("Console output")]
public sealed class SyncCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "devtools-sync-command-tests", Guid.NewGuid().ToString("n"));
    private readonly string _storeRoot;
    private readonly string _projectPath;
    private readonly SqliteStore _store;

    public SyncCommandTests()
    {
        _storeRoot = Path.Combine(_root, "store");
        _projectPath = Path.Combine(_root, "api");
        Directory.CreateDirectory(_projectPath);
        _store = new SqliteStore(_storeRoot);
    }

    private (int Exit, string Output) Run(params string[] arguments)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var previousHome = Environment.GetEnvironmentVariable("DEVTOOLS_HOME");
        var output = new StringWriter();
        var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        Environment.SetEnvironmentVariable("DEVTOOLS_HOME", _storeRoot);
        try
        {
            var exit = Program.Main(arguments).GetAwaiter().GetResult();
            return (exit, output.ToString() + error.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("DEVTOOLS_HOME", previousHome);
        }
    }

    private static string Token(string output)
    {
        var match = Regex.Match(output, @"--plan ([0-9A-Fa-f]{16})");
        Assert.True(match.Success, "missing plan token in output:\n" + output);
        return match.Groups[1].Value;
    }

    private string WriteLock(object? toolchains, params object[] projects)
    {
        var path = Path.Combine(_root, "devtools.lock");
        File.WriteAllText(path, JsonSerializer.Serialize(new { schema = 1, toolchains, projects }));
        return path;
    }

    private void SaveNodeProject(string pin, string version = "20.11.0")
    {
        var pinPath = Path.Combine(_projectPath, ".nvmrc");
        if (pin is not null) File.WriteAllText(pinPath, pin);
        _store.Save(new IndexSnapshot
        {
            Toolchains =
            [
                new Toolchain
                {
                    Tool = ToolKind.Node, Version = version, Path = $"/machines/fnm/node/{version}",
                    Manager = "fnm", Health = ToolchainHealth.Ok
                }
            ],
            Projects =
            [
                new ProjectRecord
                {
                    Key = _projectPath,
                    Path = _projectPath,
                    Name = "api",
                    State = ProjectState.Active,
                    Requirements = [Requirement.Pinned(ToolKind.Node, version, Provenance.FileOf(".nvmrc", 1))]
                }
            ]
        });
    }

    [Fact]
    public void CheckReturnsZeroWhenLockfileMatchesIndex()
    {
        SaveNodeProject("20.11.0\n");
        var lockPath = WriteLock(
            new Dictionary<string, string> { ["node"] = "20.11.0" },
            new { name = "api", path = _projectPath, requires = new Dictionary<string, string> { ["node"] = "20.11.0" } });

        var result = Run("sync", lockPath, "--check");

        Assert.Equal(0, result.Exit);
        Assert.Contains("no drift", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_store.ReadAudit());
        Assert.False(Directory.Exists(Path.Combine(_storeRoot, "backups")));
    }

    [Fact]
    public void CheckModeReportsDriftWithoutWritingFilesOrAudit()
    {
        SaveNodeProject("18.20.0\n", "18.20.0");
        var pinPath = Path.Combine(_projectPath, ".nvmrc");
        var lockPath = WriteLock(
            new Dictionary<string, string> { ["node"] = "22.0.0", ["go"] = "1.22.0" },
            new { name = "api", path = _projectPath, requires = new Dictionary<string, string> { ["node"] = "24" } },
            new { name = "ghost", path = "/code/ghost", requires = new Dictionary<string, string> { ["node"] = "24" } });

        var result = Run("sync", lockPath, "--check");

        Assert.Equal(1, result.Exit);
        Assert.Contains("version mismatch", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing toolchain", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("project not indexed", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("18.20.0\n", File.ReadAllText(pinPath));
        Assert.Empty(_store.ReadAudit());
        Assert.False(Directory.Exists(Path.Combine(_storeRoot, "backups")));
        Assert.Equal("18.20.0", Assert.Single(_store.Load()!.Projects).Requirements[0].Raw);
    }

    [Fact]
    public void CheckRejectsMalformedAndUnsupportedLockfilesWithExitTwo()
    {
        SaveNodeProject("20.11.0\n");
        var lockPath = Path.Combine(_root, "devtools.lock");

        File.WriteAllText(lockPath, "{");
        var malformed = Run("sync", lockPath, "--check");
        Assert.Equal(2, malformed.Exit);
        Assert.Contains("not valid JSON", malformed.Output, StringComparison.OrdinalIgnoreCase);

        File.WriteAllText(lockPath, """{ "schema": 2, "toolchains": {}, "projects": [] }""");
        var unsupported = Run("sync", lockPath, "--check");
        Assert.Equal(2, unsupported.Exit);
        Assert.Contains("unsupported lockfile schema 2", unsupported.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void DryRunAndBadTokensRefuseWithoutWrites()
    {
        SaveNodeProject("18.20.0\n", "18.20.0");
        var pinPath = Path.Combine(_projectPath, ".nvmrc");
        var lockPath = WriteLock(
            null,
            new { name = "api", path = _projectPath, requires = new Dictionary<string, string> { ["node"] = "24" } });

        var dry = Run("sync", lockPath);
        Assert.Equal(0, dry.Exit);
        Assert.Contains("dry run", dry.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".nvmrc", dry.Output);
        Assert.Equal("18.20.0\n", File.ReadAllText(pinPath));
        Assert.Empty(_store.ReadAudit());
        var token = Token(dry.Output);

        var wrong = Run("sync", lockPath, "--apply", "--yes", "--plan", "0000000000000000");
        Assert.Equal(2, wrong.Exit);
        Assert.Contains("plan", wrong.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("18.20.0\n", File.ReadAllText(pinPath));
        Assert.Empty(_store.ReadAudit());

        var missingYes = Run("sync", lockPath, "--apply", "--plan", token);
        Assert.Equal(2, missingYes.Exit);
        Assert.Equal("18.20.0\n", File.ReadAllText(pinPath));
        Assert.Empty(_store.ReadAudit());

        File.WriteAllText(pinPath, "18.19.0\n");
        var changed = Run("sync", lockPath, "--apply", "--yes", "--plan", token);
        Assert.Equal(2, changed.Exit);
        Assert.Equal("18.19.0\n", File.ReadAllText(pinPath));
        Assert.Empty(_store.ReadAudit());
        Assert.False(Directory.Exists(Path.Combine(_storeRoot, "backups")));
    }

    [Fact]
    public void ApplyMigratesOnlyTheLockedProjectWithBackupAndAudit()
    {
        var otherPath = Path.Combine(_root, "other");
        Directory.CreateDirectory(otherPath);
        var otherPin = Path.Combine(otherPath, ".nvmrc");
        File.WriteAllText(otherPin, "18.20.0\n");
        SaveNodeProject("18.20.0\n", "18.20.0");
        var snapshot = _store.Load()!;
        snapshot.Projects.Add(new ProjectRecord
        {
            Key = otherPath,
            Path = otherPath,
            Name = "other",
            State = ProjectState.Active,
            Requirements = [Requirement.Pinned(ToolKind.Node, "18.20.0", Provenance.FileOf(".nvmrc", 1))]
        });
        _store.Save(snapshot);

        var pinPath = Path.Combine(_projectPath, ".nvmrc");
        var lockPath = WriteLock(
            null,
            new { name = "api", path = _projectPath, requires = new Dictionary<string, string> { ["node"] = "24" } });

        var dry = Run("sync", lockPath);
        var token = Token(dry.Output);
        var applied = Run("sync", lockPath, "--apply", "--yes", "--plan", token);

        Assert.Equal(0, applied.Exit);
        Assert.Equal("24\n", File.ReadAllText(pinPath));
        Assert.Equal("18.20.0\n", File.ReadAllText(otherPin));

        var backups = Directory.GetFiles(Path.Combine(_storeRoot, "backups"), "*", SearchOption.AllDirectories);
        Assert.Equal("18.20.0\n", File.ReadAllText(Assert.Single(backups)));

        var audit = _store.ReadAudit();
        var planId = Assert.Single(audit.Select(entry => entry.PlanId).Distinct());
        Assert.NotEqual(token, planId);
        Assert.Contains(audit, entry => entry.Action == "migrate" && entry.Outcome == "started" && entry.Target == pinPath);
        Assert.Contains(audit, entry => entry.Action == "migrate" && entry.Outcome == "ok" &&
                                        entry.Target == pinPath && entry.Reversible);
        Assert.DoesNotContain(audit, entry => entry.Target.EndsWith("other" + Path.DirectorySeparatorChar + ".nvmrc", StringComparison.Ordinal));
    }

    [Fact]
    public void ManualOnlyPlanAppliesAsManualAndRecordsItWithoutRunningACommand()
    {
        _store.Save(new IndexSnapshot());
        var lockPath = WriteLock(new Dictionary<string, string> { ["dotnet"] = "8.0.100" });

        var dry = Run("sync", lockPath);
        Assert.Equal(0, dry.Exit);
        Assert.Contains("manual:", dry.Output);
        Assert.Contains("dotnet-install --version 8.0.100", dry.Output);
        var token = Token(dry.Output);

        var applied = Run("sync", lockPath, "--apply", "--yes", "--plan", token);

        Assert.Equal(0, applied.Exit);
        Assert.Contains("manual", applied.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dotnet-install --version 8.0.100", applied.Output);
        var entry = Assert.Single(_store.ReadAudit());
        Assert.Equal("manual", entry.Outcome);
        Assert.Equal("dotnet@8.0.100", entry.Target);
    }

    [Fact]
    public void CheckJsonReportsStructuredDriftAndPlanToken()
    {
        _store.Save(new IndexSnapshot());
        var lockPath = WriteLock(new Dictionary<string, string> { ["dotnet"] = "8.0.100" });

        var result = Run("sync", lockPath, "--check", "--json");

        Assert.Equal(1, result.Exit);
        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        Assert.Equal(16, root.GetProperty("plan").GetString()!.Length);
        Assert.Equal("missingToolchain", Assert.Single(root.GetProperty("drift").EnumerateArray()).GetProperty("kind").GetString());
        var step = Assert.Single(root.GetProperty("installSteps").EnumerateArray());
        Assert.Equal("dotnet", step.GetProperty("tool").GetString());
        Assert.True(step.GetProperty("manual").GetBoolean());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}
