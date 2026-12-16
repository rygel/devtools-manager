using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>
/// Result of loading one TOML provider manifest. Invalid manifests produce diagnostics and a
/// null <see cref="Manifest"/>; nothing here throws for bad user input.
/// </summary>
public sealed class PluginManifestParseResult
{
    public PluginManifest? Manifest { get; init; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; init; } = [];
    public bool Succeeded => Manifest is not null;
}

/// <summary>
/// A declarative provider manifest. One manifest describes one tool: where its install roots
/// live, how versions are read, and optional argv templates for install, pin and activate.
/// Templates are plain argv arrays; no shell ever parses them.
/// </summary>
public sealed class PluginManifest
{
    public const int CurrentSchema = 1;
    public const string InvalidCode = "plugin-invalid";

    public int Schema { get; init; } = CurrentSchema;
    public string Id { get; init; } = "";
    public ToolKind Tool { get; init; }
    public string DisplayName { get; init; } = "";
    public string? Description { get; init; }
    public string Manager { get; init; } = "";

    /// <summary>Expanded, absolute directory paths or per-segment directory globs.</summary>
    public IReadOnlyList<string> Roots { get; init; } = [];

    /// <summary>Concrete prefix of the first root before any wildcard segment.</summary>
    public string PrimaryRoot { get; init; } = "";

    public Regex? DirnamePattern { get; init; }
    public IReadOnlyList<string>? Probe { get; init; }
    public Regex? ProbePattern { get; init; }

    public IReadOnlyList<string>? Install { get; init; }
    public bool InstallRequiresNetwork { get; init; } = true;
    public IReadOnlyList<string>? Pin { get; init; }
    public IReadOnlyList<string>? Activate { get; init; }

    /// <summary>Moves an installed version to the newest release; <c>{version}</c> is the installed version.</summary>
    public IReadOnlyList<string>? Update { get; init; }

    /// <summary>Removes one installed version.</summary>
    public IReadOnlyList<string>? Uninstall { get; init; }

    /// <summary>Makes one installed version the manager's global default.</summary>
    public IReadOnlyList<string>? Default { get; init; }

    public string SourcePath { get; init; } = "";

    public bool HasInstall => Install is not null;

    public bool UsesProbe => Probe is not null;

    public string ToolDisplay => ToolKinds.Display(Tool);

    public string? VersionFromDirectoryName(string directoryName)
    {
        if (DirnamePattern is null) return null;

        try
        {
            var match = DirnamePattern.Match(directoryName);
            return match.Success ? ExtractVersion(match, DirnamePattern) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public string? VersionFromProbeOutput(string? output)
    {
        if (ProbePattern is null || string.IsNullOrWhiteSpace(output)) return null;

        try
        {
            var match = ProbePattern.Match(output);
            return match.Success ? ExtractVersion(match, ProbePattern) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> RenderProbe(string versionDirectory)
    {
        if (Probe is null) throw new InvalidOperationException("This manifest does not declare a probe template.");
        return Render(Probe, version: null, ToolDisplay, versionDirectory);
    }

    public IReadOnlyList<string> RenderInstall(string version)
    {
        if (Install is null) throw new InvalidOperationException("This manifest does not declare an install template.");
        return Render(Install, RequireVersion(version), ToolDisplay, PrimaryRoot);
    }

    public IReadOnlyList<string> RenderPin(string version, string? root = null)
    {
        if (Pin is null) throw new InvalidOperationException("This manifest does not declare a pin template.");
        return Render(Pin, RequireVersion(version), ToolDisplay, root ?? PrimaryRoot);
    }

    public IReadOnlyList<string> RenderActivate(string version, string? root = null)
    {
        if (Activate is null) throw new InvalidOperationException("This manifest does not declare an activate template.");
        return Render(Activate, RequireVersion(version), ToolDisplay, root ?? PrimaryRoot);
    }

    public IReadOnlyList<string> RenderUpdate(string version) => RenderVerb(Update, "update", version);

    public IReadOnlyList<string> RenderUninstall(string version) => RenderVerb(Uninstall, "uninstall", version);

    public IReadOnlyList<string> RenderDefault(string version) => RenderVerb(Default, "default", version);

    private IReadOnlyList<string> RenderVerb(IReadOnlyList<string>? template, string key, string version)
    {
        if (template is null) throw new InvalidOperationException($"This manifest does not declare a {key} template.");
        return Render(template, RequireVersion(version), ToolDisplay, PrimaryRoot);
    }

    public string PinHint(string version) => Pin is null ? "" : FormatCommand(RenderPin(version));

    public string ActivateHint(string version) => Activate is null ? "" : FormatCommand(RenderActivate(version));

    private static string RequireVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("A version is required to render a command template.", nameof(version));

        return version;
    }

    private static string? ExtractVersion(Match match, Regex pattern)
    {
        var groups = pattern.GetGroupNames();
        string value;

        if (groups.Contains("version", StringComparer.Ordinal))
        {
            var named = match.Groups["version"];
            if (!named.Success) return null;
            value = named.Value;
        }
        else
        {
            string? captured = null;
            for (var index = 1; index < match.Groups.Count; index++)
            {
                if (!match.Groups[index].Success) continue;
                captured = match.Groups[index].Value;
                break;
            }

            value = captured ?? match.Value;
        }

        value = value.Trim();
        if (value.Length == 0) return null;
        if (value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character))) return null;
        return value;
    }

    internal static IReadOnlyList<string> Render(IReadOnlyList<string> template, string? version, string tool, string root)
    {
        var rendered = new string[template.Count];
        for (var index = 0; index < template.Count; index++)
        {
            rendered[index] = ReplacePlaceholders(template[index], name => name switch
            {
                "version" => version,
                "tool" => tool,
                "root" => root,
                _ => null
            });
        }

        return rendered;
    }

    private static string ReplacePlaceholders(string argument, Func<string, string?> lookup)
    {
        if (!argument.Contains('{', StringComparison.Ordinal)) return argument;

        var builder = new StringBuilder(argument.Length);
        for (var index = 0; index < argument.Length; index++)
        {
            var current = argument[index];
            if (current == '{')
            {
                var close = argument.IndexOf('}', index + 1);
                if (close > index + 1)
                {
                    var name = argument[(index + 1)..close];
                    var replacement = IsPlaceholderName(name) ? lookup(name) : null;
                    if (replacement is not null)
                    {
                        builder.Append(replacement);
                        index = close;
                        continue;
                    }
                }
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    internal static bool IsPlaceholderName(string name)
    {
        if (name.Length == 0) return false;
        if (!char.IsAsciiLetter(name[0]) && name[0] != '_') return false;
        return name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static string FormatCommand(IReadOnlyList<string> argv) =>
        string.Join(' ', argv.Select(argument =>
            argument.Length == 0 || argument.Any(char.IsWhiteSpace) || argument.Contains('"', StringComparison.Ordinal)
                ? "\"" + argument.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
                : argument));
}

/// <summary>Parses schema-1 TOML provider manifests with strict validation and line diagnostics.</summary>
public static class PluginManifestParser
{
    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        "schema", "id", "tool", "display_name", "description", "manager",
        "roots", "dirname_pattern", "probe", "probe_pattern",
        "install", "install_requires_network", "pin", "activate", "update", "uninstall", "default"
    };

    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PlaceholderToken = new(@"\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    public static PluginManifestParseResult Parse(string text, string sourcePath = "")
    {
        var errors = new List<(int? Line, string Message)>();
        PluginTomlDocument document;

        try
        {
            document = PluginTomlReader.Read(text);
        }
        catch (PluginTomlException exception)
        {
            errors.Add((exception.Line, exception.Message));
            return Failure(errors, sourcePath);
        }

        var values = new Dictionary<string, (PluginTomlValue Value, int Line)>(StringComparer.Ordinal);
        foreach (var entry in document.Entries)
        {
            values[entry.Key] = (entry.Value, entry.Line);
        }

        foreach (var entry in document.Entries)
        {
            if (!KnownKeys.Contains(entry.Key))
                errors.Add((entry.Line, $"unknown key '{entry.Key}'"));
        }

        var schema = RequireInteger(values, "schema", errors);
        if (schema is not null && schema.Value.Value != PluginManifest.CurrentSchema)
            errors.Add((schema.Value.Line, $"schema must be {PluginManifest.CurrentSchema}"));

        var id = RequireString(values, "id", errors);
        if (id is not null)
        {
            if (!IdPattern.IsMatch(id.Value.Value))
                errors.Add((id.Value.Line, "id must start with a letter or digit and contain only letters, digits, '.', '_' or '-' (at most 64 characters)"));
        }

        ToolKind? tool = null;
        var toolEntry = RequireString(values, "tool", errors);
        if (toolEntry is not null)
        {
            if (!ToolKinds.TryParse(toolEntry.Value.Value, out var parsed))
                errors.Add((toolEntry.Value.Line, $"tool '{toolEntry.Value.Value}' is not a known tool name"));
            else
                tool = parsed;
        }

        string? displayName = null;
        if (values.TryGetValue("display_name", out var displayEntry))
        {
            var value = ExpectString(displayEntry.Value, displayEntry.Line, "display_name", errors);
            if (value is not null)
            {
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add((displayEntry.Line, "display_name must not be empty"));
                else
                    displayName = value;
            }
        }

        string? description = null;
        if (values.TryGetValue("description", out var descriptionEntry))
        {
            var value = ExpectString(descriptionEntry.Value, descriptionEntry.Line, "description", errors);
            if (value is not null)
            {
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add((descriptionEntry.Line, "description must not be empty"));
                else
                    description = value;
            }
        }

        string? manager = null;
        if (values.TryGetValue("manager", out var managerEntry))
        {
            var value = ExpectString(managerEntry.Value, managerEntry.Line, "manager", errors);
            if (value is not null)
            {
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add((managerEntry.Line, "manager must not be empty"));
                else
                    manager = value;
            }
        }

        var roots = ParseRoots(values, errors);
        var primaryRoot = roots.Count > 0 ? ConcreteRootPrefix(roots[0]) : "";

        Regex? dirnamePattern = null;
        if (values.TryGetValue("dirname_pattern", out var dirnameEntry))
        {
            var value = ExpectString(dirnameEntry.Value, dirnameEntry.Line, "dirname_pattern", errors);
            if (value is not null)
            {
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add((dirnameEntry.Line, "dirname_pattern must not be empty"));
                else
                    dirnamePattern = CompilePattern(value, dirnameEntry.Line, "dirname_pattern", errors);
            }
        }

        IReadOnlyList<string>? probeTemplate = null;
        if (values.TryGetValue("probe", out var probeEntry))
            probeTemplate = ParseTemplate(probeEntry.Value, probeEntry.Line, "probe", allowVersion: false, errors);

        Regex? probePattern = null;
        if (values.TryGetValue("probe_pattern", out var probePatternEntry))
        {
            var value = ExpectString(probePatternEntry.Value, probePatternEntry.Line, "probe_pattern", errors);
            if (value is not null)
            {
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add((probePatternEntry.Line, "probe_pattern must not be empty"));
                else
                    probePattern = CompilePattern(value, probePatternEntry.Line, "probe_pattern", errors);
            }
        }

        var hasDirnameField = values.ContainsKey("dirname_pattern");
        var hasProbeField = values.ContainsKey("probe");
        if (hasDirnameField && hasProbeField)
        {
            errors.Add((values["probe"].Line, "declare either dirname_pattern or probe, not both"));
        }
        else if (!hasDirnameField && !hasProbeField)
        {
            errors.Add((null, "one of dirname_pattern or probe is required"));
        }

        if (hasProbeField && !values.ContainsKey("probe_pattern"))
            errors.Add((values["probe"].Line, "probe_pattern is required when probe is declared"));
        if (!hasProbeField && values.TryGetValue("probe_pattern", out var strayProbePattern))
            errors.Add((strayProbePattern.Line, "probe_pattern requires probe"));

        IReadOnlyList<string>? install = null;
        if (values.TryGetValue("install", out var installEntry))
            install = ParseTemplate(installEntry.Value, installEntry.Line, "install", allowVersion: true, errors);

        var installRequiresNetwork = true;
        if (values.TryGetValue("install_requires_network", out var networkEntry))
        {
            if (networkEntry.Value.Kind != PluginTomlValueKind.Boolean)
                errors.Add((networkEntry.Line, "install_requires_network must be true or false"));
            else
                installRequiresNetwork = networkEntry.Value.Boolean;
        }

        IReadOnlyList<string>? pin = null;
        if (values.TryGetValue("pin", out var pinEntry))
            pin = ParseTemplate(pinEntry.Value, pinEntry.Line, "pin", allowVersion: true, errors);

        IReadOnlyList<string>? activate = null;
        if (values.TryGetValue("activate", out var activateEntry))
            activate = ParseTemplate(activateEntry.Value, activateEntry.Line, "activate", allowVersion: true, errors);

        IReadOnlyList<string>? update = null;
        if (values.TryGetValue("update", out var updateEntry))
            update = ParseTemplate(updateEntry.Value, updateEntry.Line, "update", allowVersion: true, errors);

        IReadOnlyList<string>? uninstall = null;
        if (values.TryGetValue("uninstall", out var uninstallEntry))
            uninstall = ParseTemplate(uninstallEntry.Value, uninstallEntry.Line, "uninstall", allowVersion: true, errors);

        IReadOnlyList<string>? setDefault = null;
        if (values.TryGetValue("default", out var defaultEntry))
            setDefault = ParseTemplate(defaultEntry.Value, defaultEntry.Line, "default", allowVersion: true, errors);

        if (errors.Count > 0)
            return Failure(errors, sourcePath);

        var manifest = new PluginManifest
        {
            Schema = PluginManifest.CurrentSchema,
            Id = id!.Value.Value,
            Tool = tool!.Value,
            DisplayName = displayName ?? id.Value.Value,
            Description = description,
            Manager = manager ?? id.Value.Value,
            Roots = roots,
            PrimaryRoot = primaryRoot,
            DirnamePattern = dirnamePattern,
            Probe = probeTemplate,
            ProbePattern = probePattern,
            Install = install,
            InstallRequiresNetwork = installRequiresNetwork,
            Pin = pin,
            Activate = activate,
            Update = update,
            Uninstall = uninstall,
            Default = setDefault,
            SourcePath = sourcePath
        };

        return new PluginManifestParseResult { Manifest = manifest };
    }

    /// <summary>
    /// Splits off the concrete path prefix before any wildcard segment, so {root} in an
    /// install/pin/activate template always names a real directory rather than a glob.
    /// </summary>
    public static string ConcreteRootPrefix(string root)
    {
        try
        {
            var pathRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(pathRoot)) return root;

            var rest = root[pathRoot.Length..];
            var segments = rest.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            var combined = pathRoot;
            foreach (var segment in segments)
            {
                if (segment.Contains('*', StringComparison.Ordinal) || segment.Contains('?', StringComparison.Ordinal))
                    break;
                combined = Path.Combine(combined, segment);
            }

            return combined;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return root;
        }
    }

    private static PluginManifestParseResult Failure(IReadOnlyList<(int? Line, string Message)> errors, string sourcePath) => new()
    {
        Manifest = null,
        Diagnostics = errors.Select(error => new Diagnostic
        {
            Severity = DiagnosticSeverity.Warning,
            Code = PluginManifest.InvalidCode,
            Message = "plugin manifest skipped: " + error.Message,
            FilePath = sourcePath.Length == 0 ? null : sourcePath,
            Line = error.Line
        }).ToList()
    };

    private static (string Value, int Line)? RequireString(
        Dictionary<string, (PluginTomlValue Value, int Line)> values,
        string key,
        List<(int? Line, string Message)> errors)
    {
        if (!values.TryGetValue(key, out var entry))
        {
            errors.Add((null, $"{key} is required"));
            return null;
        }

        var value = ExpectString(entry.Value, entry.Line, key, errors);
        return value is null ? null : (value, entry.Line);
    }

    private static (long Value, int Line)? RequireInteger(
        Dictionary<string, (PluginTomlValue Value, int Line)> values,
        string key,
        List<(int? Line, string Message)> errors)
    {
        if (!values.TryGetValue(key, out var entry))
        {
            errors.Add((null, $"{key} is required"));
            return null;
        }

        if (entry.Value.Kind != PluginTomlValueKind.Integer)
        {
            errors.Add((entry.Line, $"{key} must be an integer"));
            return null;
        }

        return (entry.Value.Integer, entry.Line);
    }

    private static string? ExpectString(PluginTomlValue value, int line, string key, List<(int? Line, string Message)> errors)
    {
        if (value.Kind == PluginTomlValueKind.String) return value.String;
        errors.Add((line, $"{key} must be a string"));
        return null;
    }

    private static Regex? CompilePattern(string pattern, int line, string key, List<(int? Line, string Message)> errors)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, PatternTimeout);
        }
        catch (ArgumentException exception)
        {
            errors.Add((line, $"{key} is not a valid regular expression: {exception.Message}"));
            return null;
        }
    }

    private static List<string> ParseRoots(
        Dictionary<string, (PluginTomlValue Value, int Line)> values,
        List<(int? Line, string Message)> errors)
    {
        var roots = new List<string>();
        if (!values.TryGetValue("roots", out var entry))
        {
            errors.Add((null, "roots is required"));
            return roots;
        }

        if (entry.Value.Kind != PluginTomlValueKind.Array)
        {
            errors.Add((entry.Line, "roots must be an array of directory paths"));
            return roots;
        }

        if (entry.Value.Array.Count == 0)
        {
            errors.Add((entry.Line, "roots must contain at least one directory path"));
            return roots;
        }

        foreach (var item in entry.Value.Array)
        {
            if (item.Kind != PluginTomlValueKind.String)
            {
                errors.Add((entry.Line, "roots must be an array of non-empty strings"));
                continue;
            }

            var raw = item.String ?? "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                errors.Add((entry.Line, "roots entries must not be empty"));
                continue;
            }

            if (raw.Any(character => char.IsControl(character)))
            {
                errors.Add((entry.Line, "roots entries must not contain control characters"));
                continue;
            }

            string expanded;
            try
            {
                expanded = PlatformPaths.Expand(raw);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add((entry.Line, $"root '{raw}' could not be expanded: {exception.Message}"));
                continue;
            }

            if (Regex.IsMatch(expanded, @"%[A-Za-z_][A-Za-z0-9_]*%", RegexOptions.CultureInvariant))
            {
                errors.Add((entry.Line, $"root '{raw}' references an undefined environment variable"));
                continue;
            }

            bool absolute;
            try
            {
                absolute = Path.IsPathFullyQualified(expanded);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add((entry.Line, $"root '{raw}' is not a valid path: {exception.Message}"));
                continue;
            }

            if (!absolute)
            {
                errors.Add((entry.Line, $"root '{raw}' must be an absolute path after expanding home and environment variables"));
                continue;
            }

            roots.Add(expanded);
        }

        return roots;
    }

    private static List<string>? ParseTemplate(
        PluginTomlValue value,
        int line,
        string key,
        bool allowVersion,
        List<(int? Line, string Message)> errors)
    {
        if (value.Kind != PluginTomlValueKind.Array)
        {
            errors.Add((line, $"{key} must be an array of non-empty strings"));
            return null;
        }

        if (value.Array.Count == 0)
        {
            errors.Add((line, $"{key} must contain at least one argument"));
            return null;
        }

        var arguments = new List<string>(value.Array.Count);
        foreach (var item in value.Array)
        {
            if (item.Kind != PluginTomlValueKind.String)
            {
                errors.Add((line, $"{key} must be an array of non-empty strings"));
                continue;
            }

            var argument = item.String ?? "";
            if (string.IsNullOrWhiteSpace(argument))
            {
                errors.Add((line, $"{key} arguments must not be empty"));
                continue;
            }

            if (argument.Any(character => char.IsControl(character)))
            {
                errors.Add((line, $"{key} arguments must not contain control characters or newlines"));
                continue;
            }

            if (ContainsShellMetacharacter(argument))
            {
                errors.Add((line, $"{key} argument '{argument}' contains a shell metacharacter; templates are argv arrays and never run through a shell"));
                continue;
            }

            var valid = true;
            foreach (Match match in PlaceholderToken.Matches(argument))
            {
                var name = match.Groups[1].Value;
                if (name is not ("version" or "tool" or "root"))
                {
                    errors.Add((line, $"{key} uses unknown placeholder {{{name}}}"));
                    valid = false;
                }
                else if (name == "version" && !allowVersion)
                {
                    errors.Add((line, $"{key} cannot use {{version}} because the version is not known yet"));
                    valid = false;
                }
            }

            if (valid) arguments.Add(argument);
        }

        return arguments.Count == 0 ? null : arguments;
    }

    /// <summary>
    /// Pipelines, redirections, command separators and command substitution have no meaning in
    /// an argv array, and allowing them would let a manifest pretend it is shell syntax. A bare
    /// ampersand is rejected while a single '&amp;' inside a URL is left alone; '&amp;&amp;' is not.
    /// </summary>
    internal static bool ContainsShellMetacharacter(string argument)
    {
        if (argument == "&") return true;
        if (argument.Contains("&&", StringComparison.Ordinal)) return true;
        if (argument.Contains("$(", StringComparison.Ordinal)) return true;
        foreach (var character in argument)
        {
            if (character is '|' or ';' or '<' or '>' or '`') return true;
        }

        return false;
    }
}

internal sealed class PluginTomlException(string message, int line) : Exception(message)
{
    public int Line { get; } = line;
}

internal enum PluginTomlValueKind
{
    String,
    Integer,
    Boolean,
    Array
}

internal sealed class PluginTomlValue
{
    public PluginTomlValueKind Kind { get; init; }
    public string? String { get; init; }
    public long Integer { get; init; }
    public bool Boolean { get; init; }
    public IReadOnlyList<PluginTomlValue> Array { get; init; } = [];
}

internal sealed class PluginTomlDocument
{
    public List<(string Key, PluginTomlValue Value, int Line)> Entries { get; } = [];
}

/// <summary>
/// Strict reader for the TOML subset used by provider manifests: flat keys, strings, integers,
/// booleans and arrays. Tables, inline tables and dotted keys are rejected instead of ignored.
/// </summary>
internal sealed class PluginTomlReader
{
    private readonly string _text;
    private int _index;
    private int _line = 1;

    private PluginTomlReader(string text)
    {
        _text = text;
    }

    public static PluginTomlDocument Read(string? text) => new PluginTomlReader(text ?? "").ReadDocument();

    private bool AtEnd => _index >= _text.Length;

    private char Current => _text[_index];

    private PluginTomlDocument ReadDocument()
    {
        var document = new PluginTomlDocument();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            SkipWhitespaceAndComments(includeNewlines: true);
            if (AtEnd) break;

            var line = _line;
            if (Current == '[')
                throw new PluginTomlException("table headers are not supported; use flat keys", line);

            var key = ReadKey();
            SkipHorizontal();
            if (AtEnd || Current != '=')
                throw new PluginTomlException($"expected '=' after key '{key}'", _line);
            _index++;

            SkipHorizontal();
            var value = ReadValue();
            SkipHorizontal();
            if (!AtEnd && Current == '#') SkipComment();
            if (!AtEnd && Current is not ('\n' or '\r'))
                throw new PluginTomlException($"unexpected text after the value for '{key}'", _line);
            if (!AtEnd && Current == '\r') _index++;
            if (!AtEnd && Current == '\n')
            {
                _index++;
                _line++;
            }

            if (!seen.Add(key))
                throw new PluginTomlException($"duplicate key '{key}'", line);
            document.Entries.Add((key, value, line));
        }

        return document;
    }

    private string ReadKey()
    {
        var start = _index;
        while (!AtEnd)
        {
            var current = Current;
            if (!char.IsAsciiLetterOrDigit(current) && current is not ('_' or '-')) break;
            _index++;
        }

        if (_index == start)
            throw new PluginTomlException("expected a bare key", _line);

        return _text[start.._index];
    }

    private PluginTomlValue ReadValue()
    {
        if (AtEnd) throw new PluginTomlException("expected a value", _line);

        var current = Current;
        if (current == '"') return new PluginTomlValue { Kind = PluginTomlValueKind.String, String = ReadBasicString() };
        if (current == '\'') return new PluginTomlValue { Kind = PluginTomlValueKind.String, String = ReadLiteralString() };
        if (current == '[') return ReadArray();
        if (current == '{') throw new PluginTomlException("inline tables are not supported", _line);
        if (current == '-' || current == '+' || char.IsAsciiDigit(current)) return ReadInteger();
        if (MatchesWord("true"))
        {
            _index += 4;
            return new PluginTomlValue { Kind = PluginTomlValueKind.Boolean, Boolean = true };
        }

        if (MatchesWord("false"))
        {
            _index += 5;
            return new PluginTomlValue { Kind = PluginTomlValueKind.Boolean, Boolean = false };
        }

        throw new PluginTomlException($"unsupported value starting with '{current}'", _line);
    }

    private bool MatchesWord(string word) =>
        _index + word.Length <= _text.Length &&
        string.CompareOrdinal(_text, _index, word, 0, word.Length) == 0;

    private PluginTomlValue ReadInteger()
    {
        var start = _index;
        if (Current is '+' or '-') _index++;
        var digitsStart = _index;
        while (!AtEnd && char.IsAsciiDigit(Current)) _index++;
        if (_index == digitsStart)
            throw new PluginTomlException("expected digits after the sign", _line);

        if (!AtEnd && Current is '.' or 'e' or 'E' or '_')
            throw new PluginTomlException("only plain integers are supported", _line);

        var raw = _text[start.._index];
        if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
            throw new PluginTomlException($"integer '{raw}' is out of range", _line);

        return new PluginTomlValue { Kind = PluginTomlValueKind.Integer, Integer = parsed };
    }

    private string ReadBasicString()
    {
        var startLine = _line;
        _index++;
        var builder = new StringBuilder();

        while (true)
        {
            if (AtEnd) throw new PluginTomlException("unterminated string", startLine);
            var current = Current;
            if (current is '\n' or '\r')
                throw new PluginTomlException("newlines are not allowed inside strings", _line);
            if (current == '"')
            {
                _index++;
                return builder.ToString();
            }

            if (current == '\\')
            {
                _index++;
                if (AtEnd) throw new PluginTomlException("unterminated string escape", _line);
                var escape = Current;
                _index++;
                switch (escape)
                {
                    case 'b': builder.Append('\b'); break;
                    case 't': builder.Append('\t'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'r': builder.Append('\r'); break;
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case 'u': builder.Append(ReadUnicodeEscape(4)); break;
                    case 'U': builder.Append(ReadUnicodeEscape(8)); break;
                    default: throw new PluginTomlException($"unsupported string escape '\\{escape}'", _line);
                }

                continue;
            }

            if (char.IsControl(current) && current != '\t')
                throw new PluginTomlException("control characters are not allowed inside strings", _line);

            builder.Append(current);
            _index++;
        }
    }

    private string ReadUnicodeEscape(int digits)
    {
        if (_index + digits > _text.Length)
            throw new PluginTomlException("unterminated unicode escape", _line);

        var hex = _text.Substring(_index, digits);
        for (var offset = 0; offset < hex.Length; offset++)
        {
            if (!Uri.IsHexDigit(hex[offset]))
                throw new PluginTomlException("invalid unicode escape", _line);
        }

        _index += digits;
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codePoint))
            throw new PluginTomlException("invalid unicode escape", _line);

        try
        {
            return char.ConvertFromUtf32(codePoint);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new PluginTomlException("unicode escape is out of range", _line);
        }
    }

    private string ReadLiteralString()
    {
        var startLine = _line;
        _index++;
        var start = _index;
        while (true)
        {
            if (AtEnd) throw new PluginTomlException("unterminated literal string", startLine);
            var current = Current;
            if (current is '\n' or '\r')
                throw new PluginTomlException("newlines are not allowed inside strings", _line);
            if (current == '\'')
            {
                var value = _text[start.._index];
                _index++;
                return value;
            }

            if (char.IsControl(current) && current != '\t')
                throw new PluginTomlException("control characters are not allowed inside strings", _line);
            _index++;
        }
    }

    private PluginTomlValue ReadArray()
    {
        var startLine = _line;
        _index++;
        var items = new List<PluginTomlValue>();

        while (true)
        {
            SkipWhitespaceAndComments(includeNewlines: true);
            if (AtEnd) throw new PluginTomlException("unterminated array", startLine);
            if (Current == ']')
            {
                _index++;
                return new PluginTomlValue { Kind = PluginTomlValueKind.Array, Array = items };
            }

            items.Add(ReadValue());
            SkipWhitespaceAndComments(includeNewlines: true);
            if (AtEnd) throw new PluginTomlException("unterminated array", startLine);
            if (Current == ',')
            {
                _index++;
                continue;
            }

            if (Current == ']')
            {
                _index++;
                return new PluginTomlValue { Kind = PluginTomlValueKind.Array, Array = items };
            }

            throw new PluginTomlException("expected ',' or ']' in array", _line);
        }
    }

    private void SkipHorizontal()
    {
        while (!AtEnd && Current is ' ' or '\t' or '\r') _index++;
    }

    private void SkipComment()
    {
        while (!AtEnd && Current != '\n') _index++;
    }

    private void SkipWhitespaceAndComments(bool includeNewlines)
    {
        while (!AtEnd)
        {
            var current = Current;
            if (current is ' ' or '\t' or '\r')
            {
                _index++;
                continue;
            }

            if (current == '#')
            {
                SkipComment();
                continue;
            }

            if (includeNewlines && current == '\n')
            {
                _index++;
                _line++;
                continue;
            }

            break;
        }
    }
}
