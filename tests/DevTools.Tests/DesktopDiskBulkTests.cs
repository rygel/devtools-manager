using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DevTools.Core.Model;
using DevTools.Desktop;
using DevTools.Providers;
using DevTools.Store;
using Xunit;

namespace DevTools.Tests;

[Collection("Avalonia")]
public sealed class DesktopDiskBulkTests
{
    [Fact]
    public void TreemapLayoutIsProportionalToWeightsAndSkipsUnmeasuredValues()
    {
        var rects = TreemapLayout.Squarify([3000, 1000], 400, 100);
        Assert.Equal(2, rects.Count);
        var large = rects.Single(rect => rect.Index == 0);
        var small = rects.Single(rect => rect.Index == 1);
        Assert.Equal(30000, large.Width * large.Height, 3);
        Assert.Equal(10000, small.Width * small.Height, 3);
        Assert.Equal(40000, rects.Sum(rect => rect.Width * rect.Height), 3);
        Assert.Empty(TreemapLayout.Squarify([0, double.NaN, -5], 200, 100));
    }

    [Fact]
    public void DiskModeSwitchShowsProjectTreemapAndToolchainsWithCaches()
    {
        AvaloniaTestHost.Ensure();
        var root = NewRoot();
        try
        {
            var storeDirectory = Path.Combine(root, "store");
            var store = new SqliteStore(storeDirectory);
            store.SaveConfig(new StoreConfig { Roots = ["/code"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                EnvironmentName = "TestBox",
                Projects =
                [
                    new ProjectRecord { Name = "alpha", Path = "/code/alpha", State = ProjectState.Active, SizeBytes = 4096, ArtifactBytes = 1024 },
                    new ProjectRecord { Name = "beta", Path = "/code/beta", State = ProjectState.Active, SizeBytes = 8192 },
                    new ProjectRecord { Name = "unmeasured", Path = "/code/unmeasured", State = ProjectState.Active }
                ],
                Toolchains =
                [
                    new Toolchain { Tool = ToolKind.Node, Version = "22.11.0", Path = "/opt/node/22.11.0", Manager = "fnm", Health = ToolchainHealth.Ok, DiskBytes = 2048 },
                    new Toolchain { Tool = ToolKind.Python, Version = "3.12.1", Path = "/opt/python/3.12.1", Manager = "pyenv", Health = ToolchainHealth.Ok },
                    new Toolchain { Tool = ToolKind.Rustc, Version = "1.80.0", Path = "/opt/rust/1.80.0", Manager = "rustup", Health = ToolchainHealth.Ok, DiskBytes = 4096, Stale = true }
                ]
            });

            var cacheContext = FakeCacheContext(Path.Combine(root, "fake-home"));
            var window = new MainWindow(storeDirectory, cacheContext);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var nav = FindNamed<ListBox>(window, "Navigation");
            nav.SelectedIndex = nav.ItemsSource!.Cast<NavItem>().ToList().FindIndex(item => item.Label == "Disk");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var mode = FindNamed<ComboBox>(window, "DiskModeSelector");
            Assert.Equal(0, mode.SelectedIndex);
            Assert.Equal(["Projects", "Toolchains & caches"], mode.ItemsSource!.Cast<string>());
            Assert.Equal(3, FindNamed<ListBox>(window, "DiskList").ItemsSource!.Cast<DiskRow>().Count());

            var projectTiles = window.GetVisualDescendants().OfType<TreemapTile>()
                .Where(tile => tile.Name == "ProjectTreemapTile").ToList();
            Assert.Equal(2, projectTiles.Count);
            var alpha = projectTiles.Single(tile => tile.Plain.Contains("alpha", StringComparison.Ordinal));
            var beta = projectTiles.Single(tile => tile.Plain.Contains("beta", StringComparison.Ordinal));
            var alphaTip = Assert.IsType<string>(ToolTip.GetTip(alpha));
            Assert.Contains("/code/alpha", alphaTip);
            Assert.Contains("4096 bytes", alphaTip);
            Assert.Contains("1024 bytes", alphaTip);
            Assert.Contains("8192 bytes", Assert.IsType<string>(ToolTip.GetTip(beta)));
            Assert.DoesNotContain(projectTiles, tile => tile.Plain.Contains("unmeasured", StringComparison.Ordinal));
            var hint = FindNamed<TextBlock>(window, "ProjectTreemapHint").Text ?? "";
            Assert.Contains("Measure sizes", hint);
            Assert.Contains("1 unmeasured project", hint);

            mode.SelectedIndex = 1;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var status = FindNamed<TextBlock>(window, "CacheDiskStatus");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return (status.Text ?? "").StartsWith("Informational dry-run plan token", StringComparison.Ordinal);
            }, TimeSpan.FromSeconds(5)));

            var toolchainRows = FindNamed<ListBox>(window, "ToolchainDiskList").ItemsSource!.Cast<ToolchainDiskRow>().ToList();
            Assert.Equal(3, toolchainRows.Count);
            var node = toolchainRows.Single(row => row.Toolchain.Tool == ToolKind.Node);
            Assert.False(node.Unknown);
            Assert.Equal(2048, node.MeasuredBytes);
            Assert.Contains("2048 bytes", node.Plain);
            var python = toolchainRows.Single(row => row.Toolchain.Tool == ToolKind.Python);
            Assert.True(python.Unknown);
            Assert.Contains("unknown", python.Plain);
            var rust = toolchainRows.Single(row => row.Toolchain.Tool == ToolKind.Rustc);
            Assert.True(rust.Unknown);
            Assert.Contains("unknown (stale scan)", rust.Plain);
            Assert.DoesNotContain("4096 bytes", rust.Plain);
            Assert.StartsWith("unknown", rust.SizeText);
            var toolTotal = FindNamed<TextBlock>(window, "ToolchainDiskTotal").Text ?? "";
            Assert.Contains("2048 bytes", toolTotal);
            Assert.Contains("1 measured", toolTotal);
            Assert.Contains("2 unknown", toolTotal);

            var cacheRows = FindNamed<ListBox>(window, "CacheDiskList").ItemsSource!.Cast<CacheDiskRow>().ToList();
            var npm = cacheRows.Single(row => row.Entry.Tool == "npm");
            Assert.Equal(3000, npm.MeasuredBytes);
            Assert.False(npm.Unknown);
            Assert.Contains("3000 bytes", npm.Plain);
            var gradle = cacheRows.Single(row => row.Entry.Tool == "gradle");
            Assert.Equal(5000, gradle.MeasuredBytes);
            Assert.Contains("5000 bytes", gradle.Plain);
            var pnpm = cacheRows.Single(row => row.Entry.Tool == "pnpm");
            Assert.True(pnpm.Unknown);
            Assert.Equal("unknown", pnpm.SizeText);
            Assert.Contains("unknown", pnpm.Plain);
            var cacheTotal = FindNamed<TextBlock>(window, "CacheDiskTotal").Text ?? "";
            Assert.Contains("8000 bytes", cacheTotal);
            Assert.Contains("2 measured", cacheTotal);
            Assert.Contains("1 unknown", cacheTotal);
            Assert.Contains("Dry run only", FindNamed<TextBlock>(window, "CacheCleanupNotice").Text ?? "");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                button => (button.Content as string)?.Contains("cache", StringComparison.OrdinalIgnoreCase) == true &&
                          (button.Content as string)?.Contains("clean", StringComparison.OrdinalIgnoreCase) == true);

            var toolTiles = window.GetVisualDescendants().OfType<TreemapTile>()
                .Where(tile => tile.Name == "ToolchainTreemapTile").ToList();
            var cacheTiles = window.GetVisualDescendants().OfType<TreemapTile>()
                .Where(tile => tile.Name == "CacheTreemapTile").ToList();
            Assert.Single(toolTiles);
            Assert.Equal(2, cacheTiles.Count);
            var nodeTip = Assert.IsType<string>(ToolTip.GetTip(toolTiles[0]));
            Assert.Contains("/opt/node/22.11.0", nodeTip);
            Assert.Contains("2048 bytes", nodeTip);
            Assert.Contains(cacheTiles, tile => (ToolTip.GetTip(tile) as string)?.Contains("3000 bytes", StringComparison.Ordinal) == true);
            Assert.Contains(cacheTiles, tile => (ToolTip.GetTip(tile) as string)?.Contains("5000 bytes", StringComparison.Ordinal) == true);
            var cacheHint = FindNamed<TextBlock>(window, "ToolchainsCachesTreemapHint").Text ?? "";
            Assert.Contains("labelled unknown", cacheHint);
            window.Close();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void MultiSelectBulkMigrationPlansAndAppliesSelectedProjectsWithoutBreakingSingleSelection()
    {
        AvaloniaTestHost.Ensure();
        var root = NewRoot();
        try
        {
            var storeDirectory = Path.Combine(root, "store");
            var api = Path.Combine(root, "api");
            var web = Path.Combine(root, "web");
            var other = Path.Combine(root, "other");
            Directory.CreateDirectory(api);
            Directory.CreateDirectory(web);
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(api, ".nvmrc"), "20\n");
            File.WriteAllText(Path.Combine(web, ".nvmrc"), "20\n");
            File.WriteAllText(Path.Combine(other, ".nvmrc"), "20\n");
            var store = new SqliteStore(storeDirectory);
            store.SaveConfig(new StoreConfig { Roots = [root], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects =
                [
                    Project("api", api),
                    Project("web", web),
                    Project("other", other)
                ]
            });

            var window = new MainWindow(storeDirectory);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var list = FindNamed<ListBox>(window, "ProjectList");
            list.SelectedIndex = 0;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.Text == api);
            Assert.True(FindNamed<Button>(window, "OpenFolder").IsEffectivelyVisible);

            var search = FindNamed<TextBox>(window, "ProjectSearch");
            search.Text = "web";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("web", Assert.Single(list.ItemsSource!.Cast<ProjectRow>()).View.Project.DisplayName);
            search.Text = "";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, list.ItemsSource!.Cast<ProjectRow>().Count());

            list.SelectedIndex = 0;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var multi = FindNamed<CheckBox>(window, "ProjectMultiSelectMode");
            Assert.False(multi.IsChecked);
            multi.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(FindNamed<StackPanel>(window, "BulkActionsPanel").IsEffectivelyVisible);
            var checkboxes = window.GetVisualDescendants().OfType<BulkProjectCheckBox>().ToList();
            Assert.Equal(3, checkboxes.Count);
            foreach (var checkbox in checkboxes.Where(box => box.ProjectPath == api || box.ProjectPath == web))
                checkbox.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Contains("2 projects selected", FindNamed<TextBlock>(window, "BulkSelectedCount").Text ?? "");
            Assert.Contains("2 local", FindNamed<TextBlock>(window, "BulkSelectedCount").Text ?? "");

            var tools = FindNamed<ListBox>(window, "BulkMigrationTools");
            tools.SelectedIndex = 0;
            var target = FindNamed<TextBox>(window, "BulkMigrationTarget");
            target.Text = "24";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var review = FindNamed<Button>(window, "BulkReviewMigration");
            var apply = FindNamed<Button>(window, "BulkApplyMigration");
            var edits = FindNamed<ListBox>(window, "BulkMigrationEdits");
            var token = FindNamed<TextBlock>(window, "BulkMigrationToken");
            Assert.False(apply.IsEnabled);
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return edits.ItemsSource?.Cast<EditRow>().Any() == true;
            }, TimeSpan.FromSeconds(5)));
            var planned = edits.ItemsSource!.Cast<EditRow>().ToList();
            Assert.Equal(2, planned.Count);
            Assert.All(planned, row =>
            {
                Assert.Contains("BEFORE:\n20", row.Plain);
                Assert.Contains("AFTER:\n24", row.Plain);
            });
            Assert.StartsWith("Plan token ", token.Text);
            Assert.True((token.Text ?? "").Length > "Plan token ".Length);
            Assert.True(apply.IsEnabled);
            Assert.Equal("20\n", File.ReadAllText(Path.Combine(api, ".nvmrc")));
            Assert.Equal("20\n", File.ReadAllText(Path.Combine(web, ".nvmrc")));

            target.Text = "22";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", token.Text);
            Assert.False(apply.IsEnabled);
            Assert.Empty(edits.ItemsSource?.Cast<EditRow>() ?? []);

            target.Text = "24";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return edits.ItemsSource?.Cast<EditRow>().Any() == true;
            }, TimeSpan.FromSeconds(5)));
            Assert.StartsWith("Plan token ", token.Text);

            var webCheck = window.GetVisualDescendants().OfType<BulkProjectCheckBox>()
                .Single(box => box.ProjectPath == web);
            webCheck.IsChecked = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", token.Text);
            Assert.False(apply.IsEnabled);
            Assert.Contains("1 project selected", FindNamed<TextBlock>(window, "BulkSelectedCount").Text ?? "");
            webCheck.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Contains("2 projects selected", FindNamed<TextBlock>(window, "BulkSelectedCount").Text ?? "");
            Assert.Equal("", token.Text);

            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return edits.ItemsSource?.Cast<EditRow>().Any() == true;
            }, TimeSpan.FromSeconds(5)));
            Assert.StartsWith("Plan token ", token.Text);
            Assert.True((token.Text ?? "").Length > "Plan token ".Length);
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return File.ReadAllText(Path.Combine(api, ".nvmrc")) == "24\n" &&
                       File.ReadAllText(Path.Combine(web, ".nvmrc")) == "24\n" &&
                       !apply.IsEnabled && token.Text == "";
            }, TimeSpan.FromSeconds(5)));
            Assert.Equal("", token.Text);
            Assert.Equal("20\n", File.ReadAllText(Path.Combine(other, ".nvmrc")));
            Assert.True(Directory.Exists(Path.Combine(storeDirectory, "backups")));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(storeDirectory, "backups"), "*", SearchOption.AllDirectories).Length);
            var audits = store.ReadAudit();
            Assert.Equal(2, audits.Count(entry => entry.Action == "migrate" && entry.Outcome == "ok"));
            window.Close();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void BulkWslProjectsAreExcludedWithAVisibleHint()
    {
        AvaloniaTestHost.Ensure();
        var root = NewRoot();
        try
        {
            var storeDirectory = Path.Combine(root, "store");
            var localPath = Path.Combine(root, "local");
            Directory.CreateDirectory(localPath);
            File.WriteAllText(Path.Combine(localPath, ".nvmrc"), "20\n");
            var store = new SqliteStore(storeDirectory);
            store.SaveConfig(new StoreConfig { Roots = [root], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects = [Project("local", localPath)]
            });
            var window = new MainWindow(storeDirectory);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var wslView = MachineView.Build(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                EnvironmentName = "WSL: Debian",
                Projects =
                [
                    new ProjectRecord { Key = "/home/me/wsl-api", Path = "/home/me/wsl-api", Name = "wsl-api", State = ProjectState.Active }
                ]
            });
            var wslViewsField = typeof(MainWindow).GetField("_wslViews",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            ((Dictionary<string, MachineView>)wslViewsField.GetValue(window)!)["Debian"] = wslView;
            typeof(MainWindow).GetMethod("PopulateLists",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            FindNamed<CheckBox>(window, "ProjectMultiSelectMode").IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var boxes = window.GetVisualDescendants().OfType<BulkProjectCheckBox>().ToList();
            Assert.Equal(2, boxes.Count);
            var localBox = boxes.Single(box => !box.IsWslProject);
            var wslBox = boxes.Single(box => box.IsWslProject);
            Assert.True(wslBox.IsChecked == false);
            localBox.IsChecked = true;
            wslBox.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var count = FindNamed<TextBlock>(window, "BulkSelectedCount").Text ?? "";
            Assert.Contains("2 projects selected", count);
            Assert.Contains("1 local", count);
            Assert.Contains("1 WSL excluded", count);
            var hint = FindNamed<TextBlock>(window, "BulkWslHint");
            Assert.True(hint.IsVisible);
            Assert.Contains("WSL projects are excluded from local bulk actions", hint.Text ?? "");
            Assert.Contains("wsl-api", hint.Text ?? "");

            FindNamed<ListBox>(window, "BulkMigrationTools").SelectedIndex = 0;
            FindNamed<TextBox>(window, "BulkMigrationTarget").Text = "24";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            FindNamed<Button>(window, "BulkReviewMigration").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var edits = FindNamed<ListBox>(window, "BulkMigrationEdits");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return edits.ItemsSource?.Cast<EditRow>().Any() == true;
            }, TimeSpan.FromSeconds(5)));
            var row = Assert.Single(edits.ItemsSource!.Cast<EditRow>());
            Assert.Contains("local", row.Plain);
            Assert.DoesNotContain("wsl-api", row.Plain);
            window.Close();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void BulkCleanupPlansOnlySelectedTargetsAndFailsClosedAfterChanges()
    {
        AvaloniaTestHost.Ensure();
        var root = NewRoot();
        try
        {
            var storeDirectory = Path.Combine(root, "store");
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            var third = Path.Combine(root, "third");
            var firstArtifact = Path.Combine(first, "node_modules");
            var secondArtifact = Path.Combine(second, "node_modules");
            var thirdArtifact = Path.Combine(third, "node_modules");
            Directory.CreateDirectory(firstArtifact);
            Directory.CreateDirectory(secondArtifact);
            Directory.CreateDirectory(thirdArtifact);
            File.WriteAllBytes(Path.Combine(firstArtifact, "blob"), new byte[13]);
            File.WriteAllBytes(Path.Combine(secondArtifact, "blob"), new byte[40]);
            File.WriteAllBytes(Path.Combine(thirdArtifact, "blob"), new byte[7]);

            var store = new SqliteStore(storeDirectory);
            store.SaveConfig(new StoreConfig { Roots = [root], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects = [Project("first", first), Project("second", second), Project("third", third)]
            });
            var window = new MainWindow(storeDirectory);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            FindNamed<CheckBox>(window, "ProjectMultiSelectMode").IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var boxes = window.GetVisualDescendants().OfType<BulkProjectCheckBox>().ToList();
            foreach (var box in boxes.Where(box => box.ProjectPath == first || box.ProjectPath == second))
                box.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var review = FindNamed<Button>(window, "BulkReviewCleanup");
            var apply = FindNamed<Button>(window, "BulkApplyCleanup");
            var targets = FindNamed<ListBox>(window, "BulkCleanupTargets");
            var token = FindNamed<TextBlock>(window, "BulkCleanupToken");
            Assert.False(apply.IsEnabled);
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return targets.ItemsSource?.Cast<CleanupRow>().Any() == true && apply.IsEnabled;
            }, TimeSpan.FromSeconds(5)));
            var rows = targets.ItemsSource!.Cast<CleanupRow>().ToList();
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.Path == firstArtifact && row.Plain.Contains("13 B", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.Path == secondArtifact && row.Plain.Contains("40 B", StringComparison.Ordinal));
            Assert.DoesNotContain(rows, row => row.Path == thirdArtifact);
            Assert.StartsWith("Plan token ", token.Text);
            Assert.NotEqual("Plan token ", token.Text);
            Assert.True(File.Exists(Path.Combine(firstArtifact, "blob")));
            Assert.True(File.Exists(Path.Combine(secondArtifact, "blob")));
            Assert.True(File.Exists(Path.Combine(thirdArtifact, "blob")));

            var secondBox = window.GetVisualDescendants().OfType<BulkProjectCheckBox>()
                .Single(box => box.ProjectPath == second);
            secondBox.IsChecked = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", token.Text);
            Assert.False(apply.IsEnabled);
            Assert.Empty(targets.ItemsSource?.Cast<CleanupRow>() ?? []);
            Assert.True(File.Exists(Path.Combine(firstArtifact, "blob")));
            Assert.True(File.Exists(Path.Combine(secondArtifact, "blob")));

            secondBox.IsChecked = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return targets.ItemsSource?.Cast<CleanupRow>().Any() == true && apply.IsEnabled;
            }, TimeSpan.FromSeconds(5)));
            Assert.StartsWith("Plan token ", token.Text);

            // Changing the target after review must fail closed: CleanupExecution rechecks the fingerprint.
            File.WriteAllText(Path.Combine(firstArtifact, "new-file"), "changed");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return !apply.IsEnabled && targets.ItemsSource?.Cast<CleanupRow>().Any() != true;
            }, TimeSpan.FromSeconds(5)));
            Assert.True(Directory.Exists(firstArtifact));
            Assert.True(Directory.Exists(secondArtifact));
            Assert.True(File.Exists(Path.Combine(firstArtifact, "new-file")));
            Assert.True(File.Exists(Path.Combine(thirdArtifact, "blob")));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("Bulk cleanup stopped", StringComparison.Ordinal) == true &&
                        text.Text.Contains("changed", StringComparison.OrdinalIgnoreCase));
            window.Close();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static ProjectRecord Project(string name, string path) => new()
    {
        Key = path,
        Path = path,
        Name = name,
        State = ProjectState.Active,
        Requirements = [Requirement.Pinned(ToolKind.Node, "20", Provenance.FileOf(".nvmrc", 1))]
    };

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));

    private static T FindNamed<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static CacheCleanupContext FakeCacheContext(string home) => new()
    {
        Windows = OperatingSystem.IsWindows(),
        MacOS = OperatingSystem.IsMacOS(),
        Home = home,
        LocalAppData = Path.Combine(home, "local-app-data"),
        XdgCacheHome = Path.Combine(home, "xdg-cache"),
        XdgDataHome = Path.Combine(home, "xdg-data"),
        EnvironmentVariable = _ => null,
        FileSystem = new FakeCacheFileSystem(),
        TrashAvailable = true
    };

    private sealed class FakeCacheFileSystem : ICacheFileSystem
    {
        private static readonly DateTime FixedWrite = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public FileAttributes? GetAttributes(string path)
        {
            if (IsNpm(path) || IsGradle(path) || IsPnpmStore(path)) return FileAttributes.Directory;
            return null;
        }

        public IReadOnlyList<CacheFileSystemItem>? Enumerate(string directory)
        {
            if (IsNpm(directory))
                return [new CacheFileSystemItem("blob.bin", false, 3000, FileAttributes.Normal)];
            if (IsGradle(directory))
                return [new CacheFileSystemItem("libs.bin", false, 5000, FileAttributes.Normal)];
            if (IsPnpmStore(directory))
                return null;
            return null;
        }

        public DateTime? GetLastWriteTimeUtc(string path) => IsNpm(path) || IsGradle(path) || IsPnpmStore(path) ? FixedWrite : null;

        private static bool IsNpm(string path)
        {
            var name = Path.GetFileName(path);
            return string.Equals(name, "npm-cache", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, ".npm", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsGradle(string path)
        {
            var parent = Path.GetDirectoryName(path);
            return string.Equals(Path.GetFileName(path), "caches", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.GetFileName(parent ?? ""), ".gradle", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPnpmStore(string path)
        {
            var parent = Path.GetDirectoryName(path);
            return string.Equals(Path.GetFileName(path), "store", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.GetFileName(parent ?? ""), "pnpm", StringComparison.OrdinalIgnoreCase);
        }
    }
}
