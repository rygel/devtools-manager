using DevTools.Core.Model;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class OutdatedSummaryTests
{
    private static readonly DateOnly Today = new(2026, 11, 5);

    private static Toolchain Installed(ToolKind tool, string version, ToolchainHealth health = ToolchainHealth.Ok) => new()
    {
        Tool = tool,
        Version = version,
        Path = "/x/" + tool + "/" + version,
        Manager = "fnm",
        Health = health,
        VerifiedAt = DateTimeOffset.Now
    };

    private static IReadOnlyDictionary<ToolKind, IReadOnlyList<EolCycle>> Data() => new Dictionary<ToolKind, IReadOnlyList<EolCycle>>
    {
        [ToolKind.Node] =
        [
            new EolCycle("18", new DateOnly(2025, 4, 30), true, "18.20.8"),
            new EolCycle("22", new DateOnly(2027, 4, 30), false, "22.21.0")
        ]
    };

    [Fact]
    public void EndedLineCountsAsNeedingAttention() =>
        Assert.Equal(1, OutdatedSummary.Count([Installed(ToolKind.Node, "18.19.0")], Data(), Today));

    [Fact]
    public void CurrentLineWithTheNewestPatchDoesNotCount() =>
        Assert.Equal(0, OutdatedSummary.Count([Installed(ToolKind.Node, "22.21.0")], Data(), Today));

    [Fact]
    public void OlderPatchInASupportedLineCounts() =>
        Assert.Equal(1, OutdatedSummary.Count([Installed(ToolKind.Node, "22.1.0")], Data(), Today));

    [Fact]
    public void FailedOrStaleScansAreNotCounted() =>
        Assert.Equal(0, OutdatedSummary.Count([Installed(ToolKind.Node, "18.19.0", ToolchainHealth.Broken)], Data(), Today));

    [Fact]
    public void ToolsWithoutDataAreNotCounted() =>
        Assert.Equal(0, OutdatedSummary.Count([Installed(ToolKind.Ruby, "3.1.0")], Data(), Today));
}
