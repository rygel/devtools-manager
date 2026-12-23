using DevTools.Core.Model;
using DevTools.Scan;
using Xunit;
using static DevTools.Core.Model.RequirementStrength;

namespace DevTools.Tests;

/// <summary>
/// Labelled synthetic corpus for project detection and requirement extraction.
///
/// The corpus is generated deterministically in a temp directory so the ground truth
/// (project directory, expected ecosystems and exact extracted requirements) lives next
/// to the generator and cannot drift from the fixture files. It covers every documented
/// Tier 1 pin form in ECOSYSTEMS.md plus representative Tier 2 detection-only ecosystems,
/// and deliberately plants fixture/sample/vendor/node_modules/build-output traps.
/// </summary>
public sealed class CorpusTests : IDisposable
{
    private const int MinimumProjects = 120;
    private const double MinimumRecall = 0.97;
    private const double MinimumPrecision = 0.97;
    private const double MinimumRequirementCorrectness = 0.99;

    private readonly string _root;
    private readonly List<CorpusProject> _projects;
    private readonly List<TrapCase> _traps;

    public CorpusTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "devtools-tests", "corpus-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_root);
        _projects = BuildCorpus();
        _traps = BuildTraps();
        WriteCorpus();
    }

    [Fact]
    public void DetectionRecallPrecisionAndEcosystemsMeetGate()
    {
        var projects = Scan();
        var active = projects.Where(p => p.State == ProjectState.Active).ToList();

        var expectedPaths = _projects
            .Select(p => Normalize(FullPath(p.RelativePath)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var activeByPath = active
            .GroupBy(p => Normalize(p.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var truePositives = expectedPaths.Count(activeByPath.ContainsKey);
        var falseNegatives = expectedPaths
            .Where(path => !activeByPath.ContainsKey(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var falsePositives = activeByPath.Keys
            .Where(path => !expectedPaths.Contains(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var recall = expectedPaths.Count == 0 ? 0 : (double)truePositives / expectedPaths.Count;
        var precision = activeByPath.Count == 0 ? 0 : (double)truePositives / activeByPath.Count;
        var summary =
            $"Corpus: {_projects.Count} labelled projects + {_traps.Count} trap layouts; " +
            $"active={activeByPath.Count}, TP={truePositives}, FN={falseNegatives.Count}, FP={falsePositives.Count}; " +
            $"recall={recall:P2} (gate >= {MinimumRecall:P0}), precision={precision:P2} (gate >= {MinimumPrecision:P0})";

        Assert.True(_projects.Count >= MinimumProjects,
            $"Corpus has {_projects.Count} labelled projects; gate requires at least {MinimumProjects}.");

        Assert.True(recall >= MinimumRecall,
            summary + Environment.NewLine + "False negatives: " + DescribeRelative(falseNegatives, _root));

        Assert.True(precision >= MinimumPrecision,
            summary + Environment.NewLine + "False positives: " + DescribeRelative(falsePositives, _root));

        var ecosystemFailures = _projects
            .Select(expected =>
            {
                var path = Normalize(FullPath(expected.RelativePath));
                if (!activeByPath.TryGetValue(path, out var actual)) return null;

                var missing = expected.Ecosystems.Where(e => !actual.Ecosystems.Contains(e)).ToList();
                return missing.Count == 0
                    ? null
                    : $"{expected.RelativePath}: missing ecosystems [{string.Join(", ", missing)}], actual [{string.Join(", ", actual.Ecosystems)}]";
            })
            .Where(failure => failure is not null)
            .ToList();

        Assert.True(ecosystemFailures.Count == 0,
            summary + Environment.NewLine + "Ecosystem mismatches:" + Environment.NewLine +
            string.Join(Environment.NewLine, ecosystemFailures.Take(20)));

        var trapRoot = Normalize(FullPath("traps")) + "/";
        var trapCandidates = _traps
            .Select(trap => Normalize(FullPath(trap.RelativePath)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeTraps = activeByPath.Keys
            .Where(path => trapCandidates.Contains(path) ||
                           path.StartsWith(trapRoot, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.True(activeTraps.Count == 0,
            summary + Environment.NewLine +
            "Trap directories became active projects: " + DescribeRelative(activeTraps, _root));
    }

    [Fact]
    public void RequirementExtractionMatchesDocumentedPinForms()
    {
        var projects = Scan();
        var activeByPath = projects
            .Where(p => p.State == ProjectState.Active)
            .GroupBy(p => Normalize(p.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var matchedProjects = 0;
        var expectedRequirementCount = 0;
        var failures = new List<string>();

        foreach (var expected in _projects)
        {
            expectedRequirementCount += expected.Requirements.Count;

            var path = Normalize(FullPath(expected.RelativePath));
            if (!activeByPath.TryGetValue(path, out var actual))
            {
                failures.Add($"{expected.RelativePath}: not detected as an active project");
                continue;
            }

            var expectedSignatures = expected.Requirements
                .Select(Signature)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            var actualSignatures = actual.Requirements
                .Select(Signature)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();

            if (expectedSignatures.SequenceEqual(actualSignatures, StringComparer.Ordinal))
            {
                matchedProjects++;
                continue;
            }

            failures.Add(
                $"{expected.RelativePath}: expected [{string.Join(" | ", expectedSignatures)}] " +
                $"but got [{string.Join(" | ", actualSignatures)}]");
        }

        var correctness = _projects.Count == 0 ? 0 : (double)matchedProjects / _projects.Count;
        var summary =
            $"Corpus: {_projects.Count} labelled projects ({expectedRequirementCount} expected requirement tuples); " +
            $"projects with exact requirement match={matchedProjects}/{_projects.Count}, " +
            $"requirement correctness={correctness:P2} " +
            $"(gate >= {MinimumRequirementCorrectness:P0}); mismatches={failures.Count}";

        Assert.True(correctness >= MinimumRequirementCorrectness,
            summary + Environment.NewLine +
            string.Join(Environment.NewLine, failures.Take(25)));
    }

    private List<ProjectRecord> Scan()
    {
        var options = new ScanOptions
        {
            Roots = [_root],
            MaxDepth = 12,
            MaxParallelism = 2,
            ReadGitMetadata = false
        };

        var walk = new DirectoryWalker().Walk(options);
        return new ProjectScanner().Build(walk, options);
    }

    private string FullPath(string relative) =>
        Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string Normalize(string path) =>
        Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');

    private static string DescribeRelative(IEnumerable<string> paths, string root)
    {
        var prefix = Normalize(root) + "/";
        var relative = paths
            .Select(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path[prefix.Length..] : path)
            .Take(20)
            .ToList();
        return relative.Count == 0 ? "(none)" : string.Join(", ", relative);
    }

    private static string Signature(ExpectedRequirement requirement) =>
        $"{requirement.Tool}={requirement.Raw} [{requirement.Strength}] {requirement.SourceFile}" +
        (requirement.RollForward is null ? "" : $" rollForward={requirement.RollForward}");

    private static string Signature(Requirement requirement) =>
        $"{requirement.Tool}={requirement.Raw} [{requirement.Strength}] {requirement.Provenance.FilePath ?? ""}" +
        (requirement.RollForward is null ? "" : $" rollForward={requirement.RollForward}");

    private void WriteCorpus()
    {
        foreach (var project in _projects)
        foreach (var (file, content) in project.Files)
            WriteFile(Path.Combine(project.RelativePath, file), content);

        foreach (var trap in _traps)
        foreach (var (file, content) in trap.Files)
            WriteFile(Path.Combine(trap.RelativePath, file), content);
    }

    private void WriteFile(string relative, string content)
    {
        var path = FullPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed record ExpectedRequirement(
        ToolKind Tool,
        string Raw,
        RequirementStrength Strength,
        string SourceFile,
        string? RollForward = null);

    private sealed record CorpusProject(
        string RelativePath,
        IReadOnlyList<Ecosystem> Ecosystems,
        IReadOnlyList<ExpectedRequirement> Requirements,
        IReadOnlyList<(string File, string Content)> Files);

    private sealed record TrapCase(
        string RelativePath,
        IReadOnlyList<(string File, string Content)> Files);

    private static ExpectedRequirement R(
        ToolKind tool,
        string raw,
        RequirementStrength strength,
        string file,
        string? rollForward = null) =>
        new(tool, raw, strength, file, rollForward);

    private static List<TrapCase> BuildTraps() =>
    [
        // Pruned by the walker: dependency and build-output directories.
        Trap("traps/node_modules/left-pad", ("package.json", """{"name":"left-pad"}""")),
        Trap("traps/deno-cache/node_modules/remote", ("deno.json", "{}")),
        Trap("traps/php-vendor/vendor/acme/lib", ("composer.json", """{"name":"acme/lib"}""")),
        Trap("traps/go-vendor/vendor/example.com/dep", ("go.mod", "module example.com/dep\n")),
        Trap("traps/build/target/debug", ("Cargo.toml", "[package]\nname = \"debug-dep\"\n")),
        Trap("traps/python-project/.venv/lib/python3.12", ("pyproject.toml", "[project]\nname = \"venv-pkg\"\n")),

        // Suppressed by confidence scoring: fixtures, testdata, mocks and samples.
        Trap("traps/fixtures/node-service", ("package.json", """{"name":"fixture-node-service"}""")),
        Trap("traps/test/fixtures/java-service", ("pom.xml", "<project><artifactId>fixture-java</artifactId></project>\n")),
        Trap("traps/testdata/python-service", ("pyproject.toml", "[project]\nname = \"testdata-python\"\n")),
        Trap("traps/test-data/rust-service", ("Cargo.toml", "[package]\nname = \"test-data-rust\"\n")),
        Trap("traps/__fixtures__/go-service", ("go.mod", "module example.com/fixture\n\ngo 1.22\n")),
        Trap("traps/mocks/node-mock", ("package.json", """{"name":"mock-package"}""")),
        Trap("traps/examples/demo-web", ("package.json", """{"name":"example-web"}""")),
        Trap("traps/samples/cli-tool", ("package.json", """{"name":"sample-cli"}""")),
        Trap("traps/sample/node-sample", ("package.json", """{"name":"sample-node"}""")),
        Trap("traps/example/legacy-app", ("package.json", """{"name":"example-legacy"}""")),

        // Traps nested inside real projects: dependency, venv, build output and fixture paths.
        Trap("projects/node/pnpm-workspace/node_modules/left-pad", ("package.json", """{"name":"nested-dep"}""")),
        Trap("projects/python/pyproject-pep440/.venv/lib/python3.12", ("pyproject.toml", "[project]\nname = \"nested-venv\"\n")),
        Trap("projects/php/composer-caret/vendor/acme/lib", ("composer.json", """{"name":"nested/vendor"}""")),
        Trap("projects/dotnet/csproj-net8/bin/Debug", ("global.json", """{"sdk":{"version":"8.0.100"}}""")),
        Trap("projects/dotnet/csproj-net8/obj/Release", ("global.json", """{"sdk":{"version":"8.0.100"}}""")),
        Trap("projects/node/nvmrc-exact/test/fixtures/sample", ("package.json", """{"name":"nested-fixture"}"""))
    ];

    private static TrapCase Trap(string relativePath, params (string File, string Content)[] files) =>
        new(relativePath, files);

    private static List<CorpusProject> BuildCorpus()
    {
        var list = new List<CorpusProject>();

        void Add(
            string relativePath,
            Ecosystem[] ecosystems,
            ExpectedRequirement[] requirements,
            params (string File, string Content)[] files) =>
            list.Add(new CorpusProject("projects/" + relativePath, ecosystems, requirements, files));

        // ---------------------------------------------------------------- Node
        Add("node/nvmrc-exact", [Ecosystem.Node],
            [R(ToolKind.Node, "18.20.2", Pinned, ".nvmrc")],
            (".nvmrc", "18.20.2\n"));

        Add("node/nvmrc-lts-iron", [Ecosystem.Node],
            [R(ToolKind.Node, "lts/iron", Pinned, ".nvmrc")],
            (".nvmrc", "lts/iron\n"),
            ("package.json", """{"name":"iron-app","private":true}"""));

        Add("node/nvmrc-lts-star", [Ecosystem.Node],
            [R(ToolKind.Node, "lts/*", Pinned, ".nvmrc")],
            (".nvmrc", "lts/*\n"));

        Add("node/node-version", [Ecosystem.Node],
            [R(ToolKind.Node, "20.11.0", Pinned, ".node-version")],
            (".node-version", "20.11.0\n"));

        Add("node/engines-range", [Ecosystem.Node],
            [R(ToolKind.Node, ">=18 <21", Advisory, "package.json")],
            ("package.json", """{"name":"range-app","engines":{"node":">=18 <21"}}"""));

        Add("node/engines-with-npm", [Ecosystem.Node],
            [
                R(ToolKind.Node, ">=20", Advisory, "package.json"),
                R(ToolKind.Npm, ">=10", Advisory, "package.json")
            ],
            ("package.json", """{"name":"npm-range-app","engines":{"node":">=20","npm":">=10"}}"""));

        Add("node/corepack-pnpm", [Ecosystem.Node],
            [R(ToolKind.Pnpm, "9.1.0", Declared, "package.json")],
            ("package.json", """{"name":"pnpm-app","packageManager":"pnpm@9.1.0"}"""));

        Add("node/corepack-yarn-sha", [Ecosystem.Node],
            [R(ToolKind.Yarn, "4.2.2", Declared, "package.json")],
            ("package.json", """{"name":"yarn-app","packageManager":"yarn@4.2.2+sha256.abc123"}"""));

        Add("node/corepack-bun", [Ecosystem.Node],
            [R(ToolKind.Bun, "1.1.20", Declared, "package.json")],
            ("package.json", """{"name":"bun-app","packageManager":"bun@1.1.20"}"""));

        Add("node/volta", [Ecosystem.Node],
            [R(ToolKind.Node, "20.11.0", Pinned, "package.json")],
            ("package.json", """{"name":"volta-app","volta":{"node":"20.11.0"}}"""));

        Add("node/package-lock", [Ecosystem.Node],
            [],
            ("package.json", """{"name":"npm-lock-app"}"""),
            ("package-lock.json", "{}\n"));

        Add("node/pnpm-lock", [Ecosystem.Node],
            [R(ToolKind.Pnpm, "*", Advisory, "pnpm-lock.yaml")],
            ("package.json", """{"name":"pnpm-lock-app"}"""),
            ("pnpm-lock.yaml", "lockfileVersion: '6.0'\n"));

        Add("node/yarn-lock", [Ecosystem.Node],
            [R(ToolKind.Yarn, "*", Advisory, "yarn.lock")],
            ("package.json", """{"name":"yarn-lock-app"}"""),
            ("yarn.lock", "# yarn lockfile v1\n"));

        Add("node/bun-lock", [Ecosystem.Node],
            [R(ToolKind.Bun, "*", Advisory, "bun.lock")],
            ("package.json", """{"name":"bun-lock-app"}"""),
            ("bun.lock", "{}\n"));

        Add("node/tool-versions", [Ecosystem.Node],
            [R(ToolKind.Node, "20.11.0", Pinned, ".tool-versions")],
            ("package.json", """{"name":"asdf-node-app"}"""),
            (".tool-versions", "nodejs 20.11.0\n"));

        Add("node/pnpm-workspace", [Ecosystem.Node],
            [],
            ("pnpm-workspace.yaml", "packages:\n  - 'packages/*'\n"));

        // ---------------------------------------------------------------- Deno
        Add("deno/dvmrc", [Ecosystem.Deno],
            [R(ToolKind.Deno, "2.6.9", Pinned, ".dvmrc")],
            ("deno.json", """{"name":"@acme/api"}"""),
            (".dvmrc", "2.6.9\n"));

        Add("deno/deno-json", [Ecosystem.Deno],
            [],
            ("deno.json", """{"name":"@acme/tasks"}"""));

        Add("deno/deno-jsonc", [Ecosystem.Deno],
            [],
            ("deno.jsonc", """{"name":"@acme/edge"}"""));

        Add("deno/deno-lock", [Ecosystem.Deno],
            [],
            ("deno.json", """{"name":"@acme/locked"}"""),
            ("deno.lock", "{}\n"));

        Add("deno/tool-versions", [Ecosystem.Deno],
            [R(ToolKind.Deno, "2.6.9", Pinned, ".tool-versions")],
            ("deno.json", "{}"),
            (".tool-versions", "deno 2.6.9\n"));

        // ------------------------------------------------- Java / Gradle / Maven
        Add("java/pom-release-17", [Ecosystem.Java],
            [R(ToolKind.Jdk, "17", Declared, "pom.xml")],
            ("pom.xml", """
                <project>
                  <groupId>com.acme</groupId>
                  <artifactId>java-17-service</artifactId>
                  <properties><maven.compiler.release>17</maven.compiler.release></properties>
                </project>
                """));

        Add("java/pom-release-1-8", [Ecosystem.Java],
            [R(ToolKind.Jdk, "8", Declared, "pom.xml")],
            ("pom.xml", """
                <project>
                  <artifactId>legacy-java</artifactId>
                  <properties><maven.compiler.release>1.8</maven.compiler.release></properties>
                </project>
                """));

        Add("java/pom-java-version-21", [Ecosystem.Java],
            [R(ToolKind.Jdk, "21", Declared, "pom.xml")],
            ("pom.xml", """
                <project>
                  <artifactId>java-21-service</artifactId>
                  <properties><java.version>21</java.version></properties>
                </project>
                """));

        Add("java/pom-source-11", [Ecosystem.Java],
            [R(ToolKind.Jdk, "11", Declared, "pom.xml")],
            ("pom.xml", """
                <project>
                  <artifactId>java-11-service</artifactId>
                  <properties><maven.compiler.source>11</maven.compiler.source></properties>
                </project>
                """));

        Add("java/pom-kotlin-21", [Ecosystem.Java],
            [
                R(ToolKind.Jdk, "21", Declared, "pom.xml"),
                R(ToolKind.Kotlin, "1.9.24", Declared, "pom.xml")
            ],
            ("pom.xml", """
                <project>
                  <artifactId>kotlin-maven</artifactId>
                  <properties>
                    <maven.compiler.release>21</maven.compiler.release>
                    <kotlin.version>1.9.24</kotlin.version>
                  </properties>
                </project>
                """));

        Add("java/gradle-wrapper-8-5", [Ecosystem.Java],
            [R(ToolKind.Gradle, "8.5", Pinned, "gradle/wrapper/gradle-wrapper.properties")],
            ("build.gradle", "plugins {\n    id 'java'\n}\n"),
            ("gradle/wrapper/gradle-wrapper.properties",
                "distributionBase=GRADLE_USER_HOME\n" +
                "distributionUrl=https\\://services.gradle.org/distributions/gradle-8.5-bin.zip\n"));

        Add("java/gradle-toolchain-21", [Ecosystem.Java],
            [R(ToolKind.Jdk, "21", Declared, "build.gradle.kts")],
            ("build.gradle.kts", """
                java {
                    toolchain {
                        languageVersion = JavaLanguageVersion.of(21)
                    }
                }
                """));

        Add("java/gradle-jvm-toolchain-17", [Ecosystem.Java],
            [R(ToolKind.Jdk, "17", Declared, "build.gradle.kts")],
            ("build.gradle.kts", "kotlin {\n    jvmToolchain(17)\n}\n"));

        Add("java/gradle-kotlin-plugin", [Ecosystem.Java],
            [R(ToolKind.Kotlin, "2.0.20", Declared, "build.gradle.kts")],
            ("build.gradle.kts", "plugins {\n    kotlin(\"jvm\") version \"2.0.20\"\n}\n"));

        Add("java/gradle-kotlin-id", [Ecosystem.Java],
            [R(ToolKind.Kotlin, "1.9.24", Declared, "build.gradle")],
            ("build.gradle", "plugins {\n    id 'org.jetbrains.kotlin.jvm' version '1.9.24'\n}\n"));

        Add("java/gradle-catalog", [Ecosystem.Java],
            [R(ToolKind.Kotlin, "2.1.20", Declared, "gradle/libs.versions.toml")],
            ("build.gradle.kts", "plugins {\n    alias(libs.plugins.kotlin.jvm)\n}\n"),
            ("gradle/libs.versions.toml", """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        Add("java/sdkmanrc", [Ecosystem.Java],
            [
                R(ToolKind.Jdk, "21.0.2-tem", Pinned, ".sdkmanrc"),
                R(ToolKind.Gradle, "8.5", Pinned, ".sdkmanrc")
            ],
            (".sdkmanrc", "java=21.0.2-tem\ngradle=8.5\n"));

        Add("java/java-version", [Ecosystem.Java],
            [R(ToolKind.Jdk, "21.0.2-tem", Pinned, ".java-version")],
            (".java-version", "21.0.2-tem\n"));

        Add("java/maven-wrapper-3-9-6", [Ecosystem.Java],
            [R(ToolKind.Maven, "3.9.6", Pinned, ".mvn/wrapper/maven-wrapper.properties")],
            ("pom.xml", "<project><artifactId>maven-wrapper-app</artifactId></project>\n"),
            (".mvn/wrapper/maven-wrapper.properties",
                "distributionUrl=https\\://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.6/apache-maven-3.9.6-bin.zip\n"));

        // --------------------------------------------------------------- .NET
        Add("dotnet/global-json-rollforward", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "8.0.100", Pinned, "global.json", "latestFeature")],
            ("global.json", """{"sdk":{"version":"8.0.100","rollForward":"latestFeature"}}"""));

        Add("dotnet/csproj-net8", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "8.0", Advisory, "App.csproj")],
            ("App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                </Project>
                """));

        Add("dotnet/csproj-net8-windows", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "8.0", Advisory, "App.csproj")],
            ("App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0-windows</TargetFramework></PropertyGroup>
                </Project>
                """));

        Add("dotnet/csproj-netcoreapp3-1", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "3.1", Advisory, "Legacy.csproj")],
            ("Legacy.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netcoreapp3.1</TargetFramework></PropertyGroup>
                </Project>
                """));

        Add("dotnet/fsproj-net9", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "9.0", Advisory, "App.fsproj")],
            ("App.fsproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
                </Project>
                """));

        Add("dotnet/global-plus-csproj", [Ecosystem.DotNet],
            [
                R(ToolKind.DotNetSdk, "9.0.100", Pinned, "global.json"),
                R(ToolKind.DotNetSdk, "8.0", Advisory, "Library.csproj")
            ],
            ("global.json", """{"sdk":{"version":"9.0.100"}}"""),
            ("Library.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                </Project>
                """));

        Add("dotnet/solution-only", [Ecosystem.DotNet],
            [],
            ("App.slnx", "<Solution>\n  <Project Path=\"App.csproj\" />\n</Solution>\n"));

        Add("dotnet/directory-build-props", [Ecosystem.DotNet],
            [R(ToolKind.DotNetSdk, "8.0", Advisory, "Directory.Build.props")],
            ("Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """));

        // ------------------------------------------------------------- Python
        Add("python/pyproject-pep440", [Ecosystem.Python],
            [R(ToolKind.Python, ">=3.11,<4", Declared, "pyproject.toml")],
            ("pyproject.toml", """
                [project]
                name = "data-pipeline"
                requires-python = ">=3.11,<4"
                """));

        Add("python/pyproject-tilde", [Ecosystem.Python],
            [R(ToolKind.Python, "~=3.10", Declared, "pyproject.toml")],
            ("pyproject.toml", """
                [project]
                name = "tilde-app"
                requires-python = "~=3.10"
                """));

        Add("python/poetry-python", [Ecosystem.Python],
            [R(ToolKind.Python, "^3.11", Declared, "pyproject.toml")],
            ("pyproject.toml", """
                [tool.poetry]
                name = "poetry-app"
                [tool.poetry.dependencies]
                python = "^3.11"
                """));

        Add("python/python-version-exact", [Ecosystem.Python],
            [R(ToolKind.Python, "3.12.4", Pinned, ".python-version")],
            (".python-version", "3.12.4\n"));

        Add("python/python-version-multiline", [Ecosystem.Python],
            [R(ToolKind.Python, "3.11.9", Pinned, ".python-version")],
            (".python-version", "# active interpreter\n3.11.9\n3.10.14\n"));

        Add("python/pipfile-version", [Ecosystem.Python],
            [R(ToolKind.Python, "3.12", Declared, "Pipfile")],
            ("Pipfile", """
                [requires]
                python_version = "3.12"
                """));

        Add("python/pipfile-full-version", [Ecosystem.Python],
            [R(ToolKind.Python, "3.11.8", Declared, "Pipfile")],
            ("Pipfile", """
                [requires]
                python_full_version = "3.11.8"
                """));

        Add("python/uv-lock", [Ecosystem.Python],
            [
                R(ToolKind.Python, ">=3.11", Declared, "pyproject.toml"),
                R(ToolKind.Uv, "*", Advisory, "uv.lock")
            ],
            ("pyproject.toml", """
                [project]
                name = "uv-app"
                requires-python = ">=3.11"
                """),
            ("uv.lock", "version = 1\n"));

        Add("python/requirements-only", [Ecosystem.Python],
            [],
            ("requirements.txt", "requests==2.31.0\n"));

        Add("python/setup-py-only", [Ecosystem.Python],
            [],
            ("setup.py", "from setuptools import setup\nsetup(name='demo')\n"));

        // ----------------------------------------------------------------- Go
        Add("go/toolchain-directive", [Ecosystem.Go],
            [
                R(ToolKind.Go, ">= 1.22.1", Declared, "go.mod"),
                R(ToolKind.Go, "1.22.3", Pinned, "go.mod")
            ],
            ("go.mod", """
                module github.com/acme/thing

                go 1.22.1

                toolchain go1.22.3
                """));

        Add("go/go-floor", [Ecosystem.Go],
            [R(ToolKind.Go, ">= 1.22.1", Declared, "go.mod")],
            ("go.mod", "module github.com/acme/floor\n\ngo 1.22.1\n"));

        Add("go/go-floor-patch", [Ecosystem.Go],
            [R(ToolKind.Go, ">= 1.23.0", Declared, "go.mod")],
            ("go.mod", "module github.com/acme/patch\n\ngo 1.23.0\n"));

        Add("go/module-only", [Ecosystem.Go],
            [],
            ("go.mod", "module example.com/demo\n"));

        Add("go/work-file", [Ecosystem.Go],
            [],
            ("go.work", "go 1.22.0\n\nuse ./api\n"));

        Add("go/toolchain-crlf", [Ecosystem.Go],
            [
                R(ToolKind.Go, ">= 1.21.5", Declared, "go.mod"),
                R(ToolKind.Go, "1.21.7", Pinned, "go.mod")
            ],
            ("go.mod", "module github.com/acme/crlf\r\n\r\ngo 1.21.5\r\n\r\ntoolchain go1.21.7\r\n"));

        Add("go/go-1-27", [Ecosystem.Go],
            [R(ToolKind.Go, ">= 1.27.0", Declared, "go.mod")],
            ("go.mod", "module github.com/acme/new-go\n\ngo 1.27.0\n"));

        // --------------------------------------------------------------- Rust
        Add("rust/toolchain-toml", [Ecosystem.Rust],
            [R(ToolKind.Rustc, "1.76.0", Pinned, "rust-toolchain.toml")],
            ("rust-toolchain.toml", """
                [toolchain]
                channel = "1.76.0"
                components = ["clippy", "rustfmt"]
                """));

        Add("rust/toolchain-toml-stable", [Ecosystem.Rust],
            [R(ToolKind.Rustc, "stable", Pinned, "rust-toolchain.toml")],
            ("rust-toolchain.toml", """
                [toolchain]
                channel = "stable"
                """));

        Add("rust/toolchain-file", [Ecosystem.Rust],
            [R(ToolKind.Rustc, "1.75.0", Pinned, "rust-toolchain")],
            ("rust-toolchain", "1.75.0\n"));

        Add("rust/cargo-rust-version", [Ecosystem.Rust],
            [R(ToolKind.Rustc, "1.75", Advisory, "Cargo.toml")],
            ("Cargo.toml", """
                [package]
                name = "engine"
                version = "0.1.0"
                rust-version = "1.75"
                """));

        Add("rust/cargo-workspace", [Ecosystem.Rust],
            [],
            ("Cargo.toml", """
                [workspace]
                members = ["crates/*"]
                """));

        Add("rust/toolchain-plus-cargo", [Ecosystem.Rust],
            [
                R(ToolKind.Rustc, "1.78.0", Pinned, "rust-toolchain.toml"),
                R(ToolKind.Rustc, "1.75", Advisory, "Cargo.toml")
            ],
            ("rust-toolchain.toml", """
                [toolchain]
                channel = "1.78.0"
                """),
            ("Cargo.toml", """
                [package]
                name = "mixed-rust"
                version = "0.1.0"
                rust-version = "1.75"
                """));

        Add("rust/cargo-package-only", [Ecosystem.Rust],
            [],
            ("Cargo.toml", """
                [package]
                name = "plain-rust"
                version = "0.1.0"
                """));

        // -------------------------------------------------------------- Ruby
        Add("ruby/ruby-version", [Ecosystem.Ruby],
            [R(ToolKind.Ruby, "3.3.1", Pinned, ".ruby-version")],
            (".ruby-version", "3.3.1\n"));

        Add("ruby/rbenv-prefix", [Ecosystem.Ruby],
            [R(ToolKind.Ruby, "3.2.2", Pinned, ".ruby-version")],
            (".ruby-version", "ruby-3.2.2\n"));

        Add("ruby/gemfile-ruby", [Ecosystem.Ruby],
            [R(ToolKind.Ruby, "3.2.2", Declared, "Gemfile")],
            ("Gemfile", """
                source "https://rubygems.org"
                ruby "3.2.2"
                gem "rails", "~> 7.1"
                """));

        Add("ruby/gemfile-and-version", [Ecosystem.Ruby],
            [
                R(ToolKind.Ruby, "3.3.1", Pinned, ".ruby-version"),
                R(ToolKind.Ruby, "3.3.0", Declared, "Gemfile")
            ],
            (".ruby-version", "3.3.1\n"),
            ("Gemfile", "source \"https://rubygems.org\"\nruby \"3.3.0\"\n"));

        Add("ruby/rakefile-only", [Ecosystem.Ruby],
            [],
            ("Rakefile", "task :default do\nend\n"));

        Add("ruby/gemfile-only", [Ecosystem.Ruby],
            [],
            ("Gemfile", "source \"https://rubygems.org\"\ngem \"rack\"\n"));

        Add("ruby/ruby-version-comment", [Ecosystem.Ruby],
            [R(ToolKind.Ruby, "3.3.1", Pinned, ".ruby-version")],
            (".ruby-version", "# pinned\n3.3.1\n"));

        // --------------------------------------------------------------- PHP
        Add("php/composer-caret", [Ecosystem.Php],
            [R(ToolKind.Php, "^8.2", Declared, "composer.json")],
            ("composer.json", """{"name":"acme/site","require":{"php":"^8.2"}}"""));

        Add("php/composer-range", [Ecosystem.Php],
            [R(ToolKind.Php, ">=8.0 <9.0", Declared, "composer.json")],
            ("composer.json", """{"name":"acme/lib","require":{"php":">=8.0 <9.0"}}"""));

        Add("php/composer-union", [Ecosystem.Php],
            [R(ToolKind.Php, "^7.3|^8.0", Declared, "composer.json")],
            ("composer.json", """{"name":"acme/legacy","require":{"php":"^7.3|^8.0"}}"""));

        Add("php/composer-exact", [Ecosystem.Php],
            [R(ToolKind.Php, "8.2.1", Declared, "composer.json")],
            ("composer.json", """{"name":"acme/exact","require":{"php":"8.2.1"}}"""));

        Add("php/composer-no-require", [Ecosystem.Php],
            [],
            ("composer.json", """{"name":"acme/no-require"}"""));

        Add("php/composer-and-lock", [Ecosystem.Php],
            [R(ToolKind.Php, "^8.3", Declared, "composer.json")],
            ("composer.json", """{"name":"acme/locked","require":{"php":"^8.3"}}"""),
            ("composer.lock", "{}\n"));

        // -------------------------------------------------------------- Dart
        Add("dart/pubspec-range", [Ecosystem.Dart],
            [R(ToolKind.Dart, ">=3.3.0 <4.0.0", Declared, "pubspec.yaml")],
            ("pubspec.yaml", """
                name: mobile_app
                environment:
                  sdk: '>=3.3.0 <4.0.0'
                """));

        Add("dart/pubspec-caret", [Ecosystem.Dart],
            [R(ToolKind.Dart, "^3.4.0", Declared, "pubspec.yaml")],
            ("pubspec.yaml", """
                name: caret_app
                environment:
                  sdk: ^3.4.0
                """));

        Add("dart/pubspec-single-quoted", [Ecosystem.Dart],
            [R(ToolKind.Dart, ">=2.19.0 <4.0.0", Declared, "pubspec.yaml")],
            ("pubspec.yaml", """
                name: legacy_app
                environment:
                  sdk: '>=2.19.0 <4.0.0'
                """));

        Add("dart/pubspec-exact", [Ecosystem.Dart],
            [R(ToolKind.Dart, "3.5.0", Declared, "pubspec.yaml")],
            ("pubspec.yaml", """
                name: exact_app
                environment:
                  sdk: 3.5.0
                """));

        Add("dart/pubspec-no-env", [Ecosystem.Dart],
            [],
            ("pubspec.yaml", """
                name: plain_app
                dependencies:
                  http: ^1.2.0
                """));

        // ------------------------------------------------------------ Elixir
        Add("elixir/mix-exs-pessimistic", [Ecosystem.Elixir],
            [R(ToolKind.Elixir, "~> 1.15", Declared, "mix.exs")],
            ("mix.exs", "defmodule MyApp.MixProject do\n  def project do\n    [app: :my_app, elixir: \"~> 1.15\"]\n  end\nend\n"));

        Add("elixir/mix-exs-series", [Ecosystem.Elixir],
            [R(ToolKind.Elixir, "~> 1.16.0", Declared, "mix.exs")],
            ("mix.exs", "defmodule Series.MixProject do\n  def project, do: [app: :series, elixir: \"~> 1.16.0\"]\nend\n"));

        Add("elixir/mix-exs-range", [Ecosystem.Elixir],
            [R(ToolKind.Elixir, ">= 1.14.0", Declared, "mix.exs")],
            ("mix.exs", "defmodule Range.MixProject do\n  def project, do: [app: :range_app, elixir: \">= 1.14.0\"]\nend\n"));

        Add("elixir/mix-exs-and-lock", [Ecosystem.Elixir],
            [R(ToolKind.Elixir, "~> 1.15", Declared, "mix.exs")],
            ("mix.exs", "defmodule Locked.MixProject do\n  def project, do: [app: :locked, elixir: \"~> 1.15\"]\nend\n"),
            ("mix.lock", "%{}\n"));

        Add("elixir/mix-lock-only", [Ecosystem.Elixir],
            [],
            ("mix.lock", "%{}\n"));

        // ------------------------------------------------------------- Scala
        Add("scala/build-sbt-3-3-1", [Ecosystem.Scala],
            [R(ToolKind.Scala, "3.3.1", Declared, "build.sbt")],
            ("build.sbt", """
                ThisBuild / scalaVersion := "3.3.1"
                name := "demo-service"
                """));

        Add("scala/build-sbt-2-13-14", [Ecosystem.Scala],
            [R(ToolKind.Scala, "2.13.14", Declared, "build.sbt")],
            ("build.sbt", "scalaVersion := \"2.13.14\"\nname := \"legacy-scala\"\n"));

        Add("scala/build-sbt-multiline", [Ecosystem.Scala],
            [R(ToolKind.Scala, "3.5.0", Declared, "build.sbt")],
            ("build.sbt", "scalaVersion :=\n  \"3.5.0\"\nname := \"multiline\"\n"));

        Add("scala/build-sbt-plus-properties", [Ecosystem.Scala],
            [
                R(ToolKind.Scala, "3.3.1", Declared, "build.sbt"),
                R(ToolKind.Sbt, "1.9.9", Advisory, "project/build.properties")
            ],
            ("build.sbt", "scalaVersion := \"3.3.1\"\nname := \"sbt-pinned\"\n"),
            ("project/build.properties", "sbt.version=1.9.9\n"));

        Add("scala/scala-cli-directive", [Ecosystem.Scala],
            [R(ToolKind.Scala, "3.4.2", Declared, "Main.scala")],
            ("build.sbt", "name := \"cli-app\"\n"),
            ("Main.scala", "//> using scala 3.4.2\n\n@main def hello() = println(\"hi\")\n"));

        Add("scala/build-sc-only", [Ecosystem.Scala],
            [],
            ("build.sc", "object build extends Build\n"));

        // -------------------------------------------------------------- Zig
        Add("zig/zigversion-pin", [Ecosystem.Zig],
            [R(ToolKind.Zig, "0.13.0", Pinned, ".zigversion")],
            (".zigversion", "0.13.0\n"),
            ("build.zig", "const std = @import(\"std\");\n"));

        Add("zig/zon-minimum", [Ecosystem.Zig],
            [R(ToolKind.Zig, ">= 0.13.0", Declared, "build.zig.zon")],
            ("build.zig.zon", """
                .{
                    .name = .demo,
                    .version = "0.1.0",
                    .minimum_zig_version = "0.13.0",
                    .dependencies = .{},
                }
                """));

        Add("zig/build-only", [Ecosystem.Zig],
            [],
            ("build.zig", "const std = @import(\"std\");\n"));

        Add("zig/zigversion-and-zon", [Ecosystem.Zig],
            [
                R(ToolKind.Zig, "0.14.0", Pinned, ".zigversion"),
                R(ToolKind.Zig, ">= 0.13.0", Declared, "build.zig.zon")
            ],
            (".zigversion", "0.14.0\n"),
            ("build.zig.zon", """
                .{
                    .name = .mixed,
                    .version = "0.1.0",
                    .minimum_zig_version = "0.13.0",
                }
                """));

        Add("zig/zon-no-minimum", [Ecosystem.Zig],
            [],
            ("build.zig.zon", """
                .{
                    .name = .plain,
                    .version = "0.1.0",
                    .dependencies = .{},
                }
                """));

        // -------------------------------------------------------- Terraform
        Add("terraform/required-range", [Ecosystem.Terraform],
            [R(ToolKind.Terraform, ">= 1.5", Declared, "versions.tf")],
            ("versions.tf", "terraform {\n  required_version = \">= 1.5\"\n}\n"));

        Add("terraform/required-exact", [Ecosystem.Terraform],
            [R(ToolKind.Terraform, "1.9.5", Declared, "main.tf")],
            ("main.tf", "terraform {\n  required_version = \"1.9.5\"\n}\n"));

        Add("terraform/required-pessimistic", [Ecosystem.Terraform],
            [R(ToolKind.Terraform, "~> 1.6", Declared, "main.tf")],
            ("main.tf", "terraform {\n  required_version = \"~> 1.6\"\n}\n"));

        Add("terraform/tfenv-pin", [Ecosystem.Terraform],
            [R(ToolKind.Terraform, "1.9.5", Pinned, ".terraform-version")],
            (".terraform-version", "1.9.5\n"));

        Add("terraform/tfenv-comment", [Ecosystem.Terraform],
            [R(ToolKind.Terraform, "1.8.5", Pinned, ".terraform-version")],
            (".terraform-version", "# tfenv pin\n1.8.5\n"));

        Add("terraform/required-and-pin", [Ecosystem.Terraform],
            [
                R(ToolKind.Terraform, "1.9.5", Pinned, ".terraform-version"),
                R(ToolKind.Terraform, ">= 1.8.0", Declared, "main.tf")
            ],
            (".terraform-version", "1.9.5\n"),
            ("main.tf", "terraform {\n  required_version = \">= 1.8.0\"\n}\n"));

        Add("terraform/terragrunt-only", [Ecosystem.Terraform],
            [],
            ("terragrunt.hcl", "terraform {}\n"));

        Add("terraform/lockfile-only", [Ecosystem.Terraform],
            [],
            (".terraform.lock.hcl", "provider {}\n"));

        // ------------------------------------------------------------- Julia
        Add("julia/project-compat", [Ecosystem.Julia],
            [R(ToolKind.Julia, "1.10", Declared, "Project.toml")],
            ("Project.toml", """
                name = "MyPkg"
                uuid = "0000-1111"

                [compat]
                julia = "1.10"
                """));

        Add("julia/project-compat-range", [Ecosystem.Julia],
            [R(ToolKind.Julia, "1.6, 1.10", Declared, "Project.toml")],
            ("Project.toml", """
                name = "RangePkg"

                [compat]
                julia = "1.6, 1.10"
                """));

        Add("julia/project-compat-caret", [Ecosystem.Julia],
            [R(ToolKind.Julia, "^1.9", Declared, "Project.toml")],
            ("Project.toml", """
                name = "CaretPkg"

                [compat]
                julia = "^1.9"
                """));

        Add("julia/project-and-manifest", [Ecosystem.Julia],
            [R(ToolKind.Julia, "1.10", Declared, "Project.toml")],
            ("Project.toml", "name = \"LockedPkg\"\n\n[compat]\njulia = \"1.10\"\n"),
            ("Manifest.toml", "manifest_format = \"2.0\"\n"));

        Add("julia/manifest-only", [Ecosystem.Julia],
            [],
            ("Manifest.toml", "manifest_format = \"2.0\"\n"));

        Add("julia/project-no-compat", [Ecosystem.Julia],
            [],
            ("Project.toml", "name = \"PlainPkg\"\n"));

        // --------------------------------------------------------- C++ build tools
        Add("cpp/cmake-minimum", [Ecosystem.Cpp],
            [R(ToolKind.Cmake, ">= 3.20", Declared, "CMakeLists.txt")],
            ("CMakeLists.txt", """
                cmake_minimum_required(VERSION 3.20)
                project(demo CXX)
                set(CMAKE_CXX_STANDARD 20)
                """));

        Add("cpp/cmake-minimum-patch", [Ecosystem.Cpp],
            [R(ToolKind.Cmake, ">= 3.28.1", Declared, "CMakeLists.txt")],
            ("CMakeLists.txt", """
                cmake_minimum_required(VERSION 3.28.1)
                project(modern CXX)
                """));

        Add("cpp/cmake-presets-major-minor-patch", [Ecosystem.Cpp],
            [R(ToolKind.Cmake, ">= 3.25.0", Declared, "CMakePresets.json")],
            ("CMakePresets.json", """
                {
                  "version": 6,
                  "cmakeMinimumRequired": { "major": 3, "minor": 25, "patch": 0 }
                }
                """));

        Add("cpp/cmake-presets-version", [Ecosystem.Cpp],
            [R(ToolKind.Cmake, ">= 3.27.0", Declared, "CMakePresets.json")],
            ("CMakePresets.json", """
                {
                  "version": 6,
                  "cmakeMinimumRequired": { "version": "3.27.0" }
                }
                """));

        Add("cpp/meson-version", [Ecosystem.Cpp],
            [R(ToolKind.Meson, ">= 1.2", Declared, "meson.build")],
            ("meson.build", "project('demo', 'cpp', version : '1.0', meson_version : '>= 1.2')\n"));

        Add("cpp/conan-version", [Ecosystem.Cpp],
            [R(ToolKind.Conan, ">=2.0", Declared, "conanfile.py")],
            ("conanfile.py", """
                from conan import ConanFile

                required_conan_version = ">=2.0"
                """));

        Add("cpp/xmake-version", [Ecosystem.Cpp],
            [R(ToolKind.Xmake, ">= 2.8.5", Advisory, "xmake.lua")],
            ("xmake.lua", "set_xmakever(\"2.8.5\")\ntarget(\"app\")\n  set_kind(\"binary\")\n"));

        Add("cpp/vcpkg-only", [Ecosystem.Cpp],
            [],
            ("vcpkg.json", """{"name":"vcpkg-demo","version-string":"0.1.0"}"""));

        Add("cpp/conanfile-txt-only", [Ecosystem.Cpp],
            [],
            ("conanfile.txt", "[requires]\nfmt/10.2.1\n"));

        Add("cpp/cmake-and-presets", [Ecosystem.Cpp],
            [
                R(ToolKind.Cmake, ">= 3.20", Declared, "CMakeLists.txt"),
                R(ToolKind.Cmake, ">= 3.25.0", Declared, "CMakePresets.json")
            ],
            ("CMakeLists.txt", "cmake_minimum_required(VERSION 3.20)\nproject(combo CXX)\n"),
            ("CMakePresets.json", """
                {
                  "version": 6,
                  "cmakeMinimumRequired": { "major": 3, "minor": 25, "patch": 0 }
                }
                """));

        Add("cpp/cmake-no-minimum", [Ecosystem.Cpp],
            [],
            ("CMakeLists.txt", "project(plain CXX)\n"));

        // ------------------------------------- Additional Tier 1 / Tier 2 ecosystems
        Add("bazel/version-file", [Ecosystem.Bazel],
            [R(ToolKind.Bazel, "7.2.1", Advisory, ".bazelversion")],
            (".bazelversion", "7.2.1\n"),
            ("MODULE.bazel", "module(name = \"demo\")\n"));

        Add("bazel/floating-version", [Ecosystem.Bazel],
            [],
            (".bazelversion", "latest\n"));

        Add("pants/pants-toml", [Ecosystem.Pants],
            [R(ToolKind.Pants, "2.18.0", Advisory, "pants.toml")],
            ("pants.toml", "[GLOBAL]\npants_version = \"2.18.0\"\n"));

        Add("mill/build-mill-header", [Ecosystem.Mill],
            [R(ToolKind.Mill, "1.0.4", Advisory, "build.mill")],
            ("build.mill", "//| mill-version: 1.0.4\npackage build\n"));

        Add("mill/mill-version-file", [Ecosystem.Mill],
            [R(ToolKind.Mill, "0.12.3", Advisory, ".mill-version")],
            (".mill-version", "0.12.3\n"));

        Add("clojure/lein-project", [Ecosystem.Clojure],
            [R(ToolKind.Leiningen, ">= 2.9.1", Advisory, "project.clj")],
            ("project.clj", """
                (defproject demo "0.1.0"
                  :min-lein-version "2.9.1"
                  :dependencies [[org.clojure/clojure "1.11.1"]])
                """));

        Add("clojure/deps-edn-only", [Ecosystem.Clojure],
            [],
            ("deps.edn", "{:deps {org.clojure/clojure {:mvn/version \"1.11.1\"}}}\n"));

        Add("swift/package-swift", [Ecosystem.Swift],
            [R(ToolKind.Swift, ">= 5.10", Declared, "Package.swift")],
            ("Package.swift", "// swift-tools-version: 5.10\nimport PackageDescription\n"));

        Add("crystal/shard-yml", [Ecosystem.Crystal],
            [R(ToolKind.Crystal, ">= 1.10, < 2.0", Advisory, "shard.yml")],
            ("shard.yml", "name: demo\ncrystal: \">= 1.10, < 2.0\"\n"));

        Add("gleam/gleam-toml", [Ecosystem.Gleam],
            [R(ToolKind.Gleam, ">= 1.15.0", Declared, "gleam.toml")],
            ("gleam.toml", "name = \"app\"\ngleam = \">= 1.15.0\"\n"));

        Add("nim/app-nimble", [Ecosystem.Nim],
            [R(ToolKind.Nim, ">= 2.0.0", Declared, "app.nimble")],
            ("app.nimble", "requires \"nim >= 2.0.0\"\n"));

        Add("r/renv-description", [Ecosystem.R],
            [R(ToolKind.R, ">= 4.1.0", Declared, "DESCRIPTION")],
            ("renv.lock", "{}\n"),
            ("DESCRIPTION", "Package: demo\nDepends: R (>= 4.1.0), stats\nImports: R6\n"));

        Add("erlang/rebar-config", [Ecosystem.Erlang],
            [R(ToolKind.Erlang, ">= 24.3", Declared, "rebar.config")],
            ("rebar.config", "{erl_opts, [debug_info]}.\n{minimum_otp_vsn, \"24.3\"}.\n"));

        Add("haskell/stack-yaml", [Ecosystem.Haskell],
            [],
            ("stack.yaml", "resolver: lts-22.0\n"));

        Add("ocaml/dune-project", [Ecosystem.OCaml],
            [],
            ("dune-project", "(lang dune 3.10)\n"));

        Add("d/dub-json", [Ecosystem.D],
            [],
            ("dub.json", """{"name":"demo"}"""));

        Add("perl/cpanfile", [Ecosystem.Perl],
            [],
            ("cpanfile", "requires 'Mojolicious';\n"));

        Add("lua/luarc", [Ecosystem.Lua],
            [],
            (".luarc.json", "{}"));

        Add("nix/flake", [Ecosystem.Nix],
            [],
            ("flake.nix", "{ description = \"demo\"; }\n"));

        Add("pascal/lazarus-lpi", [Ecosystem.Pascal],
            [],
            ("demo.lpi", "<CONFIG />\n"));

        return list;
    }
}
