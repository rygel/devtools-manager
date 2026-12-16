using System.Diagnostics;
using DevTools.Scan;
using Xunit;

namespace DevTools.Tests;

/// <summary>
/// Local performance gate for a cold scan of a large synthetic tree.
///
/// Disabled by default: set DEVTOOLS_BENCH=1 to run. The tree is generated at test
/// time (tens of thousands of directories) and scanned with the real DirectoryWalker
/// and ProjectScanner. The wall-clock budget is deliberately generous so the gate
/// catches regressions and hangs locally without being flaky on a busy machine.
/// </summary>
public sealed class BenchmarkTests
{
    private const string EnableVariable = "DEVTOOLS_BENCH";
    private static readonly TimeSpan ColdScanBudget = TimeSpan.FromSeconds(30);

    private const int Shards = 25;
    private const int ReposPerShard = 24;
    private const int FillersPerRepo = 16;
    private const int PrunedDepsPerRepo = 5;

    [Fact]
    public void ColdScanOfLargeSyntheticTreeStaysWithinWallClockBudget()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal))
            return;

        var projectCount = Shards * ReposPerShard;
        var createdDirectories = 1 + Shards +
                                 projectCount * (1 + 1 + FillersPerRepo * 2 + 1 + PrunedDepsPerRepo);

        var root = Path.Combine(Path.GetTempPath(), "devtools-bench", Guid.NewGuid().ToString("n")[..12]);
        try
        {
            var generation = Stopwatch.StartNew();
            Directory.CreateDirectory(root);
            GenerateTree(root);
            generation.Stop();

            var options = new ScanOptions
            {
                Roots = [root],
                MaxDepth = 12,
                MaxParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                ReadGitMetadata = false
            };

            var scan = Stopwatch.StartNew();
            var walk = new DirectoryWalker().Walk(options);
            var projects = new ProjectScanner().Build(walk, options);
            scan.Stop();

            var summary =
                $"DEVTOOLS_BENCH synthetic tree: {createdDirectories} directories created in {generation.Elapsed.TotalSeconds:F2}s, " +
                $"DirsVisited={walk.Stats.DirsVisited}, DirsPruned={walk.Stats.DirsPruned}, " +
                $"projects={projects.Count}, cold scan={scan.Elapsed.TotalSeconds:F2}s " +
                $"(budget {ColdScanBudget.TotalSeconds:F0}s)";

            Assert.True(walk.Stats.DirsVisited >= 20_000,
                summary + "; the walker did not visit tens of thousands of directories");

            Assert.True(projects.Count == projectCount,
                summary + $"; expected {projectCount} projects");

            Assert.True(scan.Elapsed <= ColdScanBudget,
                summary + "; cold scan exceeded the wall-clock budget");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static void GenerateTree(string root)
    {
        for (var shard = 0; shard < Shards; shard++)
        {
            var shardDir = Path.Combine(root, $"shard-{shard:00}");
            Directory.CreateDirectory(shardDir);

            for (var repo = 0; repo < ReposPerShard; repo++)
            {
                var repoDir = Path.Combine(shardDir, $"repo-{repo:00}");
                Directory.CreateDirectory(repoDir);

                File.WriteAllText(Path.Combine(repoDir, "package.json"),
                    $$"""{"name":"bench-repo-{{shard}}-{{repo}}","private":true}""");
                if ((shard + repo) % 4 == 0)
                    File.WriteAllText(Path.Combine(repoDir, ".nvmrc"), "20.11.0\n");

                var srcDir = Path.Combine(repoDir, "src");
                Directory.CreateDirectory(srcDir);
                for (var filler = 0; filler < FillersPerRepo; filler++)
                    Directory.CreateDirectory(Path.Combine(srcDir, $"module-{filler:00}", "internal"));

                var nodeModules = Path.Combine(repoDir, "node_modules");
                for (var dep = 0; dep < PrunedDepsPerRepo; dep++)
                    Directory.CreateDirectory(Path.Combine(nodeModules, $"dep-{dep:00}"));
            }
        }
    }
}
