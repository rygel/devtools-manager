using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using DevTools.Core.Model;
using DevTools.Desktop;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

[Collection("Avalonia")]
public sealed class DesktopTests
{
    [Fact]
    public void ProjectListShowsRequirementsAndFiltersWithoutOpeningDetails()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            var projectPath = Path.Combine(path, "sample");
            var artifactPath = Path.Combine(projectPath, "node_modules");
            Directory.CreateDirectory(artifactPath);
            File.WriteAllText(Path.Combine(artifactPath, "fixture"), "fixture");
            File.WriteAllText(Path.Combine(projectPath, ".nvmrc"), "20\n");
            store.SaveConfig(new StoreConfig { Roots = ["/sample"], Initialised = true });
            store.Save(new IndexSnapshot { ScannedAt = DateTimeOffset.Now, Projects =
            [
                new ProjectRecord { Name = "sample", Path = projectPath, State = ProjectState.Active,
                    Requirements = [Requirement.Pinned(ToolKind.Node, "20", Provenance.FileOf(".nvmrc", 1))],
                    Frameworks = [new FrameworkUse { Id = "react", Name = "React", Ecosystem = Ecosystem.Node, Version = "^18.2.0",
                        Provenance = Provenance.FileOf("package.json", 4, "react") }] },
                new ProjectRecord { Name = "healthy", Path = "/healthy", State = ProjectState.Active }
            ] });
            var window = new MainWindow(path);
            if (double.TryParse(Environment.GetEnvironmentVariable("DEVTOOLS_TEST_WIDTH"), out var width)) window.Width = width;
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (Environment.GetEnvironmentVariable("DEVTOOLS_TEST_SCREENSHOT") is { Length: > 0 } screenshot)
                Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(window.CaptureRenderedFrame())
                    .Save(screenshot, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ProjectList");
            var row = Assert.Single(list.ItemsSource!.Cast<IRow>().Select(r => r.Plain), value => value.Contains("sample", StringComparison.Ordinal));
            Assert.Contains("sample", row);
            Assert.Contains(".nvmrc:1", row);
            Assert.Contains("Frameworks: React ^18.2.0", row);
            var problems = window.GetVisualDescendants().OfType<CheckBox>().Single(x => Equals(x.Content, "Needs attention only"));
            problems.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Single(list.ItemsSource!.Cast<IRow>().Select(r => r.Plain));
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "ProjectSearch");
            search.Text = "react";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Single(list.ItemsSource!.Cast<IRow>().Select(r => r.Plain), value => value.Contains("sample", StringComparison.Ordinal));
            search.Text = "no-match";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(list.ItemsSource!.Cast<IRow>().Select(r => r.Plain));

            var tabs = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "Navigation");
            tabs.SelectedIndex = 1;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var prepare = window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Prepare installation options"));
            prepare.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var options = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "InstallOptions");
            var installRow = Assert.Single(options.ItemsSource!.Cast<IRow>().Select(r => r.Plain));
            Assert.Contains("node", installRow, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sample", installRow);
            Assert.Contains("Projects:", installRow);
            if (Environment.GetEnvironmentVariable("DEVTOOLS_TEST_TOOLS_SCREENSHOT") is { Length: > 0 } toolsScreenshot)
                Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(window.CaptureRenderedFrame())
                    .Save(toolsScreenshot, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            tabs.SelectedIndex = 2;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var disk = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "DiskList");
            var diskRow = Assert.Single(disk.ItemsSource!.Cast<IRow>().Select(r => r.Plain), value => value.Contains(projectPath, StringComparison.Ordinal));
            disk.SelectedItem = disk.ItemsSource!.Cast<DiskRow>().Single(r => r.Plain == diskRow);
            var inspect = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "InspectCleanup");
            inspect.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var targets = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "CleanupTargets");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return targets.ItemsSource?.Cast<IRow>().Any() == true;
            }, TimeSpan.FromSeconds(3)));
            var cleanupRow = Assert.Single(targets.ItemsSource!.Cast<IRow>().Select(r => r.Plain));
            Assert.Contains(artifactPath, cleanupRow);
            Assert.Contains("7 B", cleanupRow);
            Assert.Contains("available", cleanupRow);
            Assert.True(File.Exists(Path.Combine(artifactPath, "fixture")));
            if (Environment.GetEnvironmentVariable("DEVTOOLS_TEST_DISK_SCREENSHOT") is { Length: > 0 } diskScreenshot)
                Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(window.CaptureRenderedFrame())
                    .Save(diskScreenshot, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            tabs.SelectedIndex = 3;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var migrationTools = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "MigrationTools");
            migrationTools.SelectedIndex = 0;
            var migrationTarget = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "MigrationTarget");
            migrationTarget.Text = "24";
            var review = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "ReviewMigration");
            review.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var edits = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "MigrationEdits");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return edits.ItemsSource?.Cast<IRow>().Any() == true;
            }, TimeSpan.FromSeconds(3)));
            var migrationRow = Assert.Single(edits.ItemsSource!.Cast<IRow>().Select(r => r.Plain));
            Assert.Contains("BEFORE:\n20", migrationRow);
            Assert.Contains("AFTER:\n24", migrationRow);
            Assert.Equal("20\n", File.ReadAllText(Path.Combine(projectPath, ".nvmrc")));
            if (Environment.GetEnvironmentVariable("DEVTOOLS_TEST_MIGRATION_SCREENSHOT") is { Length: > 0 } migrationScreenshot)
                Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(window.CaptureRenderedFrame())
                    .Save(migrationScreenshot, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            window.Close();

            using (var database = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + store.DatabasePath + ";Pooling=False"))
            {
                database.Open();
                using var corrupt = database.CreateCommand();
                corrupt.CommandText = "UPDATE config SET json = '{invalid' WHERE id = 1";
                Assert.Equal(1, corrupt.ExecuteNonQuery());
            }
            var errorWindow = new MainWindow(path);
            errorWindow.Show();
            Assert.Contains(errorWindow.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "The configuration could not be read.");
            Assert.Contains(errorWindow.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Scan roots") && !button.IsEnabled);
            errorWindow.Close();
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void DiskSearchNarrowsTheListByName()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            store.Save(new IndexSnapshot
            {
                Projects =
                [
                    new ProjectRecord { Name = "alpha-api", Path = "/code/alpha-api", State = ProjectState.Active, SizeBytes = 900 },
                    new ProjectRecord { Name = "beta-web", Path = "/code/beta-web", State = ProjectState.Active, SizeBytes = 100 }
                ]
            });
            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "DiskList");
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "DiskSearch");
            Assert.Equal(2, list.ItemsSource!.Cast<DiskRow>().Count());

            search.Text = "beta";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("beta-web", Assert.Single(list.ItemsSource!.Cast<DiskRow>()).Project.Name);

            search.Text = "no-match";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(list.ItemsSource!.Cast<DiskRow>());

            search.Text = "";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, list.ItemsSource!.Cast<DiskRow>().Count());
            window.Close();
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void DashboardShowsSummaryCountsAndNavigatesToRelevantPages()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            store.SaveConfig(new StoreConfig { Roots = ["/code"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero),
                Projects =
                [
                    new ProjectRecord
                    {
                        Name = "api", Path = "/code/api", State = ProjectState.Active, ArtifactBytes = 4096,
                        Ecosystems = [Ecosystem.Node],
                        Requirements = [Requirement.Pinned(ToolKind.Node, "20", Provenance.FileOf(".nvmrc", 1))]
                    },
                    new ProjectRecord
                    {
                        Name = "web", Path = "/code/web", State = ProjectState.Active, ArtifactBytes = 1024,
                        Ecosystems = [Ecosystem.Node, Ecosystem.Python],
                        Requirements = [Requirement.Pinned(ToolKind.Node, "18", Provenance.FileOf(".nvmrc", 1))]
                    },
                    new ProjectRecord
                    {
                        Name = "old", Path = "/code/old", State = ProjectState.Active, Stale = true,
                        Ecosystems = [Ecosystem.Go]
                    }
                ],
                Toolchains =
                [
                    new Toolchain { Tool = ToolKind.Node, Version = "22.11.0", Path = "/opt/node/22.11.0", Health = ToolchainHealth.Ok },
                    new Toolchain { Tool = ToolKind.Python, Version = "3.12.1", Path = "/opt/python/3.12.1", Health = ToolchainHealth.Ok },
                    new Toolchain { Tool = ToolKind.Rustc, Version = "1.80.0", Path = "/opt/rust/1.80.0", Health = ToolchainHealth.Unverified },
                    new Toolchain { Tool = ToolKind.Node, Version = "16.20.2", Path = "/opt/node/16.20.2", Health = ToolchainHealth.Ok, Stale = true }
                ]
            });
            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var nav = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "Navigation");
            var dashboardIndex = nav.ItemsSource!.Cast<NavItem>().ToList().FindIndex(item => item.Label == "Dashboard");
            Assert.True(dashboardIndex >= 0, "Dashboard must be in the sidebar");
            nav.SelectedIndex = dashboardIndex;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            string Value(string name) =>
                window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == name).Text ?? "";
            Assert.Equal("3", Value("DashboardAttentionValue"));
            Assert.Equal("2", Value("DashboardMissingValue"));
            Assert.Equal("1", Value("DashboardConflictsValue"));
            Assert.Equal("5.0 KiB", Value("DashboardReclaimableValue"));
            Assert.Equal("1", Value("DashboardStaleValue"));
            Assert.Equal("2", Value("DashboardToolchainsValue"));
            Assert.Equal("2", Value("DashboardEcosystemCount-node"));
            Assert.Equal("1", Value("DashboardEcosystemCount-python"));
            Assert.Equal("1", Value("DashboardEcosystemCount-go"));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("node 20") == true);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("node 18") == true);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("node 18 (web) vs 20 (api)") == true);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "DashboardOpenStale");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "DashboardOpenConflicts");

            var projects = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ProjectList");
            var attention = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "DashboardOpenAttention");
            attention.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, nav.SelectedIndex);
            var problems = window.GetVisualDescendants().OfType<CheckBox>().Single(x => Equals(x.Content, "Needs attention only"));
            Assert.True(problems.IsChecked);
            Assert.Equal(3, projects.ItemsSource!.Cast<ProjectRow>().Count());

            nav.SelectedIndex = dashboardIndex;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var ecosystem = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "DashboardEcosystem-node");
            ecosystem.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, nav.SelectedIndex);
            Assert.False(problems.IsChecked);
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "ProjectSearch");
            Assert.Equal("node", search.Text);
            Assert.Equal(2, projects.ItemsSource!.Cast<ProjectRow>().Count());

            nav.SelectedIndex = dashboardIndex;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "DashboardOpenToolchains")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, nav.SelectedIndex);

            nav.SelectedIndex = dashboardIndex;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "DashboardOpenReclaimable")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, nav.SelectedIndex);
            window.Close();
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public void DashboardReportsUnmeasuredArtifactsWithoutAnAction()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            store.SaveConfig(new StoreConfig { Roots = ["/code"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects = [new ProjectRecord { Name = "api", Path = "/code/api", State = ProjectState.Active }]
            });
            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var nav = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "Navigation");
            nav.SelectedIndex = nav.ItemsSource!.Cast<NavItem>().ToList().FindIndex(item => item.Label == "Dashboard");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("not measured", window.GetVisualDescendants().OfType<TextBlock>()
                .Single(x => x.Name == "DashboardReclaimableValue").Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "DashboardOpenReclaimable");
            window.Close();
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public void ActivityListsRecentAuditEntriesAndScanHistory()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            store.SaveConfig(new StoreConfig { Roots = ["/code"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero),
                Projects =
                [
                    new ProjectRecord { Name = "api", Path = "/code/api", State = ProjectState.Active },
                    new ProjectRecord { Name = "web", Path = "/code/web", State = ProjectState.Active }
                ],
                Toolchains = [new Toolchain { Tool = ToolKind.Node, Version = "22.11.0", Path = "/opt/node/22.11.0", Health = ToolchainHealth.Ok }]
            });
            store.Save(new IndexSnapshot
            {
                ScannedAt = new DateTimeOffset(2026, 12, 16, 11, 30, 0, TimeSpan.Zero),
                Projects = [new ProjectRecord { Name = "api", Path = "/code/api", State = ProjectState.Active }],
                Toolchains =
                [
                    new Toolchain { Tool = ToolKind.Node, Version = "22.11.0", Path = "/opt/node/22.11.0", Health = ToolchainHealth.Ok },
                    new Toolchain { Tool = ToolKind.Python, Version = "3.12.1", Path = "/opt/python/3.12.1", Health = ToolchainHealth.Ok }
                ]
            });
            Assert.True(store.AppendAudit(new AuditEntry
            {
                Timestamp = new DateTimeOffset(2026, 12, 16, 9, 5, 0, TimeSpan.Zero),
                Action = "migrate", Target = "/code/api/.nvmrc", Detail = "20 -> 24", Outcome = "ok",
                Rollback = "restore .nvmrc from backup"
            }));
            Assert.True(store.AppendAudit(new AuditEntry
            {
                Timestamp = new DateTimeOffset(2026, 12, 16, 11, 45, 0, TimeSpan.Zero),
                Action = "prune", Target = "/code/web/node_modules", Outcome = "trashed"
            }));

            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var nav = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "Navigation");
            var activityIndex = nav.ItemsSource!.Cast<NavItem>().ToList().FindIndex(item => item.Label == "Activity");
            Assert.True(activityIndex >= 0, "Activity must be in the sidebar");
            nav.SelectedIndex = activityIndex;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var auditList = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ActivityAuditList");
            var auditRows = auditList.ItemsSource!.Cast<ActivityAuditRow>().ToList();
            Assert.Equal(2, auditRows.Count);
            Assert.Equal("prune", auditRows[0].Entry.Action);
            Assert.Equal("migrate", auditRows[1].Entry.Action);
            Assert.Contains("2026-12-16 11:45:00", auditRows[0].Plain);
            Assert.Contains("prune", auditRows[0].Plain);
            Assert.Contains("/code/web/node_modules", auditRows[0].Plain);
            Assert.Contains("trashed", auditRows[0].Plain);
            Assert.DoesNotContain("Rollback:", auditRows[0].Plain);
            Assert.Contains("2026-12-16 09:05:00", auditRows[1].Plain);
            Assert.Contains("migrate", auditRows[1].Plain);
            Assert.Contains("/code/api/.nvmrc", auditRows[1].Plain);
            Assert.Contains("ok", auditRows[1].Plain);
            Assert.Contains("Rollback: restore .nvmrc from backup", auditRows[1].Plain);
            Assert.Contains("20 -> 24", auditRows[1].Plain);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Rollback: restore .nvmrc from backup");

            var scanList = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ActivityScanList");
            var scanRows = scanList.ItemsSource!.Cast<ActivityScanRow>().ToList();
            Assert.Equal(2, scanRows.Count);
            Assert.Equal(new DateTimeOffset(2026, 12, 16, 11, 30, 0, TimeSpan.Zero), scanRows[0].Scan.ScannedAt);
            Assert.Contains("2026-12-16 11:30:00", scanRows[0].Plain);
            Assert.Contains("scan", scanRows[0].Plain);
            Assert.Contains("local index", scanRows[0].Plain);
            Assert.Contains("1 project", scanRows[0].Plain);
            Assert.Contains("2 toolchains", scanRows[0].Plain);
            Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero), scanRows[1].Scan.ScannedAt);
            Assert.Contains("2026-12-15 10:00:00", scanRows[1].Plain);
            Assert.Contains("2 projects", scanRows[1].Plain);
            Assert.Contains("1 toolchain", scanRows[1].Plain);
            window.Close();
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }
}
