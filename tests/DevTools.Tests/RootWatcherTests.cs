using System.Threading.Channels;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class RootWatcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("n"));

    public RootWatcherTests() => Directory.CreateDirectory(_root);

    private string PathOf(string relative) =>
        Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task<WatchBatch> ReadBatchAsync(ChannelReader<WatchBatch> reader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await reader.ReadAsync(timeout.Token);
    }

    [Fact]
    public async Task CreateEditDeleteRenameOfMarkerFileProduceDebouncedCallbacks()
    {
        var project = PathOf("api");
        Directory.CreateDirectory(project);
        var marker = Path.Combine(project, "package.json");
        var renamed = Path.Combine(project, ".nvmrc");

        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(150)
        });
        using var stop = new CancellationTokenSource();
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            File.WriteAllText(marker, """{ "name": "acme" }""");
            var created = await ReadBatchAsync(batches.Reader);
            Assert.Contains(created.Paths, path => SamePath(path, marker));
            Assert.False(created.FullRescanRequired);

            File.AppendAllText(marker, " ");
            var edited = await ReadBatchAsync(batches.Reader);
            Assert.Contains(edited.Paths, path => SamePath(path, marker));
            Assert.False(edited.FullRescanRequired);

            File.Move(marker, renamed);
            var renamedBatch = await ReadBatchAsync(batches.Reader);
            Assert.Contains(renamedBatch.Paths, path => SamePath(path, renamed));
            Assert.False(renamedBatch.FullRescanRequired);

            File.Delete(renamed);
            var deleted = await ReadBatchAsync(batches.Reader);
            Assert.Contains(deleted.Paths, path => SamePath(path, renamed));
            Assert.False(deleted.FullRescanRequired);
        }
        finally
        {
            stop.Cancel();
            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task BurstOfMarkerChangesIsCoalescedIntoOneCallback()
    {
        var first = PathOf("package.json");
        var second = PathOf(".nvmrc");
        var third = PathOf("pom.xml");

        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(300)
        });
        using var stop = new CancellationTokenSource();
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            File.WriteAllText(first, """{ "name": "acme" }""");
            File.WriteAllText(second, "20.11.0\n");
            File.WriteAllText(third, "<project/>");

            var batch = await ReadBatchAsync(batches.Reader);
            Assert.False(batch.FullRescanRequired);
            Assert.Contains(batch.Paths, path => SamePath(path, first));
            Assert.Contains(batch.Paths, path => SamePath(path, second));
            Assert.Contains(batch.Paths, path => SamePath(path, third));

            await Task.Delay(900);
            Assert.False(batches.Reader.TryRead(out _));
        }
        finally
        {
            stop.Cancel();
            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PrunedDirectoriesAndNonMarkerChurnAreIgnored()
    {
        Directory.CreateDirectory(PathOf("project/build"));
        Directory.CreateDirectory(PathOf("project/src"));
        Directory.CreateDirectory(PathOf("node_modules"));
        Directory.CreateDirectory(PathOf("project/.git"));
        Directory.CreateDirectory(PathOf(".hidden"));
        Directory.CreateDirectory(PathOf(".cache"));
        Directory.CreateDirectory(PathOf("other"));
        File.WriteAllText(PathOf("project/package.json"), """{ "name": "acme" }""");

        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(150)
        });
        using var stop = new CancellationTokenSource();
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            File.WriteAllText(PathOf("node_modules/package.json"), "{}");
            File.WriteAllText(PathOf("project/.git/package.json"), "{}");
            File.WriteAllText(PathOf("project/build/package.json"), "{}");
            File.WriteAllText(PathOf(".hidden/package.json"), "{}");
            File.WriteAllText(PathOf(".cache/package.json"), "{}");
            File.WriteAllText(PathOf("notes.txt"), "not a marker");
            File.WriteAllText(PathOf("project/src/main.cs"), "// not a marker");

            await Task.Delay(650);
            Assert.False(batches.Reader.TryRead(out _));

            var marker = PathOf("other/package.json");
            File.WriteAllText(marker, "{}");
            var batch = await ReadBatchAsync(batches.Reader);
            Assert.Contains(batch.Paths, path => SamePath(path, marker));
        }
        finally
        {
            stop.Cancel();
            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CancellationStopsWatcherCleanly()
    {
        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(100)
        });
        using var stop = new CancellationTokenSource();
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            var first = PathOf("package.json");
            File.WriteAllText(first, "{}");
            _ = await ReadBatchAsync(batches.Reader);

            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));

            File.WriteAllText(PathOf(".nvmrc"), "20\n");
            await Task.Delay(400);
            Assert.False(batches.Reader.TryRead(out _));
        }
        finally
        {
            stop.Cancel();
            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DisposalStopsWatcherAndIsIdempotent()
    {
        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(100)
        });
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        });

        try
        {
            File.WriteAllText(PathOf("package.json"), "{}");
            _ = await ReadBatchAsync(batches.Reader);

            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            watcher.Dispose();

            File.WriteAllText(PathOf(".nvmrc"), "20\n");
            await Task.Delay(400);
            Assert.False(batches.Reader.TryRead(out _));

            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                watcher.RunAsync((_, _) => Task.CompletedTask));
        }
        finally
        {
            watcher.Dispose();
        }
    }

    [Fact]
    public async Task WatcherErrorRequestsFullRescan()
    {
        var batches = Channel.CreateUnbounded<WatchBatch>();
        var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = [_root],
            Debounce = TimeSpan.FromMilliseconds(100)
        });
        using var stop = new CancellationTokenSource();
        var run = watcher.RunAsync((batch, _) =>
        {
            batches.Writer.TryWrite(batch);
            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            watcher.ReportWatcherError(new InternalBufferOverflowException("buffer overflow"));

            var batch = await ReadBatchAsync(batches.Reader);
            Assert.True(batch.FullRescanRequired);
            Assert.NotNull(batch.Reason);
            Assert.Contains("InternalBufferOverflowException", batch.Reason);
            Assert.Contains("full rescan", batch.Reason);
        }
        finally
        {
            stop.Cancel();
            watcher.Dispose();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }
}
