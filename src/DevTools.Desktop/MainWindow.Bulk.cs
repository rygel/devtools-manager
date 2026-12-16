using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;

namespace DevTools.Desktop;

internal static class MigrationToolChoices
{
    public static ToolChoice[] Create() =>
    [
        new("node", "Node.js", ".nvmrc, package.json and version managers"),
        new("deno", "Deno", ".dvmrc and version managers"),
        new("python", "Python", ".python-version, pyproject.toml and version managers"),
        new("jdk", "JDK", ".java-version and version managers"),
        new("gradle", "Gradle", "wrapper distribution URL; checksum files need manual handling"),
        new("ruby", "Ruby", ".ruby-version and version managers"),
        new("dotnet", ".NET SDK", "global.json")
    ];
}

public sealed partial class MainWindow
{
    private static readonly StringComparer KeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly CheckBox _multiSelect = new() { Content = "Select multiple", Name = "ProjectMultiSelectMode" };
    private readonly TextBlock _bulkSelectedCount = Ui.Dim("0 projects selected", 12, wrap: false);
    private readonly TextBlock _bulkWslHint = Ui.Text("", 12, Palette.Warn);
    private readonly ListBox _bulkMigrationTools = MakeList();
    private readonly TextBox _bulkMigrationTarget = new() { Name = "BulkMigrationTarget", PlaceholderText = "Target version, for example 24" };
    private readonly CheckBox _bulkMigrationRanges = new() { Content = "Include compatibility ranges", Name = "BulkMigrationRanges" };
    private readonly Button _bulkReviewMigration = Ui.Button("Review bulk migration", "primary", "BulkReviewMigration");
    private readonly Button _bulkApplyMigration = Ui.Button("Apply reviewed bulk migration", "danger", "BulkApplyMigration");
    private readonly TextBlock _bulkMigrationSummary = Ui.Dim("", 12);
    private readonly TextBlock _bulkMigrationTokenText = Ui.Dim("", 11, mono: true);
    private readonly ListBox _bulkMigrationEdits = MakeList();
    private readonly Button _bulkReviewCleanup = Ui.Button("Review bulk cleanup", "primary", "BulkReviewCleanup");
    private readonly Button _bulkApplyCleanup = Ui.Button("Move reviewed targets to trash", "danger", "BulkApplyCleanup");
    private readonly TextBlock _bulkCleanupSummary = Ui.Dim("", 12);
    private readonly TextBlock _bulkCleanupTokenText = Ui.Dim("", 11, mono: true);
    private readonly ListBox _bulkCleanupTargets = MakeList();
    private readonly Dictionary<string, ProjectRow> _bulkRowsByKey = new(KeyComparer);
    private readonly HashSet<string> _bulkSelectedKeys = new(KeyComparer);
    private StackPanel? _bulkPanel;
    private string? _bulkMigrationToken;
    private MigrationOptions? _bulkMigrationOptions;
    private string[]? _bulkMigrationProjectPaths;
    private bool _bulkMigrationCanApply;
    private string? _bulkCleanupToken;
    private List<BulkCleanupSite> _bulkCleanupSites = [];
    private bool _bulkCleanupCanApply;
    private bool _bulkBusy;

    private sealed record BulkCleanupSite(string ProjectPath, string ProjectName, string Fingerprint, int TargetCount);

    private StackPanel BuildBulkActionsPanel()
    {
        _multiSelect.Margin = new Thickness(16, 0, 0, 0);
        _multiSelect.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_multiSelect, "Select multiple projects for bulk actions");
        _multiSelect.IsCheckedChanged += (_, _) => OnMultiSelectModeChanged();

        _bulkSelectedCount.Name = "BulkSelectedCount";
        _bulkWslHint.Name = "BulkWslHint";
        _bulkWslHint.IsVisible = false;

        _bulkMigrationTools.Name = "BulkMigrationTools";
        _bulkMigrationTools.Height = 150;
        _bulkMigrationTools.ItemsSource = MigrationToolChoices.Create();
        _bulkMigrationTools.ItemTemplate = new FuncDataTemplate<ToolChoice>((choice, _) => new StackPanel
        {
            Spacing = 1,
            Children =
            {
                Ui.Text(choice?.Name, 13, bold: true, wrap: false),
                Ui.Dim(choice?.Detail, 11, wrap: false)
            }
        });
        _bulkMigrationTools.SelectionChanged += (_, _) => InvalidateBulkMigration();
        _bulkMigrationTarget.TextChanged += (_, _) => InvalidateBulkMigration();
        _bulkMigrationRanges.IsCheckedChanged += (_, _) => InvalidateBulkMigration();
        _bulkMigrationSummary.Name = "BulkMigrationSummary";
        _bulkMigrationTokenText.Name = "BulkMigrationToken";
        _bulkMigrationEdits.Name = "BulkMigrationEdits";
        _bulkMigrationEdits.MaxHeight = 220;
        _bulkMigrationEdits.ItemTemplate = new FuncDataTemplate<EditRow>((edit, _) => EditRowView(edit));
        _bulkReviewMigration.Click += async (_, _) => await ReviewBulkMigrationAsync();
        _bulkApplyMigration.Click += async (_, _) => await ApplyBulkMigrationAsync();

        _bulkCleanupSummary.Name = "BulkCleanupSummary";
        _bulkCleanupTokenText.Name = "BulkCleanupToken";
        _bulkCleanupTargets.Name = "BulkCleanupTargets";
        _bulkCleanupTargets.MaxHeight = 200;
        _bulkCleanupTargets.ItemTemplate = new FuncDataTemplate<CleanupRow>((row, _) => CleanupRowView(row));
        _bulkReviewCleanup.Click += async (_, _) => await ReviewBulkCleanupAsync();
        _bulkApplyCleanup.Click += async (_, _) => await ApplyBulkCleanupAsync();

        _bulkApplyMigration.IsEnabled = false;
        _bulkApplyCleanup.IsEnabled = false;

        var panel = new StackPanel
        {
            Name = "BulkActionsPanel",
            Spacing = 8,
            IsVisible = false,
            Children =
            {
                Ui.Divider(),
                Ui.Label("Bulk actions"),
                _bulkSelectedCount,
                _bulkWslHint,
                Ui.Label("Bulk migration"),
                Ui.Dim("Rewrite existing version declarations in the selected local projects. Review first; nothing changes until you apply the reviewed plan token.", 12),
                _bulkMigrationTools,
                _bulkMigrationTarget,
                _bulkMigrationRanges,
                _bulkReviewMigration,
                _bulkMigrationSummary,
                _bulkMigrationTokenText,
                _bulkMigrationEdits,
                _bulkApplyMigration,
                Ui.Divider(),
                Ui.Label("Bulk artifact cleanup"),
                Ui.Dim("Measure and review build-artifact targets for the selected local projects. Nothing moves to trash until you apply the reviewed targets.", 12),
                _bulkReviewCleanup,
                _bulkCleanupSummary,
                _bulkCleanupTokenText,
                _bulkCleanupTargets,
                _bulkApplyCleanup,
                Ui.Divider()
            }
        };
        _bulkPanel = panel;
        UpdateBulkPanel();
        return panel;
    }

    internal static string ProjectKey(ProjectRow row) =>
        (row.IsWsl ? "WSL:" + row.Machine.Snapshot.EnvironmentName : "local") + "|" + row.View.Project.Path;

    private void OnMultiSelectModeChanged()
    {
        var enabled = _multiSelect.IsChecked == true;
        if (!enabled) _bulkSelectedKeys.Clear();
        InvalidateBulkPlans();
        if (_bulkPanel is not null) _bulkPanel.IsVisible = enabled;
        PopulateProjects();
        UpdateBulkPanel();
    }

    private void SetBulkSelected(string key, bool selected)
    {
        var changed = selected ? _bulkSelectedKeys.Add(key) : _bulkSelectedKeys.Remove(key);
        if (!changed) return;
        InvalidateBulkPlans();
        UpdateBulkPanel();
    }

    private List<ProjectRow> SelectedBulkRows() =>
        _bulkSelectedKeys.Where(_bulkRowsByKey.ContainsKey).Select(key => _bulkRowsByKey[key]).ToList();

    private List<ProjectRow> SelectedBulkLocalRows() => SelectedBulkRows().Where(row => !row.IsWsl).ToList();

    private void UpdateBulkPanel()
    {
        if (_bulkPanel is null) return;
        var rows = SelectedBulkRows();
        var localCount = rows.Count(row => !row.IsWsl);
        var wsl = rows.Where(row => row.IsWsl).ToList();
        _bulkSelectedCount.Text = rows.Count == 0
            ? "0 projects selected"
            : $"{rows.Count} project{(rows.Count == 1 ? "" : "s")} selected  ·  {localCount} local" +
              (wsl.Count > 0 ? $", {wsl.Count} WSL excluded" : "");
        _bulkWslHint.IsVisible = wsl.Count > 0;
        _bulkWslHint.Text = wsl.Count > 0
            ? "WSL projects are excluded from local bulk actions: " + string.Join(", ", wsl.Select(row => row.View.Project.DisplayName)) + "."
            : "";
        UpdateBulkControls();
    }

    private void UpdateBulkControls()
    {
        var hasLocal = SelectedBulkLocalRows().Count > 0;
        _bulkReviewMigration.IsEnabled = !_bulkBusy && hasLocal;
        _bulkReviewCleanup.IsEnabled = !_bulkBusy && hasLocal;
        _bulkMigrationTools.IsEnabled = !_bulkBusy;
        _bulkMigrationTarget.IsEnabled = !_bulkBusy;
        _bulkMigrationRanges.IsEnabled = !_bulkBusy;
        _bulkApplyMigration.IsEnabled = !_bulkBusy && _bulkMigrationToken is not null && _bulkMigrationCanApply;
        _bulkApplyCleanup.IsEnabled = !_bulkBusy && _bulkCleanupToken is not null && _bulkCleanupCanApply;
    }

    private void InvalidateBulkPlans()
    {
        InvalidateBulkMigration();
        InvalidateBulkCleanup();
    }

    private void InvalidateBulkMigration()
    {
        _bulkMigrationToken = null;
        _bulkMigrationOptions = null;
        _bulkMigrationProjectPaths = null;
        _bulkMigrationCanApply = false;
        _bulkMigrationEdits.ItemsSource = Array.Empty<EditRow>();
        _bulkMigrationSummary.Text = "";
        _bulkMigrationTokenText.Text = "";
        UpdateBulkControls();
    }

    private void InvalidateBulkCleanup()
    {
        _bulkCleanupToken = null;
        _bulkCleanupSites = [];
        _bulkCleanupCanApply = false;
        _bulkCleanupTargets.ItemsSource = Array.Empty<CleanupRow>();
        _bulkCleanupSummary.Text = "";
        _bulkCleanupTokenText.Text = "";
        UpdateBulkControls();
    }

    private async Task ReviewBulkMigrationAsync()
    {
        if (_bulkBusy) return;
        InvalidateBulkMigration();
        var selected = SelectedBulkLocalRows();
        if (selected.Count == 0)
        {
            _status.Text = "Select at least one local project for bulk migration.";
            return;
        }
        if (_bulkMigrationTools.SelectedItem is not ToolChoice choice || !ToolKinds.TryParse(choice.Id, out var tool))
        {
            _status.Text = "Select a tool to migrate.";
            return;
        }
        var version = _bulkMigrationTarget.Text?.Trim() ?? "";
        if (!MigrationPlanner.IsValidTarget(version))
        {
            _status.Text = "Enter a valid target version identifier.";
            return;
        }
        var staleCount = selected.Count(row => row.View.Project.Stale);
        var projects = selected.Select(row => row.View.Project)
            .Where(project => project.State == ProjectState.Active && !project.Stale)
            .ToList();
        if (projects.Count == 0)
        {
            _status.Text = staleCount > 0
                ? "The selected projects are stale; rescan before migrating."
                : "Select at least one active local project for bulk migration.";
            return;
        }
        var options = new MigrationOptions { Tool = tool, Target = version, IncludeRanges = _bulkMigrationRanges.IsChecked == true };
        _bulkBusy = true;
        UpdateBulkControls();
        try
        {
            var plan = await Task.Run(() => MigrationPlanner.Plan(projects, options));
            if (_disposed) return;
            _bulkMigrationOptions = options;
            _bulkMigrationProjectPaths = projects.Select(project => project.Path).ToArray();
            _bulkMigrationToken = plan.Fingerprint;
            _bulkMigrationCanApply = plan.Edits.Count > 0;
            _bulkMigrationEdits.ItemsSource = plan.Edits
                .Select(edit => MakeEdit(edit.ProjectName, edit.FullPath, edit.Change, edit.Before, edit.After))
                .Concat(plan.Skipped.Select(MakeSkipped))
                .ToArray();
            _bulkMigrationSummary.Text = (plan.Edits.Count == 1 ? "1 file will change" : plan.Edits.Count + " files will change") +
                                         $" across {plan.ProjectsAffected} project{(plan.ProjectsAffected == 1 ? "" : "s")}" +
                                         (plan.Skipped.Count > 0 ? $"  ·  {plan.Skipped.Count} skipped" : "") +
                                         (staleCount > 0 ? $"  ·  {staleCount} stale selected project{(staleCount == 1 ? "" : "s")} ignored" : "");
            _bulkMigrationTokenText.Text = "Plan token " + plan.Fingerprint;
            _status.Text = $"{plan.Edits.Count} files to change across the selected local projects. Review every edit before applying.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = "Could not plan bulk migration: " + ex.Message;
        }
        finally
        {
            _bulkBusy = false;
            if (!_disposed) UpdateBulkPanel();
        }
    }

    private async Task ApplyBulkMigrationAsync()
    {
        if (_bulkBusy || _bulkMigrationToken is null || _bulkMigrationOptions is null ||
            _bulkMigrationProjectPaths is null || !_bulkMigrationCanApply) return;
        var token = _bulkMigrationToken;
        var options = _bulkMigrationOptions;
        var projectPaths = _bulkMigrationProjectPaths;
        _bulkBusy = true;
        UpdateBulkControls();
        try
        {
            var result = await Task.Run(() => MigrationExecution.Apply(_store, options, confirmed: true, token, projectPaths));
            if (_disposed) return;
            InvalidateBulkMigration();
            if (result.Succeeded)
            {
                LoadSnapshot();
                _status.Text = $"Updated {result.Items.Count} files; rescan to refresh the index. Backups: {result.BackupDirectory}";
            }
            else
            {
                _status.Text = result.Error ?? "Bulk migration failed.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _status.Text = "Bulk migration failed: " + ex.Message;
        }
        finally
        {
            _bulkBusy = false;
            if (!_disposed)
            {
                InvalidateBulkMigration();
                UpdateBulkPanel();
            }
        }
    }

    private async Task ReviewBulkCleanupAsync()
    {
        if (_bulkBusy) return;
        InvalidateBulkCleanup();
        var selected = SelectedBulkLocalRows();
        if (selected.Count == 0)
        {
            _status.Text = "Select at least one local project to review bulk cleanup targets.";
            return;
        }
        var projects = selected.Select(row => row.View.Project)
            .Where(project => project.State == ProjectState.Active && !project.Stale)
            .ToList();
        if (projects.Count == 0)
        {
            _status.Text = "The selected projects are stale; rescan before planning cleanup.";
            return;
        }
        _bulkBusy = true;
        UpdateBulkControls();
        _bulkCleanupSummary.Text = "Measuring cleanup targets…";
        try
        {
            var cancellation = _shutdown.Token;
            var targets = await Task.Run(() => ArtifactCleanup.Plan(projects, measure: true, cancellationToken: cancellation));
            if (_disposed) return;
            var rows = targets.Select(target => MakeCleanup(target, null, target.Project.Path, null,
                target.Directory, target.SizeBytes, !PathSafety.HasLink(target.Directory))).ToArray();
            _bulkCleanupTargets.ItemsSource = rows;
            var combined = ArtifactCleanup.Fingerprint(targets);
            _bulkCleanupToken = combined;
            if (targets.Count == 0)
            {
                _bulkCleanupSites = [];
                _bulkCleanupCanApply = false;
                _bulkCleanupSummary.Text = "No build artifact targets found in the selected local projects.";
                _bulkCleanupTokenText.Text = "Plan token " + combined;
                _status.Text = _bulkCleanupSummary.Text;
            }
            else
            {
                var sites = targets.GroupBy(target => target.Project.Path, KeyComparer)
                    .Select(group => new BulkCleanupSite(group.First().Project.Path, group.First().Project.DisplayName,
                        ArtifactCleanup.Fingerprint(group), group.Count()))
                    .ToList();
                _bulkCleanupSites = sites;
                _bulkCleanupCanApply = true;
                var unavailable = rows.Count(row => !row.Available);
                _bulkCleanupSummary.Text = $"{targets.Count} director{(targets.Count == 1 ? "y" : "ies")} across " +
                                           $"{sites.Count} project{(sites.Count == 1 ? "" : "s")}" +
                                           (unavailable > 0 ? $"  ·  {unavailable} unavailable" : "") +
                                           ". Nothing moves until you apply.";
                _bulkCleanupTokenText.Text = "Plan token " + combined;
                _status.Text = _bulkCleanupSummary.Text;
            }
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Bulk cleanup review cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "Bulk cleanup review failed: " + ex.Message;
        }
        finally
        {
            _bulkBusy = false;
            if (!_disposed) UpdateBulkPanel();
        }
    }

    private async Task ApplyBulkCleanupAsync()
    {
        if (_bulkBusy || _bulkCleanupToken is null || _bulkCleanupSites.Count == 0 || !_bulkCleanupCanApply) return;
        var sites = _bulkCleanupSites;
        _bulkBusy = true;
        UpdateBulkControls();
        var moved = 0;
        string? error = null;
        try
        {
            foreach (var site in sites)
            {
                var siteResult = await Task.Run(() => CleanupExecution.Apply(_store, site.ProjectPath, null, null, confirmed: true, site.Fingerprint));
                if (_disposed) return;
                moved += siteResult.Items.Count(item => item.Moved);
                if (siteResult.Error is not null)
                {
                    error = site.ProjectName + ": " + siteResult.Error;
                    break;
                }
                var failed = siteResult.Items.Where(item => !item.Moved).ToList();
                if (failed.Count > 0)
                {
                    error = site.ProjectName + ": " + string.Join("; ", failed.Select(item => item.Path + " — " + item.Message));
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = ex.Message;
        }
        finally
        {
            _bulkBusy = false;
        }
        if (_disposed) return;
        var total = sites.Sum(site => site.TargetCount);
        InvalidateBulkCleanup();
        if (moved > 0) LoadSnapshot();
        UpdateBulkPanel();
        _status.Text = error is null
            ? $"Moved {moved} of {total} reviewed directories to trash. Rescan to refresh disk measurements."
            : $"Bulk cleanup stopped: {error} Moved {moved} directories." + (moved > 0 ? " Rescan to refresh disk measurements." : "");
    }
}
