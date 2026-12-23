using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// What the toolchain detail page can offer for changing a manager's global default.
/// <see cref="Runnable"/> is true only when the manager documents a non-interactive command
/// that can run as a plain subprocess (no sourced shell function). Everything else returns a
/// <see cref="ManualHint"/> instead of inventing a command.
/// </summary>
public sealed record GlobalDefaultPlan(
    bool Runnable,
    string? FileName,
    IReadOnlyList<string> Arguments,
    string Display,
    string? Warning,
    string? ManualHint)
{
    /// <summary>The reviewed-plan token: the exact command the user saw.</summary>
    public string Token => PlanToken.Compute(writer =>
    {
        writer.Write(FileName ?? "");
        writer.Write(Arguments.Count);
        foreach (var argument in Arguments) writer.Write(argument);
    });
}

/// <summary>
/// What the toolchain detail page and <c>devtools default</c> offer for changing a manager's global default.
/// The commands, with their sources, live with each manager in <see cref="VersionManagers"/>; managers with
/// no documented non-interactive command stay manual.
/// </summary>
public static class GlobalDefaultPlanner
{
    public static GlobalDefaultPlan Plan(Toolchain toolchain, PluginCatalog? plugins = null)
    {
        var command = VersionManagers.SetDefault(toolchain, plugins ?? PluginCatalog.LoadDefault());
        return command.Runnable
            ? new GlobalDefaultPlan(true, command.FileName, command.Arguments, command.CommandLine!, command.Warning, null)
            : new GlobalDefaultPlan(false, null, [], "", null, command.Instruction ?? command.Display);
    }
}
