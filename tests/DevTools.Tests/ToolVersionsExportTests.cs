using DevTools.Core.Model;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class ToolVersionsExportTests
{
    private static Provenance Here => Provenance.FileOf(".nvmrc", 1);

    [Fact]
    public void PinnedVersionsUseAsdfPluginNames()
    {
        var project = new ProjectRecord
        {
            Name = "api",
            Requirements =
            [
                Requirement.Pinned(ToolKind.Node, "20.11.0", Here),
                Requirement.Pinned(ToolKind.Go, "1.22", Here),
                Requirement.Pinned(ToolKind.Rustc, "1.80.0", Here)
            ]
        };

        var text = ToolVersionsExport.Build(project).Text.Replace("\r\n", "\n");

        Assert.Contains("\nnodejs 20.11.0\n", text);
        Assert.Contains("\ngolang 1.22\n", text);
        Assert.Contains("\nrust 1.80.0\n", text);
    }

    [Fact]
    public void RangesAndJdkAreListedAsNotExported()
    {
        var project = new ProjectRecord
        {
            Name = "api",
            Requirements =
            [
                Requirement.Pinned(ToolKind.Node, ">=18", Here),
                Requirement.Pinned(ToolKind.Jdk, "21", Here)
            ]
        };

        var result = ToolVersionsExport.Build(project);

        Assert.DoesNotContain("\nnodejs ", result.Text);
        Assert.Equal(2, result.Skipped.Count);
        Assert.Contains("# not exported:", result.Text);
    }

    [Fact]
    public void ProjectWithNoPinsSaysSo()
    {
        var text = ToolVersionsExport.Build(new ProjectRecord { Name = "empty" }).Text;
        Assert.Contains("nothing to export", text);
    }
}
