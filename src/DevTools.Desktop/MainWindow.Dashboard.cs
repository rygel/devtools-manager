using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;

namespace DevTools.Desktop;

public sealed partial class MainWindow
{
    private readonly ComboBox _dashboardEnvironment = new()
    {
        Name = "DashboardEnvironment",
        MinWidth = 280,
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly ComboBox _activityEnvironment = new()
    {
        Name = "ActivityEnvironment",
        MinWidth = 280,
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly StackPanel _dashboardBody = new() { Spacing = 16 };
    private readonly StackPanel _activityBody = new() { Spacing = 14 };
    private readonly ListBox _activityAudit = MakeList();
    private readonly ListBox _activityScans = MakeList();
    private EnvironmentChoice[] _environmentChoices = [];
    private string _selectedEnvironmentKey = "";
    private bool _syncingEnvironment;

    // Dashboard

    private Grid BuildDashboardPage()
    {
        _dashboardEnvironment.ItemTemplate = EnvironmentChoiceTemplate();
        _dashboardEnvironment.SelectionChanged += OnEnvironmentChanged;
        var selector = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 14),
            Children = { Ui.Label("Environment"), _dashboardEnvironment }
        };
        var scroller = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 980,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children = { _dashboardBody }
            },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        page.Children.Add(selector);
        page.Children.Add(WithRow(scroller, 1));
        RefreshEnvironmentChoices();
        PopulateDashboard();
        return page;
    }

    private static FuncDataTemplate<EnvironmentChoice> EnvironmentChoiceTemplate() =>
        new((choice, _) => new StackPanel
        {
            Spacing = 1,
            Children =
            {
                Ui.Text(choice?.Label, 13, wrap: false),
                Ui.Dim(choice?.Detail, 11, wrap: false)
            }
        });

    private MachineView? SelectedEnvironmentView() =>
        _selectedEnvironmentKey.Length == 0 ? _view : _wslViews.GetValueOrDefault(_selectedEnvironmentKey);

    private void RefreshEnvironmentChoices()
    {
        var choices = new List<EnvironmentChoice>();
        var localLabel = _view is null ? "Local" : "Local" + LocalSuffix(_view);
        var localDetail = _view is null
            ? "No index loaded"
            : $"{Plural(_view.Projects.Count, "project")}  ·  last scanned {_view.Snapshot.ScannedAt:g}";
        choices.Add(new EnvironmentChoice("", localLabel, localDetail));
        foreach (var pair in _wslViews.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var roots = pair.Value.Snapshot.ConfiguredRoots;
            choices.Add(new EnvironmentChoice(pair.Key, "WSL: " + pair.Key,
                $"{Plural(pair.Value.Projects.Count, "project")}  ·  roots: " +
                (roots.Count == 0 ? "none" : string.Join(", ", roots))));
        }

        _environmentChoices = choices.ToArray();
        var selected = _environmentChoices.FirstOrDefault(choice => choice.Key == _selectedEnvironmentKey) ?? _environmentChoices[0];
        _selectedEnvironmentKey = selected.Key;
        _syncingEnvironment = true;
        try
        {
            _dashboardEnvironment.ItemsSource = _environmentChoices;
            _dashboardEnvironment.SelectedItem = selected;
            _activityEnvironment.ItemsSource = _environmentChoices;
            _activityEnvironment.SelectedItem = selected;
        }
        finally { _syncingEnvironment = false; }
    }

    private void OnEnvironmentChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingEnvironment) return;
        if ((sender as ComboBox)?.SelectedItem is not EnvironmentChoice choice) return;
        if (choice.Key == _selectedEnvironmentKey) return;
        _selectedEnvironmentKey = choice.Key;
        _syncingEnvironment = true;
        try
        {
            _dashboardEnvironment.SelectedItem = choice;
            _activityEnvironment.SelectedItem = choice;
        }
        finally { _syncingEnvironment = false; }
        PopulateDashboard();
        PopulateActivity();
    }

    private void PopulateDashboard()
    {
        _dashboardBody.Children.Clear();
        var view = SelectedEnvironmentView();
        if (view is null)
        {
            _dashboardBody.Children.Add(Ui.Empty("No index for this environment",
                _selectedEnvironmentKey.Length == 0
                    ? "Add scan roots in Settings, then press Scan roots."
                    : "Load the WSL index from the WSL page to see its dashboard."));
            return;
        }

        var stats = view.Stats;
        var measured = view.Snapshot.Projects.Any(project => project.ArtifactBytes is not null);
        var reclaimable = stats.ReclaimableBytes is { } bytes ? FormatBytes(bytes) : measured ? FormatBytes(0) : "not measured";
        var stale = view.Projects.Count(p => p.Project.State == ProjectState.Active && p.Project.Stale);
        var environment = _environmentChoices.FirstOrDefault(choice => choice.Key == _selectedEnvironmentKey)?.Label ?? LocalName(view);
        var scanNote = $"Last scanned {view.Snapshot.ScannedAt:g}";
        if (view.Snapshot.Stats.Partial) scanNote += "  ·  incomplete scan";
        _dashboardBody.Children.Add(Ui.Dim($"{environment}  ·  {scanNote}", 12));

        void OpenNeedingAttention()
        {
            _nav.SelectedIndex = PageIndex("Projects");
            _search.Text = "";
            _problemsOnly.IsChecked = true;
        }

        void OpenToolchains()
        {
            _nav.SelectedIndex = PageIndex("Toolchains");
            _toolSearch.Text = "";
        }

        void OpenDisk()
        {
            _nav.SelectedIndex = PageIndex("Disk");
            _diskSearch.Text = "";
        }

        void FilterByEcosystem(string ecosystem)
        {
            _nav.SelectedIndex = PageIndex("Projects");
            _problemsOnly.IsChecked = false;
            _search.Text = ecosystem;
        }

        var cards = new WrapPanel();
        cards.Children.Add(DashboardCard("Projects needing attention", stats.ProjectsWithProblems.ToString("N0"),
            "DashboardAttentionValue", "Active projects with unresolved needs, drift or stale scans.",
            ("Review projects", "DashboardOpenAttention", OpenNeedingAttention)));
        cards.Children.Add(DashboardCard("Distinct missing toolchains", stats.Missing.Count.ToString("N0"),
            "DashboardMissingValue", "Different tool and version constraints that are not installed.",
            ("Open toolchains", "DashboardOpenMissing", OpenToolchains)));
        cards.Children.Add(DashboardCard("Conflicting pins", view.Conflicts.Count.ToString("N0"),
            "DashboardConflictsValue", "Pinned versions that disagree across projects."));
        cards.Children.Add(DashboardCard("Reclaimable artifacts", reclaimable,
            "DashboardReclaimableValue", measured
                ? "Artifact bytes from the latest measured scan."
                : "Build artifacts were not measured in the latest scan.",
            measured ? ("Open disk usage", "DashboardOpenReclaimable", OpenDisk) : null));
        cards.Children.Add(DashboardCard("Stale projects", stale.ToString("N0"),
            "DashboardStaleValue", "Projects unavailable during the latest scan."));
        cards.Children.Add(DashboardCard("Installed toolchains", stats.ToolchainsInstalled.ToString("N0"),
            "DashboardToolchainsValue", stats.UnverifiedToolchains > 0
                ? $"{stats.UnverifiedToolchains:N0} unverified not counted."
                : "Healthy installations in this environment.",
            ("Open toolchains", "DashboardOpenToolchains", OpenToolchains)));
        _dashboardBody.Children.Add(cards);

        _dashboardBody.Children.Add(Ui.Divider());
        _dashboardBody.Children.Add(Ui.Label("Ecosystem mix"));
        _dashboardBody.Children.Add(Ui.Dim("Active projects grouped by detected ecosystem. Select one to filter the Projects page.", 12));
        var ecosystems = new StackPanel { Spacing = 4, Name = "DashboardEcosystems" };
        if (stats.ProjectsByEcosystem.Count == 0)
        {
            ecosystems.Children.Add(Ui.Dim("No active projects yet.", 12));
        }
        else
        {
            var maximum = stats.ProjectsByEcosystem.Values.Max();
            foreach (var (ecosystem, count) in stats.ProjectsByEcosystem.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var share = Math.Clamp(count / (double)maximum, 0, 1);
                var bar = new Grid
                {
                    Height = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    ColumnDefinitions =
                    [
                        new ColumnDefinition(share, GridUnitType.Star),
                        new ColumnDefinition(1 - share, GridUnitType.Star)
                    ]
                };
                bar.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Palette.Accent, 0.85),
                    CornerRadius = new CornerRadius(2)
                });
                var track = new Border
                {
                    Background = Palette.Brush(Palette.Line),
                    CornerRadius = new CornerRadius(2),
                    Height = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = bar
                };
                var label = Ui.Text(ecosystem, 12, wrap: false);
                var countText = Ui.Text(count.ToString("N0"), 12, Palette.TextDim, wrap: false);
                countText.Name = "DashboardEcosystemCount-" + ecosystem;
                countText.TextAlignment = TextAlignment.Right;
                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("120,*,44"),
                    ColumnSpacing = 12
                };
                row.Children.Add(label);
                row.Children.Add(WithColumn(track, 1));
                row.Children.Add(WithColumn(countText, 2));
                var button = Ui.Button("", "ghost", "DashboardEcosystem-" + ecosystem);
                button.Content = row;
                button.Padding = new Thickness(6, 4);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                AutomationProperties.SetName(button, $"Filter projects by {ecosystem}: {count}");
                button.Click += (_, _) => FilterByEcosystem(ecosystem);
                ecosystems.Children.Add(button);
            }
        }
        _dashboardBody.Children.Add(ecosystems);

        _dashboardBody.Children.Add(Ui.Divider());
        _dashboardBody.Children.Add(Ui.Label("Missing toolchains"));
        if (stats.Missing.Count == 0)
        {
            _dashboardBody.Children.Add(Ui.Dim("No missing toolchains in this environment.", 12));
        }
        else
        {
            var missing = new StackPanel { Spacing = 6, Name = "DashboardMissingList" };
            foreach (var item in stats.Missing)
            {
                var version = string.IsNullOrEmpty(item.Constraint) ? item.SuggestedVersion : item.Constraint;
                var line = new StackPanel { Spacing = 1 };
                line.Children.Add(Ui.Text($"{ToolKinds.Display(item.Tool)} {version}".Trim(), 12, bold: true, wrap: false));
                var projects = item.Projects.Count == 1 ? item.Projects[0] : $"{item.Projects.Count} projects: " + string.Join(", ", item.Projects.Take(4));
                if (item.Projects.Count > 4) projects += " ...";
                line.Children.Add(Ui.Dim(projects, 11));
                missing.Children.Add(line);
            }
            _dashboardBody.Children.Add(missing);
        }

        _dashboardBody.Children.Add(Ui.Divider());
        _dashboardBody.Children.Add(Ui.Label("Scan coverage"));
        foreach (var root in view.Snapshot.RootCoverage)
        {
            var coverage = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            coverage.Children.Add(Ui.Text($"{root.Status}: {root.Root}", 12));
            if (_selectedEnvironmentKey.Length == 0 && root.Status != "complete")
            {
                var retry = Ui.Button("Retry root");
                retry.Click += async (_, _) => await ScanAsync(root.Root);
                coverage.Children.Add(retry);
            }
            _dashboardBody.Children.Add(coverage);
            foreach (var path in root.UnavailablePaths.Where(path => path != root.Root))
                _dashboardBody.Children.Add(Ui.Dim("Unreadable: " + path, 11));
        }
        if (view.Snapshot.RootCoverage.Count == 0)
            _dashboardBody.Children.Add(Ui.Dim("Run a scan to record coverage.", 12));

        _dashboardBody.Children.Add(Ui.Divider());
        _dashboardBody.Children.Add(Ui.Label("Version differences"));
        if (view.Conflicts.Count == 0)
        {
            _dashboardBody.Children.Add(Ui.Dim("No conflicting pinned versions.", 12));
        }
        else
        {
            var conflicts = new StackPanel { Spacing = 4, Name = "DashboardConflictsList" };
            foreach (var conflict in view.Conflicts)
                conflicts.Children.Add(Ui.Text(conflict.Describe(), 12, conflict.ManagerCanHoldBoth ? Palette.TextDim : Palette.Warn));
            _dashboardBody.Children.Add(conflicts);
        }
    }

    private static Border DashboardCard(string label, string value, string valueName, string detail,
        (string Text, string Name, Action Click)? action = null)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(Ui.Label(label));
        var metric = Ui.Text(value, 24, bold: true, wrap: false);
        metric.Name = valueName;
        AutomationProperties.SetName(metric, label + ": " + value);
        stack.Children.Add(metric);
        stack.Children.Add(Ui.Dim(detail, 11));
        if (action is { } choice)
        {
            var button = Ui.Button(choice.Text, "ghost", choice.Name);
            button.Click += (_, _) => choice.Click();
            stack.Children.Add(button);
        }
        var panel = Ui.Panel(stack, new Thickness(14, 12));
        panel.Width = 228;
        panel.MinHeight = 150;
        panel.Margin = new Thickness(0, 0, 10, 10);
        return panel;
    }

    // Activity

    private Grid BuildActivityPage()
    {
        _activityEnvironment.ItemTemplate = EnvironmentChoiceTemplate();
        _activityEnvironment.SelectionChanged += OnEnvironmentChanged;
        _activityAudit.Name = "ActivityAuditList";
        _activityScans.Name = "ActivityScanList";
        _activityAudit.MaxHeight = 420;
        _activityScans.MaxHeight = 320;
        _activityAudit.ItemTemplate = new FuncDataTemplate<ActivityAuditRow>((row, _) => AuditRowView(row));
        _activityScans.ItemTemplate = new FuncDataTemplate<ActivityScanRow>((row, _) => ScanRowView(row));
        var selector = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 14),
            Children = { Ui.Label("Environment"), _activityEnvironment }
        };
        var scroller = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 980,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children = { _activityBody }
            },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        page.Children.Add(selector);
        page.Children.Add(WithRow(scroller, 1));
        PopulateActivity();
        return page;
    }

    private void PopulateActivity()
    {
        _activityBody.Children.Clear();
        if (_selectedEnvironmentKey.Length > 0)
        {
            _activityBody.Children.Add(Ui.Panel(new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    Ui.Label("WSL: " + _selectedEnvironmentKey),
                    Ui.Text("Activity for a WSL distribution is kept in that distribution's own index.", 13),
                    Ui.Dim("This desktop reads only the local store's audit log and scan history. Run devtools inside the distribution to inspect its activity.", 12)
                }
            }, new Thickness(16, 14)));
            return;
        }

        IReadOnlyList<AuditEntry> audit = [];
        IReadOnlyList<ScanSummary> scans = [];
        ScanChanges? changes = null;
        string? error = null;
        try
        {
            audit = _store.ReadAudit();
            scans = _store.ScanHistory();
            changes = _store.Changes();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = ex.Message;
        }
        if (error is not null)
        {
            _activityBody.Children.Add(Ui.Text("The activity history could not be read: " + error, 12, Palette.Bad));
            return;
        }

        var auditRows = audit.Reverse().Select(entry => new ActivityAuditRow(entry, FormatAuditPlain(entry))).ToArray();
        var scanRows = scans.Select(scan => new ActivityScanRow(scan, FormatScanPlain(scan))).ToArray();
        _activityAudit.ItemsSource = auditRows;
        _activityScans.ItemsSource = scanRows;

        _activityBody.Children.Add(Ui.Label("Recent actions"));
        _activityBody.Children.Add(Ui.Dim("Newest first, from the local audit log. Rollback notes appear when the action recorded one.", 12));
        if (auditRows.Length == 0) _activityBody.Children.Add(Ui.Dim("No actions recorded yet.", 12));
        else _activityBody.Children.Add(_activityAudit);

        _activityBody.Children.Add(Ui.Divider());
        _activityBody.Children.Add(Ui.Label("Scan history"));
        if (changes is { PreviousScanAt: not null })
        {
            var entries = changes.Added.Select(p => "Added: " + p.Path)
                .Concat(changes.Removed.Select(p => "Removed: " + p.Path))
                .Concat(changes.Changed.Select(p => "Changed: " + p.Path))
                .Concat(changes.Moved.Select(p => $"Moved: {p.FromPath} to {p.ToPath}"))
                .Concat(changes.EnvironmentChanges)
                .ToArray();
            _activityBody.Children.Add(Ui.Label("Changes since the previous scan"));
            foreach (var entry in entries.Take(20))
                _activityBody.Children.Add(Ui.Dim(entry, 12));
            if (entries.Length == 0) _activityBody.Children.Add(Ui.Dim("No project changes.", 12));
            if (entries.Length > 20)
                _activityBody.Children.Add(Ui.Dim($"{entries.Length - 20} more. Run devtools changes for the full list.", 12));
        }
        _activityBody.Children.Add(Ui.Dim("Most recent scans of the local index first.", 12));
        if (scanRows.Length == 0) _activityBody.Children.Add(Ui.Dim("No scans recorded yet.", 12));
        else _activityBody.Children.Add(_activityScans);
    }

    private static Control AuditRowView(ActivityAuditRow? row)
    {
        if (row is null) return new Panel();
        var entry = row.Entry;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Text(string.IsNullOrEmpty(entry.Action) ? "(no action)" : entry.Action, 13, bold: true, wrap: false));
        head.Children.Add(Ui.Pill(string.IsNullOrEmpty(entry.Outcome) ? "unknown" : entry.Outcome, OutcomeColor(entry.Outcome)));
        head.Children.Add(Ui.Dim(FormatTime(entry.Timestamp), 11, wrap: false));
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(head);
        stack.Children.Add(Ui.Dim(entry.Target, 11, mono: true));
        if (!string.IsNullOrWhiteSpace(entry.Detail)) stack.Children.Add(Ui.Dim(entry.Detail, 12));
        if (!string.IsNullOrWhiteSpace(entry.Rollback)) stack.Children.Add(Ui.Text("Rollback: " + entry.Rollback, 12, Palette.TextDim));
        AutomationProperties.SetName(stack, row.Plain);
        return stack;
    }

    private static Control ScanRowView(ActivityScanRow? row)
    {
        if (row is null) return new Panel();
        var scan = row.Scan;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Ui.Text("scan", 13, bold: true, wrap: false));
        head.Children.Add(Ui.Pill(Plural(scan.ProjectCount, "project"), Palette.Accent));
        head.Children.Add(Ui.Dim(FormatTime(scan.ScannedAt), 11, wrap: false));
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(head);
        stack.Children.Add(Ui.Dim($"Local index  ·  {Plural(scan.ToolchainCount, "toolchain")}", 11));
        AutomationProperties.SetName(stack, row.Plain);
        return stack;
    }

    private static Color OutcomeColor(string outcome)
    {
        if (outcome.StartsWith("failed", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("error", StringComparison.OrdinalIgnoreCase)) return Palette.Bad;
        if (outcome.Equals("ok", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("trashed", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("verified", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("indexed", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("completed", StringComparison.OrdinalIgnoreCase)) return Palette.Ok;
        if (outcome.Equals("manual", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("started", StringComparison.OrdinalIgnoreCase) ||
            outcome.Equals("planned", StringComparison.OrdinalIgnoreCase)) return Palette.Warn;
        return Palette.TextDim;
    }

    private static string FormatTime(DateTimeOffset when) =>
        when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string FormatAuditPlain(AuditEntry entry)
    {
        var text = $"{FormatTime(entry.Timestamp)}  {entry.Action}  {entry.Target}  {entry.Outcome}";
        if (!string.IsNullOrWhiteSpace(entry.Detail)) text += "\n" + entry.Detail;
        if (!string.IsNullOrWhiteSpace(entry.Rollback)) text += "\nRollback: " + entry.Rollback;
        return text;
    }

    private static string FormatScanPlain(ScanSummary scan) =>
        $"{FormatTime(scan.ScannedAt)}  scan  local index  {Plural(scan.ProjectCount, "project")}, {Plural(scan.ToolchainCount, "toolchain")}";
}
