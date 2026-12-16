using System.Text;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class CacheCleanupTests
{
    [Fact]
    public void PlanListsKnownCachesMeasuresBytesAndMarksAbsentLocations()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        var local = Path.Combine(root, "local");
        var npmCache = Path.Combine(local, "npm-cache");
        var pnpmStore = Path.Combine(local, "pnpm", "store");
        var yarnCache = Path.Combine(local, "Yarn", "Cache");
        var yarnBerry = Path.Combine(home, ".yarn", "berry", "cache");
        var goCache = Path.Combine(home, "go", "pkg", "mod");
        var mavenRepo = Path.Combine(home, ".m2", "repository");
        var gradleCaches = Path.Combine(home, ".gradle", "caches");
        var nugetPackages = Path.Combine(home, ".nuget", "packages");
        var pipCache = Path.Combine(local, "pip", "cache");
        var uvCache = Path.Combine(local, "uv", "cache");

        var fs = new FakeCacheFileSystem()
            .Directory(npmCache,
                new CacheFileSystemItem("a", false, 10, FileAttributes.Normal),
                new CacheFileSystemItem("nested", true, 0, FileAttributes.Directory))
            .Directory(Path.Combine(npmCache, "nested"),
                new CacheFileSystemItem("b", false, 5, FileAttributes.Normal))
            .Directory(pnpmStore, new CacheFileSystemItem("f", false, 7, FileAttributes.Normal))
            .Directory(yarnCache, new CacheFileSystemItem("f", false, 3, FileAttributes.Normal))
            .Directory(goCache, new CacheFileSystemItem("f", false, 4, FileAttributes.Normal))
            .Directory(mavenRepo, new CacheFileSystemItem("f", false, 20, FileAttributes.Normal))
            .Directory(gradleCaches, new CacheFileSystemItem("f", false, 6, FileAttributes.Normal))
            .Directory(nugetPackages, new CacheFileSystemItem("f", false, 9, FileAttributes.Normal))
            .Directory(pipCache, new CacheFileSystemItem("f", false, 8, FileAttributes.Normal));
        var context = Context(root, fs, trashAvailable: true);

        var plan = CacheCleanup.Plan(context);

        Assert.Equal(16, plan.Token.Length);
        Assert.Equal(
            ["npm", "pnpm", "yarn", "yarn", "go", "maven", "gradle", "nuget", "pip", "uv"],
            plan.Entries.Select(entry => entry.Tool).ToArray());

        var npm = Entry(plan, "npm");
        Assert.Equal(npmCache, npm.Path);
        Assert.True(npm.Present);
        Assert.Equal(15, npm.SizeBytes);
        Assert.Equal("measured", npm.SizeStatus);
        Assert.Equal(CacheCleanupAction.Command, npm.Action);
        Assert.True(npm.Runnable);

        Assert.Equal(7, Entry(plan, "pnpm", "pnpm store").SizeBytes);
        Assert.Equal(3, Entry(plan, "yarn", "Yarn Classic cache").SizeBytes);
        Assert.Equal(4, Entry(plan, "go").SizeBytes);
        Assert.Equal(20, Entry(plan, "maven").SizeBytes);
        Assert.Equal(6, Entry(plan, "gradle").SizeBytes);
        Assert.Equal(9, Entry(plan, "nuget").SizeBytes);
        Assert.Equal(8, Entry(plan, "pip").SizeBytes);

        var berry = Entry(plan, "yarn", "Yarn Berry cache");
        Assert.Equal(yarnBerry, berry.Path);
        Assert.False(berry.Present);
        Assert.Null(berry.SizeBytes);
        Assert.Equal("not present", berry.SizeStatus);
        Assert.False(berry.Runnable);

        var uv = Entry(plan, "uv");
        Assert.Equal(uvCache, uv.Path);
        Assert.False(uv.Present);
        Assert.Null(uv.SizeBytes);
        Assert.Equal("not present", uv.SizeStatus);

        Assert.All(plan.Entries, entry => Assert.True(CacheCleanup.IsKnownCachePath(entry.Path, context)));
        Assert.All(plan.Entries, entry => Assert.True(entry.Safe));
    }

    [Fact]
    public void SizeAndInspectionFailuresAreReportedAsUnavailableInsteadOfMeasured()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var npmCache = Path.Combine(root, "local", "npm-cache");
        var pnpmStore = Path.Combine(root, "local", "pnpm", "store");
        var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
        var fs = new FakeCacheFileSystem()
            .Directory(npmCache, new CacheFileSystemItem("f", false, 5, FileAttributes.Normal))
            .Directory(pnpmStore, new CacheFileSystemItem("f", false, 5, FileAttributes.Normal))
            .Unreadable(npmCache)
            .ThrowAttributes(pnpmStore);
        var context = Context(root, fs, trashAvailable: true);

        var plan = CacheCleanup.Plan(context);

        var npm = Entry(plan, "npm");
        Assert.True(npm.Present);
        Assert.Null(npm.SizeBytes);
        Assert.StartsWith("unavailable:", npm.SizeStatus, StringComparison.Ordinal);

        var pnpm = Entry(plan, "pnpm");
        Assert.False(pnpm.Present);
        Assert.False(pnpm.Safe);
        Assert.Equal(CacheCleanupAction.Refused, pnpm.Action);
        Assert.Null(pnpm.SizeBytes);
        Assert.StartsWith("unavailable:", pnpm.SizeStatus, StringComparison.Ordinal);

        var maven = Entry(plan, "maven");
        Assert.Equal(mavenRepo, maven.Path);
        Assert.False(maven.Present);
        Assert.Equal("not present", maven.SizeStatus);
    }

    [Fact]
    public void SymlinkedReparseAndNestedReparseCacheRootsAreRefusedAndNeverTouched()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var npmCache = Path.Combine(root, "local", "npm-cache");
        var pnpmStore = Path.Combine(root, "local", "pnpm", "store");
        var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
        var gradleCaches = Path.Combine(root, "home", ".gradle", "caches");
        var fs = new FakeCacheFileSystem()
            .Directory(npmCache, new CacheFileSystemItem("f", false, 4, FileAttributes.Normal))
            .ReparseDirectory(pnpmStore)
            .Directory(mavenRepo, new CacheFileSystemItem("f", false, 4, FileAttributes.Normal))
            .ReparseDirectory(Path.Combine(root, "home", ".m2"))
            .Directory(gradleCaches,
                new CacheFileSystemItem("link", true, 0, FileAttributes.Directory | FileAttributes.ReparsePoint));
        var context = Context(root, fs, trashAvailable: true);

        var plan = CacheCleanup.Plan(context);

        var pnpm = Entry(plan, "pnpm");
        Assert.False(pnpm.Present);
        Assert.False(pnpm.Safe);
        Assert.Equal(CacheCleanupAction.Refused, pnpm.Action);
        Assert.Null(pnpm.SizeBytes);
        Assert.Contains("symbolic link", pnpm.SizeStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("symbolic link", pnpm.SafetyError ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.False(pnpm.Runnable);

        var maven = Entry(plan, "maven");
        Assert.False(maven.Safe);
        Assert.Equal(CacheCleanupAction.Refused, maven.Action);
        Assert.Contains("symbolic link", maven.SizeStatus, StringComparison.OrdinalIgnoreCase);

        var gradle = Entry(plan, "gradle");
        Assert.True(gradle.Present);
        Assert.False(gradle.Safe);
        Assert.Equal(CacheCleanupAction.Refused, gradle.Action);
        Assert.Null(gradle.SizeBytes);
        Assert.Contains("contains a symbolic link", gradle.SizeStatus, StringComparison.OrdinalIgnoreCase);

        var npm = Entry(plan, "npm");
        Assert.True(npm.Safe);
        Assert.Equal(CacheCleanupAction.Command, npm.Action);

        Assert.True(CacheCleanup.HasUnsafePath(pnpmStore, fs));
        Assert.True(CacheCleanup.IsKnownCachePath(pnpmStore, context));
        Assert.False(CacheCleanup.IsKnownCachePath(Path.Combine(root, "other", "cache"), context));
        Assert.False(CacheCleanup.IsKnownCachePath("relative/cache", context));

        var runner = new RecordingRunner();
        var trash = new RecordingTrash();
        var audit = new List<(string Action, string Target, string Detail, string Outcome, bool Reversible)>();
        var result = CacheCleanup.Apply(plan.Token, context, runner, trash,
            (action, target, detail, outcome, reversible) =>
            {
                audit.Add((action, target, detail, outcome, reversible));
                return true;
            });

        Assert.False(result.Succeeded);
        Assert.Equal(["npm"], runner.Calls.Select(call => call.File).ToArray());
        Assert.Empty(trash.Moved);
        Assert.Contains(result.Items, item => item.Tool == "pnpm" && item.Outcome == "refused" && !item.Executed);
        Assert.Contains(result.Items, item => item.Tool == "maven" && item.Outcome == "refused" && !item.Executed);
        Assert.Contains(result.Items, item => item.Tool == "gradle" && item.Outcome == "refused" && !item.Executed);
        Assert.Contains(audit, item => item.Target == pnpmStore && item.Outcome == "refused");
        Assert.Contains(audit, item => item.Target == mavenRepo && item.Outcome == "refused");
        Assert.Contains(audit, item => item.Target == gradleCaches && item.Outcome == "refused");
    }

    [Fact]
    public void ApplyRefusesAMissingWrongOrChangedPlanTokenBeforeAnyStep()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var context = Context(root, trashAvailable: true);
            var npmCache = Path.Combine(root, "local", "npm-cache");
            Directory.CreateDirectory(npmCache);
            File.WriteAllText(Path.Combine(npmCache, "one"), "12345");
            var plan = CacheCleanup.Plan(context);
            var runner = new RecordingRunner();
            var trash = new RecordingTrash();
            var audit = new List<(string Action, string Target, string Detail, string Outcome, bool Reversible)>();

            CacheAuditWriter writer = (action, target, detail, outcome, reversible) =>
            {
                audit.Add((action, target, detail, outcome, reversible));
                return true;
            };

            var missing = CacheCleanup.Apply(null, context, runner, trash, writer);
            Assert.False(missing.Succeeded);
            Assert.Contains("plan", missing.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Empty(runner.Calls);
            Assert.Empty(trash.Moved);
            Assert.Empty(audit);

            var wrong = CacheCleanup.Apply("0000000000000000", context, runner, trash, writer);
            Assert.False(wrong.Succeeded);
            Assert.Contains("plan", wrong.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Empty(runner.Calls);
            Assert.Empty(trash.Moved);
            Assert.Empty(audit);

            File.WriteAllText(Path.Combine(npmCache, "two"), "more-data");
            var changed = CacheCleanup.Apply(plan.Token, context, runner, trash, writer);
            Assert.False(changed.Succeeded);
            Assert.Contains("changed", changed.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Empty(runner.Calls);
            Assert.Empty(trash.Moved);
            Assert.Empty(audit);
            Assert.True(File.Exists(Path.Combine(npmCache, "two")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManualAndRunnableClassificationDependsOnDocumentedCommandsAndTrashAvailability()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var npmCache = Path.Combine(root, "local", "npm-cache");
        var pnpmStore = Path.Combine(root, "local", "pnpm", "store");
        var yarnCache = Path.Combine(root, "local", "Yarn", "Cache");
        var goCache = Path.Combine(root, "home", "go", "pkg", "mod");
        var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
        var gradleCaches = Path.Combine(root, "home", ".gradle", "caches");
        var nugetPackages = Path.Combine(root, "home", ".nuget", "packages");
        var pipCache = Path.Combine(root, "local", "pip", "cache");
        var fake = new CacheFileSystemItem("f", false, 2, FileAttributes.Normal);
        var fs = new FakeCacheFileSystem()
            .Directory(npmCache, fake)
            .Directory(pnpmStore, fake)
            .Directory(yarnCache, fake)
            .Directory(goCache, fake)
            .Directory(mavenRepo, fake)
            .Directory(gradleCaches, fake)
            .Directory(nugetPackages, fake)
            .Directory(pipCache, fake);

        var manualContext = Context(root, fs, trashAvailable: false);
        var manualPlan = CacheCleanup.Plan(manualContext);

        var npm = Entry(manualPlan, "npm");
        Assert.Equal(CacheCleanupAction.Command, npm.Action);
        Assert.True(npm.Runnable);
        Assert.Equal("npm", npm.FileName);
        Assert.Equal(["cache", "clean", "--force"], npm.Arguments);

        var pnpm = Entry(manualPlan, "pnpm");
        Assert.Equal(CacheCleanupAction.Command, pnpm.Action);
        Assert.Equal("pnpm", pnpm.FileName);
        Assert.Equal(["store", "prune"], pnpm.Arguments);

        var go = Entry(manualPlan, "go");
        Assert.Equal(CacheCleanupAction.Command, go.Action);
        Assert.Equal("go", go.FileName);
        Assert.Equal(["clean", "-modcache"], go.Arguments);

        foreach (var tool in new[] { "maven", "gradle", "nuget", "pip", "uv" })
        {
            var entry = tool == "uv" ? Entry(manualPlan, "uv") : Entry(manualPlan, tool);
            Assert.Equal(CacheCleanupAction.Manual, entry.Action);
            Assert.True(entry.IsManual);
            Assert.False(entry.Runnable);
            Assert.Null(entry.FileName);
            Assert.Empty(entry.Arguments);
            Assert.Contains("No documented clean command", entry.Instruction, StringComparison.Ordinal);
            Assert.Contains("manually", entry.Instruction, StringComparison.Ordinal);
        }

        var yarn = Entry(manualPlan, "yarn", "Yarn Classic cache");
        Assert.Equal(CacheCleanupAction.Manual, yarn.Action);
        Assert.Null(yarn.FileName);
        Assert.Empty(yarn.Arguments);

        var trashContext = Context(root, fs, trashAvailable: true);
        var trashPlan = CacheCleanup.Plan(trashContext);
        foreach (var tool in new[] { "maven", "gradle", "nuget", "pip" })
        {
            var entry = Entry(trashPlan, tool);
            Assert.Equal(CacheCleanupAction.Trash, entry.Action);
            Assert.True(entry.Runnable);
            Assert.Null(entry.FileName);
            Assert.Empty(entry.Arguments);
        }
        Assert.Equal(CacheCleanupAction.Trash, Entry(trashPlan, "yarn", "Yarn Classic cache").Action);
        Assert.Equal(CacheCleanupAction.Command, Entry(trashPlan, "pnpm").Action);
        var absentUv = Entry(trashPlan, "uv");
        Assert.False(absentUv.Present);
        Assert.Equal(CacheCleanupAction.Trash, absentUv.Action);
        Assert.False(absentUv.Runnable);
        Assert.NotEqual(manualPlan.Token, trashPlan.Token);
    }

    [Fact]
    public void ApplyRunsDocumentedCommandsMovesOtherCachesToTrashAndAuditsEveryEntry()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var context = Context(root, trashAvailable: true);
            var npmCache = Path.Combine(root, "local", "npm-cache");
            var pnpmStore = Path.Combine(root, "local", "pnpm", "store");
            var goCache = Path.Combine(root, "home", "go", "pkg", "mod");
            var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
            foreach (var directory in new[] { npmCache, pnpmStore, goCache, mavenRepo })
                Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(npmCache, "a"), "1234");
            File.WriteAllText(Path.Combine(pnpmStore, "b"), "123");
            File.WriteAllText(Path.Combine(goCache, "c"), "12");
            File.WriteAllText(Path.Combine(mavenRepo, "d"), "1");

            var plan = CacheCleanup.Plan(context);
            var runner = new RecordingRunner();
            var trash = new RecordingTrash();
            var audit = new List<(string Action, string Target, string Detail, string Outcome, bool Reversible)>();

            var result = CacheCleanup.Apply(plan.Token, context, runner, trash,
                (action, target, detail, outcome, reversible) =>
                {
                    audit.Add((action, target, detail, outcome, reversible));
                    return true;
                });

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(["npm", "pnpm", "go"], runner.Calls.Select(call => call.File).ToArray());
            Assert.Equal(["cache", "clean", "--force"], runner.Calls[0].Arguments);
            Assert.Equal(["store", "prune"], runner.Calls[1].Arguments);
            Assert.Equal(["clean", "-modcache"], runner.Calls[2].Arguments);
            Assert.Equal([mavenRepo], trash.Moved);

            Assert.Equal("cache-clean-plan", audit[0].Action);
            Assert.Equal("started", audit[0].Outcome);
            Assert.Contains(audit, item => item.Target == npmCache && item.Outcome == "started");
            Assert.Contains(audit, item => item.Target == npmCache && item.Outcome == "completed");
            Assert.Contains(audit, item => item.Target == pnpmStore && item.Outcome == "completed");
            Assert.Contains(audit, item => item.Target == goCache && item.Outcome == "completed");
            Assert.Contains(audit, item => item.Target == mavenRepo && item.Outcome == "trashed" && item.Reversible);
            Assert.All(plan.Entries, entry =>
                Assert.Contains(audit, item => item.Action == "cache-clean" && item.Target == entry.Path));
            Assert.Equal(plan.Entries.Count(entry => !entry.Present),
                result.Items.Count(item => !item.Executed && item.Outcome == "skipped"));
            Assert.True(Directory.Exists(mavenRepo));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ApplyReportsFailedCommandsAndAuditsTheFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var context = Context(root, trashAvailable: true);
            var pnpmStore = Path.Combine(root, "local", "pnpm", "store");
            Directory.CreateDirectory(pnpmStore);
            File.WriteAllText(Path.Combine(pnpmStore, "b"), "123");
            var plan = CacheCleanup.Plan(context);
            var runner = new RecordingRunner
            {
                Respond = (file, _) => file == "pnpm"
                    ? new ProcessResult { ExitCode = 1, StdErr = "prune failed" }
                    : new ProcessResult { ExitCode = 0, StdOut = "ok" }
            };
            var audit = new List<(string Action, string Target, string Detail, string Outcome, bool Reversible)>();

            var result = CacheCleanup.Apply(plan.Token, context, runner, new RecordingTrash(),
                (action, target, detail, outcome, reversible) =>
                {
                    audit.Add((action, target, detail, outcome, reversible));
                    return true;
                });

            Assert.False(result.Succeeded);
            var failed = Assert.Single(result.Items, item => item.Tool == "pnpm");
            Assert.True(failed.Executed);
            Assert.False(failed.Succeeded);
            Assert.Equal("failed", failed.Outcome);
            Assert.Contains("prune failed", failed.Message, StringComparison.Ordinal);
            Assert.Contains(audit, item => item.Target == pnpmStore && item.Outcome == "failed");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManualStepsAreReportedAuditedAndNotExecuted()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var context = Context(root, trashAvailable: false);
            var npmCache = Path.Combine(root, "local", "npm-cache");
            var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
            Directory.CreateDirectory(npmCache);
            Directory.CreateDirectory(mavenRepo);
            File.WriteAllText(Path.Combine(npmCache, "a"), "1234");
            File.WriteAllText(Path.Combine(mavenRepo, "d"), "1");
            var plan = CacheCleanup.Plan(context);
            var runner = new RecordingRunner();
            var trash = new RecordingTrash();
            var audit = new List<(string Action, string Target, string Detail, string Outcome, bool Reversible)>();

            var result = CacheCleanup.Apply(plan.Token, context, runner, trash,
                (action, target, detail, outcome, reversible) =>
                {
                    audit.Add((action, target, detail, outcome, reversible));
                    return true;
                });

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(["npm"], runner.Calls.Select(call => call.File).ToArray());
            Assert.Empty(trash.Moved);
            var maven = Assert.Single(result.Items, item => item.Tool == "maven");
            Assert.False(maven.Executed);
            Assert.Equal("manual", maven.Outcome);
            Assert.Contains("No documented clean command", maven.Message, StringComparison.Ordinal);
            Assert.Contains(audit, item => item.Target == mavenRepo && item.Outcome == "manual");
            Assert.True(Directory.Exists(mavenRepo));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void StoreExecutionRequiresConfirmationAndTokenAndAuditsEveryStep()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var context = Context(root, trashAvailable: true);
            var mavenRepo = Path.Combine(root, "home", ".m2", "repository");
            Directory.CreateDirectory(mavenRepo);
            File.WriteAllText(Path.Combine(mavenRepo, "d"), "1");
            var plan = CacheCleanup.Plan(context);
            var store = new SqliteStore(Path.Combine(root, "store"));
            var runner = new RecordingRunner();
            var trash = new RecordingTrash();

            var unconfirmed = CacheCleanupExecution.Apply(store, false, plan.Token, context, runner, trash);
            Assert.False(unconfirmed.Succeeded);
            Assert.Contains("--yes", unconfirmed.Error ?? "", StringComparison.Ordinal);
            Assert.Empty(trash.Moved);
            Assert.Empty(store.ReadAudit());

            var wrongToken = CacheCleanupExecution.Apply(store, true, "0000000000000000", context, runner, trash);
            Assert.False(wrongToken.Succeeded);
            Assert.Contains("plan", wrongToken.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Empty(trash.Moved);
            Assert.Empty(store.ReadAudit());

            var applied = CacheCleanupExecution.Apply(store, true, plan.Token, context, runner, trash);
            Assert.True(applied.Succeeded, applied.Error);
            Assert.Equal([mavenRepo], trash.Moved);
            var audit = store.ReadAudit();
            Assert.Contains(audit, entry => entry.Action == "cache-clean-plan" && entry.Outcome == "started" && entry.PlanId == plan.Token);
            Assert.Contains(audit, entry => entry.Action == "cache-clean" && entry.Target == mavenRepo &&
                                           entry.Outcome == "trashed" && entry.Reversible && entry.PlanId == plan.Token);
            Assert.All(plan.Entries, entry =>
                Assert.Contains(audit, item => item.Action == "cache-clean" && item.Target == entry.Path && item.PlanId == plan.Token));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ArtifactPruneNeverIncludesPackageCaches()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        try
        {
            Directory.CreateDirectory(Path.Combine(project, "node_modules"));
            Directory.CreateDirectory(Path.Combine(project, ".m2", "repository"));
            Directory.CreateDirectory(Path.Combine(project, ".gradle", "caches"));
            var record = new ProjectRecord { Path = project };
            var targets = ArtifactCleanup.Plan([record], project);
            var target = Assert.Single(targets);
            Assert.Equal(Path.Combine(project, "node_modules"), target.Directory);
            Assert.DoesNotContain(targets, item =>
                item.Directory.Contains(Path.DirectorySeparatorChar + ".m2" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                item.Directory.Contains(Path.DirectorySeparatorChar + ".gradle" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static CachePlanEntry Entry(CacheCleanupPlan plan, string tool, string? label = null)
    {
        return label is null
            ? Assert.Single(plan.Entries, entry => entry.Tool == tool)
            : Assert.Single(plan.Entries, entry => entry.Tool == tool && entry.Label == label);
    }

    private static CacheCleanupContext Context(string root, bool trashAvailable)
    {
        return new CacheCleanupContext
        {
            Windows = true,
            MacOS = false,
            Home = Path.Combine(root, "home"),
            LocalAppData = Path.Combine(root, "local"),
            XdgCacheHome = "",
            XdgDataHome = "",
            EnvironmentVariable = _ => null,
            TrashAvailable = trashAvailable,
            ResolveCommand = (file, arguments) => (file, arguments)
        };
    }

    private static CacheCleanupContext Context(string root, ICacheFileSystem fs, bool trashAvailable)
    {
        return new CacheCleanupContext
        {
            Windows = true,
            MacOS = false,
            Home = Path.Combine(root, "home"),
            LocalAppData = Path.Combine(root, "local"),
            XdgCacheHome = "",
            XdgDataHome = "",
            EnvironmentVariable = _ => null,
            FileSystem = fs,
            TrashAvailable = trashAvailable,
            ResolveCommand = (file, arguments) => (file, arguments)
        };
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private sealed class FakeCacheFileSystem : ICacheFileSystem
    {
        private readonly Dictionary<string, FileAttributes> _attributes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<CacheFileSystemItem>> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unreadable = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _throwAttributes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _times = new(StringComparer.OrdinalIgnoreCase);

        public FakeCacheFileSystem Directory(string path, params CacheFileSystemItem[] items)
        {
            var full = Normalize(path);
            _attributes[full] = FileAttributes.Directory;
            _entries[full] = items.ToList();
            _times[full] = new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc);
            return this;
        }

        public FakeCacheFileSystem ReparseDirectory(string path)
        {
            var full = Normalize(path);
            _attributes[full] = FileAttributes.Directory | FileAttributes.ReparsePoint;
            _entries.TryAdd(full, []);
            return this;
        }

        public FakeCacheFileSystem Unreadable(string path)
        {
            _unreadable.Add(Normalize(path));
            return this;
        }

        public FakeCacheFileSystem ThrowAttributes(string path)
        {
            _throwAttributes.Add(Normalize(path));
            return this;
        }

        public FileAttributes? GetAttributes(string path)
        {
            var full = Normalize(path);
            if (_throwAttributes.Contains(full)) throw new UnauthorizedAccessException("access denied");
            return _attributes.TryGetValue(full, out var attributes) ? attributes : null;
        }

        public IReadOnlyList<CacheFileSystemItem>? Enumerate(string directory)
        {
            var full = Normalize(directory);
            if (_unreadable.Contains(full)) return null;
            return _entries.TryGetValue(full, out var items) ? items : null;
        }

        public DateTime? GetLastWriteTimeUtc(string path) =>
            _times.TryGetValue(Normalize(path), out var value) ? value : null;
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult> Respond { get; init; } =
            (_, _) => new ProcessResult { ExitCode = 0, StdOut = "ok" };

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null,
            Encoding? outputEncoding = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return Respond(fileName, arguments);
        }
    }

    private sealed class RecordingTrash : ICacheTrash
    {
        public List<string> Moved { get; } = [];

        public void Move(string path) => Moved.Add(path);
    }
}
