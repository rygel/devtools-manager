using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// One reviewed toolchain removal. Executable steps run only the owning manager's documented
/// non-interactive uninstall/remove command for that exact version. Managers without such a
/// command become manual steps that show the documented command or a plain removal hint.
/// </summary>
public sealed class ToolchainPruneStep
{
    [JsonIgnore]
    public ToolKind Kind { get; init; }

    public string Tool { get; init; } = "";

    public string Version { get; init; } = "";

    public string Manager { get; init; } = "";

    public string Path { get; init; } = "";

    public long? DiskBytes { get; init; }

    public string Description { get; init; } = "";

    public string? FileName { get; init; }

    public List<string> Arguments { get; init; } = [];

    public bool Manual { get; init; }

    public string? Hint { get; init; }

    /// <summary>Active projects that referenced this installation, only present when forced.</summary>
    public List<string> AffectedProjects { get; init; } = [];

    /// <summary>How to get this installation back: the manager's reinstall command, or a manual instruction.</summary>
    public ManagerCommand Reinstall { get; init; } = new();

    public string Rollback { get; init; } = "";

    [JsonIgnore]
    public string Display => Manual
        ? Hint ?? Description
        : FileName + " " + string.Join(' ', Arguments);

    [JsonIgnore]
    public string Plan => ToolchainPrunePlanner.Fingerprint([this]);
}

/// <summary>An install that is healthy and unused but kept because an interlock forbids removal.</summary>
public sealed class ToolchainPruneRefusal
{
    [JsonIgnore]
    public ToolKind Kind { get; init; }

    public string Tool => ToolKinds.Display(Kind);

    public string Version { get; init; } = "";

    public string Manager { get; init; } = "";

    public string Path { get; init; } = "";

    public long? DiskBytes { get; init; }

    public string Reason { get; init; } = "";

    public List<string> AffectedProjects { get; init; } = [];
}

public sealed class ToolchainPrunePlan
{
    public string Title { get; init; } = "";

    public List<ToolchainPruneStep> Steps { get; init; } = [];

    public List<ToolchainPruneRefusal> Refused { get; init; } = [];

    public bool IsEmpty => Steps.Count == 0;

    public string Plan => ToolchainPrunePlanner.Fingerprint(Steps);
}

/// <summary>
/// Plans removal of unused, healthy, non-stale toolchains. Global defaults are always refused,
/// even with a forced override. An install referenced by active projects is refused unless
/// every affected project is explicitly named in the forced override.
///
/// Executable commands are limited to managers whose documentation gives a non-interactive
/// command selecting one installed version:
/// fnm (<c>fnm uninstall &lt;version&gt;</c>), mise (<c>mise uninstall &lt;tool&gt;@&lt;version&gt;</c>),
/// asdf (<c>asdf uninstall &lt;plugin&gt; &lt;version&gt;</c>),
/// rustup (<c>rustup toolchain uninstall &lt;toolchain&gt;</c>),
/// pyenv (<c>pyenv uninstall -f &lt;version&gt;</c>),
/// rbenv (<c>rbenv uninstall --force &lt;version&gt;</c> from ruby-build),
/// dvm (<c>dvm uninstall &lt;version&gt;</c>),
/// tfenv (<c>tfenv uninstall &lt;version&gt;</c>) and
/// juliaup (<c>juliaup remove &lt;version&gt;</c>).
/// Everything else is manual: Volta documents uninstalling a tool name only, nvm and SDKMAN
/// are shell functions, uv's <c>uv python uninstall</c> is outside the executable allow-list,
/// and other managers have no documented per-version uninstall command here.
/// </summary>
public static class ToolchainPrunePlanner
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static ToolchainPrunePlan Build(MachineView view, IEnumerable<string>? forceProjects = null)
    {
        var forcedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var forcedPaths = new HashSet<string>(
            PathComparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (forceProjects is not null)
        {
            foreach (var raw in forceProjects)
            {
                var value = raw.Trim();
                if (value.Length == 0) continue;
                forcedNames.Add(value);
                var normalized = NormalizePath(value);
                if (normalized.Length > 0) forcedPaths.Add(normalized);
            }
        }

        var steps = new List<ToolchainPruneStep>();
        var refused = new List<ToolchainPruneRefusal>();

        foreach (var toolchain in view.Snapshot.Toolchains
                     .Where(t => t.Health == ToolchainHealth.Ok && !t.Stale)
                     .OrderBy(t => ToolKinds.Display(t.Tool), StringComparer.Ordinal)
                     .ThenBy(t => t.Version, StringComparer.Ordinal)
                     .ThenBy(t => t.Manager ?? "", StringComparer.OrdinalIgnoreCase)
                     .ThenBy(t => t.Path, StringComparer.Ordinal))
        {
            if (toolchain.IsGlobalDefault)
            {
                Refuse(toolchain, "global default", ReferencingProjects(view, toolchain));
                continue;
            }

            if (toolchain.IsProxy)
            {
                Refuse(toolchain, "proxy path", ReferencingProjects(view, toolchain));
                continue;
            }

            if (string.IsNullOrWhiteSpace(toolchain.Version) ||
                string.Equals(toolchain.Version, "unknown", StringComparison.OrdinalIgnoreCase) ||
                toolchain.Parsed is null)
            {
                Refuse(toolchain, "unknown version", ReferencingProjects(view, toolchain));
                continue;
            }

            var affected = ReferencingProjects(view, toolchain);
            if (affected.Count > 0 && !affected.All(project => IsForced(project, forcedNames, forcedPaths)))
            {
                Refuse(toolchain, "referenced by active project", affected);
                continue;
            }

            var step = StepFor(toolchain);
            steps.Add(new ToolchainPruneStep
            {
                Kind = step.Kind,
                Tool = step.Tool,
                Version = step.Version,
                Manager = step.Manager,
                Path = step.Path,
                DiskBytes = step.DiskBytes,
                Description = step.Description,
                FileName = step.FileName,
                Arguments = step.Arguments,
                Manual = step.Manual,
                Hint = step.Hint,
                AffectedProjects = affected.Select(project => project.DisplayName)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToList(),
                Reinstall = step.Reinstall,
                Rollback = step.Rollback
            });
        }

        return new ToolchainPrunePlan
        {
            Title = steps.Count == 0
                ? "Nothing to prune"
                : $"Prune {steps.Count} toolchain{(steps.Count == 1 ? "" : "s")}",
            Steps = steps,
            Refused = refused
        };

        void Refuse(Toolchain toolchain, string reason, List<ProjectRecord> projects) =>
            refused.Add(new ToolchainPruneRefusal
            {
                Kind = toolchain.Tool,
                Version = toolchain.Version,
                Manager = toolchain.Manager ?? "",
                Path = toolchain.Path,
                DiskBytes = toolchain.DiskBytes,
                Reason = reason,
                AffectedProjects = projects.Select(project => project.DisplayName)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToList()
            });
    }

    public static string Fingerprint(IEnumerable<ToolchainPruneStep> steps)
    {
        return PlanToken.Compute(writer =>
        {
            foreach (var step in steps
                         .OrderBy(s => s.Tool, StringComparer.Ordinal)
                         .ThenBy(s => s.Version, StringComparer.Ordinal)
                         .ThenBy(s => s.Manager, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(s => s.Path, StringComparer.Ordinal))
            {
                writer.Write(step.Tool);
                writer.Write(step.Version);
                writer.Write(step.Manager);
                writer.Write(step.Path);
                writer.Write(step.DiskBytes.HasValue);
                if (step.DiskBytes.HasValue) writer.Write(step.DiskBytes.Value);
                writer.Write(step.Manual);
                writer.Write(step.Description);
                writer.Write(step.FileName ?? "");
                writer.Write(step.Hint ?? "");
                writer.Write(step.Arguments.Count);
                foreach (var argument in step.Arguments) writer.Write(argument);
                writer.Write(step.AffectedProjects.Count);
                foreach (var project in step.AffectedProjects.Order(StringComparer.Ordinal)) writer.Write(project);
                writer.Write(step.Reinstall.Display);
                writer.Write(step.Rollback);
            }
        });
    }

    private static ToolchainPruneStep StepFor(Toolchain toolchain)
    {
        var uninstall = Uninstall(toolchain);
        var reinstall = Reinstall(toolchain);
        var tool = ToolKinds.Display(toolchain.Tool);
        return new ToolchainPruneStep
        {
            Kind = toolchain.Tool,
            Tool = tool,
            Version = toolchain.Version,
            Manager = toolchain.Manager ?? "",
            Path = toolchain.Path,
            DiskBytes = toolchain.DiskBytes,
            Description = uninstall.Description,
            FileName = uninstall.FileName,
            Arguments = uninstall.Arguments.ToList(),
            Manual = !uninstall.Runnable,
            Hint = uninstall.Instruction,
            Reinstall = reinstall,
            Rollback = RollbackNote(toolchain)
        };
    }

    /// <summary>
    /// The owning manager's documented non-interactive uninstall command for this exact version, or the
    /// manual instruction when the manager has none.
    /// </summary>
    public static ManagerCommand Uninstall(Toolchain toolchain)
    {
        var manager = (toolchain.Manager ?? "").Trim().ToLowerInvariant();
        var tool = ToolKinds.Display(toolchain.Tool);
        var description = $"uninstall {tool} {toolchain.Version}" +
                          (string.IsNullOrWhiteSpace(toolchain.Manager) ? "" : $" via {toolchain.Manager}");
        var version = toolchain.Version;
        string[]? argv = manager switch
        {
            "fnm" when toolchain.Tool == ToolKind.Node => ["fnm", "uninstall", version],
            "mise" => ["mise", "uninstall", $"{MiseName(toolchain.Tool)}@{version}"],
            "asdf" => ["asdf", "uninstall", AsdfName(toolchain.Tool), version],
            "rustup" when toolchain.Tool == ToolKind.Rustc => ["rustup", "toolchain", "uninstall", RustupToolchainName(toolchain)],
            "pyenv" when toolchain.Tool == ToolKind.Python => ["pyenv", "uninstall", "-f", version],
            "rbenv" when toolchain.Tool == ToolKind.Ruby => ["rbenv", "uninstall", "--force", version],
            "dvm" when toolchain.Tool == ToolKind.Deno => ["dvm", "uninstall", version],
            "tfenv" when toolchain.Tool == ToolKind.Terraform => ["tfenv", "uninstall", version],
            "juliaup" when toolchain.Tool == ToolKind.Julia => ["juliaup", "remove", version],
            _ => null
        };
        return argv is null
            ? ManagerCommand.Manual(description, ManualHint(toolchain, manager))
            : ManagerCommand.Run(description, argv[0], argv[1..]);
    }

    /// <summary>
    /// The owning manager's documented command to install this exact version again. Managers that are shell
    /// functions (nvm, sdkman) and nvm for Windows give a manual instruction that shows the command.
    /// </summary>
    public static ManagerCommand Reinstall(Toolchain toolchain)
    {
        var manager = (toolchain.Manager ?? "").Trim().ToLowerInvariant();
        var tool = ToolKinds.Display(toolchain.Tool);
        var label = string.IsNullOrWhiteSpace(toolchain.Manager) ? "unknown" : toolchain.Manager;
        var description = $"Reinstall {tool} {toolchain.Version} (manager {label})";
        var argv = ReinstallArgv(toolchain, manager);
        if (argv is null)
            return ManagerCommand.Manual(description,
                $"No documented reinstall command for {tool} {toolchain.Version} (manager {label}); reinstall it with the tool that installed it.");
        if (manager is "nvm" or "nvm-windows" or "sdkman")
            return ManagerCommand.Manual(description,
                string.Join(' ', argv) + $"   (manual: run it in a shell where {toolchain.Manager} is loaded)");
        return ManagerCommand.Run(description, argv[0], argv[1..]);
    }

    private static string ManualHint(Toolchain toolchain, string manager)
    {
        var version = toolchain.Version;
        switch (manager)
        {
            case "volta" when toolchain.Tool == ToolKind.Node:
                return "volta uninstall node   (manual: Volta documents uninstall by tool name only, not one version; review what it affects)";
            case "nvm" when toolchain.Tool == ToolKind.Node:
                return $"nvm uninstall {version}   (manual: nvm is a shell function; run it in a shell where nvm is loaded)";
            case "nvm-windows" when toolchain.Tool == ToolKind.Node:
                return $"nvm uninstall {version}   (manual: run nvm for Windows from a shell where nvm is available)";
            case "sdkman":
                return $"sdk uninstall {SdkmanCandidate(toolchain.Tool)} {SdkmanVersion(toolchain)}   (manual: sdk is a shell function; source ~/.sdkman/bin/sdkman-init.sh first)";
            case "uv" when toolchain.Tool == ToolKind.Python:
                return $"uv python uninstall {version}   (manual)";
            default:
                var label = string.IsNullOrWhiteSpace(manager) ? "unknown" : manager;
                return $"No documented per-version uninstall command for manager '{label}'; remove it with the installer or package manager that installed it.";
        }
    }

    private static string[]? ReinstallArgv(Toolchain toolchain, string manager)
    {
        var version = toolchain.Version;
        return manager switch
        {
            "fnm" when toolchain.Tool == ToolKind.Node => ["fnm", "install", version],
            "volta" when toolchain.Tool == ToolKind.Node => ["volta", "fetch", $"node@{version}"],
            "mise" => ["mise", "install", $"{MiseName(toolchain.Tool)}@{version}"],
            "asdf" => ["asdf", "install", AsdfName(toolchain.Tool), version],
            "rustup" when toolchain.Tool == ToolKind.Rustc => ["rustup", "toolchain", "install", RustupToolchainName(toolchain)],
            "pyenv" when toolchain.Tool == ToolKind.Python => ["pyenv", "install", "-s", version],
            "rbenv" when toolchain.Tool == ToolKind.Ruby => ["rbenv", "install", "-s", version],
            "dvm" when toolchain.Tool == ToolKind.Deno => ["dvm", "install", version],
            "tfenv" when toolchain.Tool == ToolKind.Terraform => ["tfenv", "install", version],
            "juliaup" when toolchain.Tool == ToolKind.Julia => ["juliaup", "add", version],
            "nvm" or "nvm-windows" when toolchain.Tool == ToolKind.Node => ["nvm", "install", version],
            "sdkman" => ["sdk", "install", SdkmanCandidate(toolchain.Tool), SdkmanVersion(toolchain)],
            "uv" when toolchain.Tool == ToolKind.Python => ["uv", "python", "install", version],
            "corepack" when toolchain.Tool is ToolKind.Pnpm or ToolKind.Yarn =>
                ["corepack", "prepare", $"{ToolKinds.Display(toolchain.Tool)}@{version}"],
            "zvm" when toolchain.Tool == ToolKind.Zig => ["zvm", "i", version],
            _ => null
        };
    }

    private static string RollbackNote(Toolchain toolchain)
    {
        var removed = $"Removed {ToolKinds.Display(toolchain.Tool)} {toolchain.Version} " +
                      $"(manager {(string.IsNullOrWhiteSpace(toolchain.Manager) ? "unknown" : toolchain.Manager)}) " +
                      $"from {toolchain.Path}";
        var argv = ReinstallArgv(toolchain, (toolchain.Manager ?? "").Trim().ToLowerInvariant());
        return argv is null
            ? removed + ". No documented reinstall command for this manager; reinstall it with the tool that installed it."
            : $"{removed}. Reinstall with: {string.Join(' ', argv)}";
    }

    private static List<ProjectRecord> ReferencingProjects(MachineView view, Toolchain toolchain)
    {
        var projects = new List<ProjectRecord>();
        foreach (var project in view.Projects)
        {
            if (project.Project.State != ProjectState.Active) continue;
            if (project.Resolution.Tools.Any(tool => tool.Toolchain is not null && SameInstall(tool.Toolchain, toolchain)))
                projects.Add(project.Project);
        }

        return projects;
    }

    private static bool SameInstall(Toolchain left, Toolchain right) =>
        left.Tool == right.Tool &&
        string.Equals(NormalizePath(left.Path), NormalizePath(right.Path), PathComparison);

    private static bool IsForced(ProjectRecord project, HashSet<string> forcedNames, HashSet<string> forcedPaths) =>
        forcedNames.Contains(project.DisplayName) ||
        (NormalizePath(project.Path) is { Length: > 0 } path && forcedPaths.Contains(path));

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().TrimEnd('/', '\\');
        }
    }

    private static string MiseName(ToolKind tool) => tool switch
    {
        ToolKind.Jdk => "java",
        _ => ToolKinds.Display(tool)
    };

    private static string AsdfName(ToolKind tool) => tool switch
    {
        ToolKind.Node => "nodejs",
        _ => ToolKinds.Display(tool)
    };

    private static string SdkmanCandidate(ToolKind tool) => tool switch
    {
        ToolKind.Jdk => "java",
        ToolKind.Maven => "maven",
        ToolKind.Gradle => "gradle",
        ToolKind.Kotlin => "kotlin",
        _ => ToolKinds.Display(tool)
    };

    private static string SdkmanVersion(Toolchain toolchain) =>
        string.IsNullOrWhiteSpace(toolchain.RawVersion) ? toolchain.Version : toolchain.RawVersion!;

    private static string RustupToolchainName(Toolchain toolchain)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(toolchain.Path));
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return !string.IsNullOrWhiteSpace(toolchain.RawVersion) ? toolchain.RawVersion! : toolchain.Version;
    }
}
