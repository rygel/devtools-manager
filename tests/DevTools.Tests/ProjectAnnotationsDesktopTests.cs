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
public sealed class ProjectAnnotationsDesktopTests
{
    [Fact]
    public void ProjectDetailShowsAndEditsTagsAndNoteThroughTheStore()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            var projectPath = Path.Combine(path, "api");
            Directory.CreateDirectory(projectPath);
            store.SaveConfig(new StoreConfig { Roots = ["/r"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Projects =
                [
                    new ProjectRecord
                    {
                        Key = projectPath, Path = projectPath, Name = "api", State = ProjectState.Active,
                        Tags = ["backend"], Note = "keep me"
                    }
                ]
            });

            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ProjectList");
            list.SelectedIndex = 0;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var texts = string.Join(" | ", window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Contains("backend", texts);
            Assert.Contains("Note: keep me", texts);

            var tagsInput = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "ProjectTagsInput");
            Assert.Equal("backend", tagsInput.Text);
            tagsInput.Text = "backend, urgent";
            var saveTags = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveProjectTags");
            saveTags.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(["backend", "urgent"], store.Load()!.Projects.Single().Tags);
            Assert.Contains(store.ReadAudit(), e => e.Action == "tag" && e.Outcome == "indexed" && e.Target == projectPath);

            var noteInput = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "ProjectNoteInput");
            Assert.Equal("keep me", noteInput.Text);
            noteInput.Text = "updated note";
            var saveNote = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveProjectNote");
            saveNote.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal("updated note", store.Load()!.Projects.Single().Note);
            Assert.Contains(store.ReadAudit(), e => e.Action == "note" && e.Outcome == "indexed" && e.Target == projectPath);

            noteInput = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "ProjectNoteInput");
            noteInput.Text = "";
            saveNote = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveProjectNote");
            saveNote.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Null(store.Load()!.Projects.Single().Note);

            window.Close();
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void ToolchainDetailOffersRunnableDefaultsOnlyWhereDocumentedAndWarnsForMise()
    {
        AvaloniaTestHost.Ensure();
        var path = Path.Combine(Path.GetTempPath(), "devtools-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteStore(path);
            store.SaveConfig(new StoreConfig { Roots = ["/r"], Initialised = true });
            store.Save(new IndexSnapshot
            {
                ScannedAt = DateTimeOffset.Now,
                Toolchains =
                [
                    Tool(ToolKind.Node, "20.11.0", "fnm"),
                    Tool(ToolKind.Node, "21.0.0", "mise"),
                    Tool(ToolKind.Jdk, "21.0.2", "sdkman", "21.0.2-tem")
                ]
            });
            var window = new MainWindow(path);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "Navigation").SelectedIndex = 1;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var list = window.GetVisualDescendants().OfType<GroupedListBox>().Single();
            var rows = list.ItemsSource!.Cast<IRow>().OfType<ToolRow>().ToList();
            void Select(string manager)
            {
                list.SelectedItem = rows.Single(row => row.Toolchain.Manager == manager);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            string? NamedText(string name) => window.GetVisualDescendants().OfType<TextBlock>()
                .SingleOrDefault(t => t.Name == name)?.Text;

            Select("fnm");
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SetGlobalDefault");
            Assert.True(button.IsEffectivelyVisible);
            Assert.Equal("$ fnm default 20.11.0", NamedText("GlobalDefaultCommand"));
            Assert.Null(NamedText("GlobalDefaultWarning"));

            Select("mise");
            Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SetGlobalDefault");
            Assert.Equal("$ mise use -g node@21.0.0", NamedText("GlobalDefaultCommand"));
            var warning = NamedText("GlobalDefaultWarning");
            Assert.NotNull(warning);
            Assert.Contains("Warning", warning);
            Assert.Contains("global", warning, StringComparison.OrdinalIgnoreCase);

            Select("sdkman");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SetGlobalDefault");
            var hint = NamedText("GlobalDefaultHint");
            Assert.NotNull(hint);
            Assert.Contains("sdk default java 21.0.2-tem", hint);
            window.Close();
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void GlobalDefaultPlannerUsesOnlyDocumentedCommandsAndKeepsShellManagersManual()
    {
        var fnm = GlobalDefaultPlanner.Plan(Tool(ToolKind.Node, "20.11.0", "fnm"));
        Assert.True(fnm.Runnable);
        Assert.Equal("fnm", fnm.FileName);
        Assert.Equal(["default", "20.11.0"], fnm.Arguments);
        Assert.Equal("fnm default 20.11.0", fnm.Display);
        Assert.Null(fnm.Warning);

        var rustup = GlobalDefaultPlanner.Plan(Tool(ToolKind.Rustc, "1.80.0", "rustup", "stable"));
        Assert.Equal(["default", "stable"], rustup.Arguments);
        Assert.Equal("rustup default stable", rustup.Display);

        var pyenv = GlobalDefaultPlanner.Plan(Tool(ToolKind.Python, "3.12.1", "pyenv", "3.12.1"));
        Assert.Equal(["global", "3.12.1"], pyenv.Arguments);

        var rbenv = GlobalDefaultPlanner.Plan(Tool(ToolKind.Ruby, "3.3.0", "rbenv", "3.3.0"));
        Assert.Equal(["global", "3.3.0"], rbenv.Arguments);

        var asdf = GlobalDefaultPlanner.Plan(Tool(ToolKind.Node, "20.11.0", "asdf", "20.11.0"));
        Assert.Equal("asdf", asdf.FileName);
        Assert.Equal(["set", "-u", "nodejs", "20.11.0"], asdf.Arguments);

        var mise = GlobalDefaultPlanner.Plan(Tool(ToolKind.Node, "21.0.0", "mise"));
        Assert.True(mise.Runnable);
        Assert.Equal(["use", "-g", "node@21.0.0"], mise.Arguments);
        Assert.Contains("Warning", mise.Warning);
        Assert.Contains("global", mise.Warning, StringComparison.OrdinalIgnoreCase);

        foreach (var (tool, version, manager, raw, expected) in new (ToolKind, string, string, string?, string)[]
                 {
                     (ToolKind.Node, "20.11.0", "nvm", "v20.11.0", "nvm alias default v20.11.0"),
                     (ToolKind.Node, "20.11.0", "nvm-windows", "20.11.0", "nvm use 20.11.0"),
                     (ToolKind.Node, "20.11.0", "volta", null, "volta install node@20.11.0"),
                     (ToolKind.Jdk, "21.0.2", "sdkman", "21.0.2-tem", "sdk default java 21.0.2-tem"),
                     (ToolKind.Terraform, "1.9.0", "tfenv", null, "tfenv use 1.9.0")
                 })
        {
            var plan = GlobalDefaultPlanner.Plan(Tool(tool, version, manager, raw));
            Assert.False(plan.Runnable, manager);
            Assert.Null(plan.FileName);
            Assert.NotNull(plan.ManualHint);
            Assert.Contains(expected, plan.ManualHint);
        }

        var system = GlobalDefaultPlanner.Plan(Tool(ToolKind.Node, "20.11.0", "system"));
        Assert.False(system.Runnable);
        Assert.Contains("No documented non-interactive set-default command", system.ManualHint);
        var unknown = GlobalDefaultPlanner.Plan(Tool(ToolKind.Node, "20.11.0", null));
        Assert.False(unknown.Runnable);
        Assert.Contains("manager unknown", unknown.ManualHint);
    }

    private static Toolchain Tool(ToolKind tool, string version, string? manager, string? raw = null) => new()
    {
        Tool = tool, Version = version, Path = "/tools/" + tool.ToString().ToLowerInvariant() + "/" + version,
        Manager = manager, RawVersion = raw, Health = ToolchainHealth.Ok
    };
}
