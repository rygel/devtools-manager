using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevTools.Core.Constraints;
using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>One committed <c>devtools.lock</c> document, as written by <c>devtools export --format lock</c>.</summary>
public sealed class SyncLockfile
{
    public const int CurrentSchema = 1;

    public int Schema { get; init; } = CurrentSchema;
    public DateTimeOffset? GeneratedAt { get; init; }
    public IReadOnlyDictionary<ToolKind, string> Toolchains { get; init; } = new Dictionary<ToolKind, string>();
    public IReadOnlyList<SyncLockfileProject> Projects { get; init; } = [];
}

public sealed class SyncLockfileProject
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public IReadOnlyDictionary<ToolKind, string> Requires { get; init; } = new Dictionary<ToolKind, string>();
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Path : Name;
}

/// <summary>Reads and validates the JSON exported by <c>export --format lock</c>.</summary>
public static class LockfileReader
{
    public const int MaxLockfileBytes = 16 * 1024 * 1024;

    public static SyncLockfile Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                throw new InvalidDataException("lockfile not found: " + path);
            if (new FileInfo(path).Length > MaxLockfileBytes)
                throw new InvalidDataException($"lockfile is larger than {MaxLockfileBytes / (1024 * 1024)} MiB: {path}");

            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("could not read lockfile " + path + ": " + ex.Message, ex);
        }
    }

    public static SyncLockfile Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("lockfile is not valid JSON: " + ex.Message, ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("a devtools lockfile must be a JSON object.");

            return new SyncLockfile
            {
                Schema = ReadSchema(root),
                GeneratedAt = ReadGeneratedAt(root),
                Toolchains = ReadToolchains(root),
                Projects = ReadProjects(root)
            };
        }
    }

    private static int ReadSchema(JsonElement root)
    {
        if (!root.TryGetProperty("schema", out var element)) return SyncLockfile.CurrentSchema;

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var schema))
            throw new InvalidDataException($"lockfile field 'schema' must be an integer (supported: {SyncLockfile.CurrentSchema}).");
        if (schema != SyncLockfile.CurrentSchema)
            throw new InvalidDataException($"unsupported lockfile schema {schema}; this build supports schema {SyncLockfile.CurrentSchema}.");

        return schema;
    }

    private static DateTimeOffset? ReadGeneratedAt(JsonElement root)
    {
        if (!root.TryGetProperty("generatedAt", out var element) || element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("lockfile field 'generatedAt' must be an ISO-8601 date/time string.");

        var text = element.GetString()!;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var generatedAt))
            throw new InvalidDataException($"lockfile field 'generatedAt' is not a valid date/time: '{text}'.");

        return generatedAt;
    }

    private static Dictionary<ToolKind, string> ReadToolchains(JsonElement root)
    {
        var result = new Dictionary<ToolKind, string>();
        if (!root.TryGetProperty("toolchains", out var element) || element.ValueKind == JsonValueKind.Null) return result;
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("lockfile field 'toolchains' must be an object or null.");

        foreach (var property in element.EnumerateObject())
        {
            var tool = ReadTool(property.Name, "toolchains");
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"lockfile toolchains.{property.Name} must be a version string.");

            var version = property.Value.GetString()!.Trim();
            if (version.Length == 0)
                throw new InvalidDataException($"lockfile toolchains.{property.Name} must not be empty.");
            if (!MigrationPlanner.IsValidTarget(version))
                throw new InvalidDataException($"lockfile toolchains.{property.Name} has an invalid version '{version}'; expected an exact version such as 20.11.0.");
            if (!result.TryAdd(tool, version))
                throw new InvalidDataException($"lockfile toolchains lists tool '{property.Name}' more than once.");
        }

        return result;
    }

    private static List<SyncLockfileProject> ReadProjects(JsonElement root)
    {
        var result = new List<SyncLockfileProject>();
        if (!root.TryGetProperty("projects", out var element) || element.ValueKind == JsonValueKind.Null) return result;
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("lockfile field 'projects' must be an array.");

        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var location = $"projects[{index++}]";
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"lockfile {location} must be an object.");

            var name = ReadOptionalString(item, "name", location);
            var path = ReadOptionalString(item, "path", location);
            if (name.Length == 0 && path.Length == 0)
                throw new InvalidDataException($"lockfile {location} must have a non-empty name or path.");

            result.Add(new SyncLockfileProject
            {
                Name = name,
                Path = path,
                Requires = ReadRequires(item, location)
            });
        }

        return result;
    }

    private static string ReadOptionalString(JsonElement item, string propertyName, string location)
    {
        if (!item.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null) return "";
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"lockfile {location}.{propertyName} must be a string.");
        return element.GetString()!.Trim();
    }

    private static Dictionary<ToolKind, string> ReadRequires(JsonElement item, string location)
    {
        var result = new Dictionary<ToolKind, string>();
        if (!item.TryGetProperty("requires", out var element) || element.ValueKind == JsonValueKind.Null) return result;
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"lockfile {location}.requires must be an object.");

        foreach (var property in element.EnumerateObject())
        {
            var path = $"{location}.requires.{property.Name}";
            var tool = ReadTool(property.Name, location + ".requires");
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"lockfile {path} must be a version constraint string.");

            var value = property.Value.GetString()!.Trim();
            if (value.Length == 0)
                throw new InvalidDataException($"lockfile {path} must not be empty.");

            var constraint = ParseLockConstraint(tool, value);
            if (constraint.Kind == ConstraintKind.Unknown)
                throw new InvalidDataException($"lockfile {path} has an invalid version '{value}': {constraint.Reason ?? "not a recognisable version or range"}.");
            if (!result.TryAdd(tool, value))
                throw new InvalidDataException($"lockfile {location}.requires lists tool '{property.Name}' more than once.");
        }

        return result;
    }

    private static ToolKind ReadTool(string name, string location)
    {
        if (!ToolKinds.TryParse(name, out var tool))
            throw new InvalidDataException($"lockfile {location} names unknown tool '{name}'.");
        return tool;
    }

    /// <summary>
    /// <c>Constraint.Display()</c> writes LTS constraints as "LTS name" or "any LTS", which
    /// <see cref="ConstraintParser"/> does not accept as input on its own.
    /// </summary>
    internal static Constraint ParseLockConstraint(ToolKind tool, string raw)
    {
        var text = raw.Trim();
        if (text.Equals("any LTS", StringComparison.OrdinalIgnoreCase)) return Constraint.LtsOf(null, raw);
        if (text.StartsWith("LTS ", StringComparison.OrdinalIgnoreCase))
        {
            var name = text[4..].Trim();
            return name.Length == 0 ? Constraint.LtsOf(null, raw) : Constraint.LtsOf(name, raw);
        }

        return ConstraintParser.Parse(tool, raw);
    }
}

public enum SyncDriftKind
{
    MissingToolchain,
    ToolchainVersionMismatch,
    ProjectNotIndexed,
    ProjectRequirementMissing,
    ProjectRequirementMismatch
}

public sealed class SyncDrift
{
    public SyncDriftKind Kind { get; init; }
    public ToolKind? Tool { get; init; }
    public string? Expected { get; init; }
    public string? Actual { get; init; }
    public string? ProjectName { get; init; }
    public string? ProjectPath { get; init; }
    public string Description { get; init; } = "";
}

public sealed class SyncProjectEdit
{
    public ToolKind Tool { get; init; }
    public string Target { get; init; } = "";
    public FileEdit Edit { get; init; } = new();
    public string FullPath => Edit.FullPath;
    public string ProjectName => Edit.ProjectName;
    public string RelativePath => Edit.RelativePath;
}

public sealed class SyncPlan
{
    public required SyncLockfile Lockfile { get; init; }
    public List<SyncDrift> Drift { get; init; } = [];
    public List<PlannedStep> InstallSteps { get; init; } = [];
    public List<SyncProjectEdit> ProjectEdits { get; init; } = [];
    public List<string> ReportedOnly { get; init; } = [];
    public List<string> Skipped { get; init; } = [];

    public string Token => SyncPlanner.Fingerprint(this);
    public bool HasDrift => Drift.Count > 0;
    public bool IsEmpty => InstallSteps.Count == 0 && ProjectEdits.Count == 0;
}

/// <summary>
/// Compares a lockfile with the current index and builds a plan from the existing planners:
/// exact installs come from <see cref="InstallPlanner"/>, project pin updates from
/// <see cref="MigrationPlanner"/> (existing native files only). Never writes anything.
/// </summary>
public static class SyncPlanner
{
    public static SyncPlan Build(IndexSnapshot snapshot, SyncLockfile lockfile) =>
        Build(MachineView.Build(snapshot), lockfile, null);

    public static SyncPlan Build(MachineView view, SyncLockfile lockfile) =>
        Build(view, lockfile, null);

    internal static SyncPlan Build(MachineView view, SyncLockfile lockfile,
        Func<ToolKind, IReadOnlyList<Toolchain>, string>? chooseManager)
    {
        var plan = new SyncPlan { Lockfile = lockfile };
        var snapshot = view.Snapshot;

        var allByTool = snapshot.Toolchains
            .GroupBy(toolchain => toolchain.Tool)
            .ToDictionary(group => group.Key, group => group.ToList());
        var healthyByTool = snapshot.Toolchains
            .Where(toolchain => toolchain.Health == ToolchainHealth.Ok && !toolchain.Stale && toolchain.Parsed is not null)
            .GroupBy(toolchain => toolchain.Tool)
            .ToDictionary(group => group.Key, group => group.ToList());

        foreach (var (tool, version) in lockfile.Toolchains
                     .OrderBy(pair => ToolKinds.Display(pair.Key), StringComparer.Ordinal))
        {
            var desired = LockfileReader.ParseLockConstraint(tool, version);
            healthyByTool.TryGetValue(tool, out var installed);
            installed ??= [];

            if (installed.Any(toolchain => desired.Satisfies(toolchain.Parsed!, tool))) continue;

            if (installed.Count == 0)
            {
                plan.Drift.Add(new SyncDrift
                {
                    Kind = SyncDriftKind.MissingToolchain,
                    Tool = tool,
                    Expected = version,
                    Description = $"missing toolchain: {ToolKinds.Display(tool)} {version} is not installed"
                });
            }
            else
            {
                var actual = string.Join(", ", installed
                    .Select(toolchain => toolchain.Version)
                    .OrderBy(value => value, StringComparer.Ordinal));
                plan.Drift.Add(new SyncDrift
                {
                    Kind = SyncDriftKind.ToolchainVersionMismatch,
                    Tool = tool,
                    Expected = version,
                    Actual = actual,
                    Description = $"version mismatch: {ToolKinds.Display(tool)} {version} required, installed {actual}"
                });
            }

            IReadOnlyList<Toolchain> toolchains = allByTool.TryGetValue(tool, out var found) ? found : [];
            var manager = chooseManager is not null ? chooseManager(tool, toolchains) : ChooseManager(tool, toolchains);
            var step = InstallPlanner.BuildStep(new MissingToolchain
            {
                Tool = tool,
                Constraint = version,
                SuggestedVersion = version,
                RequiresVersionChoice = false
            }, manager);

            plan.InstallSteps.Add(ApplyExactManualVersion(step, version));
        }

        var editsByPath = new Dictionary<string, SyncProjectEdit>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var lockProject in lockfile.Projects)
        {
            var indexed = FindProject(snapshot, lockProject);
            if (indexed is null)
            {
                plan.Drift.Add(new SyncDrift
                {
                    Kind = SyncDriftKind.ProjectNotIndexed,
                    ProjectName = lockProject.DisplayName,
                    ProjectPath = lockProject.Path,
                    Description = $"project not indexed: {lockProject.DisplayName}" +
                                  (lockProject.Path.Length > 0 ? " (" + lockProject.Path + ")" : "")
                });
                plan.ReportedOnly.Add($"{lockProject.DisplayName}: project is not indexed on this machine; reported only");
                continue;
            }

            foreach (var (tool, lockValue) in lockProject.Requires
                         .OrderBy(pair => ToolKinds.Display(pair.Key), StringComparer.Ordinal))
            {
                var desired = LockfileReader.ParseLockConstraint(tool, lockValue);
                var current = indexed.Requirements
                    .Where(requirement => requirement.Tool == tool && requirement.Strength <= RequirementStrength.Declared)
                    .OrderBy(requirement => requirement.Precedence)
                    .ThenBy(requirement => requirement.Strength)
                    .FirstOrDefault();

                if (current is null)
                {
                    plan.Drift.Add(new SyncDrift
                    {
                        Kind = SyncDriftKind.ProjectRequirementMissing,
                        Tool = tool,
                        Expected = lockValue,
                        ProjectName = indexed.DisplayName,
                        ProjectPath = indexed.Path,
                        Description = $"project {indexed.DisplayName}: {ToolKinds.Display(tool)} {lockValue} is not declared"
                    });
                    plan.ReportedOnly.Add($"{indexed.DisplayName}: {ToolKinds.Display(tool)} is not declared; reported only");
                    continue;
                }

                if (string.Equals(desired.Display(), current.Constraint.Display(), StringComparison.OrdinalIgnoreCase))
                    continue;

                plan.Drift.Add(new SyncDrift
                {
                    Kind = SyncDriftKind.ProjectRequirementMismatch,
                    Tool = tool,
                    Expected = lockValue,
                    Actual = current.Constraint.Display(),
                    ProjectName = indexed.DisplayName,
                    ProjectPath = indexed.Path,
                    Description = $"project {indexed.DisplayName}: {ToolKinds.Display(tool)} {lockValue} required, declares {current.Constraint.Display()}"
                });

                var target = PinTarget(lockValue, desired);
                if (target is null)
                {
                    plan.ReportedOnly.Add($"{indexed.DisplayName}: {ToolKinds.Display(tool)} {lockValue} is not an exact pin; reported only");
                    continue;
                }

                if (indexed.State != ProjectState.Active || indexed.Stale)
                {
                    plan.ReportedOnly.Add($"{indexed.DisplayName}: project is not active and current in the index; reported only");
                    continue;
                }

                if (MigrationPlanner.FilesFor(tool).Count == 0)
                {
                    plan.ReportedOnly.Add($"{indexed.DisplayName}: migrate has no native pin editor for {ToolKinds.Display(tool)}; reported only");
                    continue;
                }

                var migration = MigrationPlanner.Plan([indexed], new MigrationOptions
                {
                    Tool = tool,
                    Target = target
                });

                foreach (var skipped in migration.Skipped) plan.Skipped.Add(skipped);
                if (migration.Edits.Count == 0)
                {
                    plan.ReportedOnly.Add($"{indexed.DisplayName}: no existing native pin file to update for {ToolKinds.Display(tool)} {target}; reported only");
                    continue;
                }

                foreach (var edit in migration.Edits)
                {
                    var full = Path.GetFullPath(edit.FullPath);
                    var key = OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
                    var candidate = new SyncProjectEdit { Tool = tool, Target = target, Edit = edit };

                    if (editsByPath.TryGetValue(key, out var existing))
                    {
                        if (!string.Equals(existing.Edit.After, edit.After, StringComparison.Ordinal))
                            plan.Skipped.Add($"{indexed.DisplayName}: {edit.RelativePath} — conflicting lockfile pins; kept the first edit");
                        continue;
                    }

                    editsByPath[key] = candidate;
                    plan.ProjectEdits.Add(candidate);
                }
            }
        }

        return plan;
    }

    private static string ChooseManager(ToolKind tool, IReadOnlyList<Toolchain> installed)
    {
        var preference = InstallPlanner.Managers.TryGetValue(tool, out var configured) ? configured : ["manual"];

        foreach (var candidate in preference)
        {
            if (installed.Any(toolchain => string.Equals(toolchain.Manager, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        foreach (var candidate in preference)
        {
            if (InstallPlanner.IsAvailable(candidate)) return candidate;
        }

        return "manual";
    }

    /// <summary>Substitutes the target version into the placeholder hints of existing manual planner steps.</summary>
    private static PlannedStep ApplyExactManualVersion(PlannedStep step, string version)
    {
        if (!step.Manual || step.Hint is null || !step.Hint.Contains("<version>", StringComparison.Ordinal)) return step;

        return new PlannedStep
        {
            Tool = step.Tool,
            Version = step.Version,
            Description = step.Description,
            FileName = step.FileName,
            Arguments = step.Arguments,
            RequiresNetwork = step.RequiresNetwork,
            Manual = step.Manual,
            Hint = step.Hint.Replace("<version>", version, StringComparison.Ordinal),
            Projects = step.Projects
        };
    }

    private static string? PinTarget(string lockValue, Constraint constraint)
    {
        if (constraint.Kind is not (ConstraintKind.Exact or ConstraintKind.Toolchain)) return null;

        var value = lockValue.Trim();
        if (MigrationPlanner.IsValidTarget(value)) return value;
        return constraint.Exact is not null && MigrationPlanner.IsValidTarget(constraint.Exact.ToString())
            ? constraint.Exact.ToString()
            : null;
    }

    private static ProjectRecord? FindProject(IndexSnapshot snapshot, SyncLockfileProject lockProject)
    {
        if (lockProject.Path.Length > 0)
        {
            var byPath = snapshot.Projects.FirstOrDefault(project => SamePath(project.Path, lockProject.Path));
            if (byPath is not null) return byPath;
        }

        if (lockProject.Name.Length > 0)
        {
            var matches = snapshot.Projects
                .Where(project => string.Equals(project.DisplayName, lockProject.Name, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToList();
            if (matches.Count == 1) return matches[0];
        }

        return null;
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }

    private static bool SamePath(string left, string right) =>
        left.Length > 0 && right.Length > 0 &&
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.Ordinal);

    internal static string Fingerprint(SyncPlan plan)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("devtools-sync-v1");
            writer.Write(plan.Lockfile.Schema);
            writer.Write(plan.Lockfile.GeneratedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "");

            foreach (var (tool, version) in plan.Lockfile.Toolchains
                         .OrderBy(pair => ToolKinds.Display(pair.Key), StringComparer.Ordinal))
            {
                writer.Write((int)tool);
                writer.Write(version);
            }

            foreach (var project in plan.Lockfile.Projects
                         .OrderBy(project => project.Path, StringComparer.Ordinal)
                         .ThenBy(project => project.Name, StringComparer.Ordinal))
            {
                writer.Write(project.Name);
                writer.Write(project.Path);
                foreach (var (tool, value) in project.Requires
                             .OrderBy(pair => ToolKinds.Display(pair.Key), StringComparer.Ordinal))
                {
                    writer.Write((int)tool);
                    writer.Write(value);
                }
            }

            writer.Write(InstallPlanner.Fingerprint(plan.InstallSteps));

            foreach (var edit in plan.ProjectEdits.OrderBy(edit => edit.FullPath, StringComparer.Ordinal))
            {
                writer.Write(edit.Tool.ToString());
                writer.Write(edit.Target);
                writer.Write(edit.Edit.ProjectPath);
                writer.Write(edit.Edit.RelativePath);
                writer.Write(edit.Edit.Before);
                writer.Write(edit.Edit.After);
                writer.Write(edit.Edit.Change);
            }

            foreach (var note in plan.ReportedOnly.Order(StringComparer.Ordinal)) writer.Write(note);
            foreach (var note in plan.Skipped.Order(StringComparer.Ordinal)) writer.Write(note);
            foreach (var drift in plan.Drift.OrderBy(item => item.Description, StringComparer.Ordinal))
                writer.Write(drift.Description);
        }

        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()))[..16];
    }
}
