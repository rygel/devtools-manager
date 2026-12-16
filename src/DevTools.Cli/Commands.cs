using System.Diagnostics;
using DevTools.Core.Model;
using DevTools.Core.Resolution;
using DevTools.Providers;
using DevTools.Scan;
using DevTools.Store;

namespace DevTools.Cli;

internal static class Commands
{
    private static SqliteStore Store() => new(PlatformPaths.ApplicationData);

    public static int Snapshot()
    {
        var store = new SqliteStore(PlatformPaths.ApplicationData, createDirectory: false);
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();
        snapshot.ConfiguredRoots = store.LoadConfig(createIfMissing: false).Roots;
        JsonOut.Write(snapshot);
        return 0;
    }

    public static int Environments(Args args)
    {
        if (args.Value("load") is { } distribution)
        {
            if (!OperatingSystem.IsWindows()) return Usage("Loading WSL indexes requires Windows.");
            var service = new WslSnapshots();
            if (args.Value("cleanup-plan") is { } cleanupProject)
            {
                var (targets, cleanupError) = service.CleanupPlan(distribution, cleanupProject);
                if (cleanupError is not null) { Console.Error.WriteLine(cleanupError); return 1; }
                JsonOut.Write(targets);
                return 0;
            }
            if (args.Value("cleanup") is { } cleanupPath)
            {
                var artifact = args.Value("artifact");
                var token = args.Value("plan");
                if (!args.Has("yes") || artifact is null || token is null || !ArtifactCleanup.IsKnownName(artifact))
                    return Usage("--cleanup requires --artifact NAME --plan TOKEN --yes");
                var target = new WslCleanupTarget(cleanupPath.TrimEnd('/') + "/" + artifact, null, token, true);
                var (success, message) = service.Cleanup(distribution, cleanupPath, target);
                if (!success) { Console.Error.WriteLine(message); return 1; }
                Out.Line(message);
                return 0;
            }
            if (args.Has("scan"))
            {
                if (!args.Has("yes")) return Usage("Add --yes to rescan the selected WSL distribution's configured roots.");
                var (current, currentError) = service.Load(distribution);
                if (current is null) { Console.Error.WriteLine(currentError); return 1; }
                if (current.ConfiguredRoots.Count == 0) return Usage("No WSL roots are configured; add them inside the distribution first.");
                var (succeeded, message) = service.Scan(distribution, args.Has("measure"), args.Has("no-probe"));
                if (!succeeded) { Console.Error.WriteLine(message); return 1; }
            }
            var (snapshot, loadError) = service.Load(distribution);
            if (snapshot is null) { Console.Error.WriteLine(loadError); return 1; }
            JsonOut.Write(snapshot);
            return 0;
        }
        IReadOnlyList<string> wsl = [];
        string? error = null;
        if (OperatingSystem.IsWindows()) (wsl, error) = new WslSnapshots().List();
        if (args.Json) JsonOut.Write(new { local = IndexSnapshot.CurrentEnvironmentName, wsl, error });
        else
        {
            Out.Line("  " + IndexSnapshot.CurrentEnvironmentName + " (local)");
            foreach (var name in wsl) Out.Line("  WSL: " + name + " (index not checked)");
            if (!string.IsNullOrEmpty(error)) Out.Line("  WSL discovery: " + error);
        }
        return error is null ? 0 : 1;
    }

    // ---------------------------------------------------------------- scan

    public static async Task<int> Scan(Args args)
    {
        var store = Store();
        using var scanLock = store.TryAcquireScanLock();
        if (scanLock is null)
        {
            Out.Line(Out.RedText("Another scan is already using this index."));
            return 2;
        }
        var config = store.LoadConfig();
        var previous = store.Load();

        var roots = args.Positional.Count > 0
            ? args.Positional.Select(PlatformPaths.Expand).ToList()
            : config.Roots.ToList();

        if (roots.Count == 0)
        {
            roots = StoreConfig.WithDefaults().Roots.ToList();
            if (roots.Count == 0)
            {
                Out.Line(Out.RedText("No scan roots configured."));
                Out.Line("Add one:  " + Out.BoldText("devtools roots add C:\\Develop"));
                return 2;
            }
        }

        var request = new ScanRequest
        {
            Roots = roots,
            MaxDepth = args.GetNumber("depth", config.MaxDepth),
            IncludeInventory = !args.Has("no-inventory"),
            AllowProbing = !args.Has("no-probe"),
            MeasureSizes = args.Has("measure"),
            MeasureToolchains = args.Has("measure"),
            Excludes = config.Excludes,
            FollowSymlinks = args.Has("follow-symlinks")
        };

        if (!args.Json)
        {
            Out.Line();
            Out.Line("  " + Out.DimText("roots") + "  " + string.Join(", ", roots));
            Out.Line("  " + Out.DimText("mode") + "   walk · inventory " +
                     (request.IncludeInventory ? "on" : "off") +
                     (request.MeasureSizes ? " · measuring sizes" : ""));
            Out.Line();
        }

        var stopwatch = Stopwatch.StartNew();
        var snapshot = await new ScanService().ScanAsync(request, previous);
        stopwatch.Stop();

        store.Save(snapshot);

        config.Roots = roots;
        config.Initialised = true;
        config.MaxDepth = request.MaxDepth;
        store.SaveConfig(config);

        var view = MachineView.Build(snapshot);

        if (args.Json)
        {
            JsonOut.Write(new
            {
                scannedAt = snapshot.ScannedAt,
                roots = snapshot.Roots,
                stats = snapshot.Stats,
                projects = snapshot.Projects.Count,
                active = view.Stats.ActiveProjects,
                suppressed = view.Stats.SuppressedProjects,
                withProblems = view.Stats.ProjectsWithProblems,
                toolchains = snapshot.Toolchains.Count,
                ecosystems = view.Stats.ProjectsByEcosystem,
                missing = view.Stats.Missing.Select(m => new { tool = ToolKinds.Display(m.Tool), m.Constraint, projects = m.Projects.Count })
            });
            return 0;
        }

        var stats = snapshot.Stats;
        Out.Line("  " + Out.DimText("visited") + "   " + stats.DirsVisited.ToString("N0") + " directories in " +
                 FormatDuration(stopwatch.Elapsed));
        Out.Line("  " + Out.DimText("pruned") + "    " + stats.DirsPruned.ToString("N0") + "  " +
                 Out.DimText(string.Join(" · ", stats.PrunedByReason.OrderByDescending(kv => kv.Value).Take(4)
                     .Select(kv => $"{kv.Key} {kv.Value:N0}"))));

        if (stats.Errors > 0)
            Out.Line("  " + Out.DimText("skipped") + "   " + stats.Errors + " unreadable");
        if (stats.Partial)
            Out.Line(Out.YellowText("  incomplete scan — previous records for unavailable paths were retained as stale"));
        foreach (var diagnostic in snapshot.Diagnostics.Where(d => d.Code.StartsWith("plugin-", StringComparison.Ordinal)))
            Out.Line(Out.YellowText("  plugin: ") + diagnostic.Message +
                     (diagnostic.FilePath is null ? "" : Out.DimText("  (" + diagnostic.FilePath +
                         (diagnostic.Line is > 0 ? ":" + diagnostic.Line : "") + ")")));

        Out.Line();
        Out.Line("  " + Out.BoldText(stats.ProjectsFound + " projects") +
                 (stats.ProjectsSuppressed > 0 ? Out.DimText($"  ({stats.ProjectsSuppressed} suppressed)") : ""));

        foreach (var (ecosystem, count) in view.Stats.ProjectsByEcosystem.OrderByDescending(kv => kv.Value))
            Out.Line("    " + ecosystem.PadRight(8) + " " + count);

        Out.Line();
        Out.Line("  " + Out.DimText("toolchains") + "  " + snapshot.Toolchains.Count + " installed" +
                 (view.Stats.Missing.Count > 0
                     ? "  ·  " + Out.YellowText(view.Stats.ProjectsWithProblems + " projects need something you don't have")
                     : "  ·  " + Out.GreenText("every requirement satisfied")));

        if (view.Stats.Missing.Count > 0)
        {
            Out.Line();
            foreach (var missing in view.Stats.Missing.Take(6))
            {
                Out.Line("    " + Out.RedText("✘") + " " + ToolKinds.Display(missing.Tool).PadRight(7) +
                         " " + missing.Constraint.PadRight(16) +
                         Out.DimText("← " + string.Join(", ", missing.Projects.Take(4)) +
                                  (missing.Projects.Count > 4 ? $" +{missing.Projects.Count - 4}" : "")));
            }

            Out.Line();
            Out.Line("  " + Out.DimText("next") + "  devtools doctor     or     devtools install");
        }

        Out.Line();
        return 0;
    }

    // ---------------------------------------------------------------- watch

    public static async Task<int> Watch(Args args)
    {
        var store = Store();
        using var scanLock = store.TryAcquireScanLock();
        if (scanLock is null)
        {
            Out.Line(Out.RedText("Another scan is already using this index."));
            return 2;
        }

        var config = store.LoadConfig();
        var previous = store.Load();

        var roots = args.Positional.Count > 0
            ? args.Positional.Select(PlatformPaths.Expand).ToList()
            : config.Roots.ToList();

        if (roots.Count == 0)
        {
            roots = StoreConfig.WithDefaults().Roots.ToList();
            if (roots.Count == 0)
            {
                Out.Line(Out.RedText("No scan roots configured."));
                Out.Line("Add one:  " + Out.BoldText("devtools roots add C:\\Develop"));
                return 2;
            }
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var missing = roots.Where(root => !Directory.Exists(root)).Distinct(pathComparer).ToList();
        if (missing.Count > 0)
        {
            Out.Line(Out.RedText("watch root does not exist: ") + string.Join(", ", missing));
            return 2;
        }

        var request = new ScanRequest
        {
            Roots = roots,
            MaxDepth = args.GetNumber("depth", config.MaxDepth),
            IncludeInventory = !args.Has("no-inventory"),
            AllowProbing = !args.Has("no-probe"),
            MeasureSizes = args.Has("measure"),
            MeasureToolchains = args.Has("measure"),
            Excludes = config.Excludes,
            FollowSymlinks = args.Has("follow-symlinks")
        };

        using var watcher = new RootWatcher(new RootWatcherOptions
        {
            Roots = roots,
            Excludes = config.Excludes,
            Debounce = RootWatcherOptions.DefaultDebounce
        });
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        Out.Line();
        Out.Line("  " + Out.DimText("watching") + "  " + string.Join(", ", roots) + "  (foreground - Ctrl+C to stop)");
        Out.Line("  " + Out.DimText("debounce") + "  " + (int)RootWatcherOptions.DefaultDebounce.TotalMilliseconds + " ms  -  opt-in marker watch");
        Out.Line();

        var scanService = new ScanService();
        try
        {
            await watcher.RunAsync(async (batch, token) =>
            {
                if (batch.FullRescanRequired)
                    Out.Line("  " + Out.YellowText("watcher: ") + (batch.Reason ?? "missed-event risk") + " - running a full rescan");
                else
                    Out.Line("  " + Out.DimText("changed: ") + batch.Paths.Count + " marker path" + (batch.Paths.Count == 1 ? "" : "s"));

                var batchRequest = new ScanRequest
                {
                    Roots = roots,
                    MaxDepth = request.MaxDepth,
                    IncludeInventory = request.IncludeInventory,
                    AllowProbing = request.AllowProbing,
                    MeasureSizes = request.MeasureSizes,
                    MeasureToolchains = request.MeasureToolchains,
                    Excludes = request.Excludes,
                    FollowSymlinks = request.FollowSymlinks,
                    CancellationToken = token
                };

                var started = Stopwatch.StartNew();
                var snapshot = await scanService.ScanAsync(batchRequest, previous);
                started.Stop();

                store.Save(snapshot);
                previous = snapshot;

                config.Roots = roots;
                config.Initialised = true;
                config.MaxDepth = batchRequest.MaxDepth;
                store.SaveConfig(config);

                var view = MachineView.Build(snapshot);
                Out.Line("  " + Out.DimText("rescanned") + " in " + FormatDuration(started.Elapsed) + "  -  " +
                         Out.BoldText(snapshot.Stats.ProjectsFound + " projects") +
                         " (" + view.Stats.ActiveProjects + " active, " +
                         view.Stats.ProjectsWithProblems + " with problems)" +
                         (snapshot.Stats.Partial ? "  " + Out.YellowText("incomplete") : ""));
                Out.Line();
            }, stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        Out.Line("  watcher stopped");
        return 0;
    }

    // ---------------------------------------------------------------- list

    public static int List(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        IEnumerable<ProjectView> projects = view.Projects;

        if (!args.Has("all")) projects = projects.Where(p => p.Project.State == ProjectState.Active);

        if (args.Value("tool") is { } toolText && ToolKinds.TryParse(toolText, out var tool))
            projects = projects.Where(p => p.Project.Requirements.Any(r => r.Tool == tool));

        if (args.Value("ecosystem") is { } ecosystemText)
            projects = projects.Where(p => p.Project.Ecosystems.Any(e =>
                string.Equals(ToolKinds.DisplayEcosystem(e), ecosystemText, StringComparison.OrdinalIgnoreCase)));

        if (args.Value("framework") is { } frameworkText)
            projects = projects.Where(p => p.Project.Frameworks.Any(f =>
                string.Equals(f.Id, frameworkText, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.Name, frameworkText, StringComparison.OrdinalIgnoreCase)));

        if (args.Value("tag") is { } tagText)
        {
            var tag = tagText.Trim();
            projects = projects.Where(p => p.Project.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)));
        }

        projects = args.Value("status") switch
        {
            "missing" => projects.Where(p => p.HasProblems),
            "ok" => projects.Where(p => !p.HasProblems),
            "problem" => projects.Where(p => p.HasProblems),
            _ => projects
        };

        if (int.TryParse(args.Value("stale"), out var staleDays))
        {
            var cutoff = DateTimeOffset.Now.AddDays(-staleDays);
            projects = projects.Where(p => (p.Project.LastActivityAt ?? DateTimeOffset.MinValue) < cutoff);
        }

        var list = projects.ToList();

        if (args.Json)
        {
            JsonOut.Write(list.Select(p => new
            {
                name = p.Project.DisplayName,
                path = p.Project.Path,
                ecosystems = p.Project.Ecosystems.Select(ToolKinds.DisplayEcosystem),
                state = p.Project.State,
                stale = p.Project.Stale,
                incomplete = p.Project.Incomplete,
                confidence = Math.Round(p.Project.Confidence, 2),
                lastActivity = p.Project.LastActivityAt,
                tags = p.Project.Tags,
                note = p.Project.Note,
                overrides = p.Project.ToolOverrides,
                frameworks = FrameworkJson(p.Project),
                tools = p.Resolution.Tools.Select(t => new
                {
                    tool = ToolKinds.Display(t.Tool),
                    required = t.ConstraintDisplay,
                    status = t.Status,
                    installed = t.Toolchain?.Version,
                    from = t.Requirement?.Provenance.Describe()
                })
            }));
            return 0;
        }

        var table = new Table("PROJECT", "ECOSYSTEMS", "TOOLCHAINS", "FRAMEWORKS", "STATUS", "LAST", "PATH");

        foreach (var project in list.Take(args.GetNumber("limit", 60)))
        {
            var tools = string.Join(" ", project.Resolution.Tools
                .Take(4)
                .Select(t => ToolKinds.Display(t.Tool) + (t.Toolchain?.Version ?? "")));

            table.Add(
                Out.BoldText(Truncate(project.Project.DisplayName, 26)),
                Format.Environments(project.Project.Ecosystems).PadRight(12),
                Truncate(tools, 26),
                Truncate(string.Join(", ", project.Project.Frameworks.Select(f => f.Name)), 24),
                project.Project.Stale ? Out.YellowText("stale scan") : project.Project.Incomplete ? Out.YellowText("incomplete") : project.Resolution.Tools.Count == 0
                    ? Out.DimText("—")
                    : project.HasProblems
                        ? Out.RedText($"{project.Resolution.ProblemCount} issue{(project.Resolution.ProblemCount == 1 ? "" : "s")}")
                        : Out.GreenText("ok"),
                Out.DimText(Format.Relative(project.Project.LastActivityAt)),
                Out.DimText(Format.Path(project.Project.Path, 40)));
        }

        table.Write();
        Out.Line();
        Out.Line(Out.DimText($"{list.Count} project{(list.Count == 1 ? "" : "s")}" +
                          (list.Count > 60 ? "  (showing 60, use --limit)" : "")));
        return 0;
    }

    // ---------------------------------------------------------------- show

    public static int Show(Args args)
    {
        if (args.Positional.Count == 0) return Usage("devtools show <path|name>");

        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var project = FindProject(view, args.Positional[0]);

        if (project is null)
        {
            Out.Line(Out.RedText("No project matching ") + args.Positional[0]);
            return 1;
        }

        if (args.Json)
        {
            JsonOut.Write(new
            {
                project = project.Project,
                frameworks = FrameworkJson(project.Project),
                resolution = project.Resolution,
                tools = project.Resolution.Tools.Select(t => new
                {
                    tool = ToolKinds.Display(t.Tool),
                    required = t.ConstraintDisplay,
                    status = t.Status,
                    installed = t.Toolchain?.Version,
                    nearest = t.Nearest?.Version,
                    detail = t.Detail,
                    provenance = t.Requirement?.Provenance,
                    strength = t.Requirement?.Strength.ToString()
                })
            });
            return project.HasProblems ? 1 : 0;
        }

        var record = project.Project;

        Out.Line();
        Out.Line("  " + Out.BoldText(record.DisplayName) + "   " + Out.DimText(Format.Path(record.Path, 70)));
        if (record.Stale) Out.Line(Out.YellowText("  Stale: the project was unavailable during the last scan."));
        if (record.Incomplete) Out.Line(Out.YellowText("  Incomplete: one or more declarations could not be interpreted; see diagnostics."));
        if (record.GitRemote is not null)
            Out.Line("  " + Out.DimText("git") + "     " + record.GitRemote +
                     (record.GitBranch is null ? "" : "  (" + record.GitBranch + ")") +
                     "   " + Out.DimText(Format.Relative(record.LastCommitAt)));
        Out.Line("  " + Out.DimText("last") + "    " + Format.Relative(record.LastActivityAt) +
                 (record.SizeBytes is not null ? "   " + HumanBytes.Format(record.SizeBytes) +
                     (record.ArtifactBytes is > 0 ? Out.DimText(" (" + HumanBytes.Format(record.ArtifactBytes) + " artifacts)") : "") : ""));
        if (record.Tags.Count > 0)
            Out.Line("  " + Out.DimText("tags") + "    " + string.Join(", ", record.Tags));
        if (record.Note is not null)
            Out.Line("  " + Out.DimText("note") + "    " + record.Note);
        if (record.ToolOverrides.Count > 0)
            Out.Line("  " + Out.DimText("override") + " " + string.Join(", ", record.ToolOverrides
                .OrderBy(pair => pair.Key).Select(pair => ToolKinds.Display(pair.Key) + " " + pair.Value)));
        Out.Line();

        if (project.Resolution.Tools.Count == 0)
        {
            Out.Line("  " + Out.DimText(record.Incomplete ? "Requirements could not be fully determined." : "No toolchain requirements were declared in this project."));
            foreach (var diagnostic in record.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Info))
                Out.Line("  " + Out.YellowText(diagnostic.Code + ": ") + diagnostic.Message);
            PrintFrameworks(record);
            Out.Line();
            return 0;
        }

        Out.Line("  " + Out.DimText("REQUIREMENT".PadRight(16) + "VERSION".PadRight(18) + "SOURCE".PadRight(38) + "STATUS"));
        foreach (var tool in project.Resolution.Tools)
        {
            var status = tool.Toolchain is not null
                ? Out.GreenText("✔ available " + tool.Toolchain.Version +
                             (tool.Toolchain.Manager is null ? "" : " (" + tool.Toolchain.Manager + ")")) +
                  (tool.Detail is null ? "" : Out.DimText("  · " + tool.Detail))
                : tool.Status switch
                {
                    ResolutionStatus.Unknown => Out.YellowText("? " + (tool.Detail ?? "unknown")),
                    ResolutionStatus.Missing => Out.RedText("✘ missing"),
                    ResolutionStatus.UnsatisfiedRange => Out.RedText("✘ " + (tool.Nearest is null ? "no match" : "nearest " + tool.Nearest.Version)),
                    _ => Out.DimText(tool.Status.ToString().ToLowerInvariant())
                };

            Out.Line("  " + ToolKinds.Display(tool.Tool).PadRight(16) +
                     Truncate(tool.ConstraintDisplay, 16).PadRight(18) +
                     Truncate(tool.Requirement?.Provenance.Describe() ?? "", 36).PadRight(38) +
                     status);
        }

        PrintFrameworks(record);

        if (args.Has("explain"))
        {
            Out.Line();
            Out.Line("  " + Out.DimText("explanation"));
            foreach (var tool in project.Resolution.Tools)
            {
                var requirement = tool.Requirement;
                if (requirement is null) continue;

                Out.Line("    " + ToolKinds.Display(tool.Tool) + " " + tool.ConstraintDisplay +
                         " ← " + requirement.Strength.ToString().ToLowerInvariant() + " " +
                         requirement.Provenance.Describe());

                if (requirement.Provenance.Note is { } note)
                    Out.Line("        " + Out.DimText(note));

                foreach (var superseded in tool.Superseded)
                {
                    Out.Line("        " + Out.DimText("superseded: " + superseded.Display + " from " +
                                                   superseded.Provenance.Describe()));
                }

                if (tool.Diagnostics.Count > 0)
                {
                    foreach (var diagnostic in tool.Diagnostics)
                        Out.Line("        " + Out.YellowText("⚠ " + diagnostic.Message));
                }
            }
        }

        foreach (var diagnostic in record.Diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Info) continue;
            Out.Line("  " + Out.YellowText("⚠ ") + diagnostic.Message +
                     (diagnostic.FilePath is null ? "" : Out.DimText("  (" + diagnostic.FilePath +
                         (diagnostic.Line is > 0 ? ":" + diagnostic.Line : "") + ")")));
        }

        Out.Line();
        return project.HasProblems ? 1 : 0;
    }

    // ---------------------------------------------------------------- frameworks

    public static int Frameworks(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();
        var groups = snapshot.Projects
            .Where(p => p.State == ProjectState.Active && !p.Stale)
            .SelectMany(p => p.Frameworks.Select(f => (Project: p, Framework: f)))
            .GroupBy(x => x.Framework.Id)
            .Select(g => (Id: g.Key, First: g.First().Framework, Projects: g.Select(x => x.Project.DisplayName).Distinct().Count(),
                Versions: g.Select(x => x.Framework.Version ?? "undeclared").Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList()))
            .OrderByDescending(g => g.Projects).ThenBy(g => g.First.Name, StringComparer.Ordinal)
            .ToList();

        if (args.Json)
        {
            JsonOut.Write(groups.Select(g => new
            {
                id = g.Id,
                name = g.First.Name,
                ecosystem = ToolKinds.DisplayEcosystem(g.First.Ecosystem),
                projects = g.Projects,
                versions = g.Versions
            }));
            return 0;
        }

        if (groups.Count == 0)
        {
            Out.Line("  " + Out.DimText("No frameworks were found in the indexed projects. Rescan after adding projects, or see ECOSYSTEMS.md for what is recognised."));
            return 0;
        }

        var table = new Table("FRAMEWORK", "ECOSYSTEM", "PROJECTS", "DECLARED VERSIONS");
        foreach (var group in groups)
            table.Add(Out.BoldText(group.First.Name), ToolKinds.DisplayEcosystem(group.First.Ecosystem), group.Projects.ToString(),
                Truncate(string.Join(", ", group.Versions.Take(4)) + (group.Versions.Count > 4 ? ", …" : ""), 60));
        table.Write();
        Out.Line();
        Out.Line(Out.DimText("Frameworks are declared by projects, not installed. For installed tools use `devtools toolchains`."));
        return 0;
    }

    private static IEnumerable<object> FrameworkJson(ProjectRecord project) => project.Frameworks.Select(f => new
    {
        id = f.Id,
        name = f.Name,
        ecosystem = ToolKinds.DisplayEcosystem(f.Ecosystem),
        version = f.Version,
        from = f.Provenance.Describe()
    });

    /// <summary>Frameworks are what the project is built with, not what is installed: no status, no exit code.</summary>
    private static void PrintFrameworks(ProjectRecord record)
    {
        if (record.Frameworks.Count == 0) return;
        Out.Line();
        Out.Line("  " + Out.DimText("FRAMEWORK".PadRight(20) + "DECLARED".PadRight(18) + "SOURCE"));
        foreach (var framework in record.Frameworks)
            Out.Line("  " + framework.Name.PadRight(20) + Truncate(framework.Version ?? "—", 16).PadRight(18) +
                     Out.DimText(Truncate(framework.Provenance.Describe(), 44)));
        Out.Line("  " + Out.DimText("Frameworks are declared by the project. They are not installed or managed by devtools."));
    }

    // ---------------------------------------------------------------- doctor

    public static int Doctor(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);

        if (args.Positional.Count > 0)
        {
            var exit = Show(new ArgsBuilder(args).Positional(args.Positional[0]).Build());
            return exit;
        }

        if (args.Json)
        {
            JsonOut.Write(new
            {
                stats = view.Stats,
                missing = view.Stats.Missing.Select(m => new
                {
                    tool = ToolKinds.Display(m.Tool),
                    required = m.Constraint,
                    projects = m.Projects
                }),
                conflicts = view.Conflicts.Select(c => new { c.Tool, c.VersionA, c.VersionB, c.ProjectA, c.ProjectB }),
                problems = view.Projects.Where(p => p.HasProblems).Select(p => new
                {
                    name = p.Project.DisplayName,
                    path = p.Project.Path,
                    problems = p.Resolution.Tools.Where(t => t.IsProblem)
                        .Select(t => new { tool = ToolKinds.Display(t.Tool), required = t.ConstraintDisplay, status = t.Status })
                })
            });
            return view.Stats.ProjectsWithProblems > 0 ? 1 : 0;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("machine health"));
        Out.Line("  " + Out.DimText("projects") + "    " + view.Stats.ActiveProjects + " active" +
                 (view.Stats.SuppressedProjects > 0 ? Out.DimText(", " + view.Stats.SuppressedProjects + " suppressed") : ""));
        Out.Line("  " + Out.DimText("toolchains") + "  " + view.Stats.ToolchainsInstalled + " installed, " +
                 view.Stats.UnusedToolchains + " unused");
        Out.Line("  " + Out.DimText("health") + "      " +
                 (view.Stats.ProjectsWithProblems == 0
                     ? Out.GreenText("all requirements satisfied")
                     : Out.RedText(view.Stats.ProjectsWithProblems + " of " + view.Stats.ActiveProjects + " projects have problems")));

        if (view.Stats.Missing.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("missing toolchains"));
            foreach (var missing in view.Stats.Missing)
            {
                Out.Line("    " + Out.RedText("✘") + " " + ToolKinds.Display(missing.Tool).PadRight(8) +
                         missing.Constraint.PadRight(18) + Out.DimText(string.Join(", ", missing.Projects.Take(5)) +
                             (missing.Projects.Count > 5 ? $" +{missing.Projects.Count - 5}" : "")));
            }

            Out.Line();
            Out.Line("  " + Out.DimText("fix") + "  devtools install            " + Out.DimText("# dry run"));
            Out.Line("       devtools install --apply --yes --plan <plan-token>");
        }

        if (view.Conflicts.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("conflicting pins"));
            foreach (var conflict in view.Conflicts.Take(10))
                Out.Line("    " + Out.YellowText("⚠") + " " + conflict.Describe());
        }

        var unknown = view.Projects
            .SelectMany(p => p.Resolution.Tools.Select(t => (Project: p, Tool: t)))
            .Where(x => x.Tool.Status == ResolutionStatus.Unknown)
            .Take(5)
            .ToList();

        if (unknown.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("unreadable declarations"));
            foreach (var (project, tool) in unknown)
            {
                Out.Line("    " + Out.YellowText("?") + " " + project.Project.DisplayName.PadRight(24) +
                         ToolKinds.Display(tool.Tool).PadRight(8) + Out.DimText(tool.Detail ?? ""));
            }
        }

        Out.Line();
        return view.Stats.ProjectsWithProblems > 0 ? 1 : 0;
    }

    // ---------------------------------------------------------------- toolchains

    public static int Toolchains(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var usedPaths = view.Projects
            .SelectMany(p => p.Resolution.Tools)
            .Where(t => t.Toolchain is not null)
            .Select(t => t.Toolchain!.Path)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        IEnumerable<Toolchain> toolchains = snapshot.Toolchains;

        if (args.Value("tool") is { } toolText && ToolKinds.TryParse(toolText, out var tool))
            toolchains = toolchains.Where(t => t.Tool == tool);

        if (args.Has("unused"))
            toolchains = toolchains.Where(t => !usedPaths.Contains(t.Path) && !t.IsGlobalDefault);

        var list = toolchains.ToList();

        if (args.Json)
        {
            JsonOut.Write(list.Select(t => new
            {
                tool = ToolKinds.Display(t.Tool),
                t.Version,
                t.Manager,
                t.Path,
                globalDefault = t.IsGlobalDefault,
                health = t.Health,
                t.Stale,
                t.HealthDetail,
                t.VerifiedAt,
                usedBy = view.Projects.Count(p => p.Resolution.Tools.Any(x =>
                    string.Equals(x.Toolchain?.Path, t.Path, StringComparison.OrdinalIgnoreCase))),
                disk = t.DiskBytes
            }));
            return 0;
        }

        var table = new Table("TOOL", "VERSION", "MANAGER", "USED BY", "DISK", "HEALTH", "PATH");

        Out.Line("  " + Out.DimText("environment") + "  " + snapshot.EnvironmentName);

        foreach (var toolchain in list)
        {
            var usedBy = view.Projects.Count(p => p.Resolution.Tools.Any(x =>
                string.Equals(x.Toolchain?.Path, toolchain.Path, StringComparison.OrdinalIgnoreCase)));

            table.Add(
                ToolKinds.Display(toolchain.Tool).PadRight(8),
                (toolchain.Version + (toolchain.IsGlobalDefault ? Out.GreenText("*") : "")).PadRight(14),
                (toolchain.Manager ?? "—").PadRight(12),
                (usedBy == 0 ? Out.DimText("unused") : usedBy + " project" + (usedBy == 1 ? "" : "s")).PadRight(10),
                HumanBytes.Format(toolchain.DiskBytes).PadRight(8),
                toolchain.Stale ? Out.YellowText("stale") : toolchain.Health == ToolchainHealth.Ok ? Out.GreenText("ok") : Out.YellowText(toolchain.Health.ToString().ToLowerInvariant()),
                Out.DimText(Format.Path(toolchain.Path, 48)));
        }

        table.Write();
        Out.Line();
        Out.Line(Out.DimText($"{list.Count} toolchain{(list.Count == 1 ? "" : "s")}  ·  * = machine default"));
        return 0;
    }

    // ---------------------------------------------------------------- audit

    /// <summary>What changed between the two most recent scans. Reads the local database only.</summary>
    public static int Changes(Args args)
    {
        var store = new SqliteStore(PlatformPaths.ApplicationData, createDirectory: false);
        var changes = store.Changes();
        if (changes is null)
        {
            Out.Line("No scan has been stored yet. Run `devtools scan` first.");
            return 0;
        }

        if (args.Json)
        {
            JsonOut.Write(new
            {
                currentScanAt = changes.CurrentScanAt,
                previousScanAt = changes.PreviousScanAt,
                added = changes.Added,
                removed = changes.Removed,
                moved = changes.Moved,
                changed = changes.Changed
            });
            return 0;
        }

        if (changes.PreviousScanAt is null)
        {
            Out.Line("Only one scan is stored, so there is nothing to compare yet.");
            return 0;
        }

        Out.Line($"Changes from {changes.PreviousScanAt.Value.ToLocalTime():yyyy-MM-dd HH:mm} to {changes.CurrentScanAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (changes.Added.Count + changes.Removed.Count + changes.Moved.Count + changes.Changed.Count == 0)
        {
            Out.Line(Out.DimText("  no projects were added, removed, moved or changed"));
            return 0;
        }

        foreach (var project in changes.Added) Out.Line("  " + Out.GreenText("added    ") + project.Name + "  " + Format.Path(project.Path));
        foreach (var project in changes.Removed) Out.Line("  " + Out.RedText("removed  ") + project.Name + "  " + Format.Path(project.Path));
        foreach (var move in changes.Moved) Out.Line("  " + Out.CyanText("moved    ") + move.Name + "  " + Format.Path(move.FromPath) + " -> " + Format.Path(move.ToPath));
        foreach (var project in changes.Changed) Out.Line("  " + Out.YellowText("changed  ") + project.Name + "  " + Format.Path(project.Path));
        return 0;
    }

    /// <summary>
    /// Vulnerability lookup for one project's locked dependencies. Running it is the consent: it sends each package's
    /// ecosystem, name and version to api.osv.dev and nothing else. Exit code 0 unless --strict and something was found
    /// (or the lookup could not complete, since that is not the same as clean).
    /// </summary>
    public static int Audit(Args args)
    {
        if (args.Positional.Count != 1) return Usage("devtools audit <project-path> [--json] [--strict]");

        var directory = Path.GetFullPath(args.Positional[0]);
        if (!Directory.Exists(directory)) { Console.Error.WriteLine("No such directory: " + directory); return 1; }

        var read = DependencyReader.Read(directory);
        foreach (var error in read.Errors) Console.Error.WriteLine(Out.RedText("audit: ") + error);
        if (read.Dependencies.Count == 0)
        {
            Console.Error.WriteLine("No supported lockfile (package-lock.json, pnpm-lock.yaml, yarn.lock, Cargo.lock, uv.lock, poetry.lock, Pipfile.lock, Gemfile.lock, composer.lock or packages.lock.json) with resolved packages in " + directory +
                ". Only locked versions are checked, because a manifest range does not say what is installed.");
            return read.Errors.Count > 0 ? 2 : 1;
        }

        if (!args.Json)
            Out.Line(Out.DimText($"  sending {read.Dependencies.Count} package names and versions from {string.Join(", ", read.Files)} to api.osv.dev"));

        var result = new OsvClient().Audit(read.Dependencies);
        foreach (var error in result.Errors) Console.Error.WriteLine(Out.RedText("audit: ") + error);

        if (args.Json)
        {
            JsonOut.Write(new
            {
                files = read.Files,
                packagesChecked = result.Checked,
                complete = result.Complete,
                vulnerable = result.Vulnerable.Select(f => new
                {
                    f.Dependency.Ecosystem,
                    f.Dependency.Name,
                    f.Dependency.Version,
                    vulnerabilities = f.Vulnerabilities.Select(v => new { v.Id, v.Summary, v.Severity })
                })
            });
        }
        else
        {
            foreach (var finding in result.Vulnerable.OrderBy(f => f.Dependency.Name, StringComparer.Ordinal))
            {
                Out.Line("  " + Out.BoldText(finding.Dependency.Name) + " " + finding.Dependency.Version + Out.DimText("  (" + finding.Dependency.Ecosystem + ")"));
                foreach (var vulnerability in finding.Vulnerabilities)
                {
                    var severity = vulnerability.Severity is null ? Out.DimText("unrated") : vulnerability.Severity.ToUpperInvariant() is "HIGH" or "CRITICAL" ? Out.RedText(vulnerability.Severity) : Out.YellowText(vulnerability.Severity);
                    Out.Line($"    {vulnerability.Id}  {severity}  {vulnerability.Summary ?? Out.DimText("no summary available")}");
                }
            }

            Out.Line();
            Out.Line(Out.DimText($"{result.Checked} packages checked  ·  {result.Vulnerable.Count} with known vulnerabilities" +
                                 (result.Complete ? "" : "  ·  INCOMPLETE: the errors above mean this is not a clean result")));
        }

        return args.Has("strict") && (!result.Complete || result.Vulnerable.Count > 0) ? 1 : 0;
    }

    // ---------------------------------------------------------------- end of life

    /// <summary>
    /// End-of-life status for installed toolchains. Reading uses only the local cache; --refresh is the one
    /// explicit action that contacts endoflife.date. Informational: it never changes exit codes or project status.
    /// </summary>
    public static int Eol(Args args)
    {
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var service = new EndOfLifeService(store.Root);
        if (args.Has("refresh"))
        {
            var tools = snapshot.Toolchains.Select(t => t.Tool).Distinct().ToList();
            if (!args.Json) Out.Line(Out.DimText("  contacting endoflife.date for " + tools.Select(EndOfLifeProducts.For).OfType<string>().Distinct().Count() + " products"));
            var refresh = service.Refresh(tools, DateTimeOffset.UtcNow, force: true);
            foreach (var error in refresh.Errors) Console.Error.WriteLine(Out.RedText("eol: ") + error);
            if (!args.Json) Out.Line(Out.DimText($"  fetched {refresh.Fetched}, failed {refresh.Errors.Count}"));
        }

        var data = service.Load();
        if (data.Count == 0)
        {
            Console.Error.WriteLine("No end-of-life data is cached. Run `devtools eol --refresh` (this contacts endoflife.date).");
            return 1;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var covered = snapshot.Toolchains.Where(t => EndOfLifeProducts.For(t.Tool) is not null).ToList();
        // An installation whose version is not known cannot be matched to a release line; say so once instead of listing it.
        var unverified = covered.Count(t => string.Equals(t.Version, "unknown", StringComparison.OrdinalIgnoreCase));
        var rows = covered
            .Where(t => !string.Equals(t.Version, "unknown", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => (int)t.Tool).ThenByDescending(t => t.Parsed)
            .Select(t => (Toolchain: t, Result: EndOfLifeAssessor.Assess(data, t, today)))
            .ToList();

        if (args.Json)
        {
            JsonOut.Write(rows.Select(row => new
            {
                tool = ToolKinds.Display(row.Toolchain.Tool),
                row.Toolchain.Version,
                row.Toolchain.Path,
                state = row.Result.State.ToString().ToLowerInvariant(),
                cycle = row.Result.Cycle,
                endDate = row.Result.EndDate?.ToString("yyyy-MM-dd"),
                releaseNotesUrl = row.Result.ReleaseNotesUrl
            }));
            return 0;
        }

        var table = new Table("TOOL", "VERSION", "STATE", "DETAIL");
        foreach (var (toolchain, result) in rows)
        {
            var state = result.State switch
            {
                EolState.Ended => Out.RedText("end of life"),
                EolState.EndingSoon => Out.YellowText("ending soon"),
                EolState.Supported => Out.GreenText("supported"),
                _ => Out.DimText("unknown")
            };
            table.Add(ToolKinds.Display(toolchain.Tool).PadRight(8), toolchain.Version.PadRight(14), state, Out.DimText(result.DescribeWithReleaseNotes()));
        }

        table.Write();
        Out.Line();
        Out.Line(Out.DimText($"{rows.Count} toolchain{(rows.Count == 1 ? "" : "s")}  ·  data from endoflife.date, cached locally" +
                             (unverified > 0 ? $"  ·  {unverified} with an unknown version not listed (verify them with `devtools verify-toolchain`)" : "")));
        return 0;
    }

    // ---------------------------------------------------------------- outdated

    /// <summary>
    /// Which installed toolchains have a newer release, from the same endoflife.date cache `eol` uses.
    /// Reading uses only the local cache; --refresh is the one thing that contacts the network.
    /// </summary>
    /// <summary>Active projects that use a toolchain which is outdated or whose release line has ended.</summary>
    /// <summary>Patch status of the installed .NET SDKs, from <c>dotnet sdk check</c>. endoflife.date lists runtimes, not SDKs.</summary>
    private static int OutdatedSdks(Args args)
    {
        var dotnet = PathSolver.Which("dotnet");
        if (dotnet is null)
        {
            Console.Error.WriteLine("dotnet was not found on this process's PATH.");
            return 1;
        }

        var (entries, error) = DotNetSdkCheck.Run(ProcessRunner.Shared, dotnet);
        if (entries is null)
        {
            Console.Error.WriteLine("dotnet sdk check failed: " + error);
            return 1;
        }

        if (args.Json)
        {
            JsonOut.Write(entries.Select(entry => new
            {
                version = entry.Version,
                status = entry.Status,
                latestPatch = entry.LatestPatch,
                releaseNotesUrl = ReleaseNotes.For(ToolKind.DotNetSdk)
            }));
            return 0;
        }

        var table = new Table("VERSION", "STATUS");
        foreach (var entry in entries)
        {
            var status = entry.PatchAvailable ? Out.YellowText(entry.Status)
                : entry.Status == "Up to date." ? Out.GreenText(entry.Status)
                : Out.RedText(entry.Status);
            table.Add(entry.Version.PadRight(14), status);
        }

        table.Write();
        var patches = entries.Count(entry => entry.PatchAvailable);
        Out.Line();
        Out.Line(Out.DimText($"{patches} of {entries.Count} SDK{(entries.Count == 1 ? "" : "s")} have a newer patch  ·  from `dotnet sdk check`"));
        if (ReleaseNotes.For(ToolKind.DotNetSdk) is { } sdkNotes) Out.Line(Out.DimText("  release notes  " + sdkNotes));
        return 0;
    }

    private static int OutdatedByProject(IndexSnapshot snapshot, IReadOnlyDictionary<DevTools.Core.Model.ToolKind, IReadOnlyList<DevTools.Providers.EolCycle>> data, Args args)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = MachineView.Build(snapshot).Projects
            .Where(view => view.Project.State == ProjectState.Active)
            .SelectMany(view => view.Resolution.Tools
                .Where(tool => tool.Toolchain is not null && OutdatedSummary.NeedsAttention(tool.Toolchain, data, today))
                .Select(tool => (Project: view.Project, Toolchain: tool.Toolchain!)))
            .OrderBy(row => row.Project.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => (int)row.Toolchain.Tool)
            .ToList();

        if (args.Json)
        {
            JsonOut.Write(rows.Select(row =>
            {
                var freshness = FreshnessAssessor.Assess(data, row.Toolchain);
                return new
                {
                    project = row.Project.DisplayName,
                    path = row.Project.Path,
                    tool = ToolKinds.Display(row.Toolchain.Tool),
                    row.Toolchain.Version,
                    freshness = freshness.Describe(),
                    endOfLife = EndOfLifeAssessor.Assess(data, row.Toolchain, today).Describe(),
                    releaseNotesUrl = freshness.ReleaseNotesUrl
                };
            }));
            return 0;
        }

        if (rows.Count == 0)
        {
            Out.Line("No active project uses an outdated or end-of-life toolchain.");
            return 0;
        }

        var table = new Table("PROJECT", "TOOL", "VERSION", "DETAIL");
        foreach (var (project, toolchain) in rows)
        {
            var freshness = FreshnessAssessor.Assess(data, toolchain);
            var eol = EndOfLifeAssessor.Assess(data, toolchain, today);
            var detail = string.Join("; ", new[] { freshness.State == FreshnessState.Outdated ? freshness.DescribeWithReleaseNotes() : null,
                eol.State == EolState.Ended ? eol.DescribeWithReleaseNotes() : null }.OfType<string>());
            table.Add(project.DisplayName.PadRight(20), ToolKinds.Display(toolchain.Tool).PadRight(8), toolchain.Version.PadRight(14), Out.DimText(detail));
        }

        table.Write();
        Out.Line();
        Out.Line(Out.DimText($"{rows.Count} project use{(rows.Count == 1 ? "s" : "")} an outdated or end-of-life toolchain  ·  data from endoflife.date, cached locally"));
        return 0;
    }

    public static int Outdated(Args args)
    {
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var service = new EndOfLifeService(store.Root);
        if (args.Has("refresh"))
        {
            var tools = snapshot.Toolchains.Select(t => t.Tool).Distinct().ToList();
            if (!args.Json) Out.Line(Out.DimText("  contacting endoflife.date for " + tools.Select(EndOfLifeProducts.For).OfType<string>().Distinct().Count() + " products"));
            var refresh = service.Refresh(tools, DateTimeOffset.UtcNow, force: true);
            foreach (var error in refresh.Errors) Console.Error.WriteLine(Out.RedText("releases: ") + error);
            if (!args.Json) Out.Line(Out.DimText($"  fetched {refresh.Fetched}, failed {refresh.Errors.Count}"));
        }

        if (args.Has("sdk")) return OutdatedSdks(args);

        var data = service.Load();
        if (data.Count == 0)
        {
            Console.Error.WriteLine("No release data is cached. Run `devtools outdated --refresh` (this contacts endoflife.date).");
            return 1;
        }

        if (args.Has("projects")) return OutdatedByProject(snapshot, data, args);

        var rows = snapshot.Toolchains
            .Where(t => t.Health == ToolchainHealth.Ok && !t.Stale && FreshnessAssessor.CanCompare(t.Tool)
                        && !string.Equals(t.Version, "unknown", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => (int)t.Tool).ThenByDescending(t => t.Parsed)
            .Select(t => (Toolchain: t, Result: FreshnessAssessor.Assess(data, t)))
            .ToList();
        var skipped = snapshot.Toolchains.Count(t => !FreshnessAssessor.CanCompare(t.Tool));

        if (args.Json)
        {
            JsonOut.Write(rows.Select(row => new
            {
                tool = ToolKinds.Display(row.Toolchain.Tool),
                row.Toolchain.Version,
                row.Toolchain.Path,
                state = row.Result.State.ToString().ToLowerInvariant(),
                line = row.Result.Line,
                latestInLine = row.Result.LatestInLine,
                newestLine = row.Result.NewestLine,
                releaseNotesUrl = row.Result.ReleaseNotesUrl
            }));
            return 0;
        }

        var table = new Table("TOOL", "VERSION", "STATE", "DETAIL");
        foreach (var (toolchain, result) in rows)
        {
            var state = result.State switch
            {
                FreshnessState.Outdated => Out.YellowText("outdated"),
                FreshnessState.UpToDate => Out.GreenText("current"),
                _ => Out.DimText("unknown")
            };
            table.Add(ToolKinds.Display(toolchain.Tool).PadRight(8), toolchain.Version.PadRight(14), state, Out.DimText(result.DescribeWithReleaseNotes()));
        }

        table.Write();
        var outdated = rows.Count(row => row.Result.State == FreshnessState.Outdated);
        Out.Line();
        Out.Line(Out.DimText($"{outdated} outdated of {rows.Count}  ·  data from endoflife.date, cached locally" +
                             (skipped > 0 ? $"  ·  {skipped} JDK and .NET SDK installs not compared (vendor and runtime numbering differ)" : "")));
        if (outdated > 0) Out.Line(Out.DimText("  next  devtools update --outdated-only"));
        return 0;
    }

    // ---------------------------------------------------------------- env

    public static int ProbeEffective(Args args)
    {
        if (args.Positional.Count != 2 || !ToolKinds.TryParse(args.Positional[1], out var tool))
            return Usage("devtools probe-effective <project-path> <tool> [--yes]");
        var command = EffectiveToolchainProbe.Command(tool);
        if (command is null) return Usage("This tool does not support effective-version probing.");
        var store = Store();
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return Usage("Another operation is using this index.");
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();
        var path = Path.GetFullPath(PlatformPaths.Expand(args.Positional[0]));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var project = snapshot.Projects.FirstOrDefault(p => !p.Stale && p.State == ProjectState.Active &&
            string.Equals(Path.TrimEndingDirectorySeparator(p.Path), Path.TrimEndingDirectorySeparator(path), comparison));
        if (project is null) return Usage("No current indexed project at that path.");
        var executable = PathSolver.Which(command.Value.Command);
        if (executable is null) return Usage("The executable was not found on this process's PATH.");
        Out.Line("  " + executable + " " + command.Value.Argument + "  in " + project.Path);
        Out.Line("  Uses the DevTools process environment; interactive shell initialization is not run.");
        if (!args.Has("yes")) { Out.Line("  Dry run. Repeat with --yes to run the version probe."); return 0; }
        if (!store.AppendAudit(new AuditEntry { Action = "probe-effective", Target = project.Path,
                Detail = executable, Outcome = "started" }))
            return Usage("Audit log unavailable; the executable was not started.");
        var (version, error) = EffectiveToolchainProbe.Run(tool, executable, project.Path);
        if (!store.AppendAudit(new AuditEntry { Action = "probe-effective", Target = project.Path,
                Detail = error ?? version, Outcome = version is null ? "failed" : "ok" }))
            return Usage("The probe ran, but its result could not be recorded.");
        if (version is null) { Out.Line(Out.RedText("Probe failed: ") + error); return 1; }
        var requirements = project.Requirements.Where(r => r.Tool == tool).ToList();
        if (requirements.Count == 0) { Out.Line($"  effective {ToolKinds.Display(tool)}: {version}; no declaration found"); return 0; }
        var effective = new Toolchain { Tool = tool, Version = version, Path = executable, Health = ToolchainHealth.Ok };
        var result = new ResolutionEngine([effective]).ResolveTool(tool, requirements);
        Out.Line($"  process-selected: {version}  ·  declared: {result.ConstraintDisplay}  ·  {result.Status}");
        return result.IsProblem ? 1 : 0;
    }

    public static int VerifyToolchain(Args args)
    {
        if (args.Positional.Count != 1) return Usage("devtools verify-toolchain <installation-path> [--yes]");
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();
        var path = Path.GetFullPath(PlatformPaths.Expand(args.Positional[0]));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var index = snapshot.Toolchains.FindIndex(t => t.Health == ToolchainHealth.Unverified &&
            string.Equals(Path.TrimEndingDirectorySeparator(t.Path), Path.TrimEndingDirectorySeparator(path), comparison));
        if (index < 0) return Usage("No unverified toolchain at that path.");
        var candidate = snapshot.Toolchains[index];
        var executable = ManualToolchainDiscovery.FindExecutable(candidate.Tool, candidate.Path);
        Out.Line("  " + (executable ?? "executable not found") + "  (version probe)");
        if (!args.Has("yes")) { Out.Line("  Dry run. Repeat with --yes to execute this file."); return 0; }
        var result = ToolchainVerification.Run(store, path);
        Out.Line(result.Succeeded ? Out.GreenText(result.Message) : Out.RedText(result.Message));
        return result.Succeeded ? 0 : 1;
    }

    public static int Ignore(Args args, bool ignored)
    {
        if (args.Positional.Count != 1) return Usage(ignored ? "devtools ignore <project-path>" : "devtools unignore <project-path>");
        var result = ProjectIgnore.Set(Store(), args.Positional[0], ignored);
        Out.Line(result.Succeeded ? Out.GreenText(result.Message) : Out.RedText(result.Message));
        return result.Succeeded ? 0 : 1;
    }

    public static int Tag(Args args)
    {
        const string usage = "devtools tag <project-path> --add <tag> | --remove <tag>";
        if (args.Positional.Count != 1) return Usage(usage);
        var add = args.Value("add");
        var remove = args.Value("remove");
        if ((add is null) == (remove is null)) return Usage(usage);
        var result = add is not null
            ? ProjectAnnotations.AddTag(Store(), args.Positional[0], add)
            : ProjectAnnotations.RemoveTag(Store(), args.Positional[0], remove!);
        Out.Line(result.Succeeded ? Out.GreenText(result.Message) : Out.RedText(result.Message));
        return result.Succeeded ? 0 : 1;
    }

    public static int Note(Args args)
    {
        const string usage = "devtools note <project-path> --set <text> | --clear";
        if (args.Positional.Count != 1) return Usage(usage);
        var clear = args.Has("clear");
        var text = args.Value("set");
        if (clear == (text is not null)) return Usage(usage);
        var result = ProjectAnnotations.SetNote(Store(), args.Positional[0], clear ? null : text);
        Out.Line(result.Succeeded ? Out.GreenText(result.Message) : Out.RedText(result.Message));
        return result.Succeeded ? 0 : 1;
    }

    public static int Override(Args args)
    {
        const string usage = "devtools override <project-path> --tool <tool> --version <version> | --clear";
        if (args.Positional.Count != 1) return Usage(usage);
        var toolText = args.Value("tool");
        if (toolText is null) return Usage(usage);
        if (!ToolKinds.TryParse(toolText, out var tool)) return Usage("Unknown tool '" + toolText + "'. " + usage);
        var clear = args.Has("clear");
        var version = args.Value("version");
        if (clear == (version is not null)) return Usage(usage);
        var result = clear
            ? ProjectAnnotations.ClearOverride(Store(), args.Positional[0], tool)
            : ProjectAnnotations.SetOverride(Store(), args.Positional[0], tool, version!);
        Out.Line(result.Succeeded ? Out.GreenText(result.Message) : Out.RedText(result.Message));
        return result.Succeeded ? 0 : 1;
    }

    public static int Env(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var target = args.Positional.Count > 0 ? args.Positional[0] : Environment.CurrentDirectory;

        var project = FindProject(view, target);
        if (project is null)
        {
            Console.Error.WriteLine($"no project at or above {target}");
            return 1;
        }

        var engine = new ResolutionEngine(snapshot.Toolchains);
        var patch = EnvComposer.Compose(project, engine);
        var shell = args.Value("shell") ?? (OperatingSystem.IsWindows() ? "pwsh" : "bash");

        if (args.Json)
        {
            JsonOut.Write(new
            {
                project = project.Project.DisplayName,
                path = project.Project.Path,
                set = patch.Set,
                pathPrepend = patch.PathPrepend,
                notes = patch.Notes
            });
            return 0;
        }

        Console.WriteLine(patch.Render(shell));
        return 0;
    }

    public static int Shell(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var target = args.Positional.Count > 0 ? args.Positional[0] : Environment.CurrentDirectory;
        var project = FindProject(view, target);

        if (project is null)
        {
            Console.Error.WriteLine($"no project at or above {target}");
            return 1;
        }

        var engine = new ResolutionEngine(snapshot.Toolchains);
        var patch = EnvComposer.Compose(project, engine);

        var shell = args.Value("shell") ??
                    (OperatingSystem.IsWindows()
                        ? "pwsh"
                        : Environment.GetEnvironmentVariable("SHELL") ?? "/bin/bash");

        var startInfo = new ProcessStartInfo
        {
            FileName = shell,
            UseShellExecute = false,
            WorkingDirectory = project.Project.Path
        };

        foreach (var (key, value) in patch.Set) startInfo.Environment[key] = value;

        if (patch.PathPrepend.Count > 0)
        {
            var separator = OperatingSystem.IsWindows() ? ";" : ":";
            var current = startInfo.Environment.TryGetValue("PATH", out var existing) ? existing : "";
            startInfo.Environment["PATH"] = string.Join(separator, patch.PathPrepend) + separator + current;
        }

        Out.Line(Out.DimText("entering " + project.Project.Path + " with " +
                          (patch.Set.Count + patch.PathPrepend.Count) + " environment changes"));

        try
        {
            using var process = Process.Start(startInfo);
            process?.WaitForExit();
            return process?.ExitCode ?? 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("could not start shell: " + ex.Message);
            return 2;
        }
    }

    // ---------------------------------------------------------------- install

    public static int Install(Args args)
    {
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var plan = InstallPlanner.Build(view, args.Value("tool"), args.Value("version"));

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(plan);
            return 0;
        }

        if (plan.IsEmpty)
        {
            Out.Line(Out.GreenText("No installable missing versions in the current index. Check 'devtools doctor' for unresolved declarations."));
            return 0;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText(plan.Title));
        Out.Line("  plan " + plan.Plan);

        if (!args.Has("apply"))
        {
            var table = new Table("TOOL", "VERSION", "ACTION", "PLAN");
            foreach (var step in plan.Steps)
                table.Add(step.Tool, step.Version, (step.Manual ? "manual: " : "run: ") + step.Display, step.Plan);
            table.Write();

            Out.Line();
            Out.Line(Out.DimText("  dry run — nothing was executed."));
            Out.Line(Out.DimText("  Repeat with the same filters and add --apply --yes --plan " + plan.Plan));
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to install without --yes."));
            Out.Line(Out.DimText("Confirm you want these commands run on this machine, then repeat with --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Plan, StringComparison.OrdinalIgnoreCase))
            return Usage("The installation plan is missing or has changed. Review it again and provide --plan TOKEN.");
        var result = InstallExecution.Apply(store, args.Value("tool"), args.Value("version"), plan.Plan);
        if (args.Json)
        {
            JsonOut.Write(result);
            return result.Succeeded ? 0 : 1;
        }
        foreach (var item in result.Items) Out.Line($"  {item.Tool} {item.Version}  ·  {item.Outcome}  ·  {item.Message}");
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        return result.Succeeded ? 0 : 1;
    }

    // ---------------------------------------------------------------- update

    public static int Update(Args args)
    {
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var tool = args.Value("tool");
        var service = new EndOfLifeService(store.Root);
        if (args.Has("refresh"))
        {
            var refresh = service.Refresh(snapshot.Toolchains.Select(t => t.Tool).Distinct().ToList(), DateTimeOffset.UtcNow, force: true);
            foreach (var error in refresh.Errors) Console.Error.WriteLine(Out.RedText("releases: ") + error);
        }

        var releases = service.Load();
        var outdatedOnly = args.Has("outdated-only");
        if (outdatedOnly && releases.Count == 0)
        {
            Console.Error.WriteLine("No release data is cached. Run `devtools update --outdated-only --refresh` (this contacts endoflife.date).");
            return 1;
        }

        var plan = UpdatePlanner.Build(MachineView.Build(snapshot), tool, releases, outdatedOnly);

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(plan);
            return 0;
        }

        if (plan.IsEmpty)
        {
            Out.Line(Out.GreenText("No installed toolchain has a documented update route. See docs/UPDATING.md."));
            return 0;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText(plan.Title));
        Out.Line("  plan " + plan.Plan);

        if (!args.Has("apply"))
        {
            var table = new Table("TOOL", "TARGET", "NEWER", "ACTION", "PLAN");
            foreach (var step in plan.Steps)
                table.Add(step.Tool, step.Version,
                    step.Outdated switch { true => Out.YellowText(step.Available ?? "newer"), false => Out.GreenText("current"), _ => Out.DimText("unchecked") },
                    (step.Manual ? "manual: " : "run: ") + step.Display, step.Plan);
            table.Write();

            Out.Line();
            Out.Line(Out.DimText("  dry run — nothing was executed."));
            Out.Line(Out.DimText("  Repeat with the same filters and add --apply --yes --plan " + plan.Plan));
            if (releases.Count == 0)
                Out.Line(Out.DimText("  NEWER is unchecked: run with --refresh to compare against release data from endoflife.date."));
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to update without --yes."));
            Out.Line(Out.DimText("Confirm you want these commands run on this machine, then repeat with --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Plan, StringComparison.OrdinalIgnoreCase))
            return Usage("The update plan is missing or has changed. Review it again and provide --plan TOKEN.");

        var result = UpdateExecution.Apply(store, tool, plan.Plan, releases: releases, outdatedOnly: outdatedOnly);
        if (args.Json)
        {
            JsonOut.Write(result);
            return result.Succeeded ? 0 : 1;
        }

        foreach (var item in result.Items) Out.Line($"  {item.Tool} {item.Version}  ·  {item.Outcome}  ·  {item.Message}");
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        Out.Line(Out.DimText("  Run devtools scan to refresh the index."));
        return result.Succeeded ? 0 : 1;
    }

    // ---------------------------------------------------------------- prune

    public static int Prune(Args args)
    {
        if (args.Has("toolchains") || args.Has("unused-toolchains"))
            return PruneToolchains(args);

        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        DateTimeOffset? olderThan = null;
        if (args.Value("older-than") is { } age)
        {
            if (!int.TryParse(age, out var days) || days < 0 || days > 100000)
                return Usage("--older-than requires a non-negative number of days");
            olderThan = DateTimeOffset.Now.AddDays(-days);
        }
        var artifactName = args.Value("artifact");
        if (artifactName is not null && !ArtifactCleanup.IsKnownName(artifactName))
            return Usage("--artifact must be node_modules, target, obj, or dist");
        var targets = ArtifactCleanup.Plan(snapshot.Projects, args.Value("project"), olderThan, args.Has("measure"), artifactName);
        var fingerprint = ArtifactCleanup.Fingerprint(targets);

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(new { plan = fingerprint, targets = targets.Select(t => new { project = t.Project.DisplayName, path = t.Directory, sizeBytes = t.SizeBytes,
                available = !ArtifactCleanup.HasUnsafePath(t.Directory), plan = ArtifactCleanup.Fingerprint([t]) }) });
            return 0;
        }

        if (args.Json && args.Has("apply"))
        {
            if (!args.Has("yes") || !string.Equals(args.Value("plan"), fingerprint, StringComparison.OrdinalIgnoreCase))
                return Usage("Review the cleanup plan and provide --yes --plan TOKEN.");
            var applied = CleanupExecution.Apply(store, args.Value("project"), olderThan, artifactName, fingerprint);
            JsonOut.Write(applied);
            return applied.Succeeded ? 0 : 1;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("reclaimable build artifacts"));
        Out.Line("  " + targets.Count + " directories across " + targets.Select(t => t.Project).Distinct().Count() + " projects");
        Out.Line("  plan " + fingerprint);
        Out.Line();

        foreach (var target in targets)
            Out.Line("    " + Out.DimText("•") + " " + target.Directory +
                     (args.Has("measure") ? "  ·  " + (target.SizeBytes is null ? "size unavailable" : HumanBytes.Format(target.SizeBytes)) : "") +
                     (ArtifactCleanup.HasUnsafePath(target.Directory) ? "  ·  unavailable: unsafe path" : "  ·  available"));
        if (!args.Has("measure")) Out.Line(Out.DimText("  Add --measure to calculate each target's logical file size."));

        Out.Line();

        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run — nothing was deleted."));
            Out.Line(Out.DimText("  To move these targets to trash, repeat this command with the same filters and add --apply --yes --plan " + fingerprint));
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to delete without --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            Out.Line(Out.RedText("The cleanup plan is missing or has changed. Review the current list and use its --plan value."));
            return 2;
        }

        var result = CleanupExecution.Apply(store, args.Value("project"), olderThan, artifactName, fingerprint);
        foreach (var item in result.Items)
            Out.Line("    " + (item.Moved ? Out.GreenText("moved to trash ") : Out.RedText("failed ")) + item.Path + "  " + item.Message);
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        Out.Line($"  moved {result.Items.Count(item => item.Moved)} of {targets.Count} directories to trash");
        return result.Succeeded ? 0 : 1;
    }

    // ---------------------------------------------------------------- clean-cache

    public static int CleanCache(Args args)
    {
        var plan = CacheCleanup.Plan(new CacheCleanupContext());

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(new
            {
                plan = plan.Token,
                caches = plan.Entries.Select(entry => new
                {
                    tool = entry.Tool,
                    label = entry.Label,
                    path = entry.Path,
                    present = entry.Present,
                    safe = entry.Safe,
                    sizeBytes = entry.SizeBytes,
                    sizeStatus = entry.SizeStatus,
                    action = entry.Action,
                    runnable = entry.Runnable,
                    manual = entry.IsManual,
                    instruction = entry.Instruction,
                    command = entry.FileName is null ? null : entry.DisplayCommand,
                    safetyError = entry.SafetyError
                })
            });
            return 0;
        }

        if (args.Json && args.Has("apply"))
        {
            if (!args.Has("yes"))
                return Usage("Refusing to clean package caches without --yes.");
            if (!string.Equals(args.Value("plan"), plan.Token, StringComparison.OrdinalIgnoreCase))
                return Usage("The cache cleanup plan is missing or has changed. Review the current list and repeat with its --plan value.");
            var applied = CacheCleanupExecution.Apply(Store(), true, plan.Token);
            JsonOut.Write(applied);
            return applied.Succeeded ? 0 : 1;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("package caches") + "  " + Out.DimText("(opt-in; never touched by devtools prune)"));
        Out.Line("  plan " + plan.Token);
        Out.Line();
        foreach (var entry in plan.Entries)
        {
            Out.Line("    " + Out.DimText("•") + " " + entry.Label + " " + Out.DimText("(" + entry.Tool + ")") + "  " + entry.Path);
            var size = entry.SizeBytes is null
                ? "size unavailable (" + entry.SizeStatus + ")"
                : HumanBytes.Format(entry.SizeBytes);
            var action = entry.Action == CacheCleanupAction.Refused
                ? "refused: " + (entry.SafetyError ?? entry.Instruction)
                : !entry.Present
                    ? "not present"
                    : entry.Action switch
                    {
                        CacheCleanupAction.Command => "run: " + entry.DisplayCommand,
                        CacheCleanupAction.Trash => "move to trash: " + entry.Path,
                        CacheCleanupAction.Manual => "manual: " + entry.Instruction,
                        _ => "refused"
                    };
            Out.Line("      " + size + "  ·  " + action);
        }
        Out.Line();

        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run — nothing was changed."));
            Out.Line(Out.DimText("  Review the list, then repeat with --apply --yes --plan " + plan.Token));
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to clean package caches without --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Token, StringComparison.OrdinalIgnoreCase))
        {
            Out.Line(Out.RedText("The cache cleanup plan is missing or has changed. Review the current list and use its --plan value."));
            return 2;
        }

        var run = CacheCleanupExecution.Apply(Store(), true, plan.Token);
        foreach (var item in run.Items)
        {
            var outcome = item.Succeeded ? Out.GreenText(item.Outcome) : Out.RedText(item.Outcome);
            Out.Line("    " + outcome + " " + item.Tool + " " + item.Path + "  " + item.Message);
        }
        if (run.Error is not null) Out.Line(Out.RedText(run.Error));
        return run.Succeeded ? 0 : 1;
    }

    // ---------------------------------------------------------------- undo

    public static int Undo(Args args)
    {
        var store = Store();
        if (args.Has("list"))
        {
            var plans = UndoPlanner.ListPlans(store);
            if (args.Json)
            {
                JsonOut.Write(plans);
                return 0;
            }

            Out.Line();
            Out.Line("  " + Out.BoldText("recent undoable plans"));
            if (plans.Count == 0)
                Out.Line("    " + Out.DimText("none"));
            foreach (var item in plans)
                Out.Line($"    {item.PlanId}  {item.Actions}  {Out.DimText(Format.Relative(item.LastAt))}  {item.Summary}");
            Out.Line();
            Out.Line(Out.DimText("  devtools undo <plan-id>    review the undo plan (dry run)"));
            Out.Line();
            return 0;
        }

        if (args.Positional.Count != 1)
            return Usage("devtools undo <plan-id> [--apply --yes --plan TOKEN] | devtools undo --list");

        var planId = args.Positional[0];
        if (args.Json && !args.Has("apply"))
        {
            var jsonPlan = UndoPlanner.Plan(store, planId);
            JsonOut.Write(jsonPlan);
            return jsonPlan.Error is null ? 0 : 2;
        }

        if (args.Json && args.Has("apply"))
        {
            var jsonResult = UndoExecution.Apply(store, planId, args.Has("yes"), args.Value("plan"));
            JsonOut.Write(jsonResult);
            return jsonResult.Succeeded ? 0 : jsonResult.Items.Count == 0 ? 2 : 1;
        }

        var plan = UndoPlanner.Plan(store, planId);
        if (plan.Error is not null)
        {
            if (args.Has("apply"))
            {
                var failed = UndoExecution.Apply(store, planId, args.Has("yes"), args.Value("plan"));
                Out.Line(Out.RedText(failed.Error ?? plan.Error));
            }
            else
            {
                Out.Line(Out.RedText(plan.Error));
            }
            return 2;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("undo ") + plan.PlanId);
        Out.Line("  plan " + plan.Token);
        Out.Line();
        foreach (var step in plan.Steps)
        {
            var outcome = step.Outcome switch
            {
                "refused" => Out.RedText("refused "),
                "skipped" => Out.DimText("skipped "),
                "manual" => Out.YellowText("manual  "),
                _ => Out.GreenText("planned ")
            };
            Out.Line($"    {outcome} {step.Action}  {step.Target}");
            Out.Line("      " + step.Command);
            if (!string.Equals(step.Message, step.Command, StringComparison.Ordinal))
                Out.Line("      " + Out.DimText(step.Message));
        }

        Out.Line();
        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run — nothing was changed."));
            Out.Line(Out.DimText("  apply it: devtools undo " + plan.PlanId + " --apply --yes --plan " + plan.Token));
            return 0;
        }

        var result = UndoExecution.Apply(store, planId, args.Has("yes"), args.Value("plan"));
        // The plan may have changed between review and apply; print the fresh token when it did.
        if (result.Items.Count == 0)
        {
            if (result.Error is not null) Out.Line(Out.RedText(result.Error));
            if (!string.Equals(result.PlanToken, plan.Token, StringComparison.OrdinalIgnoreCase) && result.PlanToken.Length > 0)
                Out.Line(Out.DimText("  current undo plan token: " + result.PlanToken));
            return 2;
        }

        foreach (var item in result.Items)
        {
            var outcome = item.Outcome switch
            {
                "ok" => Out.GreenText("ok      "),
                "skipped" => Out.DimText("skipped "),
                "manual" => Out.YellowText("manual  "),
                "refused" => Out.RedText("refused "),
                _ => Out.RedText("failed  ")
            };
            Out.Line($"    {outcome} {item.Action}  {item.Target}  {item.Message}");
        }
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        return result.Succeeded ? 0 : 1;
    }

    private static int PruneToolchains(Args args)
    {
        if (args.Has("artifact") || args.Has("older-than") || args.Has("project"))
            return Usage("--toolchains cannot be combined with --project, --artifact or --older-than");

        var forceRequested = args.Has("force");
        var projectList = args.Value("projects") ?? args.Value("force-projects");
        List<string>? forceProjects = null;
        if (!string.IsNullOrWhiteSpace(projectList) && projectList != "true")
        {
            if (!forceRequested)
                return Usage("--projects requires --force; a forced override must explicitly list every affected project.");
            forceProjects = projectList
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (forceRequested && (forceProjects is null || forceProjects.Count == 0))
            return Usage("--force requires --projects NAME[,NAME] listing every affected project.");

        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var plan = ToolchainPrunePlanner.Build(MachineView.Build(snapshot), forceProjects);

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(plan);
            return 0;
        }

        if (args.Json && args.Has("apply"))
        {
            if (!args.Has("yes"))
                return Usage("Refusing to prune toolchains without --yes.");
            if (!string.Equals(args.Value("plan"), plan.Plan, StringComparison.OrdinalIgnoreCase))
                return Usage("The toolchain prune plan is missing or has changed. Review it again and provide --plan TOKEN.");
            var applied = ToolchainPruneExecution.Apply(store, forceProjects, plan.Plan);
            JsonOut.Write(applied);
            return applied.Succeeded ? 0 : 1;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("toolchain prune"));
        if (plan.IsEmpty)
        {
            Out.Line("  " + Out.GreenText("Nothing to prune."));
        }
        else
        {
            var runnable = plan.Steps.Count(step => !step.Manual);
            var manual = plan.Steps.Count(step => step.Manual);
            Out.Line($"  {plan.Steps.Count} healthy, non-stale toolchain{(plan.Steps.Count == 1 ? "" : "s")}" +
                     $"  ·  {runnable} runnable  ·  {manual} manual");
            Out.Line("  plan " + plan.Plan);
            Out.Line();

            var table = new Table("TOOL", "VERSION", "MANAGER", "DISK", "ACTION", "PATH");
            foreach (var step in plan.Steps)
                table.Add(
                    step.Tool.PadRight(8),
                    step.Version.PadRight(14),
                    (string.IsNullOrWhiteSpace(step.Manager) ? "—" : step.Manager).PadRight(12),
                    HumanBytes.Format(step.DiskBytes).PadRight(8),
                    (step.Manual ? "manual: " : "run: ") + step.Display,
                    Out.DimText(Format.Path(step.Path, 48)));
            table.Write();

            foreach (var step in plan.Steps.Where(step => step.AffectedProjects.Count > 0))
                Out.Line("    " + Out.YellowText("forced ") + step.Tool + " " + step.Version +
                         " affects: " + string.Join(", ", step.AffectedProjects));
            if (plan.Steps.Any(step => step.DiskBytes is null))
                Out.Line(Out.DimText("  Run devtools scan --measure to record disk bytes for unmeasured toolchains."));
        }

        if (plan.Refused.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("kept by interlock"));
            var refused = new Table("TOOL", "VERSION", "MANAGER", "REASON", "AFFECTED PROJECTS", "PATH");
            foreach (var refusal in plan.Refused)
                refused.Add(
                    refusal.Tool.PadRight(8),
                    refusal.Version.PadRight(14),
                    (string.IsNullOrWhiteSpace(refusal.Manager) ? "—" : refusal.Manager).PadRight(12),
                    refusal.Reason,
                    refusal.AffectedProjects.Count == 0 ? Out.DimText("—") : string.Join(", ", refusal.AffectedProjects),
                    Out.DimText(Format.Path(refusal.Path, 48)));
            refused.Write();
            if (plan.Refused.Any(refusal => refusal.Reason == "referenced by active project"))
                Out.Line(Out.DimText("  A referenced toolchain needs --force --projects NAME[,NAME] naming every affected project."));
        }

        Out.Line();
        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run - nothing was executed."));
            if (!plan.IsEmpty)
                Out.Line(Out.DimText("  Repeat with the same filters and add --apply --yes --plan " + plan.Plan));
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to prune toolchains without --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Plan, StringComparison.OrdinalIgnoreCase))
        {
            Out.Line(Out.RedText("The toolchain prune plan is missing or has changed. Review the current plan and use its --plan value."));
            return 2;
        }

        var result = ToolchainPruneExecution.Apply(store, forceProjects, plan.Plan);
        foreach (var item in result.Items)
        {
            var outcome = item.Outcome switch
            {
                "ok" => Out.GreenText("ok      "),
                "manual" => Out.YellowText("manual  "),
                _ => Out.RedText("failed  ")
            };
            Out.Line($"    {outcome} {item.Tool} {item.Version} ({item.Manager})  {item.Message}");
        }
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        if (result.Succeeded && result.Items.Count > 0)
            Out.Line(Out.DimText(result.Items.Any(item => item.Outcome == "manual")
                ? "  Run devtools scan to refresh the index after any manual steps are completed."
                : "  Run devtools scan to refresh the index."));
        return result.Succeeded ? 0 : 1;
    }


    // ---------------------------------------------------------------- disk

    public static int Disk(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);

        if (args.Json)
        {
            JsonOut.Write(new
            {
                projects = snapshot.Projects
                    .Where(p => p.SizeBytes is not null)
                    .OrderByDescending(p => p.SizeBytes)
                    .Select(p => new { name = p.DisplayName, path = p.Path, total = p.SizeBytes, artifacts = p.ArtifactBytes }),
                toolchains = snapshot.Toolchains
                    .Where(t => t.DiskBytes is not null)
                    .OrderByDescending(t => t.DiskBytes)
                    .Select(t => new { tool = ToolKinds.Display(t.Tool), t.Version, t.Path, bytes = t.DiskBytes })
            });
            return 0;
        }

        var measured = snapshot.Projects.Where(p => p.SizeBytes is not null).ToList();
        if (measured.Count == 0)
        {
            Out.Line(Out.YellowText("No size data yet.") + " run:  devtools scan --measure");
            return 0;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("disk usage by project"));
        var table = new Table("PROJECT", "TOTAL", "ARTIFACTS", "PATH");

        foreach (var project in measured.OrderByDescending(p => p.SizeBytes).Take(25))
        {
            table.Add(
                Truncate(project.DisplayName, 26),
                HumanBytes.Format(project.SizeBytes).PadRight(9),
                (project.ArtifactBytes is > 0 ? HumanBytes.Format(project.ArtifactBytes) : Out.DimText("—")).PadRight(9),
                Out.DimText(Format.Path(project.Path, 50)));
        }

        table.Write();
        Out.Line();
        Out.Line(Out.DimText("total " + HumanBytes.Format(measured.Sum(p => p.SizeBytes)) +
                          " · artifacts " + HumanBytes.Format(measured.Sum(p => p.ArtifactBytes))));
        return 0;
    }

    // ---------------------------------------------------------------- export

    public static int Export(Args args)
    {
        var snapshot = Store().Load();
        if (snapshot is null) return RequireScan();

        var view = MachineView.Build(snapshot);
        var format = args.Value("format") ?? "mise";

        // One project's own mise.toml or .tool-versions instead of the machine-wide summary.
        if (format is "mise" or "tool-versions" && args.Value("project") is { } projectPath)
        {
            var wanted = Path.GetFullPath(projectPath);
            var match = snapshot.Projects.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.Path), wanted,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (match is null) { Console.Error.WriteLine("No indexed project at " + wanted + ". Run `devtools list` to see the indexed paths."); return 1; }
            var export = format == "mise" ? MiseExport.Build(match) : ToolVersionsExport.Build(match);
            Console.Write(export.Text);
            return 0;
        }

        switch (format)
        {
            case "mise":
                Console.WriteLine("# generated by devtools — tool pins across this machine");
                Console.WriteLine("[tools]");
                foreach (var group in snapshot.Projects
                             .Where(p => p.State == ProjectState.Active)
                             .SelectMany(p => p.Requirements)
                             .Where(r => r.Strength <= RequirementStrength.Declared)
                             .GroupBy(r => r.Tool))
                {
                    var version = group
                        .Select(r => r.Constraint.Exact?.ToString() ?? r.Raw)
                        .GroupBy(v => v)
                        .OrderByDescending(g => g.Count())
                        .First().Key;

                    Console.WriteLine($"{ToolKinds.Display(group.Key),-8} = \"{version}\"");
                }

                break;

            case "sdkmanrc":
                Console.WriteLine("# generated by devtools");
                foreach (var group in snapshot.Projects
                             .Where(p => p.State == ProjectState.Active)
                             .SelectMany(p => p.Requirements)
                             .Where(r => r.Tool is ToolKind.Jdk or ToolKind.Maven or ToolKind.Gradle)
                             .GroupBy(r => r.Tool))
                {
                    var version = group.Select(r => r.Constraint.Exact?.ToString() ?? r.Raw)
                        .GroupBy(v => v).OrderByDescending(g => g.Count()).First().Key;

                    var key = group.Key switch { ToolKind.Jdk => "java", ToolKind.Maven => "maven", _ => "gradle" };
                    Console.WriteLine($"{key}={version}");
                }

                break;

            case "lock":
                JsonOut.Write(new
                {
                    schema = 1,
                    generatedAt = snapshot.ScannedAt,
                    toolchains = view.Stats.Missing.Count == 0
                        ? snapshot.Toolchains.GroupBy(t => ToolKinds.Display(t.Tool))
                            .ToDictionary(g => g.Key, g => g.First().Version)
                        : null,
                    projects = snapshot.Projects.Where(p => p.State == ProjectState.Active).Select(p => new
                    {
                        name = p.DisplayName,
                        path = p.Path,
                        requires = p.Requirements
                            .Where(r => r.Strength <= RequirementStrength.Declared)
                            .GroupBy(r => ToolKinds.Display(r.Tool))
                            .ToDictionary(g => g.Key, g => g.First().Constraint.Display())
                    })
                });
                break;

            default:
                return Usage("devtools export --format mise|tool-versions|sdkmanrc|lock");
        }

        return 0;
    }

    // ---------------------------------------------------------------- sync

    private sealed record SyncItemResult(string Kind, string Tool, string Version, string Outcome, string Message, string? Path = null);

    private sealed record SyncApplyResult(bool Succeeded, IReadOnlyList<SyncItemResult> Items, string? Error = null, string? BackupDirectory = null);

    /// <summary>
    /// Compares an exported lockfile with the current index. --check never writes and exits 1 on drift.
    /// --apply executes the reviewed exact installs and native pin migrations with a plan token.
    /// </summary>
    public static int Sync(Args args)
    {
        if (args.Positional.Count > 1) return Usage("devtools sync [LOCKFILE] [--check] [--json]");

        var check = args.Has("check");
        var apply = args.Has("apply");
        if (check && apply) return Usage("Use either --check or --apply, not both.");
        var lockfilePath = SyncLockfilePath(args);

        if (apply)
        {
            if (!args.Has("yes"))
            {
                Out.Line(Out.RedText("Refusing to sync without --yes."));
                Out.Line(Out.DimText("Confirm you want these commands and edits applied, then repeat with --yes."));
                return 2;
            }

            var store = Store();
            using var operationLock = store.TryAcquireScanLock();
            if (operationLock is null) return Usage("Another operation is using this index.");
            return SyncApply(store, lockfilePath, args);
        }

        var readStore = new SqliteStore(PlatformPaths.ApplicationData, createDirectory: false);
        var snapshot = readStore.Load();
        if (snapshot is null) return RequireScan();
        if (!TryReadSyncLockfile(lockfilePath, out var lockfile)) return 2;

        var plan = SyncPlanner.Build(snapshot, lockfile);

        if (args.Json)
        {
            JsonOut.Write(SyncPlanJson(lockfilePath, plan));
            return check && plan.HasDrift ? 1 : 0;
        }

        WriteSyncPlan(lockfilePath, plan, check);
        return check && plan.HasDrift ? 1 : 0;
    }

    private static string SyncLockfilePath(Args args)
    {
        string? value = args.Positional.Count > 0 ? args.Positional[0] : args.Value("lockfile");
        if (value is null || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            var checkValue = args.Value("check");
            if (checkValue is not null && !string.Equals(checkValue, "true", StringComparison.OrdinalIgnoreCase))
                value = checkValue;
        }

        return PlatformPaths.Expand(value ?? "devtools.lock");
    }

    private static bool TryReadSyncLockfile(string path, out SyncLockfile lockfile)
    {
        try
        {
            lockfile = LockfileReader.Read(path);
            return true;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(Out.RedText("sync: ") + ex.Message);
            lockfile = null!;
            return false;
        }
    }

    private static int SyncApply(SqliteStore store, string lockfilePath, Args args)
    {
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();
        if (!TryReadSyncLockfile(lockfilePath, out var lockfile)) return 2;

        var plan = SyncPlanner.Build(snapshot, lockfile);
        if (!string.Equals(args.Value("plan"), plan.Token, StringComparison.OrdinalIgnoreCase))
            return Usage("The sync plan is missing or has changed. Review it again and provide --apply --yes --plan TOKEN.");

        if (plan.IsEmpty)
        {
            if (args.Json)
                JsonOut.Write(new { plan = plan.Token, success = true, error = (string?)null, items = Array.Empty<object>(), backupDirectory = (string?)null });
            else
            {
                Out.Line(Out.GreenText("  Nothing to install or migrate."));
                Out.Line(Out.DimText("  plan " + plan.Token));
            }
            return 0;
        }

        var result = ExecuteSyncPlan(store, plan);
        if (args.Json)
        {
            JsonOut.Write(new
            {
                plan = plan.Token,
                success = result.Succeeded,
                error = result.Error,
                items = result.Items.Select(item => new { item.Kind, item.Tool, item.Version, item.Outcome, item.Message, item.Path }),
                backupDirectory = result.BackupDirectory
            });
            return result.Succeeded ? 0 : 1;
        }

        foreach (var item in result.Items)
        {
            var outcome = item.Outcome switch
            {
                "ok" => Out.GreenText("ok"),
                "manual" => Out.YellowText("manual"),
                _ => Out.RedText(item.Outcome)
            };
            Out.Line("  " + outcome + "  " + item.Kind + "  " + item.Message +
                     (item.Path is null ? "" : "  " + Out.DimText(item.Path)));
        }

        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        if (result.BackupDirectory is not null) Out.Line(Out.DimText("  backups: " + result.BackupDirectory));
        if (result.Items.Any(item => item.Outcome == "manual"))
            Out.Line(Out.DimText("  Complete the manual steps above, then run devtools scan."));
        else if (result.Succeeded)
            Out.Line(Out.DimText("  Run devtools scan to refresh the index."));

        return result.Succeeded ? 0 : 1;
    }

    private static SyncApplyResult ExecuteSyncPlan(SqliteStore store, SyncPlan plan)
    {
        var results = new List<SyncItemResult>();
        var planId = plan.Token;
        var backupRoot = Path.Combine(store.Root, "backups");
        var backupDirectory = Path.Combine(backupRoot, planId);
        var migrated = false;

        foreach (var step in plan.InstallSteps)
        {
            if (step.Manual)
            {
                results.Add(new("install", step.Tool, step.Version, "manual", step.Hint ?? step.Description));
                continue;
            }

            var target = step.Tool + "@" + step.Version;
            if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "install", Target = target, Detail = step.Display, Outcome = "started" }))
                return new SyncApplyResult(false, results, "Audit log unavailable; no further commands were run.");

            var execution = InstallExecutor.Execute(step, TimeSpan.FromMinutes(10));
            var message = execution.Succeeded ? "Installed; rescan to refresh inventory." : execution.Error ?? execution.Combined.Trim();
            results.Add(new("install", step.Tool, step.Version, execution.Succeeded ? "ok" : "failed", message));

            if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "install", Target = target, Detail = step.Display,
                    Outcome = execution.Succeeded ? "ok" : "failed", Reversible = false }))
                return new SyncApplyResult(false, results, "A command ran, but its final audit entry could not be written.");

            if (!execution.Succeeded) return new SyncApplyResult(false, results, "Installation stopped after a failed command.");
        }

        foreach (var projectEdit in plan.ProjectEdits)
        {
            var edit = projectEdit.Edit;
            if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "migrate", Target = edit.FullPath, Detail = edit.Change, Outcome = "started" }))
                return new SyncApplyResult(false, results, "Audit log unavailable; no further files were changed.",
                    migrated ? backupDirectory : null);

            migrated = true;
            var (ok, message) = MigrationExecutor.Apply(edit, backupRoot, planId);
            results.Add(new("migrate", ToolKinds.Display(projectEdit.Tool), projectEdit.Target,
                ok ? "ok" : "failed", message, edit.FullPath));

            if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "migrate", Target = edit.FullPath, Detail = edit.Change,
                    Outcome = ok ? "ok" : "failed: " + message, Reversible = true }))
                return new SyncApplyResult(false, results, "A migration result could not be recorded; no further files were changed.", backupDirectory);

            if (!ok) return new SyncApplyResult(false, results, "Migration stopped after a failed edit.", backupDirectory);
        }

        var failed = results.Any(item => item.Outcome == "failed");
        return new SyncApplyResult(!failed, results, failed ? "Sync stopped after a failed step." : null,
            migrated ? backupDirectory : null);
    }

    private static object SyncPlanJson(string lockfilePath, SyncPlan plan) => new
    {
        lockfile = lockfilePath,
        schema = plan.Lockfile.Schema,
        generatedAt = plan.Lockfile.GeneratedAt,
        plan = plan.Token,
        drift = plan.Drift.Select(item => new
        {
            kind = item.Kind,
            tool = item.Tool is { } tool ? ToolKinds.Display(tool) : null,
            item.Expected,
            item.Actual,
            item.ProjectName,
            item.ProjectPath,
            item.Description
        }),
        installSteps = plan.InstallSteps.Select(step => new
        {
            tool = step.Tool,
            version = step.Version,
            manual = step.Manual,
            command = step.Manual ? null : step.Display,
            hint = step.Manual ? step.Hint : null,
            description = step.Description,
            arguments = step.Arguments
        }),
        projectEdits = plan.ProjectEdits.Select(edit => new
        {
            tool = ToolKinds.Display(edit.Tool),
            edit.Target,
            project = edit.ProjectName,
            projectPath = edit.Edit.ProjectPath,
            path = edit.FullPath,
            relativePath = edit.RelativePath,
            change = edit.Edit.Change,
            before = edit.Edit.Before,
            after = edit.Edit.After
        }),
        reportedOnly = plan.ReportedOnly,
        skipped = plan.Skipped
    };

    private static void WriteSyncPlan(string lockfilePath, SyncPlan plan, bool check)
    {
        Out.Line();
        Out.Line("  " + Out.BoldText("sync " + lockfilePath) + Out.DimText("  (lock schema " + plan.Lockfile.Schema +
            (plan.Lockfile.GeneratedAt is { } generatedAt
                ? ", generated " + generatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "") + ")"));

        if (plan.Drift.Count == 0)
        {
            Out.Line("  " + Out.GreenText("no drift: the lockfile matches this index."));
        }
        else
        {
            Out.Line("  " + Out.RedText(plan.Drift.Count + " drift item" + (plan.Drift.Count == 1 ? "" : "s")) +
                     " between the lockfile and this index:");
            foreach (var drift in plan.Drift)
                Out.Line("    " + Out.RedText("✘") + " " + drift.Description);
        }

        if (plan.InstallSteps.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("toolchain steps"));
            foreach (var step in plan.InstallSteps)
            {
                var action = step.Manual ? Out.YellowText("manual: ") : Out.GreenText("run: ");
                Out.Line("    " + action + step.Display + Out.DimText("  (" + step.Tool + " " + step.Version + ")"));
            }
        }

        if (plan.ProjectEdits.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("project pin edits") +
                     Out.DimText("  (existing native pin files only; backups before writing)"));
            foreach (var edit in plan.ProjectEdits)
                Out.Line("    " + Out.CyanText("migrate: ") + Truncate(edit.ProjectName, 26).PadRight(28) +
                         edit.RelativePath.PadRight(18) + Out.DimText(edit.Edit.Change));
        }

        if (plan.ReportedOnly.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.DimText("reported only:"));
            foreach (var note in plan.ReportedOnly.Distinct()) Out.Line("    " + Out.DimText("· " + note));
        }

        if (plan.Skipped.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.DimText("skipped:"));
            foreach (var note in plan.Skipped.Distinct()) Out.Line("    " + Out.DimText("· " + note));
        }

        Out.Line();
        Out.Line("  plan " + plan.Token);
        Out.Line(Out.DimText("  " + (check ? "check mode" : "dry run") + " - nothing was changed."));
        Out.Line(Out.DimText("  apply with: devtools sync " + lockfilePath + " --apply --yes --plan " + plan.Token));
        Out.Line();
    }

    // ---------------------------------------------------------------- roots

    public static int Roots(Args args)
    {
        var store = Store();
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return Usage("Another operation is using this index.");
        var config = store.LoadConfig();
        var action = args.Positional.Count > 0 ? args.Positional[0].ToLowerInvariant() : "list";
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        switch (action)
        {
            case "add" when args.Positional.Count > 1:
            {
                var path = PlatformPaths.Expand(args.Positional[1]);
                if (!Directory.Exists(path))
                {
                    Out.Line(Out.RedText("not a directory: ") + path);
                    return 2;
                }

                if (!config.Roots.Contains(path, pathComparer))
                    config.Roots.Add(path);

                store.SaveConfig(config);
                Out.Line(Out.GreenText("added ") + path);
                return 0;
            }

            case "remove" when args.Positional.Count > 1:
            {
                var path = PlatformPaths.Expand(args.Positional[1]);
                config.Roots.RemoveAll(r => pathComparer.Equals(r, path));
                store.SaveConfig(config);
                Out.Line("removed " + path);
                return 0;
            }

            default:
                Out.Line();
                Out.Line("  " + Out.BoldText("scan roots"));
                if (config.Roots.Count == 0)
                    Out.Line("    " + Out.DimText("none configured"));
                foreach (var root in config.Roots)
                    Out.Line("    " + root + (Directory.Exists(root) ? "" : Out.RedText("  (missing)")));

                Out.Line();
                Out.Line(Out.DimText("  devtools roots add <path>   ·   devtools roots remove <path>"));
                Out.Line();
                return 0;
        }
    }

    // ---------------------------------------------------------------- pin

    private sealed record PinItemResult(string Path, bool Succeeded, bool Created, string Message);
    private sealed record PinApplyResult(bool Succeeded, IReadOnlyList<PinItemResult> Items, string? Error, string? BackupDirectory);

    public static int Pin(Args args)
    {
        var toolText = args.Value("tool");
        if (string.IsNullOrWhiteSpace(toolText))
            return Usage("devtools pin --tool <node|deno|python|jdk|ruby|dotnet|rust> --version <v> [PATH]");

        if (!ToolKinds.TryParse(toolText, out var tool))
        {
            Out.Line(Out.RedText("unknown tool: ") + toolText);
            Out.Line(Out.DimText("supported: " + PinPlanner.SupportedTools));
            return 2;
        }

        var target = args.Value("version");
        if (string.IsNullOrWhiteSpace(target))
            return Usage("devtools pin --tool " + ToolKinds.Display(tool) + " --version <v> [PATH]");
        if (args.Positional.Count > 1)
            return Usage("devtools pin --tool <tool> --version <v> [PATH]");

        if (!PinPlanner.Supports(tool))
        {
            Out.Line(Out.RedText("no native pin file is supported for ") + ToolKinds.Display(tool));
            Out.Line(Out.DimText("supported: " + PinPlanner.SupportedTools));
            return 2;
        }

        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var requestedPath = args.Positional.Count == 0 ? null : args.Positional[0];
        var project = FindPinProject(snapshot, requestedPath, out var lookupError);
        if (project is null)
        {
            if (args.Json) JsonOut.Write(new { refused = true, error = lookupError });
            else Out.Line(Out.RedText("pin refused: ") + lookupError);
            return 2;
        }

        var plan = PinPlanner.Plan(project, tool, target);
        if (plan.IsRefused)
        {
            if (args.Json)
                JsonOut.Write(new { refused = true, error = plan.Error, tool = ToolKinds.Display(tool), target = plan.Target, project = plan.ProjectName, projectPath = plan.ProjectPath });
            else
                Out.Line(Out.RedText("pin refused: ") + plan.Error);
            return 2;
        }

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(new
            {
                tool = ToolKinds.Display(tool),
                target = plan.Target,
                project = plan.ProjectName,
                projectPath = plan.ProjectPath,
                status = plan.Status.ToString().ToLowerInvariant(),
                plan = plan.Fingerprint,
                path = plan.FullPath,
                relativePath = plan.RelativePath,
                createsFile = plan.CreatesFile,
                change = plan.Edit?.Change,
                before = plan.Edit?.Before,
                after = plan.Edit?.After
            });
            return 0;
        }

        if (args.Json && args.Has("apply"))
        {
            if (!args.Has("yes") || !string.Equals(args.Value("plan"), plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
                return Usage("Review the pin plan and provide --apply --yes --plan TOKEN.");
            var applied = ApplyPin(store, tool, target, requestedPath, plan.Fingerprint);
            JsonOut.Write(applied);
            return applied.Succeeded ? 0 : 1;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText($"pin {ToolKinds.Display(tool)} → {plan.Target}") + Out.DimText("  " + plan.ProjectName));

        if (plan.IsUnchanged)
        {
            Out.Line("  " + plan.RelativePath + " is already pinned to " + plan.Target + ".");
            Out.Line("  " + Out.DimText("dry run — nothing was written."));
            Out.Line();
            return 0;
        }

        var edit = plan.Edit!;
        Out.Line("  " + (plan.CreatesFile ? "create " : "update ") + edit.FullPath);
        Out.Line("  plan " + plan.Fingerprint);
        Out.Line();

        if (plan.CreatesFile)
        {
            foreach (var line in DisplayLines(edit.After))
                Out.Line("    " + Out.GreenText("+ " + line));
        }
        else
        {
            WriteDiff(edit);
            Out.Line("  resulting content:");
            foreach (var line in DisplayLines(edit.After))
                Out.Line("    " + line);
        }

        Out.Line();
        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run — nothing was written."));
            var pathArg = requestedPath is null ? "" : " " + requestedPath;
            Out.Line(Out.DimText("  apply it:       ") + $"devtools pin --tool {ToolKinds.Display(tool)} --version {plan.Target}{pathArg} --apply --yes --plan {plan.Fingerprint}");
            Out.Line();
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to write pin files without --yes."));
            Out.Line(Out.DimText("Review the plan first, then repeat with --apply --yes --plan TOKEN."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
            return Usage("The pin plan is missing or has changed. Review it again and provide --plan TOKEN.");

        var result = ApplyPin(store, tool, target, requestedPath, plan.Fingerprint);
        foreach (var item in result.Items)
            Out.Line("  " + (item.Succeeded ? Out.GreenText("✎ ") : Out.RedText("✘ ")) + item.Path + "  " + item.Message);
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        if (result.BackupDirectory is not null)
            Out.Line(Out.DimText("  backups: " + result.BackupDirectory + "; rescan to refresh the index"));
        else if (result.Succeeded)
            Out.Line(Out.DimText("  rescan to refresh the index"));
        return result.Succeeded ? 0 : 1;
    }

    private static PinApplyResult ApplyPin(SqliteStore store, ToolKind tool, string target, string? requestedPath, string fingerprint)
    {
        using var operationLock = store.TryAcquireScanLock();
        if (operationLock is null) return new(false, [], "Another operation is using this index.", null);

        var snapshot = store.Load();
        if (snapshot is null) return new(false, [], "The index is unavailable.", null);

        var project = FindPinProject(snapshot, requestedPath, out var lookupError);
        if (project is null) return new(false, [], lookupError, null);

        var plan = PinPlanner.Plan(project, tool, target);
        if (plan.IsRefused) return new(false, [], plan.Error, null);
        if (!string.Equals(plan.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            return new(false, [], "The pin plan changed. Review it again.", null);
        if (plan.IsUnchanged || plan.Edit is null)
            return new(true, [], null, null);

        var edit = plan.Edit;
        var planId = Guid.NewGuid().ToString("N");
        var backupRoot = Path.Combine(store.Root, "backups");
        var detail = edit.CreatesFile ? edit.Change : $"{edit.RelativePath}: {edit.Change}";

        if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "pin", Target = edit.FullPath, Detail = detail, Outcome = "started" }))
            return new(false, [], "Audit log unavailable; no files were changed.", null);

        var (ok, message) = MigrationExecutor.Apply(edit, backupRoot, planId);
        if (!ok)
        {
            store.AppendAudit(new AuditEntry { PlanId = planId, Action = "pin", Target = edit.FullPath, Detail = detail, Outcome = "failed: " + message, Reversible = true });
            return new(false, [new(edit.FullPath, false, edit.CreatesFile, message)], "Pin stopped after a failed edit.", null);
        }

        var outcome = edit.CreatesFile ? "created" : "ok";
        if (!store.AppendAudit(new AuditEntry { PlanId = planId, Action = "pin", Target = edit.FullPath, Detail = detail, Outcome = outcome, Reversible = true }))
            return new(false, [new(edit.FullPath, true, edit.CreatesFile, message)], "The pin was written, but its result could not be recorded.", edit.CreatesFile ? null : Path.Combine(backupRoot, planId));

        return new(true, [new(edit.FullPath, true, edit.CreatesFile, message)], null, edit.CreatesFile ? null : Path.Combine(backupRoot, planId));
    }

    private static ProjectRecord? FindPinProject(IndexSnapshot snapshot, string? requestedPath, out string error)
    {
        error = "";
        string targetPath;
        try
        {
            targetPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                requestedPath is null ? Environment.CurrentDirectory : PlatformPaths.Expand(requestedPath)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The path is invalid.";
            return null;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        ProjectRecord? project = null;

        foreach (var candidate in snapshot.Projects)
        {
            if (string.IsNullOrWhiteSpace(candidate.Path)) continue;

            string candidatePath;
            try { candidatePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate.Path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }

            var candidateReal = candidatePath;
            if (!string.IsNullOrWhiteSpace(candidate.RealPath))
            {
                try { candidateReal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate.RealPath)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { /* fall back to indexed path */ }
            }

            if (!string.Equals(targetPath, candidatePath, comparison) && !string.Equals(targetPath, candidateReal, comparison)) continue;
            project = candidate;
            break;
        }

        if (project is null && requestedPath is null) project = FindEnclosingProject(snapshot, targetPath, comparison);

        if (project is null)
        {
            error = $"No indexed project at {targetPath}. Run `devtools scan` or check the path.";
            return null;
        }

        if (project.Stale)
        {
            error = $"The indexed project at {project.Path} is stale; rescan before pinning.";
            return null;
        }

        if (project.State != ProjectState.Active)
        {
            error = $"The project at {project.Path} is ignored; unignore it before pinning.";
            return null;
        }

        return project;
    }

    private static ProjectRecord? FindEnclosingProject(IndexSnapshot snapshot, string targetPath, StringComparison comparison)
    {
        ProjectRecord? best = null;
        var bestLength = -1;

        foreach (var candidate in snapshot.Projects)
        {
            if (string.IsNullOrWhiteSpace(candidate.Path)) continue;

            string path;
            try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate.Path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }

            var prefix = path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
            if (!targetPath.StartsWith(prefix, comparison) || path.Length <= bestLength) continue;
            best = candidate;
            bestLength = path.Length;
        }

        return best;
    }

    private static string[] DisplayLines(string content)
    {
        var normalized = content.Replace("\r\n", "\n");
        if (normalized.EndsWith('\n')) normalized = normalized[..^1];
        return normalized.Split('\n');
    }

    // ---------------------------------------------------------------- migrate

    public static int Migrate(Args args)
    {
        var store = Store();
        var snapshot = store.Load();
        if (snapshot is null) return RequireScan();

        var toolText = args.Positional.Count > 0 ? args.Positional[0] : args.Value("tool");
        var target = args.Value("to");

        if (toolText is null || !ToolKinds.TryParse(toolText, out var tool))
            return Usage("devtools migrate <node|deno|python|jdk|gradle|ruby|dotnet> --to <version>");

        if (string.IsNullOrWhiteSpace(target))
            return Usage("devtools migrate " + toolText + " --to <version>");

        if (!MigrationPlanner.IsValidTarget(target.Trim()))
            return Usage("The target must be a version identifier without spaces or control characters.");
        if (args.Value("from") is { } sourceVersion && !MigrationPlanner.IsValidTarget(sourceVersion))
            return Usage("The source version filter is invalid.");

        if (MigrationPlanner.FilesFor(tool).Count == 0)
        {
            Out.Line(Out.RedText("no file editors for ") + ToolKinds.Display(tool));
            Out.Line(Out.DimText("supported: node, deno, python, jdk, gradle, ruby, dotnet"));
            return 2;
        }

        var options = new MigrationOptions
        {
            Tool = tool,
            Target = target.Trim(),
            From = args.Value("from"),
            IncludeRanges = args.Has("include-ranges")
        };

        var plan = MigrationPlanner.Plan(snapshot.Projects.Where(p => !p.Stale), options);

        if (args.Json && !args.Has("apply"))
        {
            JsonOut.Write(new
            {
                tool = ToolKinds.Display(tool),
                target = options.Target,
                plan = plan.Fingerprint,
                projects = plan.ProjectsAffected,
                files = plan.Edits.Count,
                edits = plan.Edits.Select(edit => new
                {
                    project = edit.ProjectName,
                    projectPath = edit.ProjectPath,
                    path = edit.FullPath,
                    edit.RelativePath,
                    edit.Change,
                    edit.Before,
                    edit.After
                }),
                skipped = plan.Skipped
            });
            return 0;
        }

        if (args.Json && args.Has("apply"))
        {
            if (!args.Has("yes") || !string.Equals(args.Value("plan"), plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
                return Usage("Review the migration plan and provide --yes --plan TOKEN.");
            var appliedResult = MigrationExecution.Apply(store, options, plan.Fingerprint);
            JsonOut.Write(appliedResult);
            return appliedResult.Succeeded ? 0 : 1;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText($"migrate {ToolKinds.Display(tool)} → {options.Target}") +
                 (options.From is null ? "" : Out.DimText($"  (from {options.From})")));

        if (plan.IsEmpty)
        {
            Out.Line("  " + Out.GreenText("nothing to change."));
            if (plan.Skipped.Count > 0)
                Out.Line("  " + Out.DimText(plan.Skipped.Count + " file(s) skipped — see --json"));
            Out.Line();
            return 0;
        }

        Out.Line("  " + plan.Edits.Count + " file" + (plan.Edits.Count == 1 ? "" : "s") +
                 " across " + plan.ProjectsAffected + " project" + (plan.ProjectsAffected == 1 ? "" : "s"));
        Out.Line("  plan " + plan.Fingerprint);
        Out.Line();

        var limit = args.GetNumber("limit", 200);
        foreach (var edit in plan.Edits.Take(limit))
        {
            Out.Line("    " + Truncate(edit.ProjectName, 26).PadRight(28) +
                     edit.RelativePath.PadRight(18) +
                     Out.DimText(edit.Change));

            if (args.Has("diff")) WriteDiff(edit);
        }

        if (plan.Edits.Count > limit)
            Out.Line(Out.DimText($"    … and {plan.Edits.Count - limit} more (use --limit)"));

        if (plan.Skipped.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.DimText("skipped " + plan.Skipped.Count + " file(s):"));

            foreach (var skipped in plan.Skipped.Distinct().Take(6))
                Out.Line("    " + Out.DimText("· " + skipped));

            if (plan.Skipped.Count > 6)
                Out.Line(Out.DimText("    … use --json for the full list"));
        }

        Out.Line();

        if (!args.Has("apply"))
        {
            Out.Line(Out.DimText("  dry run — nothing was written."));
            Out.Line(Out.DimText("  show the diff:  ") + "devtools migrate " + ToolKinds.Display(tool) +
                     " --to " + options.Target + " --diff");
            Out.Line(Out.DimText("  apply it:       ") + "devtools migrate " + ToolKinds.Display(tool) +
                     " --to " + options.Target + " --apply --yes --plan " + plan.Fingerprint + " (with the same filters)");
            Out.Line();
            return 0;
        }

        if (!args.Has("yes"))
        {
            Out.Line(Out.RedText("Refusing to rewrite files without --yes."));
            Out.Line(Out.DimText("Review with --diff first, then repeat with --apply --yes."));
            return 2;
        }

        if (!string.Equals(args.Value("plan"), plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
            return Usage("The migration plan is missing or has changed. Review it again and provide --plan TOKEN.");
        var result = MigrationExecution.Apply(store, options, plan.Fingerprint);
        if (args.Json) { JsonOut.Write(result); return result.Succeeded ? 0 : 1; }
        foreach (var item in result.Items)
            Out.Line("  " + (item.Succeeded ? Out.GreenText("✎ ") : Out.RedText("✘ ")) + item.Path + "  " + item.Message);
        if (result.Error is not null) Out.Line(Out.RedText(result.Error));
        Out.Line(Out.DimText("  backups: " + result.BackupDirectory + "; rescan to refresh the index"));
        return result.Succeeded ? 0 : 1;
    }

    private static void WriteDiff(FileEdit edit)
    {
        var before = edit.Before.Replace("\r\n", "\n").Split('\n');
        var after = edit.After.Replace("\r\n", "\n").Split('\n');

        for (var i = 0; i < Math.Min(before.Length, after.Length); i++)
        {
            if (before[i] == after[i]) continue;

            Out.Line("      " + Out.RedText("- " + Truncate(before[i].Trim(), 96)));
            Out.Line("      " + Out.GreenText("+ " + Truncate(after[i].Trim(), 96)));
            return; // one representative hunk is enough for a version bump
        }
    }

    // ---------------------------------------------------------------- support

    public static int Support(Args args, PluginCatalog? plugins = null)
    {
        var ecosystems = MarkerCatalog.MarkersByEcosystem
            .OrderBy(pair => pair.Key)
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        var parsers = ProjectScanner.Defaults().Select(p => new { id = p.Id, ecosystem = p.Ecosystem }).ToList();

        // Plugin manifests are user-supplied; they never count as compiled-in inventory.
        var pluginCatalog = plugins ?? PluginCatalog.LoadDefault();
        var pluginTools = pluginCatalog.Manifests.Select(manifest => manifest.Tool).ToHashSet();

        var inventoriedTools = ToolchainInventory.CreateBuiltIn(allowProbing: false).Tools.ToHashSet();
        var managedTools = InstallPlanner.Managers.Keys.ToHashSet();
        var advisoryTools = ToolKinds.All
            .Where(tool => !inventoriedTools.Contains(tool) && !managedTools.Contains(tool))
            .ToHashSet();

        static string CategoryOf(ToolKind tool, HashSet<ToolKind> inventoried, HashSet<ToolKind> managed) =>
            inventoried.Contains(tool) ? "inventoried"
            : managed.Contains(tool) ? "managed"
            : "advisory";

        var tools = ToolKinds.All.Select(tool => new
        {
            tool = ToolKinds.Display(tool),
            ecosystem = ToolKinds.DisplayEcosystem(ToolKinds.EcosystemOf(tool)),
            category = CategoryOf(tool, inventoriedTools, managedTools),
            inventoried = inventoriedTools.Contains(tool),
            plugin = pluginTools.Contains(tool),
            managers = InstallPlanner.Managers.TryGetValue(tool, out var toolManagers)
                ? toolManagers
                : Array.Empty<string>()
        }).ToList();

        var migration = ToolKinds.All
            .Select(tool => new { Tool = tool, Files = MigrationPlanner.FilesFor(tool) })
            .Where(entry => entry.Files.Count > 0)
            .ToList();

        if (args.Json)
        {
            JsonOut.Write(new
            {
                ecosystems = ecosystems.Select(pair => new
                {
                    ecosystem = ToolKinds.DisplayEcosystem(pair.Key),
                    markers = pair.Value,
                    suffixMarkers = pair.Key == Ecosystem.DotNet ? MarkerCatalog.ProjectFileSuffixes : []
                }),
                tools,
                managers = InstallPlanner.Managers.ToDictionary(
                    pair => ToolKinds.Display(pair.Key),
                    pair => pair.Value.Select(name => new { name, available = InstallPlanner.IsAvailable(name) })),
                parsers,
                migration = migration.Select(entry => new
                {
                    tool = ToolKinds.Display(entry.Tool),
                    files = entry.Files
                }),
                plugins = pluginCatalog.Manifests.Select(manifest => new
                {
                    id = manifest.Id,
                    tool = ToolKinds.Display(manifest.Tool),
                    displayName = manifest.DisplayName,
                    description = manifest.Description ?? "",
                    manager = manifest.Manager,
                    roots = manifest.Roots,
                    installable = manifest.Install is not null,
                    manifest = manifest.SourcePath
                }),
                pluginDiagnostics = pluginCatalog.Diagnostics.Select(diagnostic => new
                {
                    severity = diagnostic.Severity.ToString().ToLowerInvariant(),
                    code = diagnostic.Code,
                    message = diagnostic.Message,
                    file = diagnostic.FilePath,
                    line = diagnostic.Line
                }),
                resolutions = Enum.GetNames<ResolutionStatus>(),
                constraintKinds = Enum.GetNames<Core.Constraints.ConstraintKind>()
            });
            return 0;
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("what this build understands"));
        Out.Line();

        Out.Line("  " + Out.BoldText("detection") + Out.DimText("  a directory with any of these at its top level is a project"));
        foreach (var (ecosystem, markers) in ecosystems)
        {
            var names = markers.ToList();
            if (ecosystem == Ecosystem.DotNet)
                names.AddRange(MarkerCatalog.ProjectFileSuffixes.Select(suffix => "*" + suffix));

            names.AddRange(MarkerCatalog.SuffixMarkers
                .Where(pair => pair.Value == ecosystem)
                .Select(pair => "*" + pair.Key));

            WriteWrapped("    " + ToolKinds.DisplayEcosystem(ecosystem).PadRight(10) + "  ",
                string.Join(" · ", names), new string(' ', 16));
        }

        Out.Line();

        Out.Line("  " + Out.BoldText("tools") + Out.DimText("  inventoried and managed tools are tracked; advisory tools are declared in project files only"));
        Out.Line("    " + Out.BoldText("inventoried") + Out.DimText("  installed versions are discovered and matched"));
        foreach (var group in inventoriedTools.GroupBy(ToolKinds.EcosystemOf).OrderBy(group => group.Key))
        {
            WriteWrapped("      " + ToolKinds.DisplayEcosystem(group.Key).PadRight(10) + "  ",
                string.Join(" · ", group.OrderBy(ToolKinds.Display).Select(ToolKinds.Display)), new string(' ', 18));
        }

        if (managedTools.Any(tool => !inventoriedTools.Contains(tool)))
        {
            Out.Line();
            Out.Line("    " + Out.BoldText("managed") + Out.DimText("  driven by an install manager"));
            foreach (var group in managedTools
                         .Where(tool => !inventoriedTools.Contains(tool))
                         .GroupBy(ToolKinds.EcosystemOf)
                         .OrderBy(group => group.Key))
            {
                WriteWrapped("      " + ToolKinds.DisplayEcosystem(group.Key).PadRight(10) + "  ",
                    string.Join(" · ", group.OrderBy(ToolKinds.Display).Select(ToolKinds.Display)), new string(' ', 18));
            }
        }

        Out.Line();
        Out.Line("    " + Out.BoldText("advisory") + Out.DimText("  declared in project files only; not inventoried or installed"));
        foreach (var group in advisoryTools.GroupBy(ToolKinds.EcosystemOf).OrderBy(group => group.Key))
        {
            WriteWrapped("      " + ToolKinds.DisplayEcosystem(group.Key).PadRight(10) + "  ",
                string.Join(" · ", group.OrderBy(ToolKinds.Display).Select(ToolKinds.Display)), new string(' ', 18));
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("version managers") + Out.DimText("  ✓ = present on this machine"));
        foreach (var (tool, managers) in InstallPlanner.Managers.OrderBy(pair => pair.Key))
        {
            var rendered = managers.Select(name =>
                InstallPlanner.IsAvailable(name) ? name + Out.GreenText(" ✓") : name);

            WriteWrapped("    " + ToolKinds.Display(tool).PadRight(10) + "  ",
                string.Join(" · ", rendered), new string(' ', 16));
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("extractors") + Out.DimText("  parsers compiled into this build"));
        WriteWrapped("    " + new string(' ', 12),
            string.Join(" · ", parsers.Select(p => p.id).Distinct()), new string(' ', 16));

        Out.Line();
        Out.Line("  " + Out.BoldText("migration") + Out.DimText("  files `devtools migrate` can rewrite"));
        foreach (var entry in migration)
        {
            WriteWrapped("    " + ToolKinds.Display(entry.Tool).PadRight(10) + "  ",
                string.Join(" · ", entry.Files), new string(' ', 16));
        }

        Out.Line();
        Out.Line("  " + Out.BoldText("version syntax") + Out.DimText("  normalised into one comparable constraint"));
        Out.Line("      exact      18.20.2 · 20 · 8.0.100");
        Out.Line("      series     20.x · 1.8.x");
        Out.Line("      ranges     >=18 <21 · ^20.0.0 · ~1.2.3 · ~=3.10 (PEP 440) · [17,22) (Maven)");
        Out.Line("      names      lts/iron · lts/* · latest · stable · 21.0.2-tem (SDKMAN)");
        Out.Line("      unions     ^7.3|^8.0 · ^8.0 || ^7.4");
        Out.Line("      policies   .NET rollForward: disable · patch · feature · minor · major");
        Out.Line();
        Out.Line("  " + Out.BoldText("outcomes") + Out.DimText("  " +
                 string.Join(" · ", Enum.GetNames<ResolutionStatus>().Select(ToKebab))));

        if (pluginCatalog.Manifests.Count > 0 || pluginCatalog.Diagnostics.Count > 0)
        {
            Out.Line();
            Out.Line("  " + Out.BoldText("plugins") + Out.DimText("  user-supplied TOML manifests, not built-in inventory"));
            foreach (var diagnostic in pluginCatalog.Diagnostics)
                Out.Line("    " + Out.YellowText("⚠ ") + diagnostic.Message +
                         (diagnostic.FilePath is null ? "" : Out.DimText("  (" + diagnostic.FilePath +
                             (diagnostic.Line is > 0 ? ":" + diagnostic.Line : "") + ")")));
            foreach (var manifest in pluginCatalog.Manifests)
            {
                var details = new List<string> { manifest.DisplayName, "tool " + ToolKinds.Display(manifest.Tool) };
                if (manifest.Description is { Length: > 0 } description) details.Add(description);
                if (manifest.Install is not null) details.Add("install template");
                if (manifest.Pin is not null) details.Add("pin hint");
                if (manifest.Activate is not null) details.Add("activate hint");
                Out.Line("    " + Out.BoldText(manifest.Id) + "  " + Out.DimText(string.Join(" · ", details)));
            }
        }

        Out.Line();
        return 0;
    }

    /// <summary>Prints a label plus a long list, wrapped so wide catalogs stay readable.</summary>
    private static void WriteWrapped(string label, string items, string hangingIndent, int width = 104)
    {
        var line = new System.Text.StringBuilder(label);
        var indentLength = label.Length;
        var hung = false;

        foreach (var item in items.Split(" · "))
        {
            var piece = item + " · ";

            if (line.Length + piece.Length > width && line.Length > indentLength)
            {
                Out.Line(line.ToString().TrimEnd(' ', '·'));
                line.Clear();
                line.Append(hangingIndent);
                hung = true;
            }

            line.Append(piece);
        }

        if (hung || line.Length > 0) Out.Line(line.ToString().TrimEnd(' ', '·'));
    }

    private static string ToKebab(string name)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0) builder.Append('-');
            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }

    // ---------------------------------------------------------------- misc

    public static int Version()
    {
        var version = typeof(Commands).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        Out.Line("devtools " + version + "  ·  .NET " +
                 Environment.Version.ToString(3) + "  ·  " + Platform());
        Out.Line(Out.DimText("store: " + PlatformPaths.ApplicationData));
        return 0;
    }

    public static int Help()
    {
        Out.Line();
        Out.Line("  " + Out.BoldText("devtools") + "  —  find every project on this machine and manage its toolchain");
        Out.Line();
        Out.Line("  " + Out.DimText("DISCOVERY"));
        Out.Line("    devtools scan [roots…]        scan configured roots and build the index");
        Out.Line("      --depth N                   maximum depth below a root (default 12)");
        Out.Line("      --measure                   also measure project + artifact size");
        Out.Line("      --no-inventory              skip toolchain discovery");
        Out.Line("      --json                      machine-readable output");
        Out.Line("    devtools watch [roots.]       foreground: debounce marker changes and rescan (Ctrl+C stops)");
        Out.Line();
        Out.Line("  " + Out.DimText("DIAGNOSIS"));
        Out.Line("    devtools list                 all projects with toolchain status");
        Out.Line("      --tool node --ecosystem java --status missing");
        Out.Line("      --framework spring-boot     projects declaring a framework");
        Out.Line("      --tag <tag>                 projects labelled with a tag");
        Out.Line("      --stale 180                 not touched in 180 days");
        Out.Line("    devtools show <path|name>     requirement-by-requirement detail");
        Out.Line("      --explain                   where every version came from");
        Out.Line("    devtools doctor [path]        machine (or project) health");
        Out.Line("    devtools toolchains           every installed toolchain");
        Out.Line("    devtools frameworks           frameworks your projects declare");
        Out.Line("    devtools audit PATH           known vulnerabilities in a project's locked dependencies (contacts osv.dev)");
        Out.Line("    devtools eol [--refresh]      end-of-life status of installed toolchains (--refresh contacts endoflife.date)");
        Out.Line("    devtools verify-toolchain <path> [--yes]   verify an unpacked installation");
        Out.Line("    devtools ignore <path>        hide a project from lists and plans");
        Out.Line("    devtools unignore <path>      show an ignored project again");
        Out.Line("    devtools tag <path> --add <tag> | --remove <tag>   label a project; list --tag filters by it");
        Out.Line("    devtools note <path> --set <text> | --clear        attach or clear a project note");
        Out.Line("    devtools override <path> --tool <tool> --version <v> | --clear");
        Out.Line("                                  set or clear a manual version override above pin files");
        Out.Line("    devtools environments         list the local and available WSL environments");
        Out.Line("      --load DISTRO [--scan --yes]   load or rescan a WSL index");
        Out.Line("      --unused                    only versions no project uses");
        Out.Line("    devtools disk                 disk usage by project");
        Out.Line();
        Out.Line("  " + Out.DimText("ACTION"));
        Out.Line("    devtools env [path]           shell environment for the project");
        Out.Line("      --shell pwsh|bash|zsh|fish");
        Out.Line("    devtools shell [path]         open a shell with that environment");
        Out.Line("    devtools install              plan missing toolchains (dry run)");
        Out.Line("      --apply --yes               execute the plan");
        Out.Line("    devtools sync [LOCKFILE] [--check] [--json]   compare an exported lockfile with this index (default devtools.lock)");
        Out.Line("      --apply --yes --plan TOKEN  install lockfile toolchains and migrate existing native pins");
        Out.Line("    devtools changes [--json]     projects added, removed or changed since the previous scan");
        Out.Line("    devtools outdated [--refresh] [--projects|--sdk]  installed toolchains with a newer release; --projects lists the projects that use them; --sdk shows .NET SDK patch status from `dotnet sdk check`");
        Out.Line("    devtools update [--tool NAME] [--outdated-only] [--refresh]   plan toolchain updates (dry run)");
        Out.Line("      --apply --yes --plan TOKEN  execute the plan (see docs/UPDATING.md)");
        Out.Line("    devtools prune              plan artifact cleanup (dry run)");
        Out.Line("      --project PATH --artifact NAME --older-than DAYS --measure");
        Out.Line("      --apply --yes --plan TOKEN  move the reviewed targets to trash");
        Out.Line("      --toolchains [--force --projects NAME[,NAME]]");
        Out.Line("                                  plan unused toolchain removal through owning managers");
        Out.Line("      --apply --yes --plan TOKEN  run the reviewed uninstalls; others stay manual");
        Out.Line("    devtools pin --tool <tool> --version <v> [PATH]   create or update one project's native pin file (dry run)");
        Out.Line("      --apply --yes --plan TOKEN  write the reviewed pin file");
        Out.Line("      supported: node · deno · python · jdk · ruby · dotnet · rust");
        Out.Line("    devtools clean-cache        plan package cache cleanup (opt-in, off by default)");
        Out.Line("      --json                      machine-readable plan and measured sizes");
        Out.Line("      --apply --yes --plan TOKEN  run the reviewed cache steps (never part of prune)");
        Out.Line("    devtools undo <plan-id>      review reversing a recent plan (dry run)");
        Out.Line("      --list                      recent undoable audit plan ids (--json for scripts)");
        Out.Line("      --apply --yes --plan TOKEN  restore backups/trash or run documented inverse commands");
        Out.Line("    devtools migrate <tool>       rewrite version pins across projects");
        Out.Line("      --to 24 [--from 18] [--diff] [--apply --yes]");
        Out.Line("      --include-ranges            also rewrite engines/requires ranges");
        Out.Line();
        Out.Line("  " + Out.DimText("OTHER"));
        Out.Line("    devtools support              everything this build detects and manages");
        Out.Line("    devtools export --format mise|tool-versions|sdkmanrc|lock");
        Out.Line("      tool-versions and mise with --project PATH write one project's file");
        Out.Line("    devtools roots add|remove|list");
        Out.Line("    devtools version");
        Out.Line();
        Out.Line(Out.DimText("  exit codes: 0 ok · 1 problems found · 2 error"));
        Out.Line();
        return 0;
    }

    public static int Unknown(string command)
    {
        Out.Line(Out.RedText("unknown command: ") + command);
        Out.Line(Out.DimText("run 'devtools help'"));
        return 2;
    }

    private static int RequireScan()
    {
        Out.Line(Out.YellowText("No index yet.") + "  run:  " + Out.BoldText("devtools scan"));
        return 2;
    }

    private static int Usage(string usage)
    {
        Out.Line(Out.DimText("usage: ") + usage);
        return 2;
    }

    private static ProjectView? FindProject(MachineView view, string query)
    {
        var normalized = query.Replace('\\', '/').TrimEnd('/');

        var exact = view.Projects.FirstOrDefault(p =>
            p.Project.Path.Replace('\\', '/').Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var cwd = Environment.CurrentDirectory.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0 || cwd.StartsWith(normalized, StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(".", StringComparison.Ordinal))
        {
            var current = view.Projects
                .Where(p => cwd.StartsWith(p.Project.Path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Project.Path.Length)
                .FirstOrDefault();

            if (current is not null && normalized.Length == 0) return current;
        }

        var suffix = view.Projects
            .Where(p => p.Project.Path.Replace('\\', '/').EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Project.Path.Length)
            .FirstOrDefault();
        if (suffix is not null) return suffix;

        return view.Projects.FirstOrDefault(p =>
            string.Equals(p.Project.DisplayName, query, StringComparison.OrdinalIgnoreCase));
    }

    private static string Truncate(string text, int width) =>
        text.Length <= width ? text : text[..(width - 1)] + "…";

    private static string FormatDuration(TimeSpan span) =>
        span.TotalSeconds < 1 ? $"{span.TotalMilliseconds:0} ms"
        : span.TotalMinutes < 1 ? $"{span.TotalSeconds:0.0} s"
        : $"{span.TotalMinutes:0} min";

    private static string Platform() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
}

/// <summary>Small helper so one command can invoke another with mutated arguments.</summary>
internal sealed class ArgsBuilder
{
    private readonly string _command;
    private readonly List<string> _positional = [];

    public ArgsBuilder(Args source)
    {
        _command = source.Command;
        _positional.AddRange(source.Positional);
    }

    public ArgsBuilder Positional(string value)
    {
        _positional.Clear();
        _positional.Add(value);
        return this;
    }

    public Args Build() => Args.Parse([_command, .. _positional]);
}

