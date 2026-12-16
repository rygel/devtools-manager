using System.Text;
using System.Text.RegularExpressions;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class PinPlannerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "devtools-pin-planner-tests", Guid.NewGuid().ToString("n"));

    private string ProjectPath
    {
        get
        {
            var path = Path.Combine(_root, "project");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    private ProjectRecord Project() => new()
    {
        Key = ProjectPath,
        Path = ProjectPath,
        Name = "api",
        State = ProjectState.Active
    };

    private void Write(string relative, string content)
    {
        var path = Path.Combine(ProjectPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Theory]
    [InlineData(ToolKind.Node, ".nvmrc", "24", "24\n")]
    [InlineData(ToolKind.Deno, ".dvmrc", "2.7.0", "2.7.0\n")]
    [InlineData(ToolKind.Python, ".python-version", "3.13", "3.13\n")]
    [InlineData(ToolKind.Jdk, ".java-version", "25", "25\n")]
    [InlineData(ToolKind.Ruby, ".ruby-version", "3.4.1", "3.4.1\n")]
    [InlineData(ToolKind.Rustc, "rust-toolchain.toml", "1.85.0", "[toolchain]\nchannel = \"1.85.0\"\n")]
    public void CreatesNativePinFile(ToolKind tool, string relative, string target, string expected)
    {
        var plan = PinPlanner.Plan(Project(), tool, target);

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.True(plan.CreatesFile);
        Assert.Equal(relative, plan.RelativePath);
        Assert.NotNull(plan.Edit);
        Assert.Equal("", plan.Edit.Before);
        Assert.Equal(expected, plan.Edit.After);
        Assert.False(File.Exists(Path.Combine(ProjectPath, relative)));
    }

    [Fact]
    public void CreatesDotNetGlobalJsonWithSdkVersion()
    {
        var plan = PinPlanner.Plan(Project(), ToolKind.DotNetSdk, "10.0.403");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.Equal("global.json", plan.RelativePath);
        Assert.Equal("{\n  \"sdk\": {\n    \"version\": \"10.0.403\"\n  }\n}\n", plan.Edit!.After);
    }

    [Fact]
    public void CreatesSdkmanrcForVendorQualifiedJdk()
    {
        var plan = PinPlanner.Plan(Project(), ToolKind.Jdk, "21.0.2-tem");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.Equal(".sdkmanrc", plan.RelativePath);
        Assert.Equal("java=21.0.2-tem\n", plan.Edit!.After);
    }

    [Fact]
    public void UpdatesExistingFileThroughMigrationEditor()
    {
        Write(".nvmrc", "# pinned for CI\r\n18.20.2\r\n");

        var plan = PinPlanner.Plan(Project(), ToolKind.Node, "24");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.False(plan.CreatesFile);
        Assert.Equal(".nvmrc", plan.RelativePath);
        Assert.Equal("# pinned for CI\r\n24\r\n", plan.Edit!.After);
    }

    [Fact]
    public void UpdatesSdkmanrcWhenItIsTheExistingJdkPin()
    {
        Write(".sdkmanrc", "java=21.0.2-tem\nmaven=3.9.6\n");

        var plan = PinPlanner.Plan(Project(), ToolKind.Jdk, "25.0.2-tem");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.Equal(".sdkmanrc", plan.RelativePath);
        Assert.Equal("java=25.0.2-tem\nmaven=3.9.6\n", plan.Edit!.After);
    }

    [Fact]
    public void RefusesBareJdkMajorForSdkman()
    {
        Write(".sdkmanrc", "java=21.0.2-tem\n");

        var plan = PinPlanner.Plan(Project(), ToolKind.Jdk, "25");

        Assert.True(plan.IsRefused);
        Assert.Contains("SDKMAN", plan.Error);
        Assert.Contains("distribution", plan.Error);
        Assert.Null(plan.Edit);
        Assert.Equal("java=21.0.2-tem\n", File.ReadAllText(Path.Combine(ProjectPath, ".sdkmanrc")));
    }

    [Fact]
    public void RefusesConflictingJdkPinFiles()
    {
        Write(".sdkmanrc", "java=21.0.2-tem\n");
        Write(".java-version", "21\n");

        var plan = PinPlanner.Plan(Project(), ToolKind.Jdk, "21.0.2-tem");

        Assert.True(plan.IsRefused);
        Assert.Contains("both", plan.Error);
    }

    [Fact]
    public void UpdatesRustToolchainPreservingCommentsAndOtherFields()
    {
        Write("rust-toolchain.toml", """
            # toolchain
            [toolchain]
            channel = "1.80.0" # keep this note
            components = ["rustfmt", "clippy"]
            """);

        var plan = PinPlanner.Plan(Project(), ToolKind.Rustc, "stable");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.Equal("rust-toolchain.toml", plan.RelativePath);
        Assert.Contains("channel = \"stable\" # keep this note", plan.Edit!.After);
        Assert.Contains("components = [\"rustfmt\", \"clippy\"]", plan.Edit.After);
        Assert.Contains("# toolchain", plan.Edit.After);
    }

    [Fact]
    public void AlreadyPinnedFileIsUnchanged()
    {
        Write(".nvmrc", "24.4.1\n");

        var plan = PinPlanner.Plan(Project(), ToolKind.Node, "24");

        Assert.True(plan.IsUnchanged, plan.Error);
        Assert.Null(plan.Edit);
    }

    [Theory]
    [InlineData("24\nmalicious")]
    [InlineData("24 25")]
    [InlineData("")]
    public void InvalidTargetIsRefused(string target)
    {
        var plan = PinPlanner.Plan(Project(), ToolKind.Node, target);

        Assert.True(plan.IsRefused);
        Assert.Null(plan.Edit);
    }

    [Fact]
    public void UnsupportedToolIsRefusedClearly()
    {
        var plan = PinPlanner.Plan(Project(), ToolKind.Go, "1.24");

        Assert.True(plan.IsRefused);
        Assert.Contains("no native pin file is supported", plan.Error);
        Assert.Contains("node", plan.Error);
    }

    [Fact]
    public void RustDatedNightlyTargetIsAllowed()
    {
        var plan = PinPlanner.Plan(Project(), ToolKind.Rustc, "nightly-2025-01-15");

        Assert.True(plan.IsPlanned, plan.Error);
        Assert.Contains("channel = \"nightly-2025-01-15\"", plan.Edit!.After);
    }

    [Fact]
    public void CreationRefusesWhenFileAppearedAfterPlanning()
    {
        var root = ProjectPath;
        var project = Project();
        var plan = PinPlanner.Plan(project, ToolKind.Node, "24");
        var path = Path.Combine(root, ".nvmrc");
        File.WriteAllText(path, "20.0.0\n");

        var (ok, message, _) = MigrationExecutor.Apply(plan.Edit!, Path.Combine(_root, "backups"), "p");

        Assert.False(ok);
        Assert.Contains("appeared", message);
        Assert.Equal("20.0.0\n", File.ReadAllText(path));
    }

    [Fact]
    public void CreationCannotEscapeTheProjectRoot()
    {
        var root = ProjectPath;
        var edit = new FileEdit
        {
            ProjectPath = root,
            RelativePath = "../outside-pin.txt",
            Before = "",
            After = "24\n",
            CreatesFile = true
        };

        var (ok, message, _) = MigrationExecutor.Apply(edit, Path.Combine(_root, "backups"), "p");

        Assert.False(ok);
        Assert.Contains("escapes", message);
        Assert.False(File.Exists(Path.Combine(_root, "outside-pin.txt")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}

[Collection("Console output")]
public sealed class PinCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "devtools-pin-command-tests", Guid.NewGuid().ToString("n"));
    private readonly string _storeRoot;
    private readonly string _projectPath;
    private readonly SqliteStore _store;

    public PinCommandTests()
    {
        _storeRoot = Path.Combine(_root, "store");
        _projectPath = Path.Combine(_root, "api");
        Directory.CreateDirectory(_projectPath);
        _store = new SqliteStore(_storeRoot);
        _store.Save(new IndexSnapshot
        {
            Projects =
            [
                new ProjectRecord
                {
                    Key = _projectPath,
                    Path = _projectPath,
                    Name = "api",
                    State = ProjectState.Active
                }
            ]
        });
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

    [Fact]
    public void DryRunShowsPlanAndApplyRequiresYesAndToken()
    {
        var target = Path.Combine(_projectPath, ".nvmrc");

        var dry = Run("pin", "--tool", "node", "--version", "24", _projectPath);
        Assert.Equal(0, dry.Exit);
        Assert.Contains(".nvmrc", dry.Output);
        Assert.Contains("24", dry.Output);
        Assert.Contains("dry run", dry.Output);
        Assert.False(File.Exists(target));
        Assert.Empty(_store.ReadAudit());

        var token = Token(dry.Output);
        var wrong = Run("pin", "--tool", "node", "--version", "24", _projectPath,
            "--apply", "--yes", "--plan", "0000000000000000");
        Assert.Equal(2, wrong.Exit);
        Assert.False(File.Exists(target));
        Assert.Empty(_store.ReadAudit());

        var missingYes = Run("pin", "--tool", "node", "--version", "24", _projectPath,
            "--apply", "--plan", token);
        Assert.Equal(2, missingYes.Exit);
        Assert.False(File.Exists(target));
        Assert.Empty(_store.ReadAudit());

        var apply = Run("pin", "--tool", "node", "--version", "24", _projectPath,
            "--apply", "--yes", "--plan", token);
        Assert.Equal(0, apply.Exit);
        Assert.Equal("24\n", File.ReadAllText(target));

        var audit = _store.ReadAudit();
        Assert.Contains(audit, entry => entry.Action == "pin" && entry.Outcome == "created" &&
            entry.Target == target && entry.Detail is not null && entry.Detail.Contains("create"));
    }

    [Fact]
    public void UpdateKeepsByteExactBackupAndAuditsOk()
    {
        var target = Path.Combine(_projectPath, ".nvmrc");
        var original = new UTF8Encoding(true).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes("# pinned\r\n18.20.2\r\n"))
            .ToArray();
        File.WriteAllBytes(target, original);

        var dry = Run("pin", "--tool", "node", "--version", "24", _projectPath);
        Assert.Equal(0, dry.Exit);
        Assert.Contains("18.20.2", dry.Output);
        Assert.Equal(original, File.ReadAllBytes(target));
        var token = Token(dry.Output);

        var apply = Run("pin", "--tool", "node", "--version", "24", _projectPath,
            "--apply", "--yes", "--plan", token);
        Assert.Equal(0, apply.Exit);

        var after = File.ReadAllBytes(target);
        Assert.Equal(original[..3], after[..3]);
        Assert.Contains("24\r\n", Encoding.UTF8.GetString(after));
        Assert.Contains("# pinned", Encoding.UTF8.GetString(after));

        var backups = Directory.GetFiles(Path.Combine(_storeRoot, "backups"), "*", SearchOption.AllDirectories);
        Assert.Single(backups);
        Assert.Equal(original, File.ReadAllBytes(backups[0]));
        Assert.Contains(_store.ReadAudit(), entry => entry.Action == "pin" && entry.Outcome == "ok");
    }

    [Fact]
    public void AmbiguousJdkTargetIsRefusedWithoutWrites()
    {
        var sdkman = Path.Combine(_projectPath, ".sdkmanrc");
        File.WriteAllText(sdkman, "java=21.0.2-tem\n");

        var result = Run("pin", "--tool", "jdk", "--version", "25", _projectPath);

        Assert.Equal(2, result.Exit);
        Assert.Contains("SDKMAN", result.Output);
        Assert.Contains("distribution", result.Output);
        Assert.Equal("java=21.0.2-tem\n", File.ReadAllText(sdkman));
        Assert.False(File.Exists(Path.Combine(_projectPath, ".java-version")));
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void UnindexedProjectIsRefusedWithoutWrites()
    {
        var other = Path.Combine(_root, "not-indexed");
        Directory.CreateDirectory(other);

        var result = Run("pin", "--tool", "node", "--version", "24", other);

        Assert.Equal(2, result.Exit);
        Assert.Contains("No indexed project", result.Output);
        Assert.False(File.Exists(Path.Combine(other, ".nvmrc")));
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void UnknownToolIsRefusedWithoutWrites()
    {
        var result = Run("pin", "--tool", "not-a-tool", "--version", "1", _projectPath);

        Assert.Equal(2, result.Exit);
        Assert.Contains("unknown tool", result.Output);
        Assert.Empty(_store.ReadAudit());
    }

    [Fact]
    public void ChangedPlanIsRefusedWhenFileChangedBetweenReviewAndApply()
    {
        var target = Path.Combine(_projectPath, ".nvmrc");
        var dry = Run("pin", "--tool", "node", "--version", "24", _projectPath);
        var token = Token(dry.Output);

        File.WriteAllText(target, "20.11.0\n");
        var apply = Run("pin", "--tool", "node", "--version", "24", _projectPath,
            "--apply", "--yes", "--plan", token);

        Assert.Equal(2, apply.Exit);
        Assert.Equal("20.11.0\n", File.ReadAllText(target));
        Assert.Empty(_store.ReadAudit());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}
