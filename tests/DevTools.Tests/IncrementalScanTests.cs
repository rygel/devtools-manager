using DevTools.Core.Model;
using DevTools.Scan;
using DevTools.Scan.Parsers;
using Xunit;

namespace DevTools.Tests;

public sealed class IncrementalScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("n"));

    public IncrementalScanTests() => Directory.CreateDirectory(_root);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string PathOf(string relative) =>
        Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static ProjectScanner DefaultScanner(CountingParser? counting = null)
    {
        if (counting is null) return new ProjectScanner();
        var parsers = ProjectScanner.Defaults()
            .Select(p => p.Id == "node" ? counting : p)
            .ToList();
        return new ProjectScanner(parsers);
    }

    private static (ProjectScanner Scanner, CountingParser Node) CountingScanner()
    {
        var node = new CountingParser(new NodeParser());
        return (DefaultScanner(node), node);
    }

    private static (WalkResult Walk, List<ProjectRecord> Projects) Scan(
        string root,
        ProjectScanner scanner,
        IEnumerable<ProjectRecord>? previous = null,
        bool readGitMetadata = false,
        bool measureSizes = false)
    {
        var options = new ScanOptions
        {
            Roots = [root],
            MaxDepth = 8,
            MaxParallelism = 2,
            ReadGitMetadata = readGitMetadata,
            MeasureSizes = measureSizes
        };
        var walk = new DirectoryWalker().Walk(options);
        return (walk, scanner.Build(walk, options, previous));
    }

    private static ProjectRecord ProjectAt(IEnumerable<ProjectRecord> projects, string path) =>
        Assert.Single(projects, p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));

    private static MarkerHit MarkerOf(ProjectRecord project, string relPath) =>
        Assert.Single(project.Markers, m => m.RelPath == relPath);

    [Fact]
    public void UnchangedMarkersReusePreviousParseWithoutReopeningFiles()
    {
        var packageJson = Write("api/package.json",
            """{ "name": "acme-api", "engines": { "node": ">=20" }, "dependencies": { "react": "^18.2.0" } }""");
        Write("api/.nvmrc", "20.11.0\n");
        Write("api/yarn.lock", "# lock\n");

        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var project = ProjectAt(first, PathOf("api"));

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("acme-api", project.Name);
        Assert.Equal(ProjectScanner.ParserVersion, project.ParserVersion);
        Assert.Equal("acme-api", project.ParsedName);
        Assert.Contains(project.Ecosystems, e => e == Ecosystem.Node);
        Assert.Contains(project.Requirements, r => r.Tool == ToolKind.Node && r.Raw == "20.11.0" && r.Strength == RequirementStrength.Pinned);
        Assert.Contains(project.Requirements, r => r.Tool == ToolKind.Node && r.Raw == ">=20" && r.Strength == RequirementStrength.Advisory);
        Assert.Contains(project.Requirements, r => r.Tool == ToolKind.Yarn && r.Raw == "*" && r.Provenance.FilePath == "yarn.lock");
        Assert.Contains(project.Frameworks, f => f.Id == "react" && f.Version == "^18.2.0");

        var packageMarker = MarkerOf(project, "package.json");
        Assert.NotNull(packageMarker.SizeBytes);
        Assert.NotNull(packageMarker.LastWriteTimeUtcTicks);
        Assert.All(project.Markers, m =>
        {
            Assert.NotNull(m.SizeBytes);
            Assert.NotNull(m.LastWriteTimeUtcTicks);
        });

        // Change package.json content while keeping the exact byte size and timestamp the
        // cache key uses. A cached rescan must keep the old parse (and not invoke the parser).
        var changed = File.ReadAllText(packageJson)
            .Replace(">=20", ">=22", StringComparison.Ordinal)
            .Replace("^18.2.0", "^19.0.0", StringComparison.Ordinal);
        File.WriteAllText(packageJson, changed);
        File.SetLastWriteTimeUtc(packageJson, new DateTime(packageMarker.LastWriteTimeUtcTicks!.Value, DateTimeKind.Utc));
        Assert.Equal(packageMarker.SizeBytes, new FileInfo(packageJson).Length);

        var (_, second) = Scan(_root, scanner, first);
        var cached = ProjectAt(second, PathOf("api"));

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("acme-api", cached.Name);
        Assert.Contains(cached.Requirements, r => r.Tool == ToolKind.Node && r.Raw == "20.11.0");
        Assert.Contains(cached.Requirements, r => r.Tool == ToolKind.Node && r.Raw == ">=20");
        Assert.DoesNotContain(cached.Requirements, r => r.Raw == ">=22");
        Assert.Contains(cached.Frameworks, f => f.Id == "react" && f.Version == "^18.2.0");
        Assert.DoesNotContain(cached.Frameworks, f => f.Id == "react" && f.Version == "^19.0.0");
        Assert.Contains(cached.Requirements, r => r.Tool == ToolKind.Yarn && r.Raw == "*");
        Assert.Contains(cached.Ecosystems, e => e == Ecosystem.Node);
        Assert.Equal(ProjectScanner.ParserVersion, cached.ParserVersion);
    }

    [Fact]
    public void EditedMarkerReparses()
    {
        var packageJson = Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var project = ProjectAt(first, PathOf("api"));
        Assert.Equal(1, nodeParser.Calls);

        File.WriteAllText(packageJson, """{ "name": "acme-api-v2", "engines": { "node": ">=22" } }""");

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.Equal("acme-api-v2", rescanned.Name);
        Assert.Contains(rescanned.Requirements, r => r.Tool == ToolKind.Node && r.Raw == ">=22");
        Assert.DoesNotContain(rescanned.Requirements, r => r.Raw == ">=20");
    }

    [Fact]
    public void DeletedMarkerReparses()
    {
        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        var pin = Write("api/.nvmrc", "20.11.0\n");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        Assert.Contains(ProjectAt(first, PathOf("api")).Requirements, r => r.Raw == "20.11.0");

        File.Delete(pin);

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.DoesNotContain(rescanned.Requirements, r => r.Raw == "20.11.0");
        Assert.DoesNotContain(rescanned.Markers, m => m.RelPath == ".nvmrc");
        Assert.Equal(ProjectScanner.ParserVersion, rescanned.ParserVersion);
    }

    [Fact]
    public void NewMarkerReparses()
    {
        Write("api/package.json", """{ "name": "acme-api" }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        Assert.Equal(1, nodeParser.Calls);
        Assert.DoesNotContain(ProjectAt(first, PathOf("api")).Requirements, r => r.Strength == RequirementStrength.Pinned);

        Write("api/.nvmrc", "22.0.0\n");

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.Contains(rescanned.Requirements, r => r.Tool == ToolKind.Node && r.Raw == "22.0.0" && r.Strength == RequirementStrength.Pinned);
        var marker = MarkerOf(rescanned, ".nvmrc");
        Assert.NotNull(marker.SizeBytes);
        Assert.NotNull(marker.LastWriteTimeUtcTicks);
    }

    [Fact]
    public void RenamedMarkerReparses()
    {
        Write("api/package.json", """{ "name": "acme-api" }""");
        var pin = Write("api/.nvmrc", "20.11.0\n");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var original = ProjectAt(first, PathOf("api"));
        Assert.Contains(original.Requirements, r => r.Raw == "20.11.0" && r.Provenance.FilePath == ".nvmrc");

        var renamed = Path.Combine(Path.GetDirectoryName(pin)!, ".node-version");
        File.Move(pin, renamed);

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.DoesNotContain(rescanned.Markers, m => m.RelPath == ".nvmrc");
        Assert.Contains(rescanned.Markers, m => m.RelPath == ".node-version" && m.SizeBytes is not null);
        Assert.Contains(rescanned.Requirements, r => r.Raw == "20.11.0" && r.Provenance.FilePath == ".node-version");
        Assert.DoesNotContain(rescanned.Requirements, r => r.Provenance.FilePath == ".nvmrc");
    }

    [Fact]
    public void CachedRescanReusesDiagnosticsUntilMarkerChanges()
    {
        var packageJson = Write("api/package.json", "{ invalid json");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var broken = ProjectAt(first, PathOf("api"));
        Assert.Equal(1, nodeParser.Calls);
        Assert.Contains(broken.Diagnostics, d => d.Code == "invalid-manifest");
        Assert.Equal(ProjectScanner.ParserVersion, broken.ParserVersion);

        var (_, second) = Scan(_root, scanner, first);
        var cached = ProjectAt(second, PathOf("api"));
        Assert.Equal(1, nodeParser.Calls);
        Assert.Contains(cached.Diagnostics, d => d.Code == "invalid-manifest");

        File.WriteAllText(packageJson, """{ "name": "fixed", "engines": { "node": ">=20" } }""");
        var (_, third) = Scan(_root, scanner, second);
        var fixedProject = ProjectAt(third, PathOf("api"));
        Assert.Equal(2, nodeParser.Calls);
        Assert.DoesNotContain(fixedProject.Diagnostics, d => d.Code == "invalid-manifest");
        Assert.Equal("fixed", fixedProject.Name);
        Assert.Contains(fixedProject.Requirements, r => r.Raw == ">=20");
    }

    [Fact]
    public void ParserVersionBumpReparses()
    {
        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var prior = ProjectAt(first, PathOf("api"));
        prior.ParserVersion = ProjectScanner.ParserVersion - 1;
        Assert.Equal(1, nodeParser.Calls);

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.Equal(ProjectScanner.ParserVersion, rescanned.ParserVersion);
    }

    [Fact]
    public void LegacyRecordWithoutMetadataParsesThenPopulatesCache()
    {
        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        Write("api/.nvmrc", "20.11.0\n");
        var projectPath = PathOf("api");
        var oldSeen = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);

        var legacy = new ProjectRecord
        {
            Key = ProjectScanner.MakeKey(projectPath),
            Path = projectPath,
            Name = "legacy-name",
            Confidence = 0.75,
            State = ProjectState.Ignored,
            FirstSeenAt = oldSeen,
            Ecosystems = [Ecosystem.Node],
            Requirements = [Requirement.Declared(ToolKind.Node, "18", Provenance.FileOf("package.json"))],
            Markers =
            [
                new MarkerHit { RelPath = "package.json", Strong = true, Ecosystem = Ecosystem.Node },
                new MarkerHit { RelPath = ".nvmrc", Strong = true, Ecosystem = Ecosystem.Node }
            ]
        };
        Assert.Null(legacy.Markers[0].SizeBytes);
        Assert.Equal(0, legacy.ParserVersion);

        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner, [legacy]);
        var migrated = ProjectAt(first, projectPath);

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("acme-api", migrated.Name);
        Assert.Equal("acme-api", migrated.ParsedName);
        Assert.Equal(ProjectScanner.ParserVersion, migrated.ParserVersion);
        Assert.Contains(migrated.Requirements, r => r.Tool == ToolKind.Node && r.Raw == ">=20");
        Assert.DoesNotContain(migrated.Requirements, r => r.Raw == "18");
        Assert.All(migrated.Markers, m =>
        {
            Assert.NotNull(m.SizeBytes);
            Assert.NotNull(m.LastWriteTimeUtcTicks);
        });
        Assert.Equal(oldSeen, migrated.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, migrated.State);

        var (_, second) = Scan(_root, scanner, first);
        var cached = ProjectAt(second, projectPath);

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("acme-api", cached.Name);
        Assert.Equal(oldSeen, cached.FirstSeenAt);
        Assert.Equal(ProjectState.Ignored, cached.State);
    }

    [Fact]
    public void CachedRescanRefreshesGitActivityAndSizeWhileKeepingParse()
    {
        var packageJson = Write("repo/package.json", """{ "engines": { "node": ">=20" } }""");
        Write("repo/.git/config",
            "[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = https://github.com/acme/api.git\n");
        Write("repo/.git/HEAD", "ref: refs/heads/main\n");
        Write("repo/.git/logs/HEAD",
            "0000000 1111111 Alexander <a@example.com> 1700000000 +0000\tcommit (initial): old\n");
        Write("repo/node_modules/blob.bin", "0123456789");

        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner, readGitMetadata: true, measureSizes: true);
        var original = ProjectAt(first, PathOf("repo"));

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("api", original.Name);
        Assert.Null(original.ParsedName);
        Assert.Equal("github.com/acme/api", original.GitRemote);
        Assert.Equal("main", original.GitBranch);
        Assert.Equal(2023, original.LastCommitAt!.Value.Year);
        Assert.NotNull(original.SizeBytes);
        Assert.Equal(10, original.ArtifactBytes);

        Write("repo/.git/config",
            "[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = https://github.com/acme/renamed.git\n");
        Write("repo/.git/HEAD", "ref: refs/heads/feature\n");
        Write("repo/.git/logs/HEAD",
            "1111111 2222222 Alexander <a@example.com> 1800000000 +0000\tcommit: new\n");
        File.WriteAllText(packageJson, """{ "engines": { "node": ">=20" } }""");
        Write("repo/extra.bin", new string('x', 500));
        // Keep package.json's marker metadata unchanged so the parse is reused.
        var originalMarker = MarkerOf(original, "package.json");
        File.SetLastWriteTimeUtc(packageJson, new DateTime(originalMarker.LastWriteTimeUtcTicks!.Value, DateTimeKind.Utc));

        var (_, second) = Scan(_root, scanner, first, readGitMetadata: true, measureSizes: true);
        var rescanned = ProjectAt(second, PathOf("repo"));

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal("renamed", rescanned.Name);
        Assert.Equal("github.com/acme/renamed", rescanned.GitRemote);
        Assert.Equal("feature", rescanned.GitBranch);
        Assert.True(rescanned.LastCommitAt > original.LastCommitAt);
        Assert.True(rescanned.LastActivityAt >= rescanned.LastCommitAt);
        Assert.True(rescanned.SizeBytes > original.SizeBytes);
        Assert.Equal(10, rescanned.ArtifactBytes);
        Assert.Contains(rescanned.Requirements, r => r.Raw == ">=20");

        // Size measurement stays opt-in: disabling it leaves sizes unset on the rescan.
        var (_, third) = Scan(_root, scanner, second, readGitMetadata: true, measureSizes: false);
        var unmeasured = ProjectAt(third, PathOf("repo"));
        Assert.Equal(1, nodeParser.Calls);
        Assert.Null(unmeasured.SizeBytes);
        Assert.Null(unmeasured.ArtifactBytes);
    }

    [Fact]
    public void WorkspaceInheritanceRecomputesFromCurrentParentWhenChildParseIsCached()
    {
        Write("workspace/package.json", """{ "name": "workspace" }""");
        var parentPin = Write("workspace/.nvmrc", "20.11.0\n");
        Write("workspace/apps/api/package.json", """{ "name": "api" }""");

        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var child = ProjectAt(first, PathOf("workspace/apps/api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.Contains(child.Requirements, r => r.Tool == ToolKind.Node && r.Raw == "20.11.0" &&
            r.Provenance.Kind == ProvenanceKind.Inferred && r.Provenance.Note == "inherited from workspace");

        File.WriteAllText(parentPin, "22\n");

        var (_, second) = Scan(_root, scanner, first);
        var rescannedChild = ProjectAt(second, PathOf("workspace/apps/api"));

        // Parent reparsed; child reused its cached parse and re-derived inheritance.
        Assert.Equal(3, nodeParser.Calls);
        Assert.DoesNotContain(rescannedChild.Requirements, r => r.Raw == "20.11.0");
        var inherited = Assert.Single(rescannedChild.Requirements, r => r.Tool == ToolKind.Node);
        Assert.Equal("22", inherited.Raw);
        Assert.Equal(ProvenanceKind.Inferred, inherited.Provenance.Kind);
        Assert.Equal("inherited from workspace", inherited.Provenance.Note);
        Assert.Equal(ProjectScanner.ParserVersion, rescannedChild.ParserVersion);
    }

    [Fact]
    public void CachedRescanPreservesIgnoredStateAndFirstSeen()
    {
        Write("api/package.json", """{ "name": "acme-api" }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var prior = ProjectAt(first, PathOf("api"));
        var firstSeen = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        prior.State = ProjectState.Ignored;
        prior.FirstSeenAt = firstSeen;

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal(ProjectState.Ignored, rescanned.State);
        Assert.Equal(firstSeen, rescanned.FirstSeenAt);
    }

    [Fact]
    public void MovedProjectThatBecomesSuppressedDoesNotUseActiveParseCache()
    {
        var repo = PathOf("repo");
        Write("repo/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        Write("repo/.git/config",
            "[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = https://github.com/acme/api.git\n");

        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner, readGitMetadata: true);
        var active = ProjectAt(first, repo);
        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal(ProjectState.Active, active.State);

        var moved = PathOf("test/fixtures/moved");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(repo, moved);

        var (_, second) = Scan(_root, scanner, first, readGitMetadata: true);
        var suppressed = ProjectAt(second, moved);

        Assert.Equal(1, nodeParser.Calls);
        Assert.Equal(ProjectState.Suppressed, suppressed.State);
        Assert.Empty(suppressed.Requirements);
        Assert.Empty(suppressed.Frameworks);
        Assert.Equal(0, suppressed.ParserVersion);
    }

    [Fact]
    public void PreviousUnreadableParseFallsBackToFullParse()
    {
        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var prior = ProjectAt(first, PathOf("api"));
        prior.Diagnostics.Add(Diagnostic.Warn("input-unreadable", "File could not be read.", prior.Path, "package.json"));

        var (_, second) = Scan(_root, scanner, first);
        var rescanned = ProjectAt(second, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.DoesNotContain(rescanned.Diagnostics, d => d.Code == "input-unreadable");
        Assert.Contains(rescanned.Requirements, r => r.Raw == ">=20");
    }

    [Fact]
    public void MarkerWithMissingWalkMetadataFallsBackToFullParse()
    {
        Write("api/package.json", """{ "name": "acme-api", "engines": { "node": ">=20" } }""");
        var (scanner, nodeParser) = CountingScanner();
        var (_, first) = Scan(_root, scanner);
        var prior = ProjectAt(first, PathOf("api"));

        var options = new ScanOptions { Roots = [_root], MaxDepth = 8, MaxParallelism = 2 };
        var walk = new DirectoryWalker().Walk(options);
        var candidate = Assert.Single(walk.Candidates, c => c.Path == PathOf("api"));
        candidate.MarkerFileMetadata.Remove("package.json");

        var rescanned = scanner.Build(walk, options, first);
        var project = ProjectAt(rescanned, PathOf("api"));

        Assert.Equal(2, nodeParser.Calls);
        Assert.Null(MarkerOf(project, "package.json").SizeBytes);
        Assert.Equal(0, project.ParserVersion);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed class CountingParser(IProjectParser inner) : IProjectParser
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string Id => inner.Id;

        public Ecosystem Ecosystem => inner.Ecosystem;

        public void Extract(ProjectContext context)
        {
            Interlocked.Increment(ref _calls);
            inner.Extract(context);
        }
    }
}
