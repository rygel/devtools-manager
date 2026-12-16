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
/// Manager-specific global-default commands. Repository evidence: docs/UPDATING.md records
/// <c>fnm default &lt;version&gt;</c>, <c>rbenv global &lt;version&gt;</c> and <c>asdf set</c>
/// (0.16+); Updates.cs and docs/UPDATING.md record the shell/manager routes for nvm, nvm-windows,
/// SDKMAN, Volta and tfenv. Manager documentation records <c>rustup default &lt;toolchain&gt;</c>
/// (rustup book, Overrides), <c>pyenv global &lt;version&gt;</c> (pyenv README, Switch between
/// Python versions) and <c>mise use -g &lt;tool&gt;@&lt;version&gt;</c> (mise use reference, which
/// writes the global config and may install a missing version, so it carries an explicit warning).
/// Managers with no documented command stay manual.
/// </summary>
public static class GlobalDefaultPlanner
{
    public static GlobalDefaultPlan Plan(Toolchain toolchain)
    {
        var manager = (toolchain.Manager ?? "").ToLowerInvariant();
        var version = toolchain.Version;
        var raw = string.IsNullOrWhiteSpace(toolchain.RawVersion) ? version : toolchain.RawVersion!;
        var tool = ToolKinds.Display(toolchain.Tool);

        switch (manager)
        {
            case "fnm" when toolchain.Tool == ToolKind.Node:
                return Run("fnm", ["default", version]);

            case "rustup" when toolchain.Tool == ToolKind.Rustc:
                return Run("rustup", ["default", raw]);

            case "pyenv" when toolchain.Tool == ToolKind.Python:
                return Run("pyenv", ["global", raw]);

            case "rbenv" when toolchain.Tool == ToolKind.Ruby:
                return Run("rbenv", ["global", raw]);

            case "asdf":
                // asdf 0.16+ replaced `asdf global` with `asdf set`; -u writes ~/.tool-versions.
                return Run("asdf", ["set", "-u", AsdfPlugin(toolchain.Tool), raw]);

            case "mise":
                return Run("mise", ["use", "-g", $"{MiseName(toolchain.Tool)}@{version}"],
                    "Warning: mise use -g writes your global mise configuration and may install a missing version.");

            case "nvm" when toolchain.Tool == ToolKind.Node:
                return Manual($"nvm is a shell function, so run it in a shell where nvm is loaded: nvm alias default {raw}");

            case "nvm-windows" when toolchain.Tool == ToolKind.Node:
                return Manual($"nvm-windows selects the active version through its symlink; in an elevated shell run: nvm use {raw}");

            case "volta" when toolchain.Tool == ToolKind.Node:
                return Manual($"Volta sets its default when installing: run volta install node@{version} (this also makes it the Volta default)");

            case "sdkman":
                return Manual($"sdk is a shell function (source ~/.sdkman/bin/sdkman-init.sh first): sdk default {SdkmanCandidate(toolchain.Tool)} {raw}");

            case "tfenv":
                return Manual($"tfenv selects the active version with: tfenv use {version}");

            default:
                return Manual(manager.Length == 0
                    ? $"No documented non-interactive set-default command for {tool} (manager unknown); change the default with the tool's own configuration."
                    : $"No documented non-interactive set-default command for manager '{manager}'; change the default with {manager}'s own configuration.");
        }
    }

    private static GlobalDefaultPlan Run(string file, string[] args, string? warning = null)
    {
        var display = string.Join(" ", new[] { file }.Concat(args));
        return new GlobalDefaultPlan(true, file, args, display, warning, null);
    }

    private static GlobalDefaultPlan Manual(string hint) =>
        new(false, null, [], "", null, hint);

    private static string AsdfPlugin(ToolKind tool) =>
        tool == ToolKind.Node ? "nodejs" : ToolKinds.Display(tool);

    private static string MiseName(ToolKind tool) => tool switch
    {
        ToolKind.Jdk => "java",
        ToolKind.Node => "node",
        _ => ToolKinds.Display(tool)
    };

    private static string SdkmanCandidate(ToolKind tool) => tool switch
    {
        ToolKind.Jdk => "java",
        _ => ToolKinds.Display(tool)
    };
}
