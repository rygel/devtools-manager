using System.Text.Json;
using System.Text.RegularExpressions;
using DevTools.Core.Constraints;
using DevTools.Core.Model;

namespace DevTools.Scan.Parsers;

/// <summary>
/// Compares the runtimes named by a project's Dockerfile base images and devcontainer
/// image/feature declarations with the project's own tool declarations. Container versions are
/// advisory: they never become local toolchain requirements or change precedence. Only literal
/// concrete tags and feature versions are read; variables, expressions, untagged images and
/// floating references are skipped rather than guessed.
/// </summary>
public sealed partial class ContainerParser : IProjectParser
{
    private const string DevcontainerDirectory = ".devcontainer";

    public string Id => "container";

    // Not tied to one ecosystem: the scanner runs this parser for every project.
    public Ecosystem Ecosystem => Ecosystem.Container;

    [GeneratedRegex(@"^v?(?<version>\d+(?:\.\d+)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ConcreteVersion();

    public void Extract(ProjectContext context)
    {
        // Local declarations are captured first so container entries added below are never compared to each other.
        var local = context.Requirements.Where(r => r.Strength != RequirementStrength.Advisory).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var dockerfile in new[] { "Dockerfile", "Containerfile" })
        {
            if (!context.Fs.FileExists(dockerfile)) continue;
            var text = context.Read(dockerfile);
            if (text is null) continue;

            foreach (var (image, line) in ReadFromImages(text))
            {
                if (!TryParseImage(image, out var tool, out var version)) continue;
                Record(context, local, seen, tool, version, dockerfile, line, "FROM", "Dockerfile base image");
            }
        }

        foreach (var path in DevcontainerFiles(context))
        {
            var text = context.Read(path);
            if (text is null) continue;

            using var doc = JsonHelper.TryParse(text);
            if (doc is null)
            {
                context.Warn("invalid-manifest", "devcontainer.json could not be parsed as JSON", path);
                continue;
            }

            ParseDevcontainer(context, local, seen, path, text, doc.RootElement);
        }
    }

    private static void ParseDevcontainer(
        ProjectContext context,
        List<Requirement> local,
        HashSet<string> seen,
        string path,
        string text,
        JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        if (JsonHelper.GetText(root, "image") is { } image && TryParseImage(image, out var tool, out var version))
        {
            var line = JsonLine(text, "image", 0);
            Record(context, local, seen, tool, version, path, line, "image", "devcontainer");
        }

        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Object) return;

        foreach (var feature in features.EnumerateObject())
        {
            if (!TryFeatureTool(feature.Name, out var featureTool)) continue;
            if (feature.Value.ValueKind != JsonValueKind.Object) continue;
            if (!TryFeatureVersion(feature.Value, out var featureVersion)) continue;

            var keyIndex = FindJsonString(text, feature.Name, 0);
            var versionIndex = keyIndex >= 0 ? FindJsonString(text, "version", keyIndex) : -1;
            var line = versionIndex >= 0 ? ParserText.LineOf(text, versionIndex)
                : keyIndex >= 0 ? ParserText.LineOf(text, keyIndex)
                : 0;

            Record(context, local, seen, featureTool, featureVersion, path, line,
                $"features.{feature.Name}.version", "devcontainer");
        }
    }

    private static void Record(
        ProjectContext context,
        List<Requirement> local,
        HashSet<string> seen,
        ToolKind tool,
        string version,
        string path,
        int line,
        string key,
        string source)
    {
        // A container may carry runtimes unrelated to the project (a database image, a docs stage);
        // only tools the project already uses are recorded as advisory declarations.
        if (!context.Ecosystems.Contains(ToolKinds.EcosystemOf(tool)) && !local.Any(r => r.Tool == tool)) return;

        // The same runtime/version is usually repeated across stages or features; one entry is enough.
        if (!seen.Add(tool + "|" + version)) return;

        context.Requirements.Add(Requirement.Advisory(tool, version, Provenance.FileOf(path, line, key)));
        ReportDrift(context, local, tool, version, path, line, source);
    }

    private static void ReportDrift(
        ProjectContext context,
        List<Requirement> local,
        ToolKind tool,
        string value,
        string path,
        int line,
        string source)
    {
        var container = ConstraintParser.Parse(tool, value);
        foreach (var requirement in local.Where(r => r.Tool == tool))
        {
            var declared = ConstraintParser.Parse(tool, requirement.Raw);
            if (!DriftComparison.Conflicts(container, declared, tool)) continue;

            context.Diagnostics.Add(Diagnostic.Warn(ProjectRecord.ContainerDriftCode,
                $"{source} declares {ToolKinds.Display(tool)} {value} ({path}:{line}) but the project declares {requirement.Raw} ({requirement.Provenance.Describe()})",
                context.Directory, path, line));
            return;
        }
    }

    private static IEnumerable<string> DevcontainerFiles(ProjectContext context)
    {
        var paths = new List<string>();
        if (context.Fs.FileExists(".devcontainer.json")) paths.Add(".devcontainer.json");
        if (context.Fs.FileExists(".devcontainer/devcontainer.json")) paths.Add(".devcontainer/devcontainer.json");

        if (context.Fs.DirectoryExists(DevcontainerDirectory))
        {
            foreach (var child in context.Fs.ListDirectories(DevcontainerDirectory).OrderBy(n => n, StringComparer.Ordinal))
            {
                var path = DevcontainerDirectory + "/" + child + "/devcontainer.json";
                if (context.Fs.FileExists(path)) paths.Add(path);
            }
        }

        return paths.Distinct(StringComparer.Ordinal);
    }

    private static IEnumerable<(string Image, int Line)> ReadFromImages(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var index = 0;
        while (index < lines.Length)
        {
            var lineNumber = index + 1;
            var current = lines[index].TrimEnd('\r');
            index++;

            while (current.TrimEnd().EndsWith('\\') && index < lines.Length)
            {
                current = current.TrimEnd();
                current = current[..^1] + " " + lines[index].Trim();
                index++;
            }

            var trimmed = current.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (!trimmed.StartsWith("FROM", StringComparison.OrdinalIgnoreCase)) continue;

            var after = trimmed[4..];
            if (after.Length == 0 || !char.IsWhiteSpace(after[0])) continue;

            var tokens = after.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var tokenIndex = 0;
            while (tokenIndex < tokens.Length && tokens[tokenIndex].StartsWith("--", StringComparison.Ordinal)) tokenIndex++;
            if (tokenIndex >= tokens.Length) continue;

            yield return (tokens[tokenIndex], lineNumber);
        }
    }

    internal static bool TryParseImage(string image, out ToolKind tool, out string version)
    {
        tool = default;
        version = "";

        var reference = image.Trim();
        if (reference.Length == 0) return false;
        if (reference.IndexOfAny(['$', '{', '}']) >= 0) return false;
        if (reference.Any(char.IsWhiteSpace)) return false;

        var at = reference.IndexOf('@');
        if (at >= 0) reference = reference[..at];
        if (reference.Length == 0) return false;

        var slash = reference.LastIndexOf('/');
        var colon = reference.LastIndexOf(':');
        string repository;
        string tag;
        if (colon > slash)
        {
            repository = reference[..colon];
            tag = reference[(colon + 1)..];
        }
        else
        {
            repository = reference;
            tag = "";
        }

        // Untagged images move with whatever the registry serves next; there is no version to compare.
        if (tag.Length == 0) return false;
        if (!TryRepositoryTool(repository, out tool)) return false;

        var tokens = tag.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;

        // Devcontainer images prefix the tag with their own image generation, e.g. "1-20-bookworm".
        var versionIndex = 0;
        if (IsDevcontainerRepository(repository) && tokens.Length >= 2 && tokens[0] is "0" or "1" or "2")
            versionIndex = 1;

        if (!TryNormalizeConcreteVersion(tokens[versionIndex], out version)) return false;
        for (var i = versionIndex + 1; i < tokens.Length; i++)
        {
            if (IsPrereleaseToken(tokens[i])) return false;
        }

        return true;
    }

    private static bool TryFeatureTool(string featureId, out ToolKind tool)
    {
        tool = default;
        var id = featureId.Trim();
        if (id.Length == 0 || id.StartsWith('.') || id.Contains('$', StringComparison.Ordinal)) return false;

        var slash = id.LastIndexOf('/');
        var segment = slash >= 0 ? id[(slash + 1)..] : id;
        var at = segment.IndexOf('@');
        if (at >= 0) segment = segment[..at];
        var colon = segment.LastIndexOf(':');
        if (colon >= 0) segment = segment[..colon];

        return TryToolName(segment, out tool);
    }

    private static bool TryFeatureVersion(JsonElement options, out string version)
    {
        version = "";
        if (!options.TryGetProperty("version", out var value)) return false;

        string? raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };

        return TryNormalizeConcreteVersion(raw, out version);
    }

    private static bool TryNormalizeConcreteVersion(string? raw, out string version)
    {
        version = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var match = ConcreteVersion().Match(raw.Trim());
        if (!match.Success) return false;

        version = match.Groups["version"].Value;
        return true;
    }

    private static bool TryRepositoryTool(string repository, out ToolKind tool)
    {
        tool = default;
        var lower = repository.Trim().ToLowerInvariant();
        if (lower.Length == 0) return false;

        if (lower.EndsWith("/dotnet/sdk", StringComparison.Ordinal) || lower == "dotnet/sdk")
        {
            tool = ToolKind.DotNetSdk;
            return true;
        }

        var segments = lower.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        var last = segments[^1];

        if (last is "javascript-node" or "typescript-node") last = "node";

        if (last.Contains("openjdk", StringComparison.Ordinal) ||
            last.Contains("temurin", StringComparison.Ordinal) ||
            last.Contains("corretto", StringComparison.Ordinal) ||
            last.Contains("sapmachine", StringComparison.Ordinal) ||
            last.Contains("liberica", StringComparison.Ordinal) ||
            last.Contains("semeru", StringComparison.Ordinal) ||
            last.Contains("dragonwell", StringComparison.Ordinal) ||
            last.Contains("graalvm", StringComparison.Ordinal))
        {
            tool = ToolKind.Jdk;
            return true;
        }

        if (!TryToolName(last, out tool)) return false;
        return true;
    }

    private static bool TryToolName(string name, out ToolKind tool)
    {
        switch (name.ToLowerInvariant())
        {
            case "node": case "nodejs":
                tool = ToolKind.Node;
                return true;
            case "python":
                tool = ToolKind.Python;
                return true;
            case "golang": case "go":
                tool = ToolKind.Go;
                return true;
            case "openjdk": case "jdk": case "java": case "eclipse-temurin": case "temurin":
            case "amazoncorretto": case "corretto": case "sapmachine": case "graalvm":
            case "semeru": case "ibm-semeru-runtimes": case "dragonwell":
                tool = ToolKind.Jdk;
                return true;
            case "dotnet": case "dotnet-sdk":
                tool = ToolKind.DotNetSdk;
                return true;
            case "rust":
                tool = ToolKind.Rustc;
                return true;
            case "ruby":
                tool = ToolKind.Ruby;
                return true;
            case "php":
                tool = ToolKind.Php;
                return true;
            case "dart":
                tool = ToolKind.Dart;
                return true;
            case "elixir":
                tool = ToolKind.Elixir;
                return true;
            case "swift":
                tool = ToolKind.Swift;
                return true;
            case "crystal":
                tool = ToolKind.Crystal;
                return true;
            case "gleam":
                tool = ToolKind.Gleam;
                return true;
            case "nim":
                tool = ToolKind.Nim;
                return true;
            case "julia":
                tool = ToolKind.Julia;
                return true;
            case "r-base": case "r":
                tool = ToolKind.R;
                return true;
            case "haskell": case "ghc":
                tool = ToolKind.Ghc;
                return true;
            case "ocaml":
                tool = ToolKind.Ocaml;
                return true;
            case "perl":
                tool = ToolKind.Perl;
                return true;
            case "lua":
                tool = ToolKind.Lua;
                return true;
            default:
                tool = default;
                return false;
        }
    }

    private static bool IsDevcontainerRepository(string repository)
    {
        var lower = repository.Trim().ToLowerInvariant();
        return lower.StartsWith("mcr.microsoft.com/devcontainers/", StringComparison.Ordinal) ||
               lower.StartsWith("mcr.microsoft.com/vscode/devcontainers/", StringComparison.Ordinal);
    }

    private static bool IsPrereleaseToken(string token) =>
        token.StartsWith("rc", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("alpha", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("beta", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("preview", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("nightly", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("snapshot", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("canary", StringComparison.OrdinalIgnoreCase);

    private static int JsonLine(string text, string property, int startIndex)
    {
        var index = FindJsonString(text, property, startIndex);
        return index < 0 ? 0 : ParserText.LineOf(text, index);
    }

    private static int FindJsonString(string text, string value, int startIndex)
    {
        var needle = "\"" + value + "\"";
        return text.IndexOf(needle, startIndex, StringComparison.Ordinal);
    }
}
