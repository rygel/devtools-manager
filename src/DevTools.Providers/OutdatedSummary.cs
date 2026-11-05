using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// Counts installed toolchains that need attention: a newer release exists in the installed line, or the line has
/// reached end of life. Unknown data counts as nothing, so the count never flags a toolchain it cannot assess.
/// </summary>
public static class OutdatedSummary
{
    /// <summary>Only healthy, current scan results count. A failed or stale check is not evidence either way.</summary>
    public static bool NeedsAttention(Toolchain toolchain, IReadOnlyDictionary<ToolKind, IReadOnlyList<EolCycle>> data, DateOnly today) =>
        toolchain.Health == ToolchainHealth.Ok && !toolchain.Stale
        && (FreshnessAssessor.Assess(data, toolchain).State == FreshnessState.Outdated
            || EndOfLifeAssessor.Assess(data, toolchain, today).State == EolState.Ended);

    public static int Count(IEnumerable<Toolchain> toolchains, IReadOnlyDictionary<ToolKind, IReadOnlyList<EolCycle>> data, DateOnly today) =>
        toolchains.Count(t => NeedsAttention(t, data, today));
}
