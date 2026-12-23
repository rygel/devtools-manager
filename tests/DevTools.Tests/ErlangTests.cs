using System.Text;
using DevTools.Core.Model;
using DevTools.Core.Versioning;
using DevTools.Providers;
using DevTools.Scan;
using DevTools.Scan.Parsers;
using Xunit;

namespace DevTools.Tests;

public sealed class ErlangParserTests
{
    private static ProjectContext Run(string file, string text)
    {
        var context = ProjectContextFactory.Create(new InMemoryProjectFileSystem().File(file, text));
        new ErlangParser().Extract(context);
        return context;
    }

    [Fact]
    public void RebarConfigMinimumOtpVersionIsADeclaredFloor()
    {
        var context = Run("rebar.config",
            "{erl_opts, [debug_info]}.\n{minimum_otp_vsn, \"24.3\"}. % supported floor\n");

        Assert.Contains(Ecosystem.Erlang, context.Ecosystems);
        var requirement = Assert.Single(context.Requirements);
        Assert.Equal(ToolKind.Erlang, requirement.Tool);
        Assert.Equal(">= 24.3", requirement.Raw);
        Assert.Equal(RequirementStrength.Declared, requirement.Strength);
        Assert.Equal("rebar.config", requirement.Provenance.FilePath);
        Assert.Equal(2, requirement.Provenance.Line);
        Assert.Equal("minimum_otp_vsn", requirement.Provenance.Key);
        Assert.True(requirement.Constraint.Satisfies(VersionNumber.Parse("27.2"), ToolKind.Erlang));
        Assert.False(requirement.Constraint.Satisfies(VersionNumber.Parse("24.2"), ToolKind.Erlang));
    }

    [Fact]
    public void CommentedOutMinimumOtpVersionIsIgnored()
    {
        var context = Run("rebar.config",
            "%% {minimum_otp_vsn, \"24.3\"}.\n{erl_opts, []}.\n");

        Assert.Contains(Ecosystem.Erlang, context.Ecosystems);
        Assert.Empty(context.Requirements);
    }

    [Theory]
    [InlineData("rebar.lock", "[{<<\"cowboy\">>,{pkg,<<\"cowboy\">>,<<\"2.12.0\">>},0}].")]
    [InlineData("erlang.mk", "PROJECT = demo\n")]
    [InlineData("rebar.config", "{erl_opts, [debug_info]}.\n")]
    public void FilesWithoutAVerifiedOtpDeclarationAreDetectionOnly(string file, string text)
    {
        var context = Run(file, text);

        Assert.Contains(Ecosystem.Erlang, context.Ecosystems);
        Assert.Empty(context.Requirements);
        if (file == "rebar.lock") Assert.Contains("rebar.lock", context.Lockfiles);
    }

    [Fact]
    public void DynamicRebarConfigScriptIsNeverEvaluatedForARequirement()
    {
        var context = ProjectContextFactory.Create(new InMemoryProjectFileSystem()
            .File("rebar.config", "{erl_opts, [debug_info]}.\n")
            .File("rebar.config.script", "{minimum_otp_vsn, \"24.3\"}.\n"));
        new ErlangParser().Extract(context);

        Assert.Contains(Ecosystem.Erlang, context.Ecosystems);
        Assert.Empty(context.Requirements);
    }

    [Fact]
    public void ToolVersionsAndMisePinsCanPinErlang()
    {
        var context = ProjectContextFactory.Create(new InMemoryProjectFileSystem()
            .File(".tool-versions", "erlang 27.2.1\n")
            .File("mise.toml", "[tools]\nerlang = \"27.2.1\"\n"));
        new VersionPinParser().Extract(context);

        var requirements = context.Requirements.Where(r => r.Tool == ToolKind.Erlang).ToList();
        Assert.Equal(2, requirements.Count);
        Assert.All(requirements, requirement =>
        {
            Assert.Equal("27.2.1", requirement.Raw);
            Assert.Equal(RequirementStrength.Pinned, requirement.Strength);
        });
    }

    [Fact]
    public void ScannerUsesTheRealErlangParser()
    {
        var parsers = ProjectScanner.Defaults().ToList();
        Assert.Contains(parsers, parser => parser is ErlangParser);
        Assert.DoesNotContain(parsers, parser => parser is EcosystemOnlyParser && parser.Ecosystem == Ecosystem.Erlang);
    }
}

public sealed class ErlangProviderTests
{
    private static readonly string FakeErl = Path.Combine(
        Path.GetTempPath(), "devtools-tests", "fake-erlang", "bin", OperatingSystem.IsWindows() ? "erl.exe" : "erl");
    private static readonly string FakeRebar3 = Path.Combine(
        Path.GetTempPath(), "devtools-tests", "fake-erlang", "bin", OperatingSystem.IsWindows() ? "rebar3.cmd" : "rebar3");
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    private static string EmptyHome() =>
        Path.Combine(Path.GetTempPath(), "devtools-tests", "missing-home-" + Guid.NewGuid().ToString("N"));

    private static ErlangProvider Provider(Func<string, string?> locate) => new(locate, EmptyHome());

    private static ProviderContext Context(FakeRunner runner) =>
        new() { AllowProbing = true, Runner = runner, ProbeTimeout = ProbeTimeout };

    [Fact]
    public void ErlProbeUsesSafeArgvTimeoutAndReportsFullOtpVersion()
    {
        var runner = new FakeRunner(_ => new ProcessResult { ExitCode = 0, StdOut = "27.2.1\n" });
        var provider = Provider(name => name == "erl" ? FakeErl : null);

        var discovered = provider.Discover(Context(runner)).ToList();

        var call = Assert.Single(runner.Calls);
        Assert.Equal(FakeErl, call.FileName);
        Assert.Equal(["-noshell", "-noinput", "-eval", ErlangProvider.OtpReleaseExpression], call.Arguments);
        Assert.Equal(ProbeTimeout, call.Timeout);
        Assert.Equal(ProcessRunner.NeutralWorkingDirectory, call.WorkingDirectory);

        var toolchain = Assert.Single(discovered);
        Assert.Equal(ToolKind.Erlang, toolchain.Tool);
        Assert.Equal("27.2.1", toolchain.Version);
        Assert.Equal("27.2.1", toolchain.RawVersion);
        Assert.Equal("system", toolchain.Manager);
        Assert.Equal(Path.GetDirectoryName(FakeErl), toolchain.Path);
        Assert.True(toolchain.IsGlobalDefault);
        Assert.Equal(ToolchainHealth.Ok, toolchain.Health);
    }

    [Fact]
    public void OtpVersionPatchMarkerIsDroppedFromVersionButKeptInRaw()
    {
        var parsed = ErlangProvider.ParseOtpRelease("27.2.1**\r\n");

        Assert.NotNull(parsed);
        Assert.Equal("27.2.1", parsed.Value.Version);
        Assert.Equal("27.2.1**", parsed.Value.Raw);
    }

    [Fact]
    public void Rebar3VersionSuppliesOtpReleaseWhenErlEvalFails()
    {
        var runner = new FakeRunner(call => call.FileName == FakeErl
            ? new ProcessResult { ExitCode = 1, StdErr = "probe failed" }
            : new ProcessResult { ExitCode = 0, StdOut = "rebar 3.27.0 on Erlang/OTP 27 Erts 15.2.1\n" });
        var provider = Provider(name => name switch { "erl" => FakeErl, "rebar3" => FakeRebar3, _ => null });

        var discovered = provider.Discover(Context(runner)).ToList();

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(["-noshell", "-noinput", "-eval", ErlangProvider.OtpReleaseExpression], runner.Calls[0].Arguments);
        Assert.Equal(["version"], runner.Calls[1].Arguments);
        Assert.Equal(ProbeTimeout, runner.Calls[1].Timeout);
        var toolchain = Assert.Single(discovered);
        Assert.Equal("27", toolchain.Version);
        Assert.Contains("on Erlang/OTP 27", toolchain.RawVersion);
        Assert.Equal(Path.GetDirectoryName(FakeErl), toolchain.Path);
    }

    [Fact]
    public void Rebar3AloneCanReportTheOtpRelease()
    {
        var runner = new FakeRunner(_ => new ProcessResult
        {
            ExitCode = 0, StdOut = "rebar 3.27.0 on Erlang/OTP 27 Erts 15.2.1\n"
        });
        var provider = Provider(name => name == "rebar3" ? FakeRebar3 : null);

        var discovered = provider.Discover(Context(runner)).ToList();

        var call = Assert.Single(runner.Calls);
        Assert.Equal(FakeRebar3, call.FileName);
        Assert.Equal(["version"], call.Arguments);
        var toolchain = Assert.Single(discovered);
        Assert.Equal("27", toolchain.Version);
        Assert.Equal(Path.GetDirectoryName(FakeRebar3), toolchain.Path);
    }

    [Fact]
    public void ErlVersionFallbackRecordsTheExactReportedErtsVersion()
    {
        const string emulatorLine = "Erlang (SMP,ASYNC_THREADS) (BEAM) emulator version 13.1.5";
        var runner = new FakeRunner(_ => new ProcessResult { ExitCode = 0, StdOut = emulatorLine + "\n" });
        var provider = Provider(name => name == "erl" ? FakeErl : null);

        var discovered = provider.Discover(Context(runner)).ToList();

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(["-version"], runner.Calls[1].Arguments);
        Assert.Equal(ProbeTimeout, runner.Calls[1].Timeout);
        var toolchain = Assert.Single(discovered);
        Assert.Equal("13.1.5", toolchain.Version);
        Assert.Equal(emulatorLine, toolchain.RawVersion);
        Assert.Contains("ERTS", toolchain.HealthDetail);
    }

    [Fact]
    public void TimedOutProbesYieldNothingAndStayBounded()
    {
        var runner = new FakeRunner(_ => new ProcessResult { ExitCode = -1, TimedOut = true, Error = "timeout" });
        var provider = Provider(name => name == "erl" ? FakeErl : null);

        var discovered = provider.Discover(Context(runner)).ToList();

        Assert.Empty(discovered);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal(ProbeTimeout, call.Timeout));
    }

    [Fact]
    public void NoErlangOnPathRunsNoProcess()
    {
        var runner = new FakeRunner(_ => throw new InvalidOperationException("must not run"));
        var provider = Provider(_ => null);

        Assert.Empty(provider.Discover(Context(runner)));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void ProbingDisabledOnlyInventoriesManagerDirectories()
    {
        var home = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var asdfInstall = Path.Combine(home, ".asdf", "installs", "erlang", "26.2.5");
            var miseInstall = Path.Combine(home, ".local", "share", "mise", "installs", "erlang", "27.2.1");
            Directory.CreateDirectory(asdfInstall);
            Directory.CreateDirectory(miseInstall);
            var runner = new FakeRunner(_ => throw new InvalidOperationException("must not run"));
            var provider = new ErlangProvider(_ => FakeErl, home);

            var discovered = provider.Discover(new ProviderContext { AllowProbing = false, Runner = runner }).ToList();

            Assert.Equal(2, discovered.Count);
            Assert.Contains(discovered, toolchain =>
                toolchain.Tool == ToolKind.Erlang && toolchain.Manager == "asdf" &&
                toolchain.Version == "26.2.5" && toolchain.Path == asdfInstall);
            Assert.Contains(discovered, toolchain =>
                toolchain.Tool == ToolKind.Erlang && toolchain.Manager == "mise" &&
                toolchain.Version == "27.2.1" && toolchain.Path == miseInstall);
            Assert.Empty(runner.Calls);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, true);
        }
    }

    [Fact]
    public void ToolKindDisplaysMapsAndParsesErlang()
    {
        Assert.Equal(Ecosystem.Erlang, ToolKinds.EcosystemOf(ToolKind.Erlang));
        Assert.Equal("erlang", ToolKinds.Display(ToolKind.Erlang));
        Assert.Equal("erlang", ToolKinds.DisplayEcosystem(Ecosystem.Erlang));
        Assert.True(ToolKinds.TryParse("erlang", out var byLabel));
        Assert.Equal(ToolKind.Erlang, byLabel);
        Assert.True(ToolKinds.TryParse("Erlang", out var byName));
        Assert.Equal(ToolKind.Erlang, byName);
    }

    [Fact]
    public void DefaultInventoryIncludesErlang()
    {
        Assert.Contains(ToolKind.Erlang, ToolchainInventory.CreateDefault(allowProbing: false).Tools);
    }

    [Fact]
    public void SystemErlangHasAManualUpdateRouteNotAnExecutedCommand()
    {
        var installed = Installed("system");
        var step = Assert.Single(UpdatePlanner.Build([installed], null, _ => false).Steps);

        Assert.True(step.Manual);
        Assert.Null(step.FileName);
        Assert.Contains("erlang.org/downloads", step.Hint);
    }

    [Fact]
    public void AsdfAndMiseErlangUseTheirDocumentedUpdateCommands()
    {
        var asdfSteps = UpdatePlanner.Build([Installed("asdf")], null, _ => false).Steps;
        Assert.Equal(["plugin", "update", "erlang"], asdfSteps[0].Arguments);
        Assert.Equal(["install", "erlang", "latest:27.2"], asdfSteps[1].Arguments);

        var miseStep = Assert.Single(UpdatePlanner.Build([Installed("mise")], null, _ => false).Steps);
        Assert.Equal(["upgrade", "erlang"], miseStep.Arguments);
    }

    [Fact]
    public void PackageOwnershipLooksUpErlForErlang() =>
        Assert.Equal("erl", UpdatePlanner.ExecutableFor(ToolKind.Erlang));

    private static Toolchain Installed(string manager) => new()
    {
        Tool = ToolKind.Erlang,
        Version = "27.2.1",
        Path = "/" + manager + "/erlang/27.2.1",
        Manager = manager,
        Health = ToolchainHealth.Ok,
        VerifiedAt = DateTimeOffset.Now
    };

    private sealed class FakeRunner(Func<ProcessCall, ProcessResult> respond) : IProcessRunner
    {
        public List<ProcessCall> Calls { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            var call = new ProcessCall(fileName, arguments.ToList(), timeout, workingDirectory);
            Calls.Add(call);
            return respond(call);
        }
    }

    private sealed record ProcessCall(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout, string? WorkingDirectory);
}
