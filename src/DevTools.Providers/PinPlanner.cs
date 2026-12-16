using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevTools.Core.Model;

namespace DevTools.Providers;

public enum PinPlanStatus
{
    Planned,
    Unchanged,
    Refused
}

/// <summary>
/// One reviewed native pin-file edit for a single indexed project. Refusals carry a reason and
/// never produce a writable edit.
/// </summary>
public sealed class PinPlan
{
    public PinPlanStatus Status { get; init; }
    public string Error { get; init; } = "";
    public ToolKind Tool { get; init; }
    public string Target { get; init; } = "";
    public string ProjectName { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public FileEdit? Edit { get; init; }
    public string Fingerprint { get; init; } = "";

    public bool IsRefused => Status == PinPlanStatus.Refused;
    public bool IsUnchanged => Status == PinPlanStatus.Unchanged;
    public bool IsPlanned => Status == PinPlanStatus.Planned;
    public bool CreatesFile => Edit?.CreatesFile == true;
    public string? FullPath => Edit?.FullPath ?? (RelativePath.Length == 0 ? null : Path.Combine(ProjectPath, RelativePath));
}

/// <summary>
/// Plans creating or updating the native version pin file for one project. Reads the project
/// directory only and never writes: the CLI prints the plan and applies it with a token.
/// </summary>
public static class PinPlanner
{
    public const string SupportedTools = "node, deno, python, jdk, ruby, dotnet, rust";

    public static bool Supports(ToolKind tool) => tool is
        ToolKind.Node or ToolKind.Deno or ToolKind.Python or ToolKind.Jdk or
        ToolKind.Ruby or ToolKind.DotNetSdk or ToolKind.Rustc;

    /// <summary>
    /// The indexed project a pin applies to: the one at <paramref name="requestedPath"/>, or, with no path,
    /// the one at or enclosing the current directory. Stale and ignored projects are refused.
    /// </summary>
    public static ProjectRecord? FindProject(IndexSnapshot snapshot, string? requestedPath, out string error)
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

    public static PinPlan Plan(ProjectRecord project, ToolKind tool, string target)
    {
        var value = (target ?? "").Trim();

        if (!Supports(tool))
            return Refuse(project, tool, value, $"no native pin file is supported for {ToolKinds.Display(tool)}; supported: {SupportedTools}");

        if (string.IsNullOrWhiteSpace(project.Path))
            return Refuse(project, tool, value, "the project has no path");

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Refuse(project, tool, value, "the project path is invalid");
        }

        if (project.Stale)
            return Refuse(project, tool, value, "the project is stale in the index; rescan before pinning", root);
        if (project.State != ProjectState.Active)
            return Refuse(project, tool, value, "the project is ignored; unignore it before pinning", root);
        if (!Directory.Exists(root))
            return Refuse(project, tool, value, "the project directory does not exist", root);
        if (value.Length == 0)
            return Refuse(project, tool, value, "a version is required", root);
        if (!IsValidTarget(tool, value))
        {
            var message = tool == ToolKind.Rustc
                ? "the version must be a Rust version such as 1.85.0, or stable, beta or nightly"
                : "the version must be a version identifier without spaces or control characters";
            return Refuse(project, tool, value, message, root);
        }

        var relative = ".";
        var content = "";
        var isJdk = tool == ToolKind.Jdk;

        if (isJdk)
        {
            var hasJavaVersion = File.Exists(Path.Combine(root, ".java-version"));
            var hasSdkmanrc = File.Exists(Path.Combine(root, ".sdkmanrc"));

            if (hasJavaVersion && hasSdkmanrc)
                return Refuse(project, tool, value, "both .java-version and .sdkmanrc exist; remove one so the JDK pin is unambiguous", root);

            if (hasSdkmanrc)
            {
                if (!value.Contains('-', StringComparison.Ordinal))
                    return Refuse(project, tool, value,
                        "SDKMAN needs a distribution id such as 21.0.2-tem; a bare JDK version such as 25 is ambiguous",
                        root, ".sdkmanrc");
                relative = ".sdkmanrc";
            }
            else if (hasJavaVersion)
            {
                relative = ".java-version";
            }
            else if (value.Contains('-', StringComparison.Ordinal))
            {
                relative = ".sdkmanrc";
                content = $"java={value}\n";
            }
            else
            {
                relative = ".java-version";
                content = value + "\n";
            }
        }
        else
        {
            relative = tool switch
            {
                ToolKind.Node => ".nvmrc",
                ToolKind.Deno => ".dvmrc",
                ToolKind.Python => ".python-version",
                ToolKind.Ruby => ".ruby-version",
                ToolKind.DotNetSdk => "global.json",
                ToolKind.Rustc => "rust-toolchain.toml",
                _ => ""
            };
        }

        var full = Path.Combine(root, relative);
        if (Directory.Exists(full))
            return Refuse(project, tool, value, $"{relative} is a directory", root, relative);

        if (File.Exists(full))
        {
            if (ArtifactCleanup.HasUnsafePath(full))
                return Refuse(project, tool, value, $"{relative} is a symbolic link or unavailable", root, relative);

            var text = MigrationFile.Read(full, out _);
            if (text is null)
                return Refuse(project, tool, value, $"{relative} is unreadable or not valid UTF-8", root, relative);

            var options = new MigrationOptions { Tool = tool, Target = value };
            var result = tool == ToolKind.Rustc
                ? RewriteRustToolchain(text, value)
                : relative switch
                {
                    ".sdkmanrc" => MigrationPlanner.RewriteSdkmanrc(text, options),
                    "global.json" => MigrationPlanner.RewriteGlobalJson(text, options),
                    _ => MigrationPlanner.RewriteFirstLine(text, value, relative)
                };

            if (result.Content is null)
                return Refuse(project, tool, value, $"{relative} cannot be rewritten: {result.Reason}", root, relative);

            if (result.Content == text)
            {
                return new PinPlan
                {
                    Status = PinPlanStatus.Unchanged,
                    Tool = tool,
                    Target = value,
                    ProjectName = project.DisplayName,
                    ProjectPath = root,
                    RelativePath = relative,
                    Fingerprint = Fingerprint(tool, value, root, relative, null)
                };
            }

            var edit = new FileEdit
            {
                ProjectName = project.DisplayName,
                ProjectPath = root,
                RelativePath = relative,
                Before = text,
                After = result.Content,
                Change = result.Description ?? $"{relative} → {value}"
            };

            return new PinPlan
            {
                Status = PinPlanStatus.Planned,
                Tool = tool,
                Target = value,
                ProjectName = project.DisplayName,
                ProjectPath = root,
                RelativePath = relative,
                Edit = edit,
                Fingerprint = Fingerprint(tool, value, root, relative, edit)
            };
        }

        if (ArtifactCleanup.HasUnsafePath(root))
            return Refuse(project, tool, value, "the project path contains a symbolic link or is unavailable", root, relative);

        if (content.Length == 0) content = CreateContent(tool, value);

        var creation = new FileEdit
        {
            ProjectName = project.DisplayName,
            ProjectPath = root,
            RelativePath = relative,
            Before = "",
            After = content,
            CreatesFile = true,
            Change = $"create {relative} → {value}"
        };

        return new PinPlan
        {
            Status = PinPlanStatus.Planned,
            Tool = tool,
            Target = value,
            ProjectName = project.DisplayName,
            ProjectPath = root,
            RelativePath = relative,
            Edit = creation,
            Fingerprint = Fingerprint(tool, value, root, relative, creation)
        };
    }

    public static bool IsValidTarget(ToolKind tool, string value)
    {
        if (MigrationPlanner.IsValidTarget(value)) return true;
        if (tool != ToolKind.Rustc) return false;

        return value is "stable" or "beta" or "nightly" ||
               IsDatedNightly(value);
    }

    private static bool IsDatedNightly(string value)
    {
        if (!value.StartsWith("nightly-", StringComparison.Ordinal)) return false;
        var date = value["nightly-".Length..];
        return date.Length == 10 && date[4] == '-' && date[7] == '-' &&
               date.Where((character, index) => index != 4 && index != 7).All(char.IsAsciiDigit);
    }

    private static string CreateContent(ToolKind tool, string target) => tool switch
    {
        ToolKind.DotNetSdk =>
            "{\n  \"sdk\": {\n    \"version\": " + JsonSerializer.Serialize(target) + "\n  }\n}\n",
        ToolKind.Rustc =>
            "[toolchain]\nchannel = " + JsonSerializer.Serialize(target) + "\n",
        _ => target + "\n"
    };

    /// <summary>Rewrites <c>toolchain.channel</c> in a rust-toolchain.toml, preserving everything else.</summary>
    internal static MigrationPlanner.RewriteResult RewriteRustToolchain(string content, string target)
    {
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(newline);
        var table = "";

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith('['))
            {
                var close = trimmed.IndexOf(']');
                table = close > 1 ? trimmed[1..close].Trim() : "";
                continue;
            }

            if (table.Length != 0 && !string.Equals(table, "toolchain", StringComparison.Ordinal)) continue;

            var equals = raw.IndexOf('=');
            if (equals <= 0) continue;

            var key = raw[..equals].Trim().Trim('"');
            if (!string.Equals(key, "channel", StringComparison.Ordinal)) continue;

            var start = equals + 1;
            while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
            if (start >= raw.Length || raw[start] is not ('"' or '\''))
                return new MigrationPlanner.RewriteResult(null, null, "toolchain.channel is not a quoted string");

            var quote = raw[start];
            var end = FindClosingQuote(raw, start + 1, quote);
            if (end < 0)
                return new MigrationPlanner.RewriteResult(null, null, "toolchain.channel string is not terminated");

            var old = raw[(start + 1)..end];
            if (MigrationPlanner.AlreadyOnTarget(old, target))
                return new MigrationPlanner.RewriteResult(content, null, null);

            lines[i] = raw[..start] + quote + target + quote + raw[(end + 1)..];
            return new MigrationPlanner.RewriteResult(
                string.Join(newline, lines),
                $"toolchain.channel {old} → {target}",
                null);
        }

        return new MigrationPlanner.RewriteResult(null, null, "no toolchain.channel entry");
    }

    private static int FindClosingQuote(string line, int start, char quote)
    {
        for (var i = start; i < line.Length; i++)
        {
            if (quote == '"' && line[i] == '\\') { i++; continue; }
            if (line[i] == quote) return i;
        }

        return -1;
    }

    private static string Fingerprint(ToolKind tool, string target, string projectPath, string relative, FileEdit? edit)
    {
        return PlanToken.Compute(writer =>
        {
            writer.Write((int)tool);
            writer.Write(target);
            writer.Write(projectPath);
            writer.Write(relative);
            writer.Write(edit?.CreatesFile ?? false);
            writer.Write(edit?.Before ?? "");
            writer.Write(edit?.After ?? "");
        });
    }

    private static PinPlan Refuse(ProjectRecord project, ToolKind tool, string target, string reason,
        string? projectPath = null, string relative = "") => new()
    {
        Status = PinPlanStatus.Refused,
        Error = reason,
        Tool = tool,
        Target = target,
        ProjectName = project.DisplayName,
        ProjectPath = projectPath ?? project.Path,
        RelativePath = relative
    };
}
