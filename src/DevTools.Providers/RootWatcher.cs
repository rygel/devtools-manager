using System.Collections.Concurrent;
using System.Diagnostics;
using DevTools.Scan;

namespace DevTools.Providers;

public sealed class RootWatcherOptions
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(750);

    public IReadOnlyList<string> Roots { get; init; } = [];

    public IReadOnlyList<string> Excludes { get; init; } = [];

    public TimeSpan Debounce { get; init; } = DefaultDebounce;

    public int InternalBufferSize { get; init; } = 64 * 1024;
}

/// <summary>One debounced set of changes that asks for a rescan against the previous snapshot.</summary>
public sealed class WatchBatch
{
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>
    /// True when the watcher cannot prove it saw every event (overflow/error, directory moves,
    /// unclassified removals). The caller must run a full ScanService rescan.
    /// </summary>
    public bool FullRescanRequired { get; init; }

    public string? Reason { get; init; }

    public DateTimeOffset ObservedAt { get; init; }
}

/// <summary>
/// Opt-in foreground watcher over configured roots. It raises debounced batches for
/// marker-relevant changes and falls back to a full rescan when events may have been missed.
/// It never watches outside the roots it was given and skips churn inside directories the
/// scanner prunes.
/// </summary>
public sealed class RootWatcher : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Mirror of the scanner's project-relative output directory names.</summary>
    private static readonly HashSet<string> OutputDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "build", "Debug", "Release", "artifacts", "packages"
    };

    private readonly object _gate = new();
    private readonly TimeSpan _debounce;
    private readonly IReadOnlyList<string> _roots;
    private readonly PruningPolicy _pruning;
    private readonly HashSet<string> _pendingPaths = new(PathComparer);
    private readonly ConcurrentDictionary<string, bool> _projectCandidates = new(PathComparer);
    private readonly CancellationTokenSource _dispose = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly int _internalBufferSize;
    private TaskCompletionSource<bool>? _signal;
    private long _version;
    private long _lastEventTimestamp;
    private bool _pendingFullRescan;
    private string? _pendingReason;
    private bool _started;
    private bool _accepting;
    private bool _disposed;

    public RootWatcher(RootWatcherOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Debounce <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Debounce must be greater than zero.");

        _debounce = options.Debounce;
        _internalBufferSize = Math.Clamp(options.InternalBufferSize, 4096, 65536);
        _pruning = new PruningPolicy(options.Excludes);

        var roots = new List<string>();
        foreach (var root in options.Roots)
        {
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("Watch roots must be non-empty paths.", nameof(options));
            var full = Normalize(root);
            if (full is null)
                throw new ArgumentException("Invalid watch root: " + root, nameof(options));
            full = Path.TrimEndingDirectorySeparator(full);
            if (!Directory.Exists(full))
                throw new DirectoryNotFoundException("watch root does not exist: " + full);
            if (!roots.Contains(full, PathComparer))
                roots.Add(full);
        }

        if (roots.Count == 0)
            throw new ArgumentException("At least one watch root is required.", nameof(options));

        _roots = roots;
    }

    /// <summary>
    /// Starts watching and invokes <paramref name="onBatch"/> after each debounced burst.
    /// Completes cleanly on cancellation or disposal.
    /// </summary>
    public async Task RunAsync(Func<WatchBatch, CancellationToken, Task> onBatch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onBatch);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("This watcher has already been started.");
            _started = true;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _dispose.Token);
        var token = linked.Token;
        try
        {
            StartWatchers();

            while (!token.IsCancellationRequested)
            {
                await WaitForPendingAsync(token).ConfigureAwait(false);

                WatchBatch? batch = null;
                while (batch is null)
                {
                    token.ThrowIfCancellationRequested();

                    long version;
                    TimeSpan remaining;
                    lock (_gate)
                    {
                        version = _version;
                        remaining = _debounce - Stopwatch.GetElapsedTime(_lastEventTimestamp);
                    }

                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, token).ConfigureAwait(false);
                        continue;
                    }

                    lock (_gate)
                    {
                        if (_version == version) batch = TakeBatchLocked();
                    }
                }

                token.ThrowIfCancellationRequested();
                await onBatch(batch, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Ctrl+C, caller cancellation and disposal all stop cleanly.
        }
        finally
        {
            StopWatchers();
        }
    }

    /// <summary>
    /// Reports a watcher-level error (for example an internal buffer overflow) and forces the
    /// next batch to require a full rescan.
    /// </summary>
    internal void ReportWatcherError(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        QueueChange(null, fullRescan: true,
            $"watcher error ({error.GetType().Name}): {error.Message}; full rescan required");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _accepting = false;
        }

        _dispose.Cancel();
        StopWatchers();
        _dispose.Dispose();
    }

    private void StartWatchers()
    {
        var created = new List<FileSystemWatcher>();
        try
        {
            foreach (var root in _roots)
            {
                if (!Directory.Exists(root))
                    throw new DirectoryNotFoundException("watch root does not exist: " + root);

                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                    InternalBufferSize = _internalBufferSize
                };
                watcher.Created += (_, e) => OnCreatedOrChanged(root, WatcherChangeTypes.Created, e.FullPath);
                watcher.Changed += (_, e) => OnCreatedOrChanged(root, WatcherChangeTypes.Changed, e.FullPath);
                watcher.Deleted += (_, e) => OnDeletedOrMissing(root, e.FullPath);
                watcher.Renamed += (_, e) => OnRenamed(root, e.OldFullPath, e.FullPath);
                watcher.Error += (_, e) => OnWatcherError(e.GetException());
                created.Add(watcher);
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _accepting = true;
                foreach (var watcher in created)
                {
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
            }
        }
        catch
        {
            lock (_gate)
            {
                _accepting = false;
                _watchers.Clear();
            }
            foreach (var watcher in created)
            {
                try { watcher.EnableRaisingEvents = false; }
                catch (ObjectDisposedException) { }
                watcher.Dispose();
            }
            throw;
        }
    }

    private void StopWatchers()
    {
        List<FileSystemWatcher> toDispose;
        lock (_gate)
        {
            _accepting = false;
            toDispose = [.. _watchers];
            _watchers.Clear();
        }

        foreach (var watcher in toDispose)
        {
            try { watcher.EnableRaisingEvents = false; }
            catch (ObjectDisposedException) { }
            watcher.Dispose();
        }
    }

    private Task WaitForPendingAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_pendingPaths.Count > 0 || _pendingFullRescan || _pendingReason is not null)
                return Task.CompletedTask;
            _signal ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _signal.Task.WaitAsync(token);
        }
    }

    private WatchBatch? TakeBatchLocked()
    {
        if (_pendingPaths.Count == 0 && !_pendingFullRescan && _pendingReason is null) return null;

        var batch = new WatchBatch
        {
            Paths = _pendingPaths.OrderBy(path => path, StringComparer.Ordinal).ToList(),
            FullRescanRequired = _pendingFullRescan,
            Reason = _pendingReason,
            ObservedAt = DateTimeOffset.Now
        };
        _pendingPaths.Clear();
        _pendingFullRescan = false;
        _pendingReason = null;
        return batch;
    }

    private void QueueChange(string? path, bool fullRescan, string? reason)
    {
        lock (_gate)
        {
            if (!_accepting || _disposed) return;

            if (path is not null) _pendingPaths.Add(path);
            if (fullRescan)
            {
                _pendingFullRescan = true;
                _pendingReason ??= reason;
            }

            _version++;
            _lastEventTimestamp = Stopwatch.GetTimestamp();
            var signal = _signal;
            _signal = null;
            signal?.TrySetResult(true);
        }
    }

    private void OnCreatedOrChanged(string root, WatcherChangeTypes changeType, string path)
    {
        var full = Normalize(path);
        if (full is null || !IsWithinRoot(root, full, out _)) return;

        if (Directory.Exists(full))
        {
            // Directory attribute changes come with every child write; child events and Error
            // cover actual changes and overflow. Creation of a directory can bring nested
            // markers into view without separate file events, so require a full rescan.
            if (IsPrunedOrIgnored(root, full, lastIsDirectory: true)) return;
            if (changeType == WatcherChangeTypes.Created)
            {
                InvalidateProjectCandidatesUnder(full);
                QueueChange(full, fullRescan: true, "directory created; full rescan to catch nested markers");
            }
            return;
        }

        if (File.Exists(full))
        {
            if (IsPrunedOrIgnored(root, full, lastIsDirectory: false)) return;
            if (!MarkerCatalog.TryClassify(Path.GetFileName(full), out _, out _)) return;

            InvalidateProjectCandidate(full);
            QueueChange(full, fullRescan: false, null);
            return;
        }

        // The path vanished while the event was being handled; treat it as a removal.
        OnDeletedOrMissing(root, full);
    }

    private void OnDeletedOrMissing(string root, string path)
    {
        var full = Normalize(path);
        if (full is null || !IsWithinRoot(root, full, out _)) return;

        var name = Path.GetFileName(full);
        var isMarkerFile = MarkerCatalog.TryClassify(name, out _, out _);
        var isMarkerDirectory = MarkerCatalog.MarkerDirectories.Contains(name);

        // A removed marker name may be a dotfile (.nvmrc); do not run the hidden-directory
        // prune on it. Unknown removals are checked as possible directories.
        if (IsPrunedOrIgnored(root, full, lastIsDirectory: !isMarkerFile && !isMarkerDirectory)) return;

        InvalidateProjectCandidate(full);
        if (!isMarkerFile) InvalidateProjectCandidatesUnder(full);

        if (isMarkerDirectory)
            QueueChange(full, fullRescan: true, "marker directory removed; full rescan to catch nested markers");
        else if (isMarkerFile)
            QueueChange(full, fullRescan: false, null);
        else
            QueueChange(full, fullRescan: true, "path removed; full rescan in case it was a directory of projects");
    }

    private void OnRenamed(string root, string oldPath, string newPath)
    {
        var oldFull = Normalize(oldPath);
        var newFull = Normalize(newPath);
        if (newFull is null) return;

        var newInRoot = IsWithinRoot(root, newFull, out _);
        var oldInRoot = oldFull is not null && IsWithinRoot(root, oldFull, out _);
        if (!newInRoot && !oldInRoot) return;

        if (Directory.Exists(newFull))
        {
            var newIgnored = !newInRoot || IsPrunedOrIgnored(root, newFull, lastIsDirectory: true);
            var oldIgnored = !oldInRoot || IsPrunedOrIgnored(root, oldFull!, lastIsDirectory: true);
            InvalidateDirectoryParent(oldFull);
            InvalidateDirectoryParent(newFull);
            if (oldFull is not null) InvalidateProjectCandidatesUnder(oldFull);
            if (newInRoot) InvalidateProjectCandidatesUnder(newFull);
            if (!newIgnored || !oldIgnored)
                QueueChange(newInRoot ? newFull : oldFull, fullRescan: true,
                    "directory renamed; full rescan to catch nested markers");
            return;
        }

        if (File.Exists(newFull))
        {
            var newRelevant = newInRoot && !IsPrunedOrIgnored(root, newFull, lastIsDirectory: false) &&
                              MarkerCatalog.TryClassify(Path.GetFileName(newFull), out _, out _);
            var oldRelevant = oldInRoot && !IsPrunedOrIgnored(root, oldFull!, lastIsDirectory: false) &&
                              MarkerCatalog.TryClassify(Path.GetFileName(oldFull!), out _, out _);

            if (newRelevant) InvalidateProjectCandidate(newFull);
            if (oldRelevant) InvalidateProjectCandidate(oldFull!);

            if (newRelevant || oldRelevant)
                QueueChange(newRelevant ? newFull : oldFull, fullRescan: false, null);
            return;
        }

        if (oldInRoot) OnDeletedOrMissing(root, oldFull!);
    }

    private void OnWatcherError(Exception error) => ReportWatcherError(error);

    private bool IsPrunedOrIgnored(string root, string fullPath, bool lastIsDirectory)
    {
        if (!IsWithinRoot(root, fullPath, out var relative) || relative.Length == 0) return false;

        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var directoryPath = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var name = segments[i];
            var isLast = i == segments.Length - 1;
            if (isLast && !lastIsDirectory) break;

            directoryPath = Path.Combine(directoryPath, name);

            // Creating or deleting a marker directory (.git, .mvn, ...) matters even though
            // its contents are pruned; churn inside it is handled by the ancestor pass.
            if (isLast && MarkerCatalog.MarkerDirectories.Contains(name)) continue;

            var depth = i + 1;
            var parent = Path.GetDirectoryName(directoryPath);
            var parentIsVolumeRoot = parent is not null && Path.GetDirectoryName(parent) is null;
            var parentIsProject = OutputDirectoryNames.Contains(name) &&
                                  parent is not null && IsProjectCandidate(parent);
            var decision = _pruning.Evaluate(directoryPath, name, depth, parentIsProject, parentIsVolumeRoot);
            if (decision.ShouldPrune) return true;
        }

        return false;
    }

    private bool IsProjectCandidate(string directory)
    {
        return _projectCandidates.GetOrAdd(directory, static path =>
        {
            try
            {
                foreach (var file in new DirectoryInfo(path).EnumerateFiles())
                {
                    if (MarkerCatalog.TryClassify(file.Name, out _, out var strong) && strong)
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable parent: do not claim it is a project, so the change is kept.
            }
            return false;
        });
    }

    private void InvalidateProjectCandidate(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) _projectCandidates.TryRemove(parent, out _);
    }

    private void InvalidateDirectoryParent(string? path)
    {
        if (path is null) return;
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) _projectCandidates.TryRemove(parent, out _);
    }

    private void InvalidateProjectCandidatesUnder(string directory)
    {
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        foreach (var key in _projectCandidates.Keys)
        {
            if (key.Equals(directory, PathComparison) || key.StartsWith(prefix, PathComparison))
                _projectCandidates.TryRemove(key, out _);
        }
    }

    private static bool IsWithinRoot(string root, string fullPath, out string relative)
    {
        relative = "";
        if (fullPath.Equals(root, PathComparison)) return true;

        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, PathComparison)) return false;

        relative = fullPath[prefix.Length..];
        return true;
    }

    private static string? Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
