using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

public sealed class IndexScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-index-scan-tests", Guid.NewGuid().ToString("n"));
    private readonly string _code;
    private readonly SqliteStore _store;
    private readonly IndexScan _scan;

    public IndexScanTests()
    {
        _code = Path.Combine(_root, "code");
        var deep = Path.Combine(_code, "a", "b", "api");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "package.json"), """{ "name": "api" }""");
        File.WriteAllText(Path.Combine(deep, ".nvmrc"), "20\n");
        _store = new SqliteStore(Path.Combine(_root, "store"));
        _store.SaveConfig(new StoreConfig { Roots = [_code], MaxDepth = 1, Initialised = true });
        _scan = new IndexScan(_store, new ScanService(_ => new EmptyInventory()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task ConfiguredDepthAppliesAndARunOverrideIsNotKept()
    {
        var configured = await _scan.RunAsync(new IndexScanOptions { AllowProbing = false });
        Assert.True(configured.Succeeded, configured.Error);
        Assert.DoesNotContain(configured.Snapshot!.Projects, p => p.Name == "api");

        var deeper = await _scan.RunAsync(new IndexScanOptions { MaxDepth = 6, AllowProbing = false });
        Assert.Contains(deeper.Snapshot!.Projects, p => p.Name == "api" && p.IsCurrent);
        Assert.Equal(1, _store.LoadConfig().MaxDepth);

        var again = await _scan.RunAsync(new IndexScanOptions { AllowProbing = false });
        Assert.DoesNotContain(again.Snapshot!.Projects, p => p.Name == "api" && p.IsCurrent);
    }

    [Fact]
    public async Task TheSnapshotIsSavedAndConfiguredMeasurementIsUsed()
    {
        var config = _store.LoadConfig();
        config.MaxDepth = 6;
        config.MeasureSizes = true;
        _store.SaveConfig(config);

        var result = await _scan.RunAsync(new IndexScanOptions { AllowProbing = false });

        Assert.True(result.Succeeded, result.Error);
        var saved = Assert.Single(_store.Load()!.Projects, p => p.Name == "api");
        Assert.NotNull(saved.SizeBytes);
        Assert.Equal([_code], result.Roots);
    }

    [Fact]
    public async Task GivenRootsAreScannedAndBecomeTheConfiguredRoots()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(Path.Combine(other, "web"));
        File.WriteAllText(Path.Combine(other, "web", "package.json"), """{ "name": "web" }""");

        var result = await _scan.RunAsync(new IndexScanOptions { Roots = [other], AllowProbing = false });

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains(result.Snapshot!.Projects, p => p.Name == "web");
        Assert.Equal([other], _store.LoadConfig().Roots);
        Assert.Equal([other], _scan.Roots(new IndexScanOptions()));
    }

    [Fact]
    public async Task RetryUpdatesOnlyTheSelectedRootAndKeepsTheConfiguration()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "package.json"), """{ "name": "web" }""");
        await _scan.RunAsync(new IndexScanOptions { Roots = [_code, other], MaxDepth = 6, IncludeInventory = false });
        File.Delete(Path.Combine(other, "package.json"));
        File.WriteAllText(Path.Combine(_code, "a", "b", "api", ".nvmrc"), "24\n");

        var retry = await _scan.RunAsync(new IndexScanOptions { RetryRoot = _code, MaxDepth = 6, IncludeInventory = false });

        Assert.True(retry.Succeeded, retry.Error);
        Assert.Equal([_code, other], _store.LoadConfig().Roots);
        Assert.Contains(retry.Snapshot!.Projects, project => project.Name == "web");
        Assert.Contains(_store.Changes()!.EnvironmentChanges, change =>
            change.StartsWith("+ Requirement api ", StringComparison.Ordinal) &&
            change.EndsWith(" 24", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunRefusesWhileAnotherOperationHoldsTheIndex()
    {
        using (_store.TryAcquireScanLock())
        {
            var result = await _scan.RunAsync(new IndexScanOptions { AllowProbing = false });
            Assert.False(result.Succeeded);
            Assert.Contains("Another operation", result.Error);
        }

        Assert.Null(_store.Load());
    }

    private sealed class EmptyInventory : IToolchainInventory
    {
        public IReadOnlyList<Toolchain> Discover(CancellationToken cancellationToken = default) => [];
    }
}
