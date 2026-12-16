using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Store;

/// <summary>
/// One scan run. Null values use the stored configuration; set values apply to this run only,
/// except <see cref="Roots"/>, which become the configured roots because the index now covers them.
/// </summary>
public sealed record IndexScanOptions
{
    /// <summary>Scan these roots instead of the configured ones and keep them as the configured roots.</summary>
    public IReadOnlyList<string>? Roots { get; init; }

    public int? MaxDepth { get; init; }

    public bool? FollowSymlinks { get; init; }

    /// <summary>Measure project and toolchain sizes. Null uses the configured measurement default.</summary>
    public bool? Measure { get; init; }

    public bool IncludeInventory { get; init; } = true;

    public bool AllowProbing { get; init; } = true;

    public CancellationToken CancellationToken { get; init; }
}

/// <summary>The saved snapshot and the roots it covers, or why nothing was scanned.</summary>
public sealed record IndexScanResult(IndexSnapshot? Snapshot, IReadOnlyList<string> Roots, string? Error)
{
    public bool Succeeded => Snapshot is not null;
}

/// <summary>
/// Scans and saves the index: takes the index lock, merges the run's options with the stored
/// configuration, falls back to the suggested default roots when none are configured, scans
/// against the previous snapshot, and saves the snapshot and the roots it covers. The CLI's scan
/// and watch and the desktop's Scan button all run through here.
/// </summary>
public sealed class IndexScan(SqliteStore store, ScanService? service = null)
{
    public const string NoRoots = "No scan roots configured. Add one with devtools roots add PATH, or in Settings.";

    private readonly ScanService _service = service ?? new ScanService();

    /// <summary>The roots a run with these options would scan, without scanning. Empty when there are none.</summary>
    public IReadOnlyList<string> Roots(IndexScanOptions options) => ResolveRoots(store.LoadConfig(), options);

    public async Task<IndexScanResult> RunAsync(IndexScanOptions options)
    {
        using var scanLock = store.TryAcquireScanLock();
        if (scanLock is null) return new(null, [], "Another operation is using this index.");

        var config = store.LoadConfig();
        var roots = ResolveRoots(config, options);
        if (roots.Count == 0) return new(null, [], NoRoots);

        var measure = options.Measure ?? config.MeasureSizes;
        var snapshot = await _service.ScanAsync(new ScanRequest
        {
            Roots = [.. roots],
            MaxDepth = options.MaxDepth ?? config.MaxDepth,
            FollowSymlinks = options.FollowSymlinks ?? config.FollowSymlinks,
            Excludes = config.Excludes,
            MeasureSizes = measure,
            MeasureToolchains = measure,
            IncludeInventory = options.IncludeInventory,
            AllowProbing = options.AllowProbing,
            CancellationToken = options.CancellationToken
        }, store.Load()).ConfigureAwait(false);

        store.Save(snapshot);
        config.Roots = [.. roots];
        config.Initialised = true;
        store.SaveConfig(config);
        return new(snapshot, roots, null);
    }

    private static List<string> ResolveRoots(StoreConfig config, IndexScanOptions options)
    {
        if (options.Roots is { Count: > 0 } given) return given.Select(PlatformPaths.Expand).ToList();
        return config.Roots.Count > 0 ? [.. config.Roots] : StoreConfig.WithDefaults().Roots;
    }
}
