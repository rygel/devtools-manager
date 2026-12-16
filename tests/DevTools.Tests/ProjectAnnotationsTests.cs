using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Core.Resolution;
using DevTools.Providers;
using DevTools.Scan;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

// The CLI edit test sets DEVTOOLS_HOME and captures Console, like the other console/command tests.
[Collection("Console output")]
public sealed class ProjectAnnotationsTests
{
    [Fact]
    public async Task TagsNoteAndOverrideSurviveRescanAndMovingAGitProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var code = Path.Combine(root, "code");
        var project = Path.Combine(code, "repo");
        try
        {
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            File.WriteAllText(Path.Combine(project, "package.json"), """{"name":"acme-api"}""");
            File.WriteAllText(Path.Combine(project, ".git", "config"),
                "[remote \"origin\"]\n\turl = https://github.com/acme/api.git\n");

            var store = new SqliteStore(Path.Combine(root, "store"));
            var service = new ScanService();
            var first = await service.ScanAsync(new ScanRequest { Roots = [code], IncludeInventory = false });
            Assert.Equal("git:github.com/acme/api", Assert.Single(first.Projects).Key);
            store.Save(first);

            Assert.True(ProjectAnnotations.AddTag(store, project, "backend").Succeeded);
            Assert.True(ProjectAnnotations.SetNote(store, project, "uses pnpm").Succeeded);
            Assert.True(ProjectAnnotations.SetOverride(store, project, ToolKind.Node, "22.11.0").Succeeded);

            var rescanned = await service.ScanAsync(new ScanRequest { Roots = [code], IncludeInventory = false }, store.Load());
            var same = Assert.Single(rescanned.Projects);
            Assert.Equal(["backend"], same.Tags);
            Assert.Equal("uses pnpm", same.Note);
            Assert.Equal("22.11.0", same.ToolOverrides[ToolKind.Node]);
            store.Save(rescanned);

            var moved = Path.Combine(code, "moved");
            Directory.Move(project, moved);
            var afterMove = await service.ScanAsync(new ScanRequest { Roots = [code], IncludeInventory = false }, store.Load());
            var record = Assert.Single(afterMove.Projects);
            Assert.Equal("git:github.com/acme/api", record.Key);
            Assert.Equal(moved, record.Path);
            Assert.Equal(["backend"], record.Tags);
            Assert.Equal("uses pnpm", record.Note);
            Assert.Equal("22.11.0", record.ToolOverrides[ToolKind.Node]);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UserFieldsSurvivePathFallbackWhenThePriorKeyDiffers()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        try
        {
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "package.json"), """{"name":"plain"}""");
            var store = new SqliteStore(Path.Combine(root, "store"));
            var service = new ScanService();
            var first = await service.ScanAsync(new ScanRequest { Roots = [root], IncludeInventory = false });
            store.Save(first);
            var prior = store.Load()!;
            var record = Assert.Single(prior.Projects);
            record.Key = "legacy-key-from-an-older-snapshot";
            store.Save(prior);

            Assert.True(ProjectAnnotations.AddTag(store, project, "legacy").Succeeded);
            Assert.True(ProjectAnnotations.SetNote(store, project, "kept by path").Succeeded);
            Assert.True(ProjectAnnotations.SetOverride(store, project, ToolKind.Python, "3.12.1").Succeeded);

            var next = await service.ScanAsync(new ScanRequest { Roots = [root], IncludeInventory = false }, store.Load());
            var rescanned = Assert.Single(next.Projects);
            Assert.Equal(["legacy"], rescanned.Tags);
            Assert.Equal("kept by path", rescanned.Note);
            Assert.Equal("3.12.1", rescanned.ToolOverrides[ToolKind.Python]);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ManualOverrideOutranksAPinFileAndAnUnsetOverrideChangesNothing()
    {
        var engine = new ResolutionEngine([Node("18.20.2"), Node("22.11.0")]);
        var project = new ProjectRecord
        {
            Key = "p", Path = "/p", Name = "p", State = ProjectState.Active,
            Requirements = [Requirement.Pinned(ToolKind.Node, "18.20.2", Provenance.FileOf(".nvmrc", 1))]
        };

        var baseline = Assert.Single(engine.Resolve(project).Tools);
        Assert.Equal("18.20.2", baseline.Toolchain!.Version);
        Assert.Equal(ProvenanceKind.File, baseline.Requirement!.Provenance.Kind);

        project.ToolOverrides[ToolKind.Node] = "22";
        var overridden = Assert.Single(engine.Resolve(project).Tools);
        Assert.Equal("22.11.0", overridden.Toolchain!.Version);
        Assert.Equal("22", overridden.ConstraintDisplay);
        Assert.Equal(ProvenanceKind.User, overridden.Requirement!.Provenance.Kind);
        Assert.Equal("user override", overridden.Requirement.Provenance.Describe());
        Assert.Contains(overridden.Superseded, r => r.Raw == "18.20.2");
        Assert.Contains(overridden.Diagnostics, d => d.Code == "conflicting-declaration");

        project.ToolOverrides.Remove(ToolKind.Node);
        var cleared = Assert.Single(engine.Resolve(project).Tools);
        Assert.Equal("18.20.2", cleared.Toolchain!.Version);
        Assert.Equal(ProvenanceKind.File, cleared.Requirement!.Provenance.Kind);
    }

    [Fact]
    public void ManualOverrideReplacesThePinInCrossProjectConflicts()
    {
        var first = new ProjectRecord
        {
            Key = "a", Path = "/a", Name = "a", State = ProjectState.Active,
            Requirements = [Requirement.Pinned(ToolKind.Node, "18.20.2", Provenance.FileOf(".nvmrc"))]
        };
        var second = new ProjectRecord
        {
            Key = "b", Path = "/b", Name = "b", State = ProjectState.Active,
            Requirements = [Requirement.Pinned(ToolKind.Node, "20.11.0", Provenance.FileOf(".nvmrc"))]
        };
        Assert.Single(ResolutionEngine.FindConflicts([first, second]));

        first.ToolOverrides[ToolKind.Node] = "20.11.0";
        Assert.Empty(ResolutionEngine.FindConflicts([first, second]));
    }

    [Fact]
    public void OverrideCanAlsoSatisfyAToolTheProjectDidNotDeclare()
    {
        var engine = new ResolutionEngine([Node("22.11.0")]);
        var project = new ProjectRecord { Key = "p", Path = "/p", Name = "p", State = ProjectState.Active };
        Assert.Empty(engine.Resolve(project).Tools);

        project.ToolOverrides[ToolKind.Node] = "22.11.0";
        var node = Assert.Single(engine.Resolve(project).Tools);
        Assert.Equal(ResolutionStatus.Satisfied, node.Status);
        Assert.Equal("22.11.0", node.Toolchain!.Version);
    }

    [Fact]
    public void CliTagNoteAndOverrideEditThroughTheStoreAndAudit()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var storeRoot = Path.Combine(root, "store");
        var api = Path.Combine(root, "api");
        var web = Path.Combine(root, "web");
        var previousHome = Environment.GetEnvironmentVariable("DEVTOOLS_HOME");
        var originalOut = Console.Out;
        var originalError = Console.Error;
        try
        {
            Directory.CreateDirectory(api);
            Directory.CreateDirectory(web);
            var store = new SqliteStore(storeRoot);
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects =
                [
                    new ProjectRecord { Key = api, Path = api, Name = "api", State = ProjectState.Active },
                    new ProjectRecord { Key = web, Path = web, Name = "web", State = ProjectState.Active }
                ]
            });
            Environment.SetEnvironmentVariable("DEVTOOLS_HOME", storeRoot);

            (int Exit, string Output) Run(params string[] arguments)
            {
                var output = new StringWriter();
                var error = new StringWriter();
                Console.SetOut(output);
                Console.SetError(error);
                try
                {
                    var exit = Program.Main(arguments).GetAwaiter().GetResult();
                    return (exit, output.ToString() + error.ToString());
                }
                finally
                {
                    Console.SetOut(originalOut);
                    Console.SetError(originalError);
                }
            }

            var tag = Run("tag", api, "--add", "backend");
            Assert.Equal(0, tag.Exit);
            Assert.Equal(["backend"], store.Load()!.Projects.Single(p => p.Path == api).Tags);
            Assert.Contains(store.ReadAudit(), e => e.Action == "tag" && e.Target == api && e.Outcome == "started" && e.Detail == "add backend");
            Assert.Contains(store.ReadAudit(), e => e.Action == "tag" && e.Target == api && e.Outcome == "indexed" && e.Detail == "add backend");

            var filtered = Run("list", "--tag", "BACKEND");
            Assert.Equal(0, filtered.Exit);
            Assert.Contains("api", filtered.Output);
            Assert.DoesNotContain("web", filtered.Output);
            var noMatch = Run("list", "--tag", "missing");
            Assert.Equal(0, noMatch.Exit);
            Assert.DoesNotContain("api", noMatch.Output);

            Assert.Equal(0, Run("tag", api, "--remove", "backend").Exit);
            Assert.Empty(store.Load()!.Projects.Single(p => p.Path == api).Tags);

            var note = Run("note", api, "--set", "needs review");
            Assert.Equal(0, note.Exit);
            Assert.Equal("needs review", store.Load()!.Projects.Single(p => p.Path == api).Note);
            Assert.Contains(store.ReadAudit(), e => e.Action == "note" && e.Outcome == "indexed" && e.Detail == "set: needs review");

            Assert.Equal(0, Run("note", api, "--clear").Exit);
            Assert.Null(store.Load()!.Projects.Single(p => p.Path == api).Note);

            var over = Run("override", api, "--tool", "node", "--version", "22.11.0");
            Assert.Equal(0, over.Exit);
            var record = store.Load()!.Projects.Single(p => p.Path == api);
            Assert.Equal("22.11.0", record.ToolOverrides[ToolKind.Node]);
            Assert.Contains(store.ReadAudit(), e => e.Action == "override" && e.Outcome == "indexed" && e.Detail == "node 22.11.0");

            Assert.Equal(0, Run("override", api, "--tool", "node", "--clear").Exit);
            Assert.Empty(store.Load()!.Projects.Single(p => p.Path == api).ToolOverrides);
            Assert.Equal(2, Run("tag", api).Exit);
            Assert.Equal(2, Run("override", api, "--tool", "bogus", "--version", "1").Exit);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("DEVTOOLS_HOME", previousHome);
            Directory.Delete(root, true);
        }
    }

    private static Toolchain Node(string version, string manager = "fnm") => new()
    {
        Tool = ToolKind.Node, Version = version, Path = "/tools/node/" + version,
        Manager = manager, Health = ToolchainHealth.Ok
    };
}
