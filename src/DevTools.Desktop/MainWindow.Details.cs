using Avalonia;
using Avalonia.Controls;
using DevTools.Core.Model;
using DevTools.Providers;
using DevTools.Store;

namespace DevTools.Desktop;

public sealed partial class MainWindow
{
    /// <summary>
    /// Shows the project's user-owned tags and note, and for local projects an editor that
    /// writes through the store helper (scan lock + audit) before reloading the index view.
    /// </summary>
    private StackPanel BuildProjectAnnotations(ProjectRow row)
    {
        var project = row.View.Project;
        var panel = new StackPanel { Spacing = 8, Name = "ProjectAnnotationsSection" };
        panel.Children.Add(Ui.Label("Tags and notes"));

        if (project.Tags.Count > 0)
        {
            var chips = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
            foreach (var tag in project.Tags)
            {
                var chip = Ui.Chip(tag);
                chip.Margin = new Thickness(0, 0, 6, 4);
                chips.Children.Add(chip);
            }
            panel.Children.Add(chips);
        }
        else
        {
            panel.Children.Add(Ui.Dim("No tags yet.", 12));
        }

        if (!string.IsNullOrWhiteSpace(project.Note))
            panel.Children.Add(Ui.Text("Note: " + project.Note, 12));
        else
            panel.Children.Add(Ui.Dim("No note yet.", 12));

        if (row.IsWsl)
        {
            panel.Children.Add(Ui.Dim("Edit tags and notes inside the WSL distribution with the devtools tag and note commands.", 11));
            return panel;
        }

        var tagsInput = new TextBox
        {
            Name = "ProjectTagsInput",
            Text = string.Join(", ", project.Tags),
            PlaceholderText = "Comma-separated tags"
        };
        var saveTags = Ui.Button("Save tags", null, "SaveProjectTags");
        saveTags.Click += (_, _) =>
        {
            var result = ProjectAnnotations.SetTags(_store, project.Path, ParseTags(tagsInput.Text));
            if (result.Succeeded) ReloadAfterAnnotationEdit(project.Path);
            _status.Text = result.Message;
        };
        panel.Children.Add(tagsInput);
        panel.Children.Add(saveTags);

        var noteInput = new TextBox
        {
            Name = "ProjectNoteInput",
            Text = project.Note ?? "",
            PlaceholderText = "A note about this project (leave empty to clear)",
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MinHeight = 54
        };
        var saveNote = Ui.Button("Save note", null, "SaveProjectNote");
        saveNote.Click += (_, _) =>
        {
            var result = ProjectAnnotations.SetNote(_store, project.Path, noteInput.Text);
            if (result.Succeeded) ReloadAfterAnnotationEdit(project.Path);
            _status.Text = result.Message;
        };
        panel.Children.Add(noteInput);
        panel.Children.Add(saveNote);
        return panel;
    }

    private static IEnumerable<string> ParseTags(string? text) =>
        (text ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => tag.Trim())
            .Where(tag => tag.Length > 0);

    private void ReloadAfterAnnotationEdit(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        LoadSnapshot();
        var rows = _projects.ItemsSource?.Cast<ProjectRow>().ToList() ?? [];
        var row = rows.FirstOrDefault(candidate =>
            !candidate.IsWsl && string.Equals(candidate.View.Project.Path, path, comparison));
        if (row is not null) _projects.SelectedItem = row;
        ShowProject();
    }

    /// <summary>
    /// Global-default section for the selected toolchain. Managers with a documented
    /// non-interactive command get an action button (mise carries an explicit warning);
    /// shell-function and undocumented managers show the documented route as manual text.
    /// </summary>
    private StackPanel BuildGlobalDefaultSection(ToolRow row)
    {
        var tool = row.Toolchain;
        var stack = new StackPanel { Spacing = 8, Name = "GlobalDefaultSection" };
        stack.Children.Add(Ui.Divider());
        stack.Children.Add(Ui.Label("Global default"));

        if (tool.IsGlobalDefault)
        {
            stack.Children.Add(Ui.Dim("This installation is the active global default.", 12));
            return stack;
        }

        var plan = GlobalDefaultPlanner.Plan(tool);
        if (row.IsWsl)
        {
            var hint = plan.Runnable ? plan.Display : plan.ManualHint ?? "";
            var wslHint = Ui.Text("WSL: set this default inside the distribution: " + hint, 12, Palette.TextDim);
            wslHint.Name = "GlobalDefaultHint";
            stack.Children.Add(wslHint);
            return stack;
        }

        if (!plan.Runnable)
        {
            var manual = Ui.Text("Manual: " + plan.ManualHint, 12, Palette.TextDim);
            manual.Name = "GlobalDefaultHint";
            stack.Children.Add(manual);
            return stack;
        }

        if (tool.Stale || tool.Health != ToolchainHealth.Ok)
        {
            var unhealthy = Ui.Text("Manual: this installation is not healthy, so the command is not run here: " + plan.Display, 12, Palette.Warn);
            unhealthy.Name = "GlobalDefaultHint";
            stack.Children.Add(unhealthy);
            return stack;
        }

        if (plan.Warning is { Length: > 0 } warning)
        {
            var notice = Ui.Text(warning, 12, Palette.Warn);
            notice.Name = "GlobalDefaultWarning";
            stack.Children.Add(notice);
        }

        var command = Ui.Dim("$ " + plan.Display, 11, mono: true);
        command.Name = "GlobalDefaultCommand";
        stack.Children.Add(command);

        var button = Ui.Button("Set as global default", null, "SetGlobalDefault");
        ToolTip.SetTip(button, plan.Display);
        button.Click += async (_, _) =>
        {
            if (_installBusy) return;
            _installBusy = true;
            button.IsEnabled = false;
            _busy.IsVisible = true;
            try { await RunGlobalDefaultAsync(row, plan); }
            finally
            {
                _installBusy = false;
                _busy.IsVisible = false;
                ShowTool();
            }
        };
        stack.Children.Add(button);
        return stack;
    }

    private async Task RunGlobalDefaultAsync(ToolRow row, GlobalDefaultPlan plan)
    {
        if (plan.FileName is null) return;
        var label = ToolIcons.Title(row.Toolchain.Tool) + " " + row.Toolchain.Version;
        if (!_store.AppendAudit(new AuditEntry
            {
                Action = "global-default", Target = label, Detail = plan.Display, Outcome = "started"
            }))
        {
            _status.Text = "Audit log unavailable; the command was not run.";
            return;
        }

        var result = await Task.Run(() => ProcessRunner.Shared.Run(
            plan.FileName, plan.Arguments, TimeSpan.FromMinutes(2), ProcessRunner.NeutralWorkingDirectory));
        var output = result.Combined.Trim();
        var truncated = output.Length > 1024 ? output[..1024] + "..." : output;
        var message = result.Succeeded
            ? $"Ran {plan.Display}. Rescan to refresh the default marker."
            : result.Error ?? (truncated.Length > 0 ? truncated : "exit code " + result.ExitCode);
        if (!_store.AppendAudit(new AuditEntry
            {
                Action = "global-default", Target = label, Detail = plan.Display,
                Outcome = result.Succeeded ? "ok" : "failed", Reversible = false
            }))
            message += " The final audit record could not be written.";
        _status.Text = message;
    }
}
