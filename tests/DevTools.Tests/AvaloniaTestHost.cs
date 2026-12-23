using Avalonia;
using Avalonia.Headless;
using Xunit;

namespace DevTools.Tests;

/// <summary>Avalonia can be set up once per process, and its UI thread is single-threaded.</summary>
[CollectionDefinition("Avalonia")]
public sealed class AvaloniaSerialGroup;

internal static class AvaloniaTestHost
{
    private static readonly object Gate = new();
    private static bool _started;

    public static void Ensure()
    {
        lock (Gate)
        {
            if (!_started)
            {
                AppBuilder.Configure<DevTools.Desktop.App>().UseSkia()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
                _started = true;
            }
            // xUnit installs its own synchronization context around each test. UI event handlers
            // await background work, so route their continuations through the Avalonia dispatcher;
            // RunJobs() then pumps them on the UI thread as the real app loop does.
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
                && SynchronizationContext.Current is not Avalonia.Threading.AvaloniaSynchronizationContext)
                SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext());
        }
    }
}
