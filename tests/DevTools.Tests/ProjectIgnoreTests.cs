using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Scan;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class ProjectIgnoreTests
{
    private static (SqliteStore Store, string Root, string ProjectPath) Setup(ProjectState state = ProjectState.Active, double confidence = 1.0)
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var projectPath = Path.Combine(root, "project");
        Directory.CreateDirectory(projectPath);
        var store = new SqliteStore(Path.Combine(root, "store"));
        store.Save(new IndexSnapshot
        {
            Projects = [new ProjectRecord { Key = "k", Path = projectPath, State = state, Confidence = confidence }]
        });
        return (store, root, projectPath);
    }

    [Fact]
    public void IgnoreMarksTheProjectAndRecordsAnAuditEntry()
    {
        var (store, root, path) = Setup();
        try
        {
            var result = ProjectIgnore.Set(store, path, ignored: true);
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(ProjectState.Ignored, store.Load()!.Projects.Single().State);
            Assert.Contains(store.ReadAudit(), e => e.Action == "ignore" && e.Target == path);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnignoreRestoresActiveWhenConfidenceIsAboveTheThreshold()
    {
        var (store, root, path) = Setup(ProjectState.Ignored, Confidence.Threshold + 0.1);
        try
        {
            Assert.True(ProjectIgnore.Set(store, path, ignored: false).Succeeded);
            Assert.Equal(ProjectState.Active, store.Load()!.Projects.Single().State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnignoreRestoresSuppressedWhenConfidenceIsBelowTheThreshold()
    {
        var (store, root, path) = Setup(ProjectState.Ignored, Confidence.Threshold - 0.1);
        try
        {
            Assert.True(ProjectIgnore.Set(store, path, ignored: false).Succeeded);
            Assert.Equal(ProjectState.Suppressed, store.Load()!.Projects.Single().State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnknownPathIsRejectedWithoutChangingTheIndex()
    {
        var (store, root, _) = Setup();
        try
        {
            var result = ProjectIgnore.Set(store, Path.Combine(root, "elsewhere"), ignored: true);
            Assert.False(result.Succeeded);
            Assert.Contains("No indexed project", result.Message);
            Assert.Equal(ProjectState.Active, store.Load()!.Projects.Single().State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void IgnoredProjectsAreExcludedFromCleanupPlans()
    {
        var (store, root, path) = Setup();
        try
        {
            Directory.CreateDirectory(Path.Combine(path, "node_modules"));
            Assert.True(ProjectIgnore.Set(store, path, ignored: true).Succeeded);
            Assert.Empty(DevTools.Providers.ArtifactCleanup.Plan(store.Load()!.Projects, path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IgnoredStateSurvivesMovingAGitProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "repo");
        try
        {
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            File.WriteAllText(Path.Combine(project, "package.json"), """{ "name": "acme-api" }""");
            File.WriteAllText(Path.Combine(project, ".git", "config"),
                "[remote \"origin\"]\n\turl = https://github.com/acme/api.git\n");

            var store = new SqliteStore(Path.Combine(root, "store"));
            var service = new ScanService();
            var first = await service.ScanAsync(new ScanRequest { Roots = [root], IncludeInventory = false });
            store.Save(first);
            var key = Assert.Single(first.Projects).Key;
            Assert.Equal("git:github.com/acme/api", key);

            Assert.True(ProjectIgnore.Set(store, project, ignored: true).Succeeded);
            var ignored = store.Load()!;
            var firstSeen = Assert.Single(ignored.Projects).FirstSeenAt;

            var movedPath = Path.Combine(root, "moved");
            Directory.Move(project, movedPath);
            var second = await service.ScanAsync(new ScanRequest { Roots = [root], IncludeInventory = false }, ignored);
            var moved = Assert.Single(second.Projects);

            Assert.Equal(key, moved.Key);
            Assert.Equal(firstSeen, moved.FirstSeenAt);
            Assert.Equal(ProjectState.Ignored, moved.State);
            Assert.Equal(movedPath, moved.Path);

            store.Save(second);
            var change = Assert.Single(store.Changes()!.Moved);
            Assert.Equal(key, change.Key);
            Assert.Equal(project, change.FromPath);
            Assert.Equal(movedPath, change.ToPath);
        }
        finally { Directory.Delete(root, true); }
    }
}
