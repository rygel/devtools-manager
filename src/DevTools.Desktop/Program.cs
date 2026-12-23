using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace DevTools.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<App>()
        .UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class App : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        AppTheme.Resources(Resources);
        Styles.Add(AppTheme.Create());
        Styles.Add(AppTheme.Styles());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            if (desktop.Args?.Contains("--validate-startup", StringComparer.Ordinal) == true)
            {
                window.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    Console.WriteLine("DevTools desktop window opened.");
                    desktop.Shutdown();
                });
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
