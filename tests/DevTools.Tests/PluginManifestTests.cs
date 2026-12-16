using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

[Collection("Console output")]
public sealed class PluginManifestTests : IDisposable
{
    private const string DirnamePatternLine = "dirname_pattern = '^v?(?<version>[0-9]+(?:\\.[0-9]+)+)$'";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "devtools-plugin-tests", Guid.NewGuid().ToString("n"));

    public PluginManifestTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ discovery

    [Fact]
    public void DiscoversVersionDirectoriesFromConcreteAndGlobRoots()
    {
        var firstRoot = Path.Combine(_root, "versions");
        var firstVersion = Path.Combine(firstRoot, "1.2.3");
        var secondRoot = Path.Combine(_root, "extra", "v1", "versions");
        var secondVersion = Path.Combine(secondRoot, "2.0.0");
        var skipped = Path.Combine(firstRoot, "not-a-version");
        Directory.CreateDirectory(firstVersion);
        Directory.CreateDirectory(secondVersion);
        Directory.CreateDirectory(skipped);

        var glob = Path.Combine(_root, "extra", "*", "versions");
        var text = string.Join("\n",
            "schema = 1",
            $"id = {Toml("plugin-bazel")}",
            $"tool = {Toml("bazel")}",
            $"display_name = {Toml("Bazel Plugin")}",
            $"description = {Toml("Plugin managed Bazel installs")}",
            $"manager = {Toml("mybazel")}",
            $"roots = [{Toml(firstRoot)}, {Toml(glob)}]",
            DirnamePatternLine);

        var manifest = ParseValid(text);
        var provider = new DeclarativeProvider(manifest);
        var runner = new FakeRunner(_ => throw new InvalidOperationException("dirname discovery must not probe"));
        var discovered = provider.Discover(new ProviderContext { AllowProbing = true, Runner = runner }).ToList();

        Assert.Empty(runner.Calls);
        Assert.Equal(ToolKind.Bazel, manifest.Tool);
        Assert.Equal("Bazel Plugin", manifest.DisplayName);
        Assert.Equal("Plugin managed Bazel installs", manifest.Description);
        Assert.Equal("mybazel", manifest.Manager);
        Assert.Equal([firstRoot, glob], manifest.Roots);
        Assert.Equal(firstRoot, manifest.PrimaryRoot);

        Assert.Equal(2, discovered.Count);
        Assert.All(discovered, toolchain => Assert.Equal(ToolKind.Bazel, toolchain.Tool));
        Assert.All(discovered, toolchain => Assert.Equal("mybazel", toolchain.Manager));
        Assert.Equal(["1.2.3"], discovered.Where(t => SamePath(t.Path, firstVersion)).Select(t => t.Version));
        Assert.Equal(["2.0.0"], discovered.Where(t => SamePath(t.Path, secondVersion)).Select(t => t.Version));
        Assert.DoesNotContain(discovered, toolchain => SamePath(toolchain.Path, skipped));
    }

    [Fact]
    public void ProbeBasedVersionUsesRunnerSeamWithWorkingDirectoryTimeoutAndNoProbeFlag()
    {
        var versionsRoot = Path.Combine(_root, "manual");
        var installDirectory = Path.Combine(versionsRoot, "weird-install-name");
        Directory.CreateDirectory(installDirectory);

        var text = string.Join("\n",
            "schema = 1",
            $"id = {Toml("probe-bazel")}",
            $"tool = {Toml("bazel")}",
            $"roots = [{Toml(versionsRoot)}]",
            "probe = [\"probe-tool\", \"--version\", \"--root\", \"{root}\", \"--for\", \"{tool}\"]",
            "probe_pattern = 'Build label: (?<version>[0-9]+(?:\\.[0-9]+)+)'");

        var manifest = ParseValid(text);
        var timeout = TimeSpan.FromSeconds(3);
        var runner = new FakeRunner(_ => new ProcessResult { ExitCode = 0, StdOut = "Build label: 7.2.1\n" });
        var provider = new DeclarativeProvider(manifest);
        var context = new ProviderContext { AllowProbing = true, ProbeTimeout = timeout, Runner = runner };

        var discovered = provider.Discover(context).ToList();
        var call = Assert.Single(runner.Calls);
        Assert.Equal("probe-tool", call.FileName);
        Assert.Equal(["--version", "--root", installDirectory, "--for", "bazel"], call.Arguments);
        Assert.True(SamePath(installDirectory, call.WorkingDirectory));
        Assert.Equal(timeout, call.Timeout);

        var toolchain = Assert.Single(discovered);
        Assert.Equal(ToolKind.Bazel, toolchain.Tool);
        Assert.Equal("7.2.1", toolchain.Version);
        Assert.True(SamePath(installDirectory, toolchain.Path));
        Assert.Equal("probe-bazel", toolchain.Manager);

        // --no-probe must skip probe-based discovery and never invoke the runner.
        var noProbeRunner = new FakeRunner(_ => throw new InvalidOperationException("probe must not run with --no-probe"));
        Assert.Empty(provider.Discover(context with { AllowProbing = false, Runner = noProbeRunner }));
        Assert.Empty(noProbeRunner.Calls);
    }

    [Fact]
    public void ProbeFailuresTimeoutsAndUnmatchedOutputSkipTheDirectory()
    {
        var versionsRoot = Path.Combine(_root, "manual");
        var good = Path.Combine(versionsRoot, "good");
        var failed = Path.Combine(versionsRoot, "failed");
        var timedOut = Path.Combine(versionsRoot, "timed-out");
        var unmatched = Path.Combine(versionsRoot, "unmatched");
        Directory.CreateDirectory(good);
        Directory.CreateDirectory(failed);
        Directory.CreateDirectory(timedOut);
        Directory.CreateDirectory(unmatched);

        var text = string.Join("\n",
            "schema = 1",
            $"id = {Toml("probe-bazel")}",
            $"tool = {Toml("bazel")}",
            $"roots = [{Toml(versionsRoot)}]",
            "probe = [\"{root}/probe\", \"--version\"]",
            "probe_pattern = 'Build label: (?<version>[0-9]+(?:\\.[0-9]+)+)'");
        var manifest = ParseValid(text);
        var runner = new FakeRunner(call =>
        {
            if (SamePath(call.WorkingDirectory, good)) return new ProcessResult { ExitCode = 0, StdOut = "Build label: 1.0.0" };
            if (SamePath(call.WorkingDirectory, failed)) return new ProcessResult { ExitCode = 1, StdErr = "boom" };
            if (SamePath(call.WorkingDirectory, timedOut)) return new ProcessResult { ExitCode = -1, TimedOut = true, Error = "timeout" };
            return new ProcessResult { ExitCode = 0, StdOut = "unrecognised output" };
        });

        var discovered = new DeclarativeProvider(manifest).Discover(new ProviderContext { Runner = runner }).ToList();
        var only = Assert.Single(discovered);
        Assert.Equal("1.0.0", only.Version);
        Assert.True(SamePath(good, only.Path));
        Assert.Equal(4, runner.Calls.Count);
    }

    [Fact]
    public void DirectoryNamePatternUsesFirstGroupWhenThereIsNoNamedVersionGroup()
    {
        var versionsRoot = Path.Combine(_root, "versions");
        Directory.CreateDirectory(Path.Combine(versionsRoot, "bazel-5.4.1-linux"));
        var text = string.Join("\n",
            "schema = 1",
            $"id = {Toml("plugin-bazel")}",
            $"tool = {Toml("bazel")}",
            $"roots = [{Toml(versionsRoot)}]",
            "dirname_pattern = '^bazel-([0-9]+(?:\\.[0-9]+)+)-linux$'");
        var manifest = ParseValid(text);
        var only = Assert.Single(new DeclarativeProvider(manifest).Discover(new ProviderContext()));
        Assert.Equal("5.4.1", only.Version);
    }

    // ------------------------------------------------------------------ catalog, diagnostics, built-ins

    [Fact]
    public async Task InvalidManifestIsSkippedWithDiagnosticAndBuiltInsAndValidPluginsStillRun()
    {
        var plugins = Path.Combine(_root, "plugins");
        var versionsRoot = Path.Combine(_root, "versions");
        var versionDirectory = Path.Combine(versionsRoot, "1.0.0");
        Directory.CreateDirectory(plugins);
        Directory.CreateDirectory(versionDirectory);

        WriteFile(plugins, "bad.toml", "schema = 2\nid = \"bad\"\ntool = \"bazel\"\n");
        WriteFile(plugins, "good.toml", DirnameManifest("plugin-bazel", "bazel", versionsRoot));

        var catalog = PluginCatalog.Load(plugins);
        var manifest = Assert.Single(catalog.Manifests);
        Assert.Equal("plugin-bazel", manifest.Id);
        Assert.NotEmpty(catalog.Diagnostics);
        Assert.All(catalog.Diagnostics, diagnostic =>
        {
            Assert.Equal("plugin-invalid", diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Equal(Path.Combine(plugins, "bad.toml"), diagnostic.FilePath);
        });
        var schemaDiagnostic = catalog.Diagnostics.Single(diagnostic => diagnostic.Message.Contains("schema must be 1", StringComparison.Ordinal));
        Assert.Equal(1, schemaDiagnostic.Line);

        var inventory = ToolchainInventory.CreateDefault(
            allowProbing: false,
            pluginsDirectory: plugins,
            runner: new FakeRunner(_ => new ProcessResult { ExitCode = 0 }));
        Assert.Contains(ToolKind.Node, inventory.Tools);
        Assert.Contains(ToolKind.Bazel, inventory.Tools);
        Assert.Equal(catalog.Diagnostics.Count, inventory.Diagnostics.Count);
        Assert.Contains(inventory.Diagnostics, diagnostic => diagnostic.Code == "plugin-invalid");

        var discovered = inventory.Discover().Where(toolchain => toolchain.Tool == ToolKind.Bazel).ToList();
        var bazel = Assert.Single(discovered);
        Assert.Equal("1.0.0", bazel.Version);
        Assert.True(SamePath(versionDirectory, bazel.Path));

        var scanRoot = Path.Combine(_root, "scan");
        Directory.CreateDirectory(scanRoot);
        var service = new ScanService(_ => ToolchainInventory.CreateDefault(
            allowProbing: false,
            pluginsDirectory: plugins,
            runner: new FakeRunner(_ => new ProcessResult { ExitCode = 0 })));
        var snapshot = await service.ScanAsync(new ScanRequest { Roots = [scanRoot], IncludeInventory = true });
        Assert.Contains(snapshot.Diagnostics, d => d.Code == "plugin-invalid" && d.FilePath == Path.Combine(plugins, "bad.toml"));
        Assert.Contains(snapshot.Toolchains, t => t.Tool == ToolKind.Bazel && t.Version == "1.0.0" && SamePath(t.Path, versionDirectory));
    }

    [Fact]
    public void DuplicateOfBuiltInDiscoveryIsDedupedByToolVersionAndCanonicalPath()
    {
        var versionsRoot = Path.Combine(_root, "kotlin", "versions");
        var versionDirectory = Path.Combine(versionsRoot, "1.2.3");
        Directory.CreateDirectory(versionDirectory);

        var manifest = ParseValid(DirnameManifest("plugin-kotlin", "kotlin", versionsRoot));
        var builtIn = new VersionDirectoryProvider(ToolKind.Kotlin, (versionsRoot, "sdkman"));
        var inventory = new ToolchainInventory([builtIn, new DeclarativeProvider(manifest)])
        {
            Context = new ProviderContext { AllowProbing = false }
        };

        var only = Assert.Single(inventory.Discover());
        Assert.Equal(ToolKind.Kotlin, only.Tool);
        Assert.Equal("1.2.3", only.Version);
        Assert.True(SamePath(versionDirectory, only.Path));
        Assert.Equal("sdkman", only.Manager);
    }

    // ------------------------------------------------------------------ strict validation

    [Fact]
    public void MissingOrUnsupportedSchemaIsRejected()
    {
        var missing = ParseInvalid(ValidManifest(removeSchema: true));
        Assert.Contains(missing, d => d.Message.Contains("schema is required", StringComparison.Ordinal));

        var wrong = ParseInvalid(ValidManifest(schema: 2));
        Assert.Contains(wrong, d => d.Message.Contains("schema must be 1", StringComparison.Ordinal));
    }

    [Fact]
    public void ToolMustParseViaToolKindsOrKnownDisplayName()
    {
        var invalid = ParseInvalid(DirnameManifest("plugin-x", "not-a-tool", _root));
        Assert.Contains(invalid, d => d.Message.Contains("not a known tool name", StringComparison.Ordinal));

        Assert.Equal(ToolKind.Rustc, ParseValid(DirnameManifest("plugin-rust", "rust", _root)).Tool);
        Assert.Equal(ToolKind.DotNetSdk, ParseValid(DirnameManifest("plugin-dotnet", "DotNetSdk", _root)).Tool);
        Assert.Equal(ToolKind.Jdk, ParseValid(DirnameManifest("plugin-jdk", "jdk", _root)).Tool);
    }

    [Fact]
    public void RootsMustBeAbsoluteAfterHomeAndEnvironmentExpansion()
    {
        var relative = ParseInvalid(DirnameManifest("plugin-rel", "bazel", "relative/path"));
        Assert.Contains(relative, d => d.Message.Contains("absolute path", StringComparison.Ordinal));

        var homeManifest = ParseValid(DirnameManifest("plugin-home", "bazel", "~/devtools-plugin-home-test"));
        Assert.Equal(Path.Combine(PlatformPaths.Home, "devtools-plugin-home-test"), Assert.Single(homeManifest.Roots));

        var variable = "DEVTOOLS_PLUGIN_TEST_ROOT";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, _root);
            var expanded = ParseValid(DirnameManifest("plugin-env", "bazel", $"%{variable}%"));
            Assert.True(Path.IsPathFullyQualified(Assert.Single(expanded.Roots)));
            Assert.True(SamePath(_root, expanded.Roots[0]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Theory]
    [InlineData("install = [\"sh\", \"-c\", \"mytool install | tee log\"]")]
    [InlineData("install = [\"sh\", \"-c\", \"mytool install; rm -rf /\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"1.0\", \">\", \"out.txt\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"1.0 && echo pwned\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"<input.txt\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"&\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"`whoami`\"]")]
    [InlineData("install = [\"mytool\", \"install\", \"$(whoami)\"]")]
    [InlineData("pin = [\"sh\", \"-c\", \"pin it | cat\"]")]
    [InlineData("activate = [\"sh\", \"-c\", \"activate; echo hi\"]")]
    public void TemplatesRejectShellMetacharacters(string extra)
    {
        var diagnostics = ParseInvalid(DirnameManifest("plugin-meta", "bazel", _root, extra));
        Assert.Contains(diagnostics, d => d.Message.Contains("shell metacharacter", StringComparison.Ordinal));
    }

    [Fact]
    public void ProbeTemplateAlsoRejectsShellMetacharacters()
    {
        var text = string.Join("\n",
            "schema = 1",
            $"id = {Toml("probe-bazel")}",
            $"tool = {Toml("bazel")}",
            $"roots = [{Toml(_root)}]",
            "probe = [\"sh\", \"-c\", \"tool --version | cat\"]",
            "probe_pattern = '([0-9]+)'");
        var diagnostics = ParseInvalid(text);
        Assert.Contains(diagnostics, d => d.Message.Contains("shell metacharacter", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("install = \"mytool install\"")]
    [InlineData("install = []")]
    [InlineData("install = [\"mytool\", \"\"]")]
    [InlineData("install = [\"mytool\", \"   \"]")]
    [InlineData("install = [1]")]
    [InlineData("install = [\"mytool\", \"a\\nb\"]")]
    [InlineData("pin = []")]
    [InlineData("activate = [\"\"]")]
    public void TemplatesMustBeArraysOfNonEmptyStrings(string extra)
    {
        var diagnostics = ParseInvalid(DirnameManifest("plugin-meta", "bazel", _root, extra));
        Assert.NotEmpty(diagnostics);
    }

    [Fact]
    public void ProbeArgvMustBeArrayOfNonEmptyStringsAndRequiresProbePattern()
    {
        var wrongType = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = \"tool --version\"", "probe_pattern = '([0-9]+)'"));
        Assert.NotEmpty(wrongType);

        var empty = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = []", "probe_pattern = '([0-9]+)'"));
        Assert.NotEmpty(empty);

        var nonString = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = [\"tool\", 2]", "probe_pattern = '([0-9]+)'"));
        Assert.NotEmpty(nonString);

        var noPattern = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = [\"tool\", \"--version\"]"));
        Assert.Contains(noPattern, d => d.Message.Contains("probe_pattern is required", StringComparison.Ordinal));

        var strayPattern = ParseInvalid(DirnameManifest("p", "bazel", _root, "probe_pattern = '([0-9]+)'"));
        Assert.Contains(strayPattern, d => d.Message.Contains("probe_pattern requires probe", StringComparison.Ordinal));
    }

    [Fact]
    public void VersionSourceMustBeExactlyOneOfDirnamePatternOrProbe()
    {
        var neither = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]"));
        Assert.Contains(neither, d => d.Message.Contains("one of dirname_pattern or probe is required", StringComparison.Ordinal));

        var both = ParseInvalid(DirnameManifest("p", "bazel", _root,
            "probe = [\"tool\", \"--version\"]\nprobe_pattern = '([0-9]+)'"));
        Assert.Contains(both, d => d.Message.Contains("not both", StringComparison.Ordinal));
    }

    [Fact]
    public void RegexFieldsMustCompile()
    {
        var badDirname = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "dirname_pattern = '('"));
        Assert.Contains(badDirname, d => d.Message.Contains("not a valid regular expression", StringComparison.Ordinal));

        var badProbe = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = [\"tool\"]", "probe_pattern = '['"));
        Assert.Contains(badProbe, d => d.Message.Contains("not a valid regular expression", StringComparison.Ordinal));
    }

    [Fact]
    public void PlaceholdersAreScopedAndRejectUnknownNames()
    {
        var probeVersion = ParseInvalid(string.Join("\n",
            "schema = 1", $"id = {Toml("p")}", $"tool = {Toml("bazel")}", $"roots = [{Toml(_root)}]",
            "probe = [\"tool\", \"--version\", \"{version}\"]", "probe_pattern = '([0-9]+)'"));
        Assert.Contains(probeVersion, d => d.Message.Contains("cannot use {version}", StringComparison.Ordinal));

        var unknown = ParseInvalid(DirnameManifest("p", "bazel", _root, "install = [\"mytool\", \"{nope}\"]"));
        Assert.Contains(unknown, d => d.Message.Contains("unknown placeholder {nope}", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownKeysTablesDuplicateKeysAndBadIdAreRejected()
    {
        var unknownKey = ParseInvalid(DirnameManifest("p", "bazel", _root, "timout = 5"));
        Assert.Contains(unknownKey, d => d.Message.Contains("unknown key 'timout'", StringComparison.Ordinal));

        var table = ParseInvalid("[inventory]\n" + DirnameManifest("p", "bazel", _root));
        Assert.Contains(table, d => d.Message.Contains("table headers are not supported", StringComparison.Ordinal));

        var duplicate = ParseInvalid(DirnameManifest("p", "bazel", _root, $"id = {Toml("again")}"));
        Assert.Contains(duplicate, d => d.Message.Contains("duplicate key 'id'", StringComparison.Ordinal));

        var badId = ParseInvalid(DirnameManifest("bad id!", "bazel", _root));
        Assert.Contains(badId, d => d.Message.Contains("id must start", StringComparison.Ordinal));

        var badNetwork = ParseInvalid(DirnameManifest("p", "bazel", _root, "install_requires_network = \"yes\""));
        Assert.Contains(badNetwork, d => d.Message.Contains("must be true or false", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicatePluginIdsSkipTheLaterManifestWithDiagnostic()
    {
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        WriteFile(plugins, "a.toml", DirnameManifest("same-id", "bazel", _root));
        WriteFile(plugins, "b.toml", DirnameManifest("SAME-ID", "pants", _root));

        var catalog = PluginCatalog.Load(plugins);
        var manifest = Assert.Single(catalog.Manifests);
        Assert.Equal("bazel", ToolKinds.Display(manifest.Tool));
        var diagnostic = Assert.Single(catalog.Diagnostics);
        Assert.Equal("plugin-duplicate-id", diagnostic.Code);
        Assert.Equal(Path.Combine(plugins, "b.toml"), diagnostic.FilePath);
    }

    [Fact]
    public void AbsentPluginsDirectoryIsEmptyCatalogWithoutDiagnostics()
    {
        var catalog = PluginCatalog.Load(Path.Combine(_root, "missing-plugins"));
        Assert.Empty(catalog.Manifests);
        Assert.Empty(catalog.Diagnostics);
    }

    // ------------------------------------------------------------------ install planning

    [Fact]
    public void InstallTemplateBecomesRunnableStepWithSubstitutionWhenNoBuiltInManagerApplies()
    {
        var versionsRoot = Path.Combine(_root, "bazel", "versions");
        Directory.CreateDirectory(Path.Combine(versionsRoot, "7.2.1"));
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);

        var template = "install = [\"mytool\", \"install\", \"{version}\", \"--root\", \"{root}\", \"--tool\", \"{tool}\"]\n" +
                       "install_requires_network = false\n" +
                       "pin = [\"mytool\", \"pin\", \"{version}\"]\n" +
                       "activate = [\"mytool\", \"activate\", \"{version}\"]";
        var text = DirnameManifest("plugin-bazel", "bazel", versionsRoot, template);
        WriteFile(plugins, "bazel.toml", text);

        var manifest = ParseValid(text);
        Assert.Equal(["mytool", "install", "7.2.1", "--root", versionsRoot, "--tool", "bazel"], manifest.RenderInstall("7.2.1"));
        Assert.Equal(["mytool", "pin", "7.2.1"], manifest.RenderPin("7.2.1"));
        Assert.Equal(["mytool", "activate", "7.2.1"], manifest.RenderActivate("7.2.1"));

        var catalog = PluginCatalog.Load(plugins);
        var view = MissingView(ToolKind.Bazel, "7.2.1", Path.Combine(_root, "project"));
        var plan = InstallPlanner.Build(view, plugins: catalog);
        var step = Assert.Single(plan.Steps);

        Assert.False(step.Manual);
        Assert.Equal("bazel", step.Tool);
        Assert.Equal("7.2.1", step.Version);
        Assert.Equal("mytool", step.FileName);
        Assert.Equal(["install", "7.2.1", "--root", versionsRoot, "--tool", "bazel"], step.Arguments);
        Assert.False(step.RequiresNetwork);
        Assert.Contains("plugin plugin-bazel", step.Description);
        Assert.Contains("pin: mytool pin 7.2.1", step.Hint);
        Assert.Contains("activate: mytool activate 7.2.1", step.Hint);

        var runner = new FakeRunner(_ => new ProcessResult { ExitCode = 0, StdOut = "installed" });
        var result = new ShimResolvingRunner(runner).Run(step.FileName!, step.Arguments, TimeSpan.FromSeconds(5));
        Assert.True(result.Succeeded);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("mytool", call.FileName);
        Assert.Equal(step.Arguments, call.Arguments);
    }

    [Fact]
    public void BuiltInManagerWinsOverPluginInstallTemplate()
    {
        var versionsRoot = Path.Combine(_root, "node-versions");
        Directory.CreateDirectory(Path.Combine(versionsRoot, "20.1.0"));
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        WriteFile(plugins, "node.toml", DirnameManifest("plugin-node", "node", versionsRoot,
            "install = [\"mytool\", \"install\", \"{version}\"]"));
        var catalog = PluginCatalog.Load(plugins);
        var missing = new MissingToolchain { Tool = ToolKind.Node, SuggestedVersion = "20.1.0" };

        var builtIn = InstallPlanner.BuildStep(missing, "asdf", catalog);
        Assert.False(builtIn.Manual);
        Assert.Equal("asdf", builtIn.FileName);
        Assert.Equal(["install", "nodejs", "20.1.0"], builtIn.Arguments);

        var plugin = InstallPlanner.BuildStep(missing, "manual", catalog);
        Assert.False(plugin.Manual);
        Assert.Equal("mytool", plugin.FileName);
        Assert.Equal(["install", "20.1.0"], plugin.Arguments);
    }

    [Fact]
    public void VersionChoiceAndRangeRequirementsStayManualWithPluginInstalled()
    {
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        WriteFile(plugins, "bazel.toml", DirnameManifest("plugin-bazel", "bazel", _root,
            "install = [\"mytool\", \"install\", \"{version}\"]"));
        var catalog = PluginCatalog.Load(plugins);

        var rangeView = MissingView(ToolKind.Bazel, ">=6 <8", Path.Combine(_root, "project"));
        var step = Assert.Single(InstallPlanner.Build(rangeView, plugins: catalog).Steps);
        Assert.True(step.Manual);
        Assert.Null(step.FileName);
        Assert.Contains("choose a version", step.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PinAndActivateWithoutInstallRemainManualHints()
    {
        var versionsRoot = Path.Combine(_root, "bazel", "versions");
        Directory.CreateDirectory(Path.Combine(versionsRoot, "7.2.1"));
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        var text = DirnameManifest("plugin-bazel", "bazel", versionsRoot,
            "pin = [\"mytool\", \"pin\", \"{version}\", \"--root\", \"{root}\"]\n" +
            "activate = [\"mytool\", \"activate\", \"{version}\"]");
        WriteFile(plugins, "bazel.toml", text);
        var manifest = ParseValid(text);
        Assert.Equal(["mytool", "pin", "7.2.1", "--root", versionsRoot], manifest.RenderPin("7.2.1"));
        Assert.Equal(["mytool", "activate", "7.2.1"], manifest.RenderActivate("7.2.1"));

        var catalog = PluginCatalog.Load(plugins);
        var view = MissingView(ToolKind.Bazel, "7.2.1", Path.Combine(_root, "project"));
        var step = Assert.Single(InstallPlanner.Build(view, plugins: catalog).Steps);

        Assert.True(step.Manual);
        Assert.Null(step.FileName);
        Assert.Contains($"pin: mytool pin 7.2.1 --root {versionsRoot}", step.Hint);
        Assert.Contains("activate: mytool activate 7.2.1", step.Hint);
    }

    [Fact]
    public void UnknownPlaceholderInProbeIsRejectedAndInstalledRootGlobUsesConcretePrefix()
    {
        var rootGlob = Path.Combine(_root, "tools", "*", "mytool", "versions");
        var manifest = ParseValid(DirnameManifest("plugin-bazel", "bazel", rootGlob,
            "install = [\"mytool\", \"install\", \"{version}\", \"--root\", \"{root}\"]"));
        Assert.Equal(Path.Combine(_root, "tools"), manifest.PrimaryRoot);
        Assert.Equal(["mytool", "install", "3.0.0", "--root", Path.Combine(_root, "tools")], manifest.RenderInstall("3.0.0"));
    }

    // ------------------------------------------------------------------ support output

    [Fact]
    public void SupportOutputListsPluginToolsWithoutClaimingBuiltInInventory()
    {
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        WriteFile(plugins, "bazel.toml", string.Join("\n",
            "schema = 1",
            $"id = {Toml("bazel-plugin")}",
            $"tool = {Toml("bazel")}",
            $"display_name = {Toml("Bazel Custom")}",
            $"description = {Toml("Custom Bazel installs")}",
            $"roots = [{Toml(_root)}]",
            DirnamePatternLine));
        WriteFile(plugins, "broken.toml", "schema = 1\nid = \"broken\"\n");

        var catalog = PluginCatalog.Load(plugins);
        Assert.Single(catalog.Manifests);
        Assert.NotEmpty(catalog.Diagnostics);

        var (jsonExit, json) = InvokeSupport(["support", "--json"], catalog);
        Assert.Equal(0, jsonExit);
        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            var plugin = Assert.Single(root.GetProperty("plugins").EnumerateArray().ToList());
            Assert.Equal("bazel-plugin", plugin.GetProperty("id").GetString());
            Assert.Equal("bazel", plugin.GetProperty("tool").GetString());
            Assert.Equal("Bazel Custom", plugin.GetProperty("displayName").GetString());
            Assert.Equal("Custom Bazel installs", plugin.GetProperty("description").GetString());
            Assert.Equal("bazel-plugin", plugin.GetProperty("manager").GetString());
            Assert.False(plugin.GetProperty("installable").GetBoolean());
            Assert.Equal([_root], plugin.GetProperty("roots").EnumerateArray().Select(value => value.GetString()!).ToList());
            Assert.Equal(Path.Combine(plugins, "bazel.toml"), plugin.GetProperty("manifest").GetString());

            var bazelEntry = root.GetProperty("tools").EnumerateArray()
                .Single(entry => entry.GetProperty("tool").GetString() == "bazel");
            Assert.False(bazelEntry.GetProperty("inventoried").GetBoolean());
            Assert.True(bazelEntry.GetProperty("plugin").GetBoolean());
            Assert.Equal("advisory", bazelEntry.GetProperty("category").GetString());

            var diagnostics = root.GetProperty("pluginDiagnostics").EnumerateArray().ToList();
            Assert.NotEmpty(diagnostics);
            Assert.All(diagnostics, diagnostic =>
            {
                Assert.Equal("plugin-invalid", diagnostic.GetProperty("code").GetString());
                Assert.Equal("warning", diagnostic.GetProperty("severity").GetString());
                Assert.StartsWith("plugin manifest skipped:", diagnostic.GetProperty("message").GetString());
                Assert.Equal(Path.Combine(plugins, "broken.toml"), diagnostic.GetProperty("file").GetString());
            });
        }

        var (textExit, text) = InvokeSupport(["support"], catalog);
        Assert.Equal(0, textExit);
        var plain = Regex.Replace(text, "\u001b\\[[0-9;]*m", "");
        Assert.Contains("tool bazel", plain);
        Assert.Contains("Bazel Custom", plain);
        Assert.Contains("plugin manifest skipped:", plain);
        Assert.Contains(Path.Combine(plugins, "broken.toml"), plain);

        // Without plugins the text output stays clean of the plugins section.
        var (emptyExit, emptyText) = InvokeSupport(["support"], PluginCatalog.Empty);
        Assert.Equal(0, emptyExit);
        Assert.DoesNotContain("user-supplied TOML manifests", Regex.Replace(emptyText, "\u001b\\[[0-9;]*m", ""));
    }

    // ------------------------------------------------------------------ helpers

    private static (int Exit, string Output) InvokeSupport(string[] argv, PluginCatalog catalog)
    {
        var original = Console.Out;
        var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            var exit = Commands.Support(Args.Parse(argv), catalog);
            return (exit, output.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    private static MachineView MissingView(ToolKind tool, string constraint, string projectPath) => MachineView.Build(new IndexSnapshot
    {
        Projects =
        [
            new ProjectRecord
            {
                Key = projectPath,
                Path = projectPath,
                Name = "app",
                Requirements = [Requirement.Declared(tool, constraint, Provenance.FileOf("project-file"))]
            }
        ]
    });

    private static string DirnameManifest(string id, string tool, string root, string extra = "")
    {
        var lines = new List<string>
        {
            "schema = 1",
            $"id = {Toml(id)}",
            $"tool = {Toml(tool)}",
            $"roots = [{Toml(root)}]",
            DirnamePatternLine
        };
        if (extra.Length > 0) lines.Add(extra);
        return string.Join("\n", lines);
    }

    private static string ValidManifest(bool removeSchema = false, int schema = 1)
    {
        var lines = new List<string>();
        if (!removeSchema) lines.Add($"schema = {schema}");
        lines.Add($"id = {Toml("plugin-bazel")}");
        lines.Add($"tool = {Toml("bazel")}");
        lines.Add($"roots = [{Toml(Path.Combine(Path.GetTempPath(), "devtools-plugin-valid"))}]");
        lines.Add(DirnamePatternLine);
        return string.Join("\n", lines);
    }

    private static string Toml(string value) =>
        "\"" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal) + "\"";

    private static PluginManifest ParseValid(string text)
    {
        var result = PluginManifestParser.Parse(text, "test.toml");
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(result.Manifest);
        return result.Manifest!;
    }

    private static IReadOnlyList<Diagnostic> ParseInvalid(string text)
    {
        var result = PluginManifestParser.Parse(text, "test.toml");
        Assert.False(result.Succeeded);
        Assert.Null(result.Manifest);
        Assert.NotEmpty(result.Diagnostics);
        Assert.All(result.Diagnostics, d => Assert.Equal("plugin-invalid", d.Code));
        Assert.All(result.Diagnostics, d => Assert.Equal("test.toml", d.FilePath));
        return result.Diagnostics;
    }

    private static void WriteFile(string directory, string name, string content) =>
        File.WriteAllText(Path.Combine(directory, name), content);

    private static bool SamePath(string? left, string? right)
    {
        if (left is null || right is null) return false;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private sealed record ProcessCall(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout, string? WorkingDirectory);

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
}
