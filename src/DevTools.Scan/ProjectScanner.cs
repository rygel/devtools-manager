using DevTools.Core.Model;
using DevTools.Scan.Parsers;

namespace DevTools.Scan;

/// <summary>
/// Turns walk candidates into project records: runs the parsers, scores confidence,
/// reads git metadata, and preserves identity across rescans.
/// </summary>
public sealed class ProjectScanner
{
    /// <summary>
    /// Version of parser/extraction logic whose output may be reused from a marker
    /// metadata cache hit. Bump whenever parser semantics or extracted fields change.
    /// </summary>
    public const int ParserVersion = 1;

    private readonly IReadOnlyList<IProjectParser> _parsers;

    public ProjectScanner(IEnumerable<IProjectParser>? parsers = null)
    {
        _parsers = (parsers ?? Defaults()).ToList();
    }

    public static IEnumerable<IProjectParser> Defaults() =>
    [
        new NodeParser(),
        new DenoParser(),
        new JavaParser(),
        new DotNetParser(),
        new PythonParser(),
        new GoParser(),
        new RustParser(),
        new RubyParser(),
        new PhpParser(),
        new DartParser(),
        new VersionPinParser(),
        new ElixirParser(),
        new ScalaParser(),
        new ZigParser(),
        new TerraformParser(),
        new JuliaParser(),
        new CppBuildParser(),
        new BazelParser(),
        new PantsParser(),
        new MillParser(),
        new ClojureParser(),
        new CiParser(),
        new ContainerParser(),
        new EcosystemOnlyParser(Ecosystem.Nix, "nix"),
        new EcosystemOnlyParser(Ecosystem.Pascal, "pascal"),
        new SwiftParser(),
        new CrystalParser(),
        new GleamParser(),
        new NimParser(),
        new RParser(),
        new EcosystemOnlyParser(Ecosystem.Haskell, "haskell"),
        new EcosystemOnlyParser(Ecosystem.OCaml, "ocaml"),
        new ErlangParser(),
        new EcosystemOnlyParser(Ecosystem.D, "d"),
        new EcosystemOnlyParser(Ecosystem.Perl, "perl"),
        new EcosystemOnlyParser(Ecosystem.Lua, "lua")
    ];

    public List<ProjectRecord> Build(
        WalkResult walk,
        ScanOptions options,
        IEnumerable<ProjectRecord>? previous = null,
        CancellationToken cancellationToken = default)
    {
        var identities = new List<CandidateIdentity>(walk.Candidates.Count);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var gitCache = new Dictionary<string, GitProjectInfo>(GitPathComparer);

        foreach (var candidate in walk.Candidates)
        {
            var pathKey = MakeKey(candidate.Path);
            if (!seenPaths.Add(pathKey)) continue;

            var (git, gitKey) = InspectGit(candidate.Path, gitCache);
            identities.Add(new CandidateIdentity
            {
                Candidate = candidate,
                PathKey = pathKey,
                GitKey = gitKey,
                Git = git
            });
        }

        // A remote + subpath identifies one project while it is unambiguous. Two on-disk
        // clones of the same repository share that key, so both fall back to path identity
        // instead of colliding and being merged into one record.
        var gitKeyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var identity in identities)
        {
            if (identity.GitKey is null) continue;
            gitKeyCounts[identity.GitKey] = gitKeyCounts.GetValueOrDefault(identity.GitKey) + 1;
        }
        foreach (var identity in identities)
        {
            identity.Key = identity.GitKey is not null && gitKeyCounts[identity.GitKey] == 1
                ? identity.GitKey
                : identity.PathKey;
        }

        var previousByKey = new Dictionary<string, ProjectRecord>(StringComparer.Ordinal);
        var previousByPath = new Dictionary<string, ProjectRecord>(StringComparer.Ordinal);
        if (previous is not null)
        {
            foreach (var record in previous)
            {
                previousByKey[record.Key] = record;
                previousByPath.TryAdd(MakeKey(record.Path), record);
            }
        }

        // Match stable keys first so a moved project wins over a different project that now
        // occupies its old path. The path fallback keeps state when an older snapshot used
        // path keys, or when an identity transition (duplicate remote fallback) moved a key.
        var matchedPrior = new ProjectRecord?[identities.Count];
        var claimedPrior = new HashSet<ProjectRecord>();
        for (var i = 0; i < identities.Count; i++)
        {
            if (previousByKey.TryGetValue(identities[i].Key, out var prior) && claimedPrior.Add(prior))
                matchedPrior[i] = prior;
        }
        for (var i = 0; i < identities.Count; i++)
        {
            if (matchedPrior[i] is not null) continue;
            if (previousByPath.TryGetValue(identities[i].PathKey, out var prior) && claimedPrior.Add(prior))
                matchedPrior[i] = prior;
        }

        var projects = new List<ProjectRecord>(walk.Candidates.Count);

        for (var index = 0; index < identities.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var candidate = identities[index].Candidate;
            var key = identities[index].Key;

            var (score, suppressedReason) = Confidence.Evaluate(candidate);
            var markers = BuildMarkers(candidate);
            var priorRecord = matchedPrior[index];

            ProjectRecord record;
            if (score >= Confidence.Threshold && priorRecord is not null && CanReuseParse(candidate, markers, priorRecord))
            {
                record = new ProjectRecord
                {
                    Key = key,
                    Path = candidate.Path,
                    RealPath = ResolveRealPath(candidate.Path),
                    Name = priorRecord.ParsedName,
                    ParsedName = priorRecord.ParsedName,
                    ParserVersion = ProjectScanner.ParserVersion,
                    Confidence = score,
                    State = ProjectState.Active,
                    SuppressedReason = suppressedReason,
                    Ecosystems = [.. priorRecord.Ecosystems],
                    // Inherited requirements are re-derived after all projects parse, so a
                    // cached child follows its parent's current pin instead of a stale one.
                    Requirements = priorRecord.Requirements
                        .Where(r => !IsInherited(r))
                        .Select(CloneRequirement)
                        .ToList(),
                    Frameworks = priorRecord.Frameworks.Select(CloneFramework).ToList(),
                    Diagnostics = priorRecord.Diagnostics.Select(d => CloneDiagnostic(d, candidate.Path)).ToList(),
                    Markers = markers,
                    FirstSeenAt = DateTimeOffset.Now,
                    LastSeenAt = DateTimeOffset.Now
                };
            }
            else
            {
                var context = new ProjectContext
                {
                    Directory = candidate.Path,
                    Fs = new PhysicalProjectFileSystem(candidate.Path)
                };

                if (score >= Confidence.Threshold)
                {
                    var present = new HashSet<Ecosystem>();
                    foreach (var file in candidate.MarkerFiles)
                    {
                        // Weak markers (README, .gitignore) say "this is a project" but never
                        // "this is a Node project" - only strong markers establish an ecosystem.
                        // Classification covers both name and suffix markers (.csproj, .tf, .nimble).
                        if (!MarkerCatalog.TryClassify(file, out var ecosystem, out var strong) || !strong) continue;
                        present.Add(ecosystem);
                    }

                    foreach (var parser in _parsers)
                    {
                        // Running every parser for every project would tag all of them with all
                        // ecosystems. Only parsers whose ecosystem is actually present, plus the
                        // multi-tool pin parser, may contribute.
                        var relevant = parser.Id is "pins" or "ci" or "container" || present.Contains(parser.Ecosystem) ||
                                       (parser.Ecosystem == Ecosystem.Container && present.Contains(Ecosystem.Container));

                        if (!relevant) continue;

                        try
                        {
                            parser.Extract(context);
                        }
                        catch (Exception ex)
                        {
                            context.Warn("parser-failed", $"{parser.Id}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }

                var parsed = score >= Confidence.Threshold;
                var cacheable = parsed &&
                                !HasBlockingParseFailure(context.Diagnostics) &&
                                HasCompleteMarkerMetadata(candidate);

                record = new ProjectRecord
                {
                    Key = key,
                    Path = candidate.Path,
                    RealPath = ResolveRealPath(candidate.Path),
                    Name = context.Name,
                    ParsedName = parsed ? context.Name : null,
                    ParserVersion = cacheable ? ProjectScanner.ParserVersion : 0,
                    Confidence = score,
                    State = parsed ? ProjectState.Active : ProjectState.Suppressed,
                    SuppressedReason = suppressedReason,
                    Ecosystems = BuildEcosystems(candidate, context),
                    Requirements = context.Requirements,
                    Frameworks = parsed ? DetectFrameworks(context) : [],
                    Diagnostics = context.Diagnostics,
                    Markers = markers,
                    FirstSeenAt = DateTimeOffset.Now,
                    LastSeenAt = DateTimeOffset.Now
                };
            }

            if (options.ReadGitMetadata)
            {
                var git = identities[index].Git;
                if (git is not null)
                {
                    record.GitRemote = git.Remote;
                    record.GitBranch = git.Branch;
                    record.LastCommitAt = git.LastCommitAt;

                    if (git.Remote is not null && record.Name is null)
                        record.Name = git.Remote.Split('/').LastOrDefault();
                }
            }

            record.LastActivityAt = Max(record.LastCommitAt, TryGetWriteTime(candidate.Path));

            if (options.MeasureSizes)
            {
                var (total, artifacts) = SizeProbe.Measure(candidate.Path, cancellationToken: cancellationToken);
                record.SizeBytes = total;
                record.ArtifactBytes = artifacts;
            }

            // Identity across rescans: first-seen date and user intent survive.
            if (matchedPrior[index] is { } prior)
            {
                record.FirstSeenAt = prior.FirstSeenAt;
                if (prior.State == ProjectState.Ignored) record.State = ProjectState.Ignored;

                // User-owned annotations and overrides follow the project, not the files on disk.
                record.Tags = prior.Tags is null ? [] : [.. prior.Tags];
                record.Note = prior.Note;
                record.ToolOverrides = prior.ToolOverrides is null
                    ? new Dictionary<ToolKind, string>()
                    : new Dictionary<ToolKind, string>(prior.ToolOverrides);

                // Names are cheap to re-derive; only keep a remembered one when it is still
                // a plausible name, otherwise template junk propagates forever.
                if (record.Name is null && prior.Name is not null)
                    record.Name = ParserText.SanitizeName(prior.Name);
            }

            projects.Add(record);
        }

        ApplyInheritance(projects);

        return projects;
    }

    /// <summary>
    /// Workspace inheritance: a child that declares nothing still builds with the parent's
    /// pinned SDK (.nvmrc at the repo root, global.json at the solution root). Only pins are
    /// inherited, only from the nearest ancestor, and only when the child has no opinion of
    /// its own — otherwise a stray root pin would silently override real project metadata.
    /// </summary>
    private static List<FrameworkUse> DetectFrameworks(ProjectContext context) => [.. FrameworkDetector.Detect(context)];

    private static void ApplyInheritance(List<ProjectRecord> projects)
    {
        var active = projects
            .Where(p => p.State == ProjectState.Active)
            .OrderBy(p => p.Path.Length)
            .ToList();

        var separator = Path.DirectorySeparatorChar;

        foreach (var project in active)
        {
            ProjectRecord? parent = null;
            var bestLength = 0;

            foreach (var candidate in active)
            {
                if (ReferenceEquals(candidate, project)) continue;
                if (candidate.Path.Length <= bestLength) continue;
                if (!project.Path.StartsWith(candidate.Path + separator, StringComparison.OrdinalIgnoreCase)) continue;

                parent = candidate;
                bestLength = candidate.Path.Length;
            }

            if (parent is null) continue;

            foreach (var inherited in parent.Requirements.Where(r => r.Strength == RequirementStrength.Pinned))
            {
                if (project.Requirements.Any(r => r.Tool == inherited.Tool)) continue;

                project.Requirements.Add(new Requirement
                {
                    Tool = inherited.Tool,
                    Raw = inherited.Raw,
                    Strength = RequirementStrength.Declared,
                    Precedence = 3,
                    Provenance = new Provenance
                    {
                        Kind = ProvenanceKind.Inferred,
                        FilePath = inherited.Provenance.FilePath,
                        Note = "inherited from " + parent.DisplayName
                    }
                });
            }
        }
    }

    private static List<Ecosystem> BuildEcosystems(DiscoveredDirectory candidate, ProjectContext context)
    {
        var ecosystems = context.Ecosystems.ToList();

        if (ecosystems.Count == 0)
        {
            foreach (var file in candidate.MarkerFiles)
            {
                if (MarkerCatalog.TryClassify(file, out var eco, out _) && !ecosystems.Contains(eco))
                    ecosystems.Add(eco);
            }
        }

        return ecosystems
            .Where(e => e != Ecosystem.Container)
            .OrderBy(e => e)
            .ToList();
    }

    private static List<MarkerHit> BuildMarkers(DiscoveredDirectory candidate)
    {
        var markers = new List<MarkerHit>(candidate.MarkerFiles.Count + candidate.MarkerDirectories.Count);
        foreach (var file in candidate.MarkerFiles)
        {
            candidate.MarkerFileMetadata.TryGetValue(file, out var metadata);
            markers.Add(new MarkerHit
            {
                RelPath = file,
                Strong = MarkerCatalog.Strong.ContainsKey(file),
                Ecosystem = MarkerCatalog.TryClassify(file, out var eco, out _) ? eco : null,
                SizeBytes = metadata?.SizeBytes,
                LastWriteTimeUtcTicks = metadata?.LastWriteTimeUtcTicks
            });
        }

        foreach (var directory in candidate.MarkerDirectories)
            markers.Add(new MarkerHit { RelPath = directory, Strong = false });

        return markers;
    }

    private static bool CanReuseParse(DiscoveredDirectory candidate, List<MarkerHit> currentMarkers, ProjectRecord prior)
    {
        if (prior.ParserVersion != ParserVersion) return false;
        if (HasBlockingParseFailure(prior.Diagnostics)) return false;

        // Unreadable marker metadata means we cannot prove the file is unchanged.
        foreach (var file in candidate.MarkerFiles)
        {
            if (!candidate.MarkerFileMetadata.ContainsKey(file)) return false;
        }

        if (currentMarkers.Count != prior.Markers.Count) return false;

        var previousByPath = new Dictionary<string, MarkerHit>(StringComparer.Ordinal);
        foreach (var hit in prior.Markers)
        {
            if (string.IsNullOrEmpty(hit.RelPath) || !previousByPath.TryAdd(hit.RelPath, hit)) return false;
        }

        foreach (var hit in currentMarkers)
        {
            if (!previousByPath.Remove(hit.RelPath, out var old)) return false;
            if (old.Strong != hit.Strong || old.Ecosystem != hit.Ecosystem) return false;
            if (old.SizeBytes != hit.SizeBytes || old.LastWriteTimeUtcTicks != hit.LastWriteTimeUtcTicks) return false;
        }

        return previousByPath.Count == 0;
    }

    private static bool HasCompleteMarkerMetadata(DiscoveredDirectory candidate)
    {
        foreach (var file in candidate.MarkerFiles)
        {
            if (!candidate.MarkerFileMetadata.ContainsKey(file)) return false;
        }

        return true;
    }

    private static bool HasBlockingParseFailure(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Any(d => d.Code is "input-unreadable" or "parser-failed");

    private static bool IsInherited(Requirement requirement) =>
        requirement.Provenance.Kind == ProvenanceKind.Inferred &&
        requirement.Provenance.Note is not null &&
        requirement.Provenance.Note.StartsWith("inherited from ", StringComparison.Ordinal);

    private static Requirement CloneRequirement(Requirement requirement) => new()
    {
        Tool = requirement.Tool,
        Raw = requirement.Raw,
        Strength = requirement.Strength,
        Precedence = requirement.Precedence,
        RollForward = requirement.RollForward,
        Provenance = CloneProvenance(requirement.Provenance)
    };

    private static FrameworkUse CloneFramework(FrameworkUse framework) => new()
    {
        Id = framework.Id,
        Name = framework.Name,
        Ecosystem = framework.Ecosystem,
        Version = framework.Version,
        Provenance = CloneProvenance(framework.Provenance)
    };

    private static Provenance CloneProvenance(Provenance provenance) => new()
    {
        Kind = provenance.Kind,
        FilePath = provenance.FilePath,
        Line = provenance.Line,
        Key = provenance.Key,
        Note = provenance.Note
    };

    private static Diagnostic CloneDiagnostic(Diagnostic diagnostic, string projectPath) => new()
    {
        Severity = diagnostic.Severity,
        Code = diagnostic.Code,
        Message = diagnostic.Message,
        ProjectKey = projectPath,
        FilePath = diagnostic.FilePath,
        Line = diagnostic.Line
    };

    /// <summary>
    /// Fallback project key: the normalized absolute path. Used for projects without a git
    /// remote and for duplicate clones whose remote identity is ambiguous. Deterministic and
    /// stable for same-path rescans, but a rename or move changes it.
    /// </summary>
    internal static string MakeKey(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }

    /// <summary>
    /// Primary project key: normalized git remote origin plus the project's slash-separated
    /// subpath inside that repository (empty for the repository root). Survives folder moves.
    /// </summary>
    internal static string MakeGitKey(string normalizedRemote, string relativeSubpath)
    {
        var remote = normalizedRemote.Replace('\\', '/').Trim().TrimEnd('/');
        var subpath = relativeSubpath.Replace('\\', '/').Trim('/');
        return subpath.Length == 0 ? "git:" + remote : "git:" + remote + "#" + subpath;
    }

    private static StringComparer GitPathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static (GitProjectInfo? Info, string? GitKey) InspectGit(string projectPath, Dictionary<string, GitProjectInfo> cache)
    {
        var repoRoot = FindGitRoot(projectPath);
        if (repoRoot is null) return (null, null);

        if (!cache.TryGetValue(repoRoot, out var info))
        {
            info = GitInfo.Read(repoRoot, new PhysicalProjectFileSystem(repoRoot));
            cache[repoRoot] = info;
        }

        if (string.IsNullOrWhiteSpace(info.Remote)) return (info, null);
        return (info, MakeGitKey(info.Remote, RelativeSubpath(repoRoot, projectPath)));
    }

    private static string? FindGitRoot(string path)
    {
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            while (!string.IsNullOrEmpty(directory))
            {
                var marker = Path.Combine(directory, ".git");
                if (Directory.Exists(marker) || File.Exists(marker)) return directory;

                var parent = Path.GetDirectoryName(directory);
                if (string.IsNullOrEmpty(parent) ||
                    string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase))
                    return null;

                directory = Path.TrimEndingDirectorySeparator(parent);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return null;
    }

    private static string RelativeSubpath(string repoRoot, string projectPath)
    {
        try
        {
            var relative = Path.GetRelativePath(repoRoot, projectPath);
            if (relative is "." or "") return "";

            var normalized = relative.Replace('\\', '/').Trim('/');
            return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    private sealed class CandidateIdentity
    {
        public required DiscoveredDirectory Candidate { get; init; }
        public required string PathKey { get; init; }
        public string? GitKey { get; init; }
        public GitProjectInfo? Git { get; init; }
        public string Key { get; set; } = "";
    }

    private static string ResolveRealPath(string path)
    {
        try
        {
            var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName ?? path;
        }
        catch
        {
            return path;
        }
    }

    private static DateTimeOffset? TryGetWriteTime(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path); }
        catch { return null; }
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : (a > b ? a : b);
}
