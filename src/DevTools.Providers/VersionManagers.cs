using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// Everything one version manager documents, in one place: whether it is present, and its install, update,
/// uninstall, reinstall and set-default commands. A verb a manager does not document is null, and
/// <see cref="VersionManagers"/> then gives the manual fallback. Sources for each command are in
/// docs/UPDATING.md and the planners' summaries.
/// </summary>
public sealed class VersionManager
{
    public required string Name { get; init; }

    /// <summary>The tools this manager handles; null means any tool (mise, asdf, sdkman).</summary>
    public IReadOnlySet<ToolKind>? Tools { get; init; }

    public Func<bool> IsPresent { get; init; } = () => false;

    /// <summary>Installs one exact version of a missing tool.</summary>
    public Func<ToolKind, string, ManagerCommand>? Install { get; init; }

    /// <summary>Moves an installed toolchain to the newest release its manager offers. Each command's description names the target.</summary>
    public Func<Toolchain, IReadOnlyList<ManagerCommand>>? Update { get; init; }

    public Func<Toolchain, ManagerCommand>? Uninstall { get; init; }

    public Func<Toolchain, ManagerCommand>? Reinstall { get; init; }

    public Func<Toolchain, ManagerCommand>? SetDefault { get; init; }

    public bool Handles(ToolKind tool) => Tools is null || Tools.Contains(tool);
}

/// <summary>
/// The version-manager Provider module (DESIGN.md §2, §8.1). Planners ask it for a manager's command; none of
/// them holds its own switch over manager names. Declarative plugins with command templates join the same table.
/// </summary>
public static class VersionManagers
{
    private static readonly IReadOnlyDictionary<string, VersionManager> BuiltIn = Build()
        .ToDictionary(manager => manager.Name, StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<VersionManager> All => BuiltIn.Values;

    /// <summary>The compiled-in manager with this name, else a plugin manifest that declares it as its manager.</summary>
    public static VersionManager? Find(string? name, PluginCatalog? plugins = null)
    {
        var key = (name ?? "").Trim();
        if (key.Length == 0) return null;
        if (BuiltIn.TryGetValue(key, out var manager)) return manager;
        var manifest = plugins?.Manifests.FirstOrDefault(item => string.Equals(item.Manager, key, StringComparison.OrdinalIgnoreCase));
        return manifest is null ? null : FromPlugin(manifest);
    }

    public static bool IsPresent(string manager) => Find(manager)?.IsPresent() ?? false;

    /// <summary>True when one of the tool's preferred managers documents an install command for it.</summary>
    public static bool IsInstallable(ToolKind tool) =>
        InstallPlanner.Managers.TryGetValue(tool, out var managers) &&
        managers.Any(name => Find(name) is { Install: not null } manager && manager.Handles(tool));

    public static ManagerCommand? Install(string manager, ToolKind tool, string version, PluginCatalog? plugins = null) =>
        Find(manager, plugins) is { Install: { } install } found && found.Handles(tool) ? install(tool, version) : null;

    public static IReadOnlyList<ManagerCommand> Update(Toolchain toolchain, PluginCatalog? plugins = null) =>
        Find(toolchain.Manager, plugins) is { Update: { } update } found && found.Handles(toolchain.Tool) ? update(toolchain) : [];

    /// <summary>The documented uninstall command for this exact version, or the manual instruction when there is none.</summary>
    public static ManagerCommand Uninstall(Toolchain toolchain, PluginCatalog? plugins = null)
    {
        if (Find(toolchain.Manager, plugins) is { Uninstall: { } uninstall } found && found.Handles(toolchain.Tool))
            return uninstall(toolchain);
        var label = string.IsNullOrWhiteSpace(toolchain.Manager) ? "unknown" : toolchain.Manager.Trim().ToLowerInvariant();
        return ManagerCommand.Manual(UninstallDescription(toolchain),
            $"No documented per-version uninstall command for manager '{label}'; remove it with the installer or package manager that installed it.");
    }

    /// <summary>The documented command that installs this exact version again, or the manual instruction when there is none.</summary>
    public static ManagerCommand Reinstall(Toolchain toolchain, PluginCatalog? plugins = null)
    {
        if (Find(toolchain.Manager, plugins) is { Reinstall: { } reinstall } found && found.Handles(toolchain.Tool))
            return reinstall(toolchain);
        return ManagerCommand.Manual(ReinstallDescription(toolchain),
            $"No documented reinstall command for {Tool(toolchain)} {toolchain.Version} (manager {Label(toolchain)}); reinstall it with the tool that installed it.");
    }

    /// <summary>The documented command that makes this installation the manager's global default, or the manual instruction.</summary>
    public static ManagerCommand SetDefault(Toolchain toolchain, PluginCatalog? plugins = null)
    {
        if (Find(toolchain.Manager, plugins) is { SetDefault: { } setDefault } found && found.Handles(toolchain.Tool))
            return setDefault(toolchain);
        var manager = (toolchain.Manager ?? "").Trim().ToLowerInvariant();
        return ManagerCommand.Manual(DefaultDescription(toolchain), manager.Length == 0
            ? $"No documented non-interactive set-default command for {Tool(toolchain)} (manager unknown); change the default with the tool's own configuration."
            : $"No documented non-interactive set-default command for manager '{manager}'; change the default with {manager}'s own configuration.");
    }

    /// <summary>mise names the JDK <c>java</c> (docs/UPDATING.md).</summary>
    public static string MiseName(ToolKind tool) => tool == ToolKind.Jdk ? "java" : ToolKinds.Display(tool);

    /// <summary>asdf's plugin for Node is <c>nodejs</c>.</summary>
    public static string AsdfName(ToolKind tool) => tool == ToolKind.Node ? "nodejs" : ToolKinds.Display(tool);

    /// <summary>SDKMAN's candidate for the JDK is <c>java</c>; maven, gradle and kotlin match the tool names.</summary>
    public static string SdkmanCandidate(ToolKind tool) => tool == ToolKind.Jdk ? "java" : ToolKinds.Display(tool);

    private static IEnumerable<VersionManager> Build()
    {
        yield return new VersionManager
        {
            Name = "fnm",
            Tools = Only(ToolKind.Node),
            IsPresent = () => OnPath("fnm"),
            Install = (tool, version) => Install(tool, version, "fnm", "install", version),
            Update = t => [ManagerCommand.Run($"latest Node {Segment(t.Version, 1)}.x", "fnm", ["install", Segment(t.Version, 1)])],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "fnm", ["uninstall", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "fnm", ["install", t.Version]),
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "fnm", ["default", t.Version])
        };

        foreach (var name in new[] { "nvm", "nvm-windows" })
        {
            var windows = name == "nvm-windows";
            yield return new VersionManager
            {
                Name = name,
                Tools = Only(ToolKind.Node),
                IsPresent = () => Directory.Exists(Path.Combine(PlatformPaths.Home, ".nvm")) ||
                                  Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nvm")),
                Install = (tool, version) => ByHand(InstallDescription(tool, version), "nvm", ["install", version],
                    "nvm is a shell function: run it in a shell where nvm is loaded"),
                Update = _ => [windows
                    ? ManagerCommand.Manual("latest Node",
                        "In an elevated shell: nvm list available, then nvm install <version> (or nvm install lts), then nvm use <version>")
                    : ManagerCommand.Manual("latest Node",
                        "nvm is a shell function, so run it in a shell where nvm is loaded: nvm ls-remote, then nvm install <version> (or nvm install --lts)")],
                Uninstall = t => ByHand(UninstallDescription(t), "nvm", ["uninstall", t.Version], windows
                    ? "manual: run nvm for Windows from a shell where nvm is available"
                    : "manual: nvm is a shell function; run it in a shell where nvm is loaded"),
                Reinstall = t => ByHand(ReinstallDescription(t), "nvm", ["install", t.Version], $"manual: run it in a shell where {name} is loaded"),
                SetDefault = t => windows
                    ? ManagerCommand.Manual(DefaultDescription(t),
                        $"nvm-windows selects the active version through its symlink; in an elevated shell run: nvm use {Raw(t)}")
                    : ManagerCommand.Manual(DefaultDescription(t),
                        $"nvm is a shell function, so run it in a shell where nvm is loaded: nvm alias default {Raw(t)}")
            };
        }

        yield return new VersionManager
        {
            Name = "volta",
            Tools = Only(ToolKind.Node),
            IsPresent = () => HomeDirectory(".volta"),
            Install = (tool, version) => Install(tool, version, "volta", "fetch", $"{ToolKinds.Display(tool)}@{version}"),
            // `volta install` also makes the version the default, which is how Volta documents installing.
            Update = t => [ManagerCommand.Run($"latest Node {Segment(t.Version, 1)}.x (becomes the Volta default)",
                "volta", ["install", $"node@{Segment(t.Version, 1)}"])],
            Uninstall = t => ManagerCommand.Manual(UninstallDescription(t),
                "volta uninstall node   (manual: Volta documents uninstall by tool name only, not one version; review what it affects)"),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "volta", ["fetch", $"node@{t.Version}"]),
            SetDefault = t => ManagerCommand.Manual(DefaultDescription(t),
                $"Volta sets its default when installing: run volta install node@{t.Version} (this also makes it the Volta default)")
        };

        yield return new VersionManager
        {
            Name = "mise",
            IsPresent = () => OnPath("mise"),
            Install = (tool, version) => Install(tool, version, "mise", "install", $"{MiseName(tool)}@{version}"),
            Update = t => [ManagerCommand.Run("latest within the configured range", "mise", ["upgrade", MiseName(t.Tool)])],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "mise", ["uninstall", $"{MiseName(t.Tool)}@{t.Version}"]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "mise", ["install", $"{MiseName(t.Tool)}@{t.Version}"]),
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "mise", ["use", "-g", $"{MiseName(t.Tool)}@{t.Version}"],
                "Warning: mise use -g writes your global mise configuration and may install a missing version.")
        };

        yield return new VersionManager
        {
            Name = "asdf",
            IsPresent = () => HomeDirectory(".asdf"),
            Install = (tool, version) => Install(tool, version, "asdf", "install", AsdfName(tool), version),
            Update = t =>
            {
                var plugin = AsdfName(t.Tool);
                var prefix = t.Tool is ToolKind.Node or ToolKind.Deno or ToolKind.Jdk ? Segment(t.Version, 1) : Segment(t.Version, 2);
                return
                [
                    ManagerCommand.Run("refresh the " + plugin + " plugin", "asdf", ["plugin", "update", plugin]),
                    ManagerCommand.Run($"latest {ToolKinds.Display(t.Tool)} {prefix}", "asdf", ["install", plugin, $"latest:{prefix}"])
                ];
            },
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "asdf", ["uninstall", AsdfName(t.Tool), t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "asdf", ["install", AsdfName(t.Tool), t.Version]),
            // asdf 0.16+ replaced `asdf global` with `asdf set`; -u writes ~/.tool-versions.
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "asdf", ["set", "-u", AsdfName(t.Tool), Raw(t)])
        };

        yield return new VersionManager
        {
            Name = "sdkman",
            IsPresent = () => HomeDirectory(".sdkman"),
            Install = (tool, version) =>
                // SDKMAN needs a distribution-qualified identifier ("21.0.2-tem"); a bare major cannot be
                // installed by name, so ask instead of emitting a command that fails.
                tool == ToolKind.Jdk && !version.Contains('-')
                    ? ManagerCommand.Manual($"pick a JDK {version} distribution",
                        $"sdk list java   # then: sdk install java {version}.0.<patch>-tem")
                    : ByHand(InstallDescription(tool, version), "sdk", ["install", SdkmanCandidate(tool), version],
                        "sdk is a shell function: run 'source ~/.sdkman/bin/sdkman-init.sh' first"),
            Update = t => [ManagerCommand.Manual("latest " + ToolKinds.Display(t.Tool),
                $"sdk is a shell function (source ~/.sdkman/bin/sdkman-init.sh first): sdk upgrade {SdkmanCandidate(t.Tool)}")],
            Uninstall = t => ByHand(UninstallDescription(t), "sdk", ["uninstall", SdkmanCandidate(t.Tool), Raw(t)],
                "manual: sdk is a shell function; source ~/.sdkman/bin/sdkman-init.sh first"),
            Reinstall = t => ByHand(ReinstallDescription(t), "sdk", ["install", SdkmanCandidate(t.Tool), Raw(t)],
                "manual: run it in a shell where sdkman is loaded"),
            SetDefault = t => ManagerCommand.Manual(DefaultDescription(t),
                $"sdk is a shell function (source ~/.sdkman/bin/sdkman-init.sh first): sdk default {SdkmanCandidate(t.Tool)} {Raw(t)}")
        };

        yield return new VersionManager
        {
            Name = "pyenv",
            Tools = Only(ToolKind.Python),
            IsPresent = () => HomeDirectory(".pyenv"),
            Install = (tool, version) => Install(tool, version, "pyenv", "install", "-s", version),
            Update = _ => [ManagerCommand.Manual("latest Python",
                "pyenv update (needs the pyenv-update plugin; on pyenv-win it refreshes the version list), pyenv install -l, then pyenv install <version>")],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "pyenv", ["uninstall", "-f", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "pyenv", ["install", "-s", t.Version]),
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "pyenv", ["global", Raw(t)])
        };

        yield return new VersionManager
        {
            Name = "uv",
            Tools = Only(ToolKind.Python),
            IsPresent = () => OnPath("uv"),
            Install = (tool, version) => Install(tool, version, "uv", "python", "install", version),
            Update = t => [ManagerCommand.Run($"latest Python {Segment(t.Version, 2)}", "uv", ["python", "upgrade", Segment(t.Version, 2)])],
            Uninstall = t => ManagerCommand.Manual(UninstallDescription(t), $"uv python uninstall {t.Version}   (manual)"),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "uv", ["python", "install", t.Version])
        };

        yield return new VersionManager
        {
            Name = "rustup",
            Tools = Only(ToolKind.Rustc),
            IsPresent = () => HomeDirectory(".rustup"),
            Install = (tool, version) => Install(tool, version, "rustup", "toolchain", "install", version),
            Update = _ => [ManagerCommand.Run("latest toolchains and rustup", "rustup", ["update"])],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "rustup", ["toolchain", "uninstall", RustupToolchainName(t)]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "rustup", ["toolchain", "install", RustupToolchainName(t)]),
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "rustup", ["default", Raw(t)])
        };

        yield return new VersionManager
        {
            Name = "rbenv",
            Tools = Only(ToolKind.Ruby),
            IsPresent = () => HomeDirectory(".rbenv"),
            Install = (tool, version) => Install(tool, version, "rbenv", "install", "-s", version),
            Update = _ => [ManagerCommand.Manual("latest Ruby",
                "Update ruby-build (brew upgrade ruby-build, or git -C \"$(rbenv root)\"/plugins/ruby-build pull), then rbenv install --list, rbenv install <version>, rbenv global <version>")],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "rbenv", ["uninstall", "--force", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "rbenv", ["install", "-s", t.Version]),
            SetDefault = t => ManagerCommand.Run(DefaultDescription(t), "rbenv", ["global", Raw(t)])
        };

        yield return new VersionManager
        {
            Name = "corepack",
            Tools = Only(ToolKind.Pnpm, ToolKind.Yarn),
            IsPresent = () => OnPath("corepack"),
            Install = (tool, version) => Install(tool, version, "corepack", "prepare", $"{ToolKinds.Display(tool)}@{version}"),
            Update = t => [ManagerCommand.Run("latest " + ToolKinds.Display(t.Tool), "corepack", ["install", "-g", ToolKinds.Display(t.Tool)])],
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "corepack", ["prepare", $"{ToolKinds.Display(t.Tool)}@{t.Version}"])
        };

        yield return new VersionManager
        {
            Name = "npm",
            Tools = Only(ToolKind.Npm),
            IsPresent = () => OnPath("npm"),
            Install = (_, version) => ManagerCommand.Manual("installing npm globally changes the active npm version",
                $"npm install -g npm@{version}   (changes the global npm version)")
        };

        yield return new VersionManager
        {
            Name = "dvm",
            Tools = Only(ToolKind.Deno),
            IsPresent = () => OnPath("dvm") || HomeDirectory(".dvm"),
            Install = (tool, version) => Install(tool, version, "dvm", "install", version),
            Update = _ => [ManagerCommand.Run("latest Deno", "dvm", ["install"])],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "dvm", ["uninstall", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "dvm", ["install", t.Version])
        };

        yield return new VersionManager
        {
            Name = "zvm",
            Tools = Only(ToolKind.Zig),
            IsPresent = () => OnPath("zvm") || HomeDirectory(".zvm"),
            Install = (tool, version) => Install(tool, version, "zvm", "i", version),
            Update = _ => [ManagerCommand.Run("latest stable Zig (becomes the active version)", "zvm", ["i", "stable"])],
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "zvm", ["i", t.Version])
        };

        yield return new VersionManager
        {
            Name = "tfenv",
            Tools = Only(ToolKind.Terraform),
            IsPresent = () => OnPath("tfenv") || HomeDirectory(".tfenv"),
            Install = (tool, version) => Install(tool, version, "tfenv", "install", version),
            Update = _ => [ManagerCommand.Run("latest Terraform", "tfenv", ["install", "latest"])],
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "tfenv", ["uninstall", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "tfenv", ["install", t.Version]),
            SetDefault = t => ManagerCommand.Manual(DefaultDescription(t), $"tfenv selects the active version with: tfenv use {t.Version}")
        };

        yield return new VersionManager
        {
            Name = "juliaup",
            Tools = Only(ToolKind.Julia),
            IsPresent = () => OnPath("juliaup"),
            Install = (tool, version) => Install(tool, version, "juliaup", "add", version),
            Uninstall = t => ManagerCommand.Run(UninstallDescription(t), "juliaup", ["remove", t.Version]),
            Reinstall = t => ManagerCommand.Run(ReinstallDescription(t), "juliaup", ["add", t.Version])
        };
    }

    /// <summary>
    /// A plugin manifest as a version manager. Each verb exists only when the manifest declares its template;
    /// reinstall is the install template rendered with the installed version.
    /// </summary>
    private static VersionManager FromPlugin(PluginManifest manifest)
    {
        ManagerCommand Render(string description, IReadOnlyList<string> argv) => ManagerCommand.Run(description, argv[0], argv.Skip(1).ToList());

        return new VersionManager
        {
            Name = manifest.Manager,
            Tools = Only(manifest.Tool),
            IsPresent = () => true,
            Install = manifest.Install is null ? null
                : (tool, version) => Render($"install {ToolKinds.Display(tool)} {version} (plugin {manifest.Id})", manifest.RenderInstall(version)),
            Update = manifest.Update is null ? null
                : t => [Render($"update {ToolKinds.Display(t.Tool)} (plugin {manifest.Id})", manifest.RenderUpdate(t.Version))],
            Uninstall = manifest.Uninstall is null ? null : t => Render(UninstallDescription(t), manifest.RenderUninstall(t.Version)),
            Reinstall = manifest.Install is null ? null : t => Render(ReinstallDescription(t), manifest.RenderInstall(t.Version)),
            SetDefault = manifest.Default is null ? null : t => Render(DefaultDescription(t), manifest.RenderDefault(t.Version))
        };
    }

    private static ManagerCommand Install(ToolKind tool, string version, string fileName, params string[] arguments) =>
        ManagerCommand.Run(InstallDescription(tool, version), fileName, arguments);

    private static ManagerCommand ByHand(string description, string fileName, string[] arguments, string why) =>
        ManagerCommand.Typed(description, fileName, arguments, $"{fileName} {string.Join(' ', arguments)}   ({why})");

    private static string InstallDescription(ToolKind tool, string version) => $"install {ToolKinds.Display(tool)} {version}";

    private static string UninstallDescription(Toolchain t) =>
        $"uninstall {Tool(t)} {t.Version}" + (string.IsNullOrWhiteSpace(t.Manager) ? "" : $" via {t.Manager}");

    private static string ReinstallDescription(Toolchain t) => $"Reinstall {Tool(t)} {t.Version} (manager {Label(t)})";

    private static string DefaultDescription(Toolchain t) => $"make {Tool(t)} {t.Version} the {Label(t)} default";

    private static string Tool(Toolchain t) => ToolKinds.Display(t.Tool);

    private static string Label(Toolchain t) => string.IsNullOrWhiteSpace(t.Manager) ? "unknown" : t.Manager;

    private static string Raw(Toolchain t) => string.IsNullOrWhiteSpace(t.RawVersion) ? t.Version : t.RawVersion!;

    /// <summary>rustup names a toolchain by its directory (e.g. <c>stable-x86_64-pc-windows-msvc</c>).</summary>
    private static string RustupToolchainName(Toolchain t)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(t.Path));
        return string.IsNullOrWhiteSpace(name) ? Raw(t) : name;
    }

    /// <summary>The first <paramref name="count"/> dotted segments of a version ("20.11.0", 2 → "20.11").</summary>
    private static string Segment(string version, int count)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries).Take(count);
        return string.Join('.', parts.Select(part => new string(part.TakeWhile(char.IsAsciiDigit).ToArray())));
    }

    private static HashSet<ToolKind> Only(params ToolKind[] tools) => [.. tools];

    private static bool OnPath(string name) => PathSolver.Which(name) is not null;

    private static bool HomeDirectory(string name) => Directory.Exists(Path.Combine(PlatformPaths.Home, name));
}
