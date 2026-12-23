using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using DevTools.Core.Model;
using DevTools.Providers;

namespace DevTools.Desktop;

public sealed partial class MainWindow
{
    private readonly ComboBox _diskMode = new() { Name = "DiskModeSelector", MinWidth = 220 };
    private readonly TreemapPanel _projectTreemap = new() { Name = "ProjectTreemap", Height = 168, Gap = 2 };
    private readonly TextBlock _projectTreemapHint = Ui.Dim("", 12);
    private readonly TreemapPanel _toolchainsTreemap = new() { Name = "ToolchainsCachesTreemap", Height = 168, Gap = 2 };
    private readonly TextBlock _toolchainsTreemapHint = Ui.Dim("", 12);
    private readonly TextBlock _toolchainDiskTotal = Ui.Dim("", 12);
    private readonly TextBlock _cacheDiskTotal = Ui.Dim("", 12);
    private readonly TextBlock _cacheDiskStatus = Ui.Dim("", 12);
    private readonly TextBlock _cacheCleanupNotice = Ui.Dim("", 12);
    private readonly ListBox _toolchainDiskList = MakeList();
    private readonly ListBox _cacheDiskList = MakeList();
    private readonly Button _refreshCaches = Ui.Button("Measure caches again", "ghost", "RefreshCacheMeasurements");
    private Control? _diskProjectsPanel;
    private Control? _diskToolchainsPanel;
    private CacheCleanupPlan? _cachePlan;
    private string? _cacheError;
    private bool _cacheBusy;

    private void InitializeDiskModeControls()
    {
        _diskMode.ItemsSource = new[] { "Projects", "Toolchains & caches" };
        _diskMode.SelectedIndex = 0;
        AutomationProperties.SetName(_diskMode, "Disk view mode");
        _projectTreemapHint.Name = "ProjectTreemapHint";
        _toolchainsTreemapHint.Name = "ToolchainsCachesTreemapHint";
        _toolchainDiskTotal.Name = "ToolchainDiskTotal";
        _cacheDiskTotal.Name = "CacheDiskTotal";
        _cacheDiskStatus.Name = "CacheDiskStatus";
        _cacheCleanupNotice.Name = "CacheCleanupNotice";
        _cacheCleanupNotice.Text = "Dry run only: package caches are measured for information and are never cleaned from this view.";
        _toolchainDiskList.Name = "ToolchainDiskList";
        _toolchainDiskList.ItemTemplate = new FuncDataTemplate<ToolchainDiskRow>((row, _) => ToolchainDiskRowView(row));
        _toolchainDiskList.MaxHeight = 260;
        _cacheDiskList.Name = "CacheDiskList";
        _cacheDiskList.ItemTemplate = new FuncDataTemplate<CacheDiskRow>((row, _) => CacheDiskRowView(row));
        _cacheDiskList.MaxHeight = 340;
        _refreshCaches.Click += async (_, _) => await RefreshCachePlanAsync();
        _diskMode.SelectionChanged += async (_, _) => await OnDiskModeChangedAsync();
    }

    private StackPanel BuildProjectTreemapSection()
    {
        return new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                Ui.Label("Project disk usage treemap"),
                new Border
                {
                    Background = Palette.Brush(Palette.Raised),
                    BorderBrush = Palette.Brush(Palette.Line),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(2),
                    Child = _projectTreemap
                },
                _projectTreemapHint
            }
        };
    }

    private ScrollViewer BuildToolchainsAndCachesPage()
    {
        var summaryRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { _refreshCaches, _cacheDiskStatus }
        };
        _cacheDiskStatus.VerticalAlignment = VerticalAlignment.Center;
        _refreshCaches.HorizontalAlignment = HorizontalAlignment.Left;
        var body = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new Border
                {
                    Background = Palette.Brush(Palette.Raised),
                    BorderBrush = Palette.Brush(Palette.Line),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(2),
                    Child = _toolchainsTreemap
                },
                _toolchainsTreemapHint,
                summaryRow,
                Ui.Divider(),
                Ui.Label("Installed toolchains"),
                _toolchainDiskTotal,
                _toolchainDiskList,
                Ui.Divider(),
                Ui.Label("Package caches"),
                _cacheCleanupNotice,
                _cacheDiskTotal,
                _cacheDiskList
            }
        };
        return new ScrollViewer
        {
            Content = body,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    private async Task OnDiskModeChangedAsync()
    {
        var toolchainsMode = _diskMode.SelectedIndex == 1;
        if (_diskProjectsPanel is not null) _diskProjectsPanel.IsVisible = !toolchainsMode;
        if (_diskToolchainsPanel is not null) _diskToolchainsPanel.IsVisible = toolchainsMode;
        _diskSearch.IsVisible = !toolchainsMode;
        _diskCount.IsVisible = !toolchainsMode;
        if (!toolchainsMode)
        {
            RenderProjectTreemap(FilteredDiskRows());
            return;
        }
        RenderToolchainsAndCaches();
        await RefreshCachePlanAsync();
    }

    private async Task RefreshCachePlanAsync()
    {
        if (_cacheBusy) return;
        _cacheBusy = true;
        _cacheError = null;
        _cachePlan = null;
        RenderToolchainsAndCaches();
        CacheCleanupPlan? plan = null;
        string? error = null;
        try
        {
            var context = _cacheContext;
            var token = _shutdown.Token;
            plan = await Task.Run(() => CacheCleanup.Plan(context, token), token);
        }
        catch (OperationCanceledException)
        {
            error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            error = ex.Message;
        }
        _cacheBusy = false;
        if (_disposed) return;
        _cachePlan = plan;
        _cacheError = error;
        RenderToolchainsAndCaches();
    }

    private static string FormatExactBytes(long bytes) =>
        bytes.ToString(CultureInfo.InvariantCulture) + " bytes";

    private void RenderProjectTreemap(DiskRow[] rows)

    {
        var tiles = new List<TreemapTile>();
        var unmeasured = 0;
        var zeroMeasured = 0;
        foreach (var row in rows)
        {
            var project = row.Project;
            if (project.SizeBytes is null && project.ArtifactBytes is null)
            {
                unmeasured++;
                continue;
            }
            var weight = project.SizeBytes ?? project.ArtifactBytes!.Value;
            if (weight <= 0)
            {
                zeroMeasured++;
                continue;
            }
            var exact = $"Project size: {(project.SizeBytes is { } size ? FormatExactBytes(size) : "not measured")}" +
                        $"\nBuild artifacts: {(project.ArtifactBytes is { } artifacts ? FormatExactBytes(artifacts) : "not measured")}";
            var tooltip = $"{project.DisplayName}\n{project.Path}\n{exact}";
            var secondary = FormatBytes(weight) +
                            (project.ArtifactBytes is { } artifactBytes && project.SizeBytes is not null
                                ? " · artifacts " + FormatBytes(artifactBytes)
                                : "");
            var plain = $"{project.DisplayName} · {project.Path} · {FormatExactBytes(weight)}" +
                        (project.ArtifactBytes is { } artifactExact ? " · artifacts " + FormatExactBytes(artifactExact) : "");
            tiles.Add(new TreemapTile("ProjectTreemapTile", weight, plain, project.DisplayName, secondary, tooltip,
                new SolidColorBrush(Palette.Accent, 0.26), new SolidColorBrush(Palette.Accent, 0.55)));
        }
        _projectTreemap.SetTiles(tiles);

        var parts = new List<string>();
        if (rows.Length == 0) parts.Add("No active projects match the current view.");
        else if (tiles.Count == 0) parts.Add("No project sizes are measured yet.");
        if (unmeasured > 0)
            parts.Add("Measure sizes with the “Measure disk usage” option and scan again to include " +
                      unmeasured + " unmeasured project" + (unmeasured == 1 ? "" : "s") + " in the treemap.");
        if (zeroMeasured > 0)
            parts.Add(zeroMeasured + " project" + (zeroMeasured == 1 ? "" : "s") + " measured at 0 bytes omitted.");
        if (tiles.Count > 0 && unmeasured == 0 && zeroMeasured == 0)
            parts.Add("Hover a tile for the project path and exact measured bytes.");
        _projectTreemapHint.Text = string.Join(" ", parts);
    }

    private void RenderToolchainsAndCaches()
    {
        var toolRows = new List<ToolchainDiskRow>();
        foreach (var (view, isWsl) in Machines())
        {
            foreach (var toolchain in view.Snapshot.Toolchains)
            {
                var measured = !toolchain.Stale && toolchain.DiskBytes is not null;
                long? bytes = measured ? toolchain.DiskBytes : null;
                var unknown = bytes is null;
                var sizeText = bytes is { } measuredBytes
                    ? $"{FormatBytes(measuredBytes)} ({FormatExactBytes(measuredBytes)})"
                    : toolchain.Stale ? "unknown (stale scan)" : "unknown (not measured)";
                var environment = isWsl ? "  ·  WSL: " + view.Snapshot.EnvironmentName : "";
                var plain = $"[{view.Snapshot.EnvironmentName}] {ToolIcons.Title(toolchain.Tool)} {toolchain.Version}  ·  " +
                            $"{toolchain.Manager ?? "unknown manager"}  ·  {sizeText}{environment}\n{toolchain.Path}";
                toolRows.Add(new ToolchainDiskRow(toolchain, view, isWsl, bytes, unknown, sizeText, plain));
            }
        }
        _toolchainDiskList.ItemsSource = toolRows;
        var measuredTools = toolRows.Where(row => row.MeasuredBytes is not null).ToList();
        var toolSum = measuredTools.Sum(row => row.MeasuredBytes!.Value);
        var unknownTools = toolRows.Count(row => row.Unknown);
        _toolchainDiskTotal.Text = toolRows.Count == 0
            ? "No installed toolchains in the loaded views."
            : $"Measured total {FormatBytes(toolSum)} ({FormatExactBytes(toolSum)})  ·  " +
              $"{measuredTools.Count} measured, {unknownTools} unknown";

        var cacheRows = new List<CacheDiskRow>();
        if (_cachePlan is not null)
        {
            foreach (var entry in _cachePlan.Entries)
            {
                var present = entry.Present;
                var measured = present && entry.SizeBytes is not null && entry.SizeStatus == "measured";
                long? bytes = measured ? entry.SizeBytes : null;
                var unknown = present && bytes is null;
                var sizeText = bytes is { } measuredBytes
                    ? $"{FormatBytes(measuredBytes)} ({FormatExactBytes(measuredBytes)})"
                    : present ? "unknown" : "not present";
                var status = present && bytes is null ? "  ·  " + entry.SizeStatus : "";
                var plain = $"{entry.Label} ({entry.Tool})  ·  {sizeText}{status}\n{entry.Path}";
                cacheRows.Add(new CacheDiskRow(entry, bytes, unknown, present, sizeText, plain));
            }
        }
        _cacheDiskList.ItemsSource = cacheRows;
        var presentCaches = cacheRows.Where(row => row.Present).ToList();
        var measuredCaches = presentCaches.Where(row => row.MeasuredBytes is not null).ToList();
        var unknownCaches = presentCaches.Count(row => row.Unknown);
        var absentCaches = cacheRows.Count - presentCaches.Count;
        var cacheSum = measuredCaches.Sum(row => row.MeasuredBytes!.Value);
        _cacheDiskTotal.Text = _cacheBusy && _cachePlan is null
            ? "Measuring package caches…"
            : _cachePlan is null
                ? "Package caches have not been measured."
                : $"Measured total {FormatBytes(cacheSum)} ({FormatExactBytes(cacheSum)})  ·  " +
                  $"{measuredCaches.Count} measured, {unknownCaches} unknown" +
                  (absentCaches > 0 ? $", {absentCaches} not present" : "");
        _cacheDiskStatus.Text = _cacheBusy
            ? "Measuring package caches…"
            : _cacheError is not null
                ? "Cache measurement failed: " + _cacheError
                : _cachePlan is not null
                    ? "Informational dry-run plan token " + _cachePlan.Token
                    : "Package caches have not been measured yet.";
        _refreshCaches.IsEnabled = !_cacheBusy;

        var tiles = new List<TreemapTile>();
        foreach (var row in measuredTools)
        {
            var bytes = row.MeasuredBytes!.Value;
            if (bytes <= 0) continue;
            var toolchain = row.Toolchain;
            var title = ToolIcons.Title(toolchain.Tool) + " " + toolchain.Version;
            var tooltip = $"{title} ({toolchain.Manager ?? "unknown manager"})\n{toolchain.Path}\n{FormatExactBytes(bytes)} measured disk usage";
            tiles.Add(new TreemapTile("ToolchainTreemapTile", bytes, $"{title} · {toolchain.Path} · {FormatExactBytes(bytes)}",
                title, FormatBytes(bytes), tooltip,
                new SolidColorBrush(Palette.Accent, 0.34), new SolidColorBrush(Palette.Accent, 0.65)));
        }
        foreach (var row in measuredCaches)
        {
            var bytes = row.MeasuredBytes!.Value;
            if (bytes <= 0) continue;
            var entry = row.Entry;
            var title = entry.Label;
            var tooltip = $"{entry.Label} ({entry.Tool})\n{entry.Path}\n{FormatExactBytes(bytes)} measured by the cache cleanup dry run";
            tiles.Add(new TreemapTile("CacheTreemapTile", bytes, $"{entry.Label} · {entry.Path} · {FormatExactBytes(bytes)}",
                title, FormatBytes(bytes), tooltip,
                new SolidColorBrush(Palette.Accent, 0.16), new SolidColorBrush(Palette.Accent, 0.42)));
        }
        _toolchainsTreemap.SetTiles(tiles);
        var omitted = unknownTools + unknownCaches;
        _toolchainsTreemapHint.Text = _cacheBusy && tiles.Count == 0
            ? "Measuring package caches…"
            : tiles.Count == 0
                ? "No measured sizes to draw. Unmeasured or stale toolchains and unmeasured caches are labelled unknown in the lists below."
                : "Tile area is proportional to measured bytes. " +
                  (omitted > 0
                      ? $"{omitted} unmeasured or stale entr{(omitted == 1 ? "y is" : "ies are")} excluded and labelled unknown below."
                      : "Hover a tile for its path and exact measured bytes.") +
                  (_cacheBusy ? " Measuring package caches…" : "");
    }

    private static Control ToolchainDiskRowView(ToolchainDiskRow? row)
    {
        if (row is null) return new Panel();
        var toolchain = row.Toolchain;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Text(ToolIcons.Title(toolchain.Tool) + " " + toolchain.Version, 13, bold: true, wrap: false));
        head.Children.Add(Ui.Pill(row.Unknown ? "unknown" : FormatBytes(row.MeasuredBytes), row.Unknown ? Palette.Warn : Palette.Accent));
        if (row.IsWsl) head.Children.Add(Ui.Chip(row.Machine.Snapshot.EnvironmentName));
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(head);
        stack.Children.Add(Ui.Dim((toolchain.Manager ?? "unknown manager") + "  ·  " + row.SizeText, 11, wrap: false));
        var path = Ui.Dim(toolchain.Path, 11, mono: true, wrap: false);
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(path);
        AutomationProperties.SetName(stack, row.Plain);
        return stack;
    }

    private static Control CacheDiskRowView(CacheDiskRow? row)
    {
        if (row is null) return new Panel();
        var entry = row.Entry;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Text(entry.Label, 13, bold: true, wrap: false));
        head.Children.Add(Ui.Chip(entry.Tool));
        var color = row.Unknown ? Palette.Warn : row.Present ? Palette.Accent : Palette.TextFaint;
        head.Children.Add(Ui.Pill(row.Unknown ? "unknown" : row.Present ? FormatBytes(row.MeasuredBytes) : "not present", color));
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(head);
        var details = row.Present && row.Unknown
            ? "unknown  ·  " + entry.SizeStatus
            : row.SizeText;
        stack.Children.Add(Ui.Dim(details, 11, wrap: false));
        var path = Ui.Dim(entry.Path, 11, mono: true, wrap: false);
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(path);
        AutomationProperties.SetName(stack, row.Plain);
        return stack;
    }
}
