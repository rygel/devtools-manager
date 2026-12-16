using DevTools.Core.Model;
using DevTools.Scan;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly string _root;

    public ScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("n"));

        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        Write("api/.nvmrc", "20.11.0\n");
        Write("api/node_modules/dependency/package.json", """{ "name": "dependency" }""");
        Write("api/node_modules/dependency/index.js", "module.exports = 1;");

        Write("legacy/pom.xml", """
        <project>
          <artifactId>legacy</artifactId>
          <properties><maven.compiler.release>1.8</maven.compiler.release></properties>
        </project>
        """);

        Write("test/fixtures/sample/package.json", """{ "name": "fixture" }""");
        Write("notes/README.md", "# notes");
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private (WalkResult Walk, List<ProjectRecord> Projects) RunScan()
    {
        var options = new ScanOptions
        {
            Roots = [_root],
            MaxDepth = 8,
            MaxParallelism = 2,
            ReadGitMetadata = false
        };

        var walk = new DirectoryWalker().Walk(options);
        var projects = new ProjectScanner().Build(walk, options);
        return (walk, projects);
    }

    [Fact]
    public void FindsProjectsAndNeverEntersNodeModules()
    {
        var (walk, projects) = RunScan();

        var paths = walk.Candidates.Select(c => c.Path.Replace('\\', '/')).ToList();
        Assert.Contains(paths, p => p.EndsWith("/api", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.EndsWith("/legacy", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("node_modules", StringComparison.Ordinal));

        var api = projects.Single(p => p.DisplayName == "acme-api");
        Assert.Equal(ProjectState.Active, api.State);
        Assert.Equal(2, api.Requirements.Count(r => r.Tool == ToolKind.Node));
        Assert.Contains(api.Requirements, r => r.Raw == "20.11.0" && r.Strength == RequirementStrength.Pinned);
        Assert.Contains(api.Requirements, r => r.Raw == ">=20" && r.Strength == RequirementStrength.Advisory);

        var legacy = projects.Single(p => p.DisplayName == "legacy");
        Assert.Contains(legacy.Requirements, r => r.Tool == ToolKind.Jdk && r.Raw == "8");
    }

    [Fact]
    public void FixtureProjectsAreSuppressedNotDropped()
    {
        var (_, projects) = RunScan();

        var fixture = Assert.Single(projects, p => p.Path.Replace('\\', '/').Contains("test/fixtures/sample"));
        Assert.Equal(ProjectState.Suppressed, fixture.State);
        Assert.NotNull(fixture.SuppressedReason);
    }

    [Fact]
    public void WeakMarkerOnlyDirectoriesAreNotProjects()
    {
        var (walk, _) = RunScan();
        Assert.DoesNotContain(walk.Candidates, c => c.Path.Replace('\\', '/').EndsWith("/notes", StringComparison.Ordinal));
    }

    [Fact]
    public void PrunedDirectoriesAreCountedSoTheReportCanExplainItself()
    {
        var (walk, _) = RunScan();

        Assert.True(walk.Stats.DirsPruned > 0);
        Assert.True(walk.Stats.PrunedByReason.ContainsKey("cache-or-output"));
        Assert.True(walk.Stats.DirsVisited > 0);
    }

    [Fact]
    public void ConfiguredExclusionsAreAppliedByTheWalker()
    {
        var walk = new DirectoryWalker().Walk(new ScanOptions
        {
            Roots = [_root], ExcludeDirectoryNames = ["api"]
        });
        Assert.DoesNotContain(walk.Candidates, c => c.Path == Path.Combine(_root, "api"));
        Assert.True(walk.Stats.PrunedByReason.ContainsKey("user-exclude"));
    }

    [Fact]
    public void OversizedManifestMakesProjectIncompleteInsteadOfParsingTruncatedData()
    {
        Write("oversized/package.json", new string(' ', 1_000_001));
        var (_, projects) = RunScan();
        var project = Assert.Single(projects, p => p.Path == Path.Combine(_root, "oversized"));
        Assert.True(project.Incomplete);
        Assert.Contains(project.Diagnostics, d => d.Code == "input-unreadable");
    }

    [Fact]
    public async Task MissingRootRetainsOldProjectsAsStaleButSuccessfulScanRemovesDeletedProjects()
    {
        var service = new ScanService();
        var request = new ScanRequest { Roots = [_root], IncludeInventory = false };
        var first = await service.ScanAsync(request);
        Assert.Contains(first.Projects, p => p.DisplayName == "acme-api");

        var unavailable = await service.ScanAsync(new ScanRequest
        {
            Roots = [Path.Combine(_root, "api") + "-missing"], IncludeInventory = false
        }, first);
        Assert.True(unavailable.Stats.Partial);
        Assert.Empty(unavailable.Projects); // Unrelated roots are not retained.

        var missingRoot = Path.Combine(_root, "api");
        var scoped = await service.ScanAsync(new ScanRequest { Roots = [missingRoot], IncludeInventory = false });
        Directory.Move(missingRoot, missingRoot + "-moved");
        var partial = await service.ScanAsync(new ScanRequest { Roots = [missingRoot], IncludeInventory = false }, scoped);
        Assert.True(partial.Stats.Partial);
        Assert.True(Assert.Single(partial.Projects).Stale);

        Directory.Move(missingRoot + "-moved", missingRoot);
        var recovered = await service.ScanAsync(new ScanRequest { Roots = [missingRoot], IncludeInventory = false }, partial);
        Assert.False(recovered.Stats.Partial);
        Assert.False(Assert.Single(recovered.Projects).Stale);
        File.Delete(Path.Combine(missingRoot, "package.json"));
        File.Delete(Path.Combine(missingRoot, ".nvmrc"));
        var deleted = await service.ScanAsync(new ScanRequest { Roots = [missingRoot], IncludeInventory = false }, recovered);
        Assert.Empty(deleted.Projects);
    }

    [Fact]
    public async Task RefusesToReplaceAnIndexFromAnotherEnvironment()
    {
        var old = new IndexSnapshot { EnvironmentName = "another environment" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ScanService().ScanAsync(new ScanRequest { Roots = [_root], IncludeInventory = false }, old));
        Assert.Contains("separate DEVTOOLS_HOME", error.Message);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}

public class GitInfoTests
{
    [Fact]
    public void ReadsOriginUrlFromConfig()
    {
        var config = """
        [core]
        	repositoryformatversion = 0
        [remote "origin"]
        	url = git@github.com:acme/api.git
        	fetch = +refs/heads/*:refs/remotes/origin/*
        """;

        Assert.Equal("github.com/acme/api", GitInfo.ParseOriginUrl(config));
    }

    [Fact]
    public void NormalisesHttpsRemotes()
    {
        Assert.Equal("github.com/acme/api", GitInfo.Normalize("https://github.com/acme/api.git"));
        Assert.Equal("gitlab.com/acme/api", GitInfo.Normalize("git@gitlab.com:acme/api.git"));
        Assert.Equal("gitlab.com/acme/api", GitInfo.Normalize("ssh://git@gitlab.com:2222/acme/api.git"));
    }

    [Fact]
    public void ReadsTheLastCommitTimestamp()
    {
        var log = "0000000 1111111 Alexander <a@example.com> 1700000000 +0100\tcommit (initial): hello\n";

        var date = GitInfo.ParseLastCommitDate(log);

        Assert.NotNull(date);
        Assert.Equal(2023, date!.Value.Year);
    }

    [Fact]
    public void EmptyConfigYieldsNoRemote()
    {
        Assert.Null(GitInfo.ParseOriginUrl(null));
        Assert.Null(GitInfo.ParseLastCommitDate(null));
    }
}

public sealed class ProjectIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("n"));

    public ProjectIdentityTests() => Directory.CreateDirectory(_root);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void WriteGitRemote(string repoDirectory, string remote)
    {
        var gitDirectory = Path.Combine(repoDirectory, ".git");
        Directory.CreateDirectory(gitDirectory);
        File.WriteAllText(Path.Combine(gitDirectory, "config"),
            $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remote}\n");
    }

    private static List<ProjectRecord> Scan(string root, IEnumerable<ProjectRecord>? previous = null)
    {
        var options = new ScanOptions
        {
            Roots = [root],
            MaxDepth = 8,
            MaxParallelism = 2,
            ReadGitMetadata = true
        };
        var walk = new DirectoryWalker().Walk(options);
        return new ProjectScanner().Build(walk, options, previous);
    }

    [Fact]
    public void MovedGitProjectKeepsKeyFirstSeenAndIgnoredState()
    {
        var original = Path.Combine(_root, "first");
        var moved = Path.Combine(_root, "second");
        Write("first/package.json", """{ "name": "acme-api" }""");
        WriteGitRemote(original, "https://github.com/acme/api.git");

        var first = Assert.Single(Scan(_root));
        Assert.Equal("git:github.com/acme/api", first.Key);
        var firstSeen = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
        first.FirstSeenAt = firstSeen;
        first.State = ProjectState.Ignored;

        Directory.Move(original, moved);
        var second = Assert.Single(Scan(_root, [first]));

        Assert.Equal(first.Key, second.Key);
        Assert.Equal(Path.Combine(_root, "second"), second.Path);
        Assert.Equal(firstSeen, second.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, second.State);
    }

    [Fact]
    public void MonorepoProjectsUseRemoteAndSubpathAndSurviveWholeRepoMove()
    {
        var repo = Path.Combine(_root, "mono");
        Write("mono/services/api/package.json", """{ "name": "api" }""");
        Write("mono/services/web/package.json", """{ "name": "web" }""");
        WriteGitRemote(repo, "git@github.com:acme/mono.git");

        var first = Scan(_root);
        var api = Assert.Single(first, p => p.DisplayName == "api");
        var web = Assert.Single(first, p => p.DisplayName == "web");
        Assert.Equal("git:github.com/acme/mono#services/api", api.Key);
        Assert.Equal("git:github.com/acme/mono#services/web", web.Key);
        Assert.NotEqual(api.Key, web.Key);

        var firstSeen = new DateTimeOffset(2024, 2, 3, 4, 5, 6, TimeSpan.Zero);
        api.FirstSeenAt = firstSeen;
        api.State = ProjectState.Ignored;

        Directory.Move(repo, Path.Combine(_root, "moved-mono"));
        var second = Scan(_root, first);
        var apiAfter = Assert.Single(second, p => p.DisplayName == "api");

        Assert.Equal(api.Key, apiAfter.Key);
        Assert.Equal(firstSeen, apiAfter.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, apiAfter.State);
    }

    [Fact]
    public void NonGitProjectRenameFallsBackToDeterministicPathKey()
    {
        var original = Path.Combine(_root, "plain");
        var renamed = Path.Combine(_root, "renamed");
        Write("plain/package.json", """{ "name": "plain" }""");

        var first = Assert.Single(Scan(_root));
        Assert.Equal(ProjectScanner.MakeKey(original), first.Key);
        var firstSeen = new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero);
        first.FirstSeenAt = firstSeen;
        first.State = ProjectState.Ignored;

        var rescan = Assert.Single(Scan(_root, [first]));
        Assert.Equal(first.Key, rescan.Key);
        Assert.Equal(firstSeen, rescan.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, rescan.State);

        Directory.Move(original, renamed);
        var moved = Assert.Single(Scan(_root, [first]));

        Assert.Equal(ProjectScanner.MakeKey(renamed), moved.Key);
        Assert.NotEqual(first.Key, moved.Key);
        Assert.NotEqual(firstSeen, moved.FirstSeenAt);
        Assert.NotEqual(ProjectState.Ignored, moved.State);

        var movedRescan = Assert.Single(Scan(_root, [moved]));
        Assert.Equal(moved.Key, movedRescan.Key);
        Assert.Equal(moved.FirstSeenAt, movedRescan.FirstSeenAt);
    }

    [Fact]
    public void DuplicateRemoteClonesRemainDistinctAndAmbiguousOnMove()
    {
        var a = Path.Combine(_root, "clones", "a");
        var b = Path.Combine(_root, "clones", "b");
        Write("clones/a/package.json", """{ "name": "clone-a" }""");
        Write("clones/b/package.json", """{ "name": "clone-b" }""");
        WriteGitRemote(a, "https://github.com/acme/api.git");
        WriteGitRemote(b, "https://github.com/acme/api.git");

        var first = Scan(_root);
        Assert.Equal(2, first.Count);
        var firstA = Assert.Single(first, p => p.DisplayName == "clone-a");
        var firstB = Assert.Single(first, p => p.DisplayName == "clone-b");
        Assert.Equal(ProjectScanner.MakeKey(a), firstA.Key);
        Assert.Equal(ProjectScanner.MakeKey(b), firstB.Key);
        Assert.NotEqual(firstA.Key, firstB.Key);

        var firstSeenA = new DateTimeOffset(2024, 4, 5, 6, 7, 8, TimeSpan.Zero);
        firstA.FirstSeenAt = firstSeenA;
        firstA.State = ProjectState.Ignored;

        var second = Scan(_root, first);
        var secondA = Assert.Single(second, p => p.DisplayName == "clone-a");
        var secondB = Assert.Single(second, p => p.DisplayName == "clone-b");
        Assert.Equal(firstA.Key, secondA.Key);
        Assert.Equal(firstB.Key, secondB.Key);
        Assert.Equal(firstSeenA, secondA.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, secondA.State);

        var c = Path.Combine(_root, "clones", "c");
        Directory.Move(a, c);
        var third = Scan(_root, second);
        Assert.Equal(2, third.Count);
        var movedA = Assert.Single(third, p => p.DisplayName == "clone-a");
        Assert.Equal(ProjectScanner.MakeKey(c), movedA.Key);
        Assert.NotEqual(ProjectScanner.MakeKey(a), movedA.Key);
        Assert.NotEqual(ProjectState.Ignored, movedA.State);
    }

    [Fact]
    public void LegacyPathKeyAtSamePathMigratesToGitKeyAndKeepsState()
    {
        var repo = Path.Combine(_root, "legacy-repo");
        Write("legacy-repo/package.json", """{ "name": "legacy-api" }""");
        WriteGitRemote(repo, "https://github.com/acme/legacy-api.git");

        var legacy = new ProjectRecord
        {
            Key = ProjectScanner.MakeKey(repo),
            Path = repo,
            Name = "legacy-api",
            State = ProjectState.Ignored,
            FirstSeenAt = new DateTimeOffset(2021, 5, 6, 7, 8, 9, TimeSpan.Zero)
        };

        var migrated = Assert.Single(Scan(_root, [legacy]));

        Assert.Equal("git:github.com/acme/legacy-api", migrated.Key);
        Assert.Equal(legacy.FirstSeenAt, migrated.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, migrated.State);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}
