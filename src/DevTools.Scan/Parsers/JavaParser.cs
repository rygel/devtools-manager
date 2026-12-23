using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DevTools.Core.Model;
using DevTools.Core.Versioning;
using DevTools.Scan.Parsers;

namespace DevTools.Scan.Parsers;

/// <summary>
/// Java toolchain extraction across the four places a JDK requirement actually hides:
/// the Maven POM, the Gradle build script, the wrapper properties, and a version-manager
/// pin file. Gradle and Maven themselves are extracted too, because a wrapper pins them
/// just as precisely as a JDK.
/// </summary>
public sealed partial class JavaParser : IProjectParser
{
    public string Id => "java";

    public Ecosystem Ecosystem => Ecosystem.Java;

    [GeneratedRegex(@"languageVersion\s*=\s*JavaLanguageVersion\.of\(\s*(\d+)\s*\)")]
    private static partial Regex GradleLanguageVersion();

    [GeneratedRegex(@"JavaLanguageVersion\.of\(\s*(\d+)\s*\)")]
    private static partial Regex GradleLanguageVersionShort();

    [GeneratedRegex(@"sourceCompatibility\s*[=:]\s*(?:JavaVersion\.VERSION_)?['""]?([0-9][0-9._]*)['""]?")]
    private static partial Regex GradleSourceCompatibility();

    [GeneratedRegex(@"jvmToolchain\(\s*(\d+)\s*\)")]
    private static partial Regex GradleJvmToolchain();

    [GeneratedRegex(@"gradle-([0-9][0-9.]*)-(?:bin|all)\.zip")]
    private static partial Regex GradleDistribution();

    [GeneratedRegex(@"apache-maven-([0-9][0-9.]*)-(?:bin|src)\.zip")]
    private static partial Regex MavenDistribution();

    [GeneratedRegex(@"kotlin\(\s*[""'](?:jvm|android|multiplatform)[""']\s*\)\s*version\s*[""']([^""']+)[""']")]
    private static partial Regex GradleKotlinPlugin();

    [GeneratedRegex(@"id\s*\(?\s*[""']org\.jetbrains\.kotlin\.(?:jvm|android|multiplatform)[""']\s*\)?\s*version\s*\(?\s*[""']([^""']+)[""']")]
    private static partial Regex GradleKotlinPluginId();

    [GeneratedRegex(@"kotlin_version\s*=\s*['""]([^'""]+)['""]")]
    private static partial Regex GradleKotlinVariable();

    [GeneratedRegex(@"org\.scala-lang:scala3?-library(?:_[0-9.]+)?:([0-9][^""'\s,)]*)")]
    private static partial Regex GradleScalaDependency();

    [GeneratedRegex(@"^scala3?-library(?:_[0-9.]+)?$")]
    private static partial Regex CatalogScalaName();

    private static readonly TimeSpan CatalogRegexTimeout = TimeSpan.FromSeconds(1);

    private static Regex CatalogRegex(string pattern, RegexOptions options = RegexOptions.None) =>
        new(pattern, options | RegexOptions.CultureInvariant, CatalogRegexTimeout);

    public void Extract(ProjectContext context)
    {
        context.Tag(Ecosystem.Java);

        if (context.Fs.FileExists("pom.xml")) ParsePom(context);
        if (context.Fs.FileExists("build.gradle") || context.Fs.FileExists("build.gradle.kts"))
        {
            var catalogs = GradleCatalogSet.Load(context);
            catalogs.WarnSettingsProblems(context);
            if (context.Fs.FileExists("build.gradle")) ParseGradle(context, "build.gradle", catalogs);
            if (context.Fs.FileExists("build.gradle.kts")) ParseGradle(context, "build.gradle.kts", catalogs);
        }

        ReadSdkmanrc(context);
        ReadSingleLinePin(context, ".java-version", ToolKind.Jdk);

        if (context.Fs.FileExists("gradle/wrapper/gradle-wrapper.properties"))
            ParseWrapper(context, "gradle/wrapper/gradle-wrapper.properties", ToolKind.Gradle);

        if (context.Fs.FileExists(".mvn/wrapper/maven-wrapper.properties"))
            ParseWrapper(context, ".mvn/wrapper/maven-wrapper.properties", ToolKind.Maven);
    }

    private static void ReadSingleLinePin(ProjectContext context, string file, ToolKind tool)
    {
        if (!context.Fs.FileExists(file)) return;

        var first = ParserText.FirstMeaningfulLine(context.Read(file));
        if (first is null) return;

        context.Add(Requirement.Pinned(tool, first.Value.Value, Provenance.FileOf(file, first.Value.Line)));
    }

    private static void ReadSdkmanrc(ProjectContext context)
    {
        if (!context.Fs.FileExists(".sdkmanrc")) return;

        var text = context.Read(".sdkmanrc");
        if (text is null) return;

        foreach (var (line, number) in ParserText.Lines(text))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//")) continue;

            var equals = trimmed.IndexOf('=');
            if (equals <= 0) continue;

            var key = trimmed[..equals].Trim();
            var value = ParserText.Unquote(trimmed[(equals + 1)..].Trim());
            if (value.Length == 0) continue;

            var tool = key switch
            {
                "java" => ToolKind.Jdk,
                "maven" => ToolKind.Maven,
                "gradle" => ToolKind.Gradle,
                _ => (ToolKind?)null
            };

            if (tool is null) continue;
            context.Add(Requirement.Pinned(tool.Value, value, Provenance.FileOf(".sdkmanrc", number, key)));
        }
    }

    private static void ParseWrapper(ProjectContext context, string file, ToolKind tool)
    {
        var text = context.Read(file);
        if (text is null) return;

        var pin = ParserText.Assignment(text, "distributionUrl");
        if (pin is null) return;

        // Java properties escape the colon in URLs ("https\://").
        var url = pin.Value.Value.Replace("\\:", ":").Replace("\\", "");
        var match = tool == ToolKind.Gradle ? GradleDistribution().Match(url) : MavenDistribution().Match(url);

        if (!match.Success)
        {
            context.Warn("wrapper-unrecognised",
                $"could not read a version from {file}", file, pin.Value.Line);
            return;
        }

        context.Add(Requirement.Pinned(tool, match.Groups[1].Value,
            Provenance.FileOf(file, pin.Value.Line, "distributionUrl")));
    }

    private static void ParseGradle(ProjectContext context, string file, GradleCatalogSet catalogs)
    {
        var text = context.Read(file);
        if (text is null) return;

        var hasLiteralToolchain = ParseGradleJavaToolchain(context, file, text);
        ParseGradleKotlin(context, file, text);
        ParseGradleScala(context, file, text);
        ParseGradleCatalog(context, file, text, catalogs, includeCatalogToolchain: !hasLiteralToolchain);
    }

    private static void ParseGradleCatalog(ProjectContext context, string buildFile, string buildText,
        GradleCatalogSet catalogs, bool includeCatalogToolchain)
    {
        var warnings = new CatalogWarningTracker(context, buildFile, catalogs);
        var lines = ParserText.Lines(buildText).ToList();
        var namespacePattern = GradleCatalogSyntax.NamespaceAlternation(catalogs.Namespaces);

        ParseCatalogPluginAliases(context, lines, catalogs, namespacePattern, warnings);
        ParseCatalogLibraryReferences(lines, catalogs, namespacePattern, warnings);
        if (includeCatalogToolchain)
            ParseCatalogJavaToolchain(context, lines, catalogs, namespacePattern, warnings);
    }

    private static void ParseCatalogPluginAliases(ProjectContext context,
        IReadOnlyList<(string Text, int Number)> lines, GradleCatalogSet catalogs,
        string namespacePattern, CatalogWarningTracker warnings)
    {
        var aliasRegex = CatalogRegex($@"\balias\s*\(?\s*(?<ns>{namespacePattern})\s*\.plugins\.(?<alias>[A-Za-z0-9_.-]+)");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (line, number) in lines)
        {
            if (GradleCatalogSyntax.IsCommentLine(line)) continue;
            foreach (Match match in aliasRegex.Matches(line))
            {
                var ns = match.Groups["ns"].Value;
                var alias = GradleCatalogSyntax.CleanAlias(match.Groups["alias"].Value);
                if (!seen.Add(ns + "|" + alias)) continue;
                if (!warnings.RequireNamespace(ns)) continue;

                var entry = catalogs.FindPlugin(ns, alias);
                if (entry is null)
                {
                    warnings.AliasUnresolved($"Could not resolve Gradle plugin alias {alias}.",
                        catalogs.PrimaryFile(ns), null);
                    continue;
                }

                if (entry.Id is null)
                {
                    warnings.AliasUnresolved($"Could not read plugin id for alias {alias}." + entry.DescribeIdProblem(),
                        entry.SourceFile, entry.Line);
                    continue;
                }

                if (!entry.Id.StartsWith("org.jetbrains.kotlin.", StringComparison.Ordinal)) continue;

                var version = catalogs.ResolveVersion(ns, entry.SourceFile, entry.Version);
                if (!version.IsResolved)
                {
                    warnings.VersionUnresolved($"Could not resolve version for Kotlin plugin alias {alias}." + version.DescribeProblem(),
                        version.FilePath ?? entry.SourceFile, version.Line ?? entry.Line);
                    continue;
                }

                context.Add(Requirement.Declared(ToolKind.Kotlin, version.Value!,
                    Provenance.FileOf(version.FilePath!, version.Line, "plugin " + alias)));
            }
        }
    }

    private static void ParseCatalogLibraryReferences(IReadOnlyList<(string Text, int Number)> lines,
        GradleCatalogSet catalogs, string namespacePattern, CatalogWarningTracker warnings)
    {
        var referenceRegex = CatalogRegex(
            $@"\b(?<ns>{namespacePattern})\.(?<path>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)");
        var seenLibraries = new HashSet<string>(StringComparer.Ordinal);
        var seenBundles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (line, number) in lines)
        {
            if (GradleCatalogSyntax.IsCommentLine(line)) continue;
            foreach (Match match in referenceRegex.Matches(line))
            {
                var ns = match.Groups["ns"].Value;
                var path = GradleCatalogSyntax.CleanAlias(match.Groups["path"].Value);
                if (path.Length == 0) continue;

                if (path == "plugins" || path.StartsWith("plugins.", StringComparison.Ordinal) ||
                    path == "versions" || path.StartsWith("versions.", StringComparison.Ordinal))
                    continue;

                if (path == "bundles" || path.StartsWith("bundles.", StringComparison.Ordinal))
                {
                    var bundleAlias = path.Length > "bundles.".Length ? path["bundles.".Length..] : "";
                    if (bundleAlias.Length == 0 || !seenBundles.Add(ns + "|" + bundleAlias)) continue;
                    if (!warnings.RequireNamespace(ns)) continue;

                    var bundle = catalogs.FindBundle(ns, bundleAlias);
                    if (bundle is null)
                    {
                        warnings.AliasUnresolved($"Could not resolve Gradle bundle alias {bundleAlias}.",
                            catalogs.PrimaryFile(ns), number);
                        continue;
                    }
                    if (bundle.Problem is not null)
                    {
                        warnings.AliasUnresolved($"Could not read libraries for bundle alias {bundleAlias}: {bundle.Problem}",
                            bundle.SourceFile, bundle.Line);
                        continue;
                    }

                    foreach (var member in bundle.Libraries)
                    {
                        if (!seenLibraries.Add(ns + "|" + member)) continue;
                        var library = catalogs.FindLibrary(ns, member);
                        if (library is null)
                        {
                            warnings.AliasUnresolved(
                                $"Could not resolve Gradle library alias {member} referenced by bundle {bundleAlias}.",
                                bundle.SourceFile, bundle.Line);
                            continue;
                        }
                        ProcessCatalogLibrary(library, ns, member, catalogs, warnings);
                    }
                    continue;
                }

                var alias = path;
                if (!seenLibraries.Add(ns + "|" + alias)) continue;
                if (!warnings.RequireNamespace(ns)) continue;

                var direct = catalogs.FindLibrary(ns, alias);
                if (direct is null)
                {
                    warnings.AliasUnresolved($"Could not resolve Gradle library alias {alias}.",
                        catalogs.PrimaryFile(ns), number);
                    continue;
                }
                ProcessCatalogLibrary(direct, ns, alias, catalogs, warnings);
            }
        }
    }

    private static void ProcessCatalogLibrary(GradleCatalogLibrary library, string ns, string alias,
        GradleCatalogSet catalogs, CatalogWarningTracker warnings)
    {
        if (!IsScalaCoordinate(library))
        {
            if (library.CoordinateProblem is not null)
                warnings.AliasUnresolved($"Could not read coordinates for Gradle library alias {alias}: {library.CoordinateProblem}",
                    library.SourceFile, library.Line);
            return;
        }

        var context = warnings.Context;
        var version = catalogs.ResolveVersion(ns, library.SourceFile, library.Version);
        if (!version.IsResolved)
        {
            warnings.VersionUnresolved($"Could not resolve version for Scala library alias {alias}." + version.DescribeProblem(),
                version.FilePath ?? library.SourceFile, version.Line ?? library.Line);
            return;
        }

        context.Add(Requirement.Declared(ToolKind.Scala, version.Value!,
            Provenance.FileOf(version.FilePath!, version.Line, "library " + alias)));
    }

    private static bool IsScalaCoordinate(GradleCatalogLibrary library) =>
        library.Group == "org.scala-lang" && library.Name is not null && CatalogScalaName().IsMatch(library.Name);

    private static void ParseCatalogJavaToolchain(ProjectContext context, IReadOnlyList<(string Text, int Number)> lines,
        GradleCatalogSet catalogs, string namespacePattern, CatalogWarningTracker warnings)
    {
        var toolchainRegex = CatalogRegex(
            $@"\b(?:JavaLanguageVersion\.of|jvmToolchain|JavaVersion\.toVersion)\s*\(\s*(?<ns>{namespacePattern})\.versions\.(?<alias>[A-Za-z_][A-Za-z0-9_.-]*)");
        var seenAliases = new HashSet<string>(StringComparer.Ordinal);
        var seenRequirements = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (line, number) in lines)
        {
            if (GradleCatalogSyntax.IsCommentLine(line)) continue;
            foreach (Match match in toolchainRegex.Matches(line))
            {
                var ns = match.Groups["ns"].Value;
                var alias = GradleCatalogSyntax.CleanAlias(match.Groups["alias"].Value);
                if (alias.Length == 0 || !seenAliases.Add(ns + "|" + alias)) continue;
                if (!warnings.RequireNamespace(ns)) continue;

                var version = catalogs.ResolveVersionAlias(ns, alias);
                if (!version.IsResolved)
                {
                    warnings.VersionUnresolved($"Could not resolve version for Java toolchain from catalog alias {alias}." + version.DescribeProblem(),
                        version.FilePath ?? catalogs.PrimaryFile(ns) ?? warnings.BuildFile, version.Line ?? number);
                    continue;
                }

                if (!seenRequirements.Add(ns + "|" + alias + "|" + version.Value))
                    continue;
                context.Add(Requirement.Declared(ToolKind.Jdk, version.Value!,
                    Provenance.FileOf(version.FilePath!, version.Line, "version " + alias)));
            }
        }
    }

    private sealed class CatalogWarningTracker
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

        public ProjectContext Context { get; }

        public string BuildFile { get; }

        private GradleCatalogSet Catalogs { get; }

        public CatalogWarningTracker(ProjectContext context, string buildFile, GradleCatalogSet catalogs)
        {
            Context = context;
            BuildFile = buildFile;
            Catalogs = catalogs;
        }

        public bool RequireNamespace(string ns)
        {
            if (Catalogs.HasCatalog(ns)) return true;
            if (_keys.Add("catalog-unavailable:" + ns))
            {
                var missing = Catalogs.MissingDeclaredFor(ns);
                var message = missing.Count > 0
                    ? "The Gradle version catalog declared in settings could not be found: " + string.Join(", ", missing)
                    : "The Gradle version catalog could not be found in this project.";
                Context.Warn("catalog-unavailable", message, BuildFile);
            }
            return false;
        }

        public void AliasUnresolved(string message, string? file, int? line)
        {
            if (_keys.Add("catalog-alias-unresolved:" + message + "|" + file + "|" + line))
                Context.Warn("catalog-alias-unresolved", message, file ?? BuildFile, line);
        }

        public void VersionUnresolved(string message, string? file, int? line)
        {
            if (_keys.Add("catalog-version-unresolved:" + message + "|" + file + "|" + line))
                Context.Warn("catalog-version-unresolved", message, file ?? BuildFile, line);
        }
    }

    /// <summary>
    /// Partial Gradle DSL reading: only version-bearing declarations, never the whole script.
    /// A Gradle build is a program; evaluating it is out of scope, but the plugin and
    /// dependency version strings are literal and safe to read.
    /// </summary>
    private static void ParseGradleKotlin(ProjectContext context, string file, string text)
    {
        Match match = GradleKotlinPlugin().Match(text);
        if (!match.Success) match = GradleKotlinPluginId().Match(text);
        if (!match.Success) match = GradleKotlinVariable().Match(text);
        if (!match.Success) return;

        context.Add(Requirement.Declared(ToolKind.Kotlin, match.Groups[1].Value,
            Provenance.FileOf(file, ParserText.LineOf(text, match.Index), "kotlin plugin")));
    }

    private static void ParseGradleScala(ProjectContext context, string file, string text)
    {
        var match = GradleScalaDependency().Match(text);
        if (!match.Success) return;

        context.Add(Requirement.Declared(ToolKind.Scala, match.Groups[1].Value,
            Provenance.FileOf(file, ParserText.LineOf(text, match.Index), "scala-library")));
    }

    private static bool ParseGradleJavaToolchain(ProjectContext context, string file, string text)
    {
        (string Value, int Line)? found = null;

        var match = GradleLanguageVersion().Match(text);
        if (!match.Success) match = GradleLanguageVersionShort().Match(text);
        if (!match.Success) match = GradleJvmToolchain().Match(text);
        if (match.Success) found = (match.Groups[1].Value, ParserText.LineOf(text, match.Index));

        if (found is null)
        {
            var compat = GradleSourceCompatibility().Match(text);
            if (compat.Success) found = (compat.Groups[1].Value, ParserText.LineOf(text, compat.Index));
        }

        if (found is null) return false;

        context.Add(Requirement.Declared(ToolKind.Jdk, found.Value.Value,
            Provenance.FileOf(file, found.Value.Line, "toolchain")));
        return true;
    }

    private static void ParsePom(ProjectContext context)
    {
        var text = context.Read("pom.xml");
        if (text is null) return;

        XDocument document;
        try
        {
            using var reader = new StringReader(text);
            document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (Exception)
        {
            context.Warn("invalid-manifest", "pom.xml could not be parsed as XML", "pom.xml");
            return;
        }

        if (document.Root is null) return;

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var propertiesElement in document.Descendants().Where(e => e.Name.LocalName == "properties"))
        {
            foreach (var property in propertiesElement.Elements())
                properties[property.Name.LocalName] = property.Value.Trim();
        }

        var artifactId = document.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "artifactId");
        context.Name ??= ParserText.SanitizeName(artifactId?.Value);

        if (document.Root.Elements().Any(e => e.Name.LocalName == "modules")) context.IsWorkspaceRoot = true;

        foreach (var module in document.Descendants().Where(e => e.Name.LocalName == "module"))
        {
            var value = module.Value.Trim();
            if (value.Length > 0) context.WorkspaceMembers.Add(value);
        }

        // Kotlin is a JVM toolchain pinned in a Maven property; read it before the Java
        // version loop, which returns as soon as it finds a JDK property.
        if (properties.TryGetValue("kotlin.version", out var kotlinVersion))
        {
            var resolved = ParserText.ResolvePlaceholders(kotlinVersion, properties) ?? kotlinVersion;
            var element = document.Descendants()
                .Where(e => e.Name.LocalName == "properties")
                .SelectMany(e => e.Elements())
                .FirstOrDefault(e => e.Name.LocalName == "kotlin.version");

            context.Add(Requirement.Declared(ToolKind.Kotlin, resolved,
                Provenance.FileOf("pom.xml", (element as IXmlLineInfo)?.LineNumber, "kotlin.version")));
        }

        // Ordered by authority: release > source > java.version.
        string[] keys = ["maven.compiler.release", "maven.compiler.source", "java.version", "maven.compiler.target"];

        foreach (var key in keys)
        {
            var element = document.Descendants()
                .Where(e => e.Name.LocalName == "properties")
                .SelectMany(e => e.Elements())
                .FirstOrDefault(e => e.Name.LocalName == key);

            if (element is null) continue;

            var rawValue = ParserText.ResolvePlaceholders(element.Value.Trim(), properties);
            if (rawValue is null || !VersionNumber.TryParse(rawValue, out var version) || version is null)
            {
                context.Add(Requirement.Declared(ToolKind.Jdk, "unknown",
                    Provenance.FileOf("pom.xml", (element as IXmlLineInfo)?.LineNumber, key)));
                context.Warn("unresolved-property",
                    $"{key} could not be resolved to a version (value: {element.Value.Trim()})", "pom.xml");
                continue;
            }

            context.Add(Requirement.Declared(ToolKind.Jdk, JavaVersions.Normalize(version).ToString(),
                Provenance.FileOf("pom.xml", (element as IXmlLineInfo)?.LineNumber, key)));
            return;
        }
    }
}

internal static class GradleCatalogSyntax
{
    private const string GetSuffix = ".get";
    private const string GetOrNullSuffix = ".getOrNull";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    public static Regex Rx(string pattern, RegexOptions options = RegexOptions.None) =>
        new(pattern, options | RegexOptions.CultureInvariant, RegexTimeout);

    public static string NamespaceAlternation(IEnumerable<string> namespaces)
    {
        var alternatives = namespaces
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(n => n.Length)
            .ThenBy(n => n, StringComparer.Ordinal)
            .Select(Regex.Escape)
            .ToList();
        return alternatives.Count == 0 ? "libs" : string.Join("|", alternatives);
    }

    public static string NormalizeAlias(string alias) => alias.Replace('-', '.').Replace('_', '.');

    public static string CleanAlias(string alias)
    {
        var value = alias.Trim().TrimEnd('.', '-');
        while (true)
        {
            if (value.EndsWith(GetOrNullSuffix, StringComparison.Ordinal))
            {
                value = value[..^GetOrNullSuffix.Length];
                continue;
            }
            if (value.EndsWith(GetSuffix, StringComparison.Ordinal))
            {
                value = value[..^GetSuffix.Length];
                continue;
            }
            return value;
        }
    }

    public static bool IsCommentLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal) ||
               trimmed.StartsWith("/*", StringComparison.Ordinal) ||
               trimmed.StartsWith('*') ||
               trimmed.StartsWith('#');
    }

    public static bool TryQuotedString(string raw, out string value)
    {
        value = "";
        raw = raw.Trim();
        if (raw.Length < 2) return false;
        var quote = raw[0];
        if (quote != '"' && quote != '\'') return false;
        if (raw[^1] != quote) return false;

        var closingIndex = -1;
        for (var i = 1; i < raw.Length; i++)
        {
            var current = raw[i];
            if (quote == '"' && current == '\\') { i++; continue; }
            if (current == quote)
            {
                closingIndex = i;
                break;
            }
        }
        if (closingIndex != raw.Length - 1) return false;

        var inner = raw[1..closingIndex];
        if (quote == '"') inner = inner.Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (inner.Length == 0) return false;
        value = inner;
        return true;
    }

    public static string StripComment(string value)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (quote == '"' && current == '\\' && !escaped) { escaped = true; continue; }
            if (!escaped && quote != '\0' && current == quote) quote = '\0';
            else if (quote == '\0' && (current == '"' || current == '\'')) quote = current;
            else if (quote == '\0' && current == '#') return value[..i].TrimEnd();
            escaped = false;
        }
        return value;
    }

    public static int FindOutsideQuotes(string text, char target)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var current = text[i];
            if (quote == '"' && current == '\\' && !escaped) { escaped = true; continue; }
            if (!escaped && quote != '\0' && current == quote) quote = '\0';
            else if (quote == '\0' && (current == '"' || current == '\'')) quote = current;
            else if (quote == '\0' && current == target) return i;
            escaped = false;
        }
        return -1;
    }

    public static string UnquoteKey(string key)
    {
        key = key.Trim();
        if (key.Length >= 2 && ((key[0] == '"' && key[^1] == '"') || (key[0] == '\'' && key[^1] == '\'')))
            return key[1..^1];
        if (!key.Contains('.', StringComparison.Ordinal)) return key;
        return string.Join(".", key.Split('.').Select(part => part.Trim()));
    }

    public static bool TrySimpleRelativeTomlPath(string expression, out string path)
    {
        path = "";
        if (!TryQuotedString(expression, out var value)) return false;
        if (value.Contains('$') || value.Contains('\\') || value.Contains('*') || value.Contains('?') ||
            value.Contains(':') || value.StartsWith('/') || value.StartsWith('~'))
            return false;

        var parts = value.Split('/');
        if (parts.Any(part => part == "..")) return false;
        var normalized = string.Join("/", parts.Where(part => part.Length > 0 && part != "."));
        if (!normalized.EndsWith(".toml", StringComparison.OrdinalIgnoreCase)) return false;
        path = normalized;
        return true;
    }
}

internal sealed class GradleCatalogVersionValue
{
    public string SourceFile { get; init; } = "";
    public int Line { get; init; }
    public string? Value { get; init; }
    public string? Problem { get; init; }
    public bool IsResolved => Value is not null && Problem is null;
}

internal sealed class GradleVersionSpec
{
    public bool Declared { get; init; }
    public string? Literal { get; init; }
    public string? Ref { get; init; }
    public string? Problem { get; init; }
    public int Line { get; init; }

    public static GradleVersionSpec Missing(int line) => new() { Line = line };
}

internal sealed record GradleVersionResolution(string? Value, string? FilePath, int? Line, bool Declared, string? Problem)
{
    public bool IsResolved => Value is not null && Problem is null;

    public string DescribeProblem() =>
        Problem is not null
            ? " " + Problem + "."
            : Declared ? " The version could not be resolved." : " No version is declared.";
}

internal sealed class GradleCatalogPlugin
{
    public string SourceFile { get; init; } = "";
    public int Line { get; init; }
    public string? Id { get; init; }
    public string? IdProblem { get; init; }
    public GradleVersionSpec Version { get; init; } = GradleVersionSpec.Missing(0);

    public string DescribeIdProblem() =>
        IdProblem is null ? "" : " " + IdProblem + ".";
}

internal sealed class GradleCatalogLibrary
{
    public string SourceFile { get; init; } = "";
    public int Line { get; init; }
    public string? Group { get; init; }
    public string? Name { get; init; }
    public string? CoordinateProblem { get; init; }
    public GradleVersionSpec Version { get; init; } = GradleVersionSpec.Missing(0);
}

internal sealed class GradleCatalogBundle
{
    public string SourceFile { get; init; } = "";
    public int Line { get; init; }
    public IReadOnlyList<string> Libraries { get; init; } = [];
    public string? Problem { get; init; }
}

internal sealed class GradleCatalog
{
    public Dictionary<string, GradleCatalogVersionValue> Versions { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GradleCatalogPlugin> Plugins { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GradleCatalogLibrary> Libraries { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GradleCatalogBundle> Bundles { get; } = new(StringComparer.Ordinal);
}

internal static class GradleCatalogParser
{
    public static GradleCatalog ParseFile(string filePath, string text)
    {
        var catalog = new GradleCatalog();
        var lines = ParserText.Lines(text).ToList();
        var section = "";

        for (var i = 0; i < lines.Count; i++)
        {
            var rawLine = lines[i].Text;
            var number = lines[i].Number;
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith("[[", StringComparison.Ordinal))
            {
                section = "";
                continue;
            }
            if (trimmed.StartsWith('['))
            {
                var header = GradleCatalogSyntax.StripComment(trimmed);
                var close = header.IndexOf(']');
                section = close > 1 ? header[1..close].Trim() : "";
                continue;
            }
            if (section is not ("versions" or "plugins" or "libraries" or "bundles")) continue;

            var equals = GradleCatalogSyntax.FindOutsideQuotes(rawLine, '=');
            if (equals <= 0) continue;
            var key = GradleCatalogSyntax.UnquoteKey(rawLine[..equals].Trim());
            if (key.Length == 0) continue;

            var value = GradleCatalogSyntax.StripComment(rawLine[(equals + 1)..]).Trim();
            if (value.Length == 0) continue;

            if (value[0] is '{' or '[')
            {
                var open = value[0];
                var close = open == '{' ? '}' : ']';
                while (DelimiterBalance(value, open, close) > 0 && i + 1 < lines.Count)
                {
                    i++;
                    var next = GradleCatalogSyntax.StripComment(lines[i].Text).Trim();
                    if (next.Length == 0) continue;
                    value += "\n" + next;
                }
            }

            switch (section)
            {
                case "versions":
                {
                    var (literal, problem) = ParseVersionDeclaration(value);
                    catalog.Versions[key] = new GradleCatalogVersionValue
                    {
                        SourceFile = filePath,
                        Line = number,
                        Value = literal,
                        Problem = problem
                    };
                    break;
                }
                case "plugins":
                    catalog.Plugins[key] = ParsePluginEntry(filePath, number, value);
                    break;
                case "libraries":
                    catalog.Libraries[key] = ParseLibraryEntry(filePath, number, value);
                    break;
                case "bundles":
                    catalog.Bundles[key] = ParseBundleEntry(filePath, number, value);
                    break;
            }
        }

        return catalog;
    }

    private static GradleCatalogPlugin ParsePluginEntry(string filePath, int line, string value)
    {
        if (!value.StartsWith('{'))
        {
            return new GradleCatalogPlugin
            {
                SourceFile = filePath,
                Line = line,
                IdProblem = "plugin entry is not an inline table",
                Version = GradleVersionSpec.Missing(line)
            };
        }

        var fields = ParseInlineTable(value);
        if (fields is null)
        {
            return new GradleCatalogPlugin
            {
                SourceFile = filePath,
                Line = line,
                IdProblem = "plugin table could not be parsed",
                Version = GradleVersionSpec.Missing(line)
            };
        }

        string? id = null;
        string? idProblem = null;
        if (fields.ContainsKey("id"))
        {
            if (TryReadLiteralField(fields, "id", out var idValue, out var problem)) id = idValue;
            else idProblem = problem;
        }
        else
        {
            idProblem = "plugin id is missing";
        }

        return new GradleCatalogPlugin
        {
            SourceFile = filePath,
            Line = line,
            Id = id,
            IdProblem = idProblem,
            Version = ReadVersionSpec(fields, line)
        };
    }

    private static GradleCatalogLibrary ParseLibraryEntry(string filePath, int line, string value)
    {
        if (value.StartsWith('{'))
        {
            var fields = ParseInlineTable(value);
            if (fields is null)
            {
                return new GradleCatalogLibrary
                {
                    SourceFile = filePath,
                    Line = line,
                    CoordinateProblem = "library table could not be parsed",
                    Version = GradleVersionSpec.Missing(line)
                };
            }

            string? group = null;
            string? name = null;
            string? inlineCoordinateProblem = null;
            if (fields.ContainsKey("module"))
            {
                if (TryReadLiteralField(fields, "module", out var module, out var moduleProblem))
                {
                    var parts = module!.Split(':');
                    if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                    {
                        group = parts[0];
                        name = parts[1];
                    }
                    else
                    {
                        inlineCoordinateProblem = "module must be group:name";
                    }
                }
                else
                {
                    inlineCoordinateProblem = moduleProblem;
                }
            }
            else
            {
                if (TryReadLiteralField(fields, "group", out var groupValue, out var groupProblem)) group = groupValue;
                else inlineCoordinateProblem = groupProblem;
                if (TryReadLiteralField(fields, "name", out var nameValue, out var nameProblem)) name = nameValue;
                else inlineCoordinateProblem ??= nameProblem;
            }

            return new GradleCatalogLibrary
            {
                SourceFile = filePath,
                Line = line,
                Group = group,
                Name = name,
                CoordinateProblem = inlineCoordinateProblem,
                Version = ReadVersionSpec(fields, line)
            };
        }

        if (!GradleCatalogSyntax.TryQuotedString(value, out var notation))
        {
            return new GradleCatalogLibrary
            {
                SourceFile = filePath,
                Line = line,
                CoordinateProblem = "library entry is not a literal coordinate or inline table",
                Version = GradleVersionSpec.Missing(line)
            };
        }

        var notationParts = notation.Split(':');
        if (notationParts.Length is not (2 or 3) || notationParts[0].Length == 0 || notationParts[1].Length == 0)
        {
            return new GradleCatalogLibrary
            {
                SourceFile = filePath,
                Line = line,
                CoordinateProblem = "library coordinate must be group:name or group:name:version",
                Version = GradleVersionSpec.Missing(line)
            };
        }

        var coordinateProblem = notationParts[0].Contains('$') || notationParts[1].Contains('$')
            ? "library coordinate contains a computed value"
            : null;
        var version = GradleVersionSpec.Missing(line);
        if (notationParts.Length == 3)
        {
            var versionPart = notationParts[2];
            if (versionPart.Length == 0)
                version = new GradleVersionSpec { Declared = true, Problem = "version is empty", Line = line };
            else if (versionPart.Contains('$'))
                version = new GradleVersionSpec { Declared = true, Problem = "version is computed", Line = line };
            else
                version = new GradleVersionSpec { Declared = true, Literal = versionPart, Line = line };
        }

        return new GradleCatalogLibrary
        {
            SourceFile = filePath,
            Line = line,
            Group = notationParts[0],
            Name = notationParts[1],
            CoordinateProblem = coordinateProblem,
            Version = version
        };
    }

    private static GradleCatalogBundle ParseBundleEntry(string filePath, int line, string value)
    {
        value = value.Trim();
        if (value.Length < 2 || value[0] != '[' || value[^1] != ']')
        {
            return new GradleCatalogBundle
            {
                SourceFile = filePath,
                Line = line,
                Problem = "bundle is not an array of library aliases"
            };
        }

        var items = new List<string>();
        foreach (var part in SplitTopLevel(value[1..^1], ','))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            if (!GradleCatalogSyntax.TryQuotedString(trimmed, out var item) || item.Contains('$'))
            {
                return new GradleCatalogBundle
                {
                    SourceFile = filePath,
                    Line = line,
                    Problem = "bundle contains a non-literal library alias"
                };
            }
            items.Add(item);
        }

        return new GradleCatalogBundle
        {
            SourceFile = filePath,
            Line = line,
            Libraries = items
        };
    }

    private static GradleVersionSpec ReadVersionSpec(Dictionary<string, string> fields, int line)
    {
        if (fields.ContainsKey("version.ref"))
        {
            if (!fields.TryGetValue("version.ref", out var rawRef) ||
                !GradleCatalogSyntax.TryQuotedString(rawRef, out var reference) ||
                reference.Contains('$'))
            {
                return new GradleVersionSpec { Declared = true, Problem = "version.ref is not a literal string", Line = line };
            }
            return new GradleVersionSpec { Declared = true, Ref = reference, Line = line };
        }

        if (fields.TryGetValue("version", out var rawVersion))
        {
            var (literal, problem) = ParseVersionValue(rawVersion);
            return new GradleVersionSpec { Declared = true, Literal = literal, Problem = problem, Line = line };
        }

        return GradleVersionSpec.Missing(line);
    }

    private static (string? Value, string? Problem) ParseVersionDeclaration(string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith('{'))
        {
            var fields = ParseInlineTable(raw);
            if (fields is null) return (null, "rich version table could not be parsed");
            if (!fields.TryGetValue("require", out var require)) return (null, "rich version declares no require");
            return ParseVersionLiteral(require);
        }
        return ParseVersionLiteral(raw);
    }

    private static (string? Value, string? Problem) ParseVersionValue(string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith('{'))
        {
            var fields = ParseInlineTable(raw);
            if (fields is null) return (null, "rich version table could not be parsed");
            if (!fields.TryGetValue("require", out var require)) return (null, "rich version declares no require");
            return ParseVersionLiteral(require);
        }
        return ParseVersionLiteral(raw);
    }

    private static (string? Value, string? Problem) ParseVersionLiteral(string raw)
    {
        if (!GradleCatalogSyntax.TryQuotedString(raw, out var value))
            return (null, "version is not a literal string");
        if (value.Contains('$'))
            return (null, "version is computed");
        return (value, null);
    }

    private static bool TryReadLiteralField(Dictionary<string, string> fields, string name,
        out string? value, out string? problem)
    {
        value = null;
        problem = null;
        if (!fields.TryGetValue(name, out var raw))
        {
            problem = $"{name} is missing";
            return false;
        }
        if (!GradleCatalogSyntax.TryQuotedString(raw, out var parsed))
        {
            problem = $"{name} is not a literal string";
            return false;
        }
        if (parsed.Contains('$'))
        {
            problem = $"{name} contains a computed value";
            return false;
        }
        value = parsed;
        return true;
    }

    private static Dictionary<string, string>? ParseInlineTable(string raw)
    {
        raw = raw.Trim();
        if (raw.Length < 2 || raw[0] != '{' || raw[^1] != '}') return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in SplitTopLevel(raw[1..^1], ','))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            var equals = GradleCatalogSyntax.FindOutsideQuotes(trimmed, '=');
            if (equals <= 0) return null;
            var key = GradleCatalogSyntax.UnquoteKey(trimmed[..equals].Trim());
            if (key.Length == 0) return null;
            fields[key] = trimmed[(equals + 1)..].Trim();
        }
        return fields;
    }

    private static IEnumerable<string> SplitTopLevel(string text, char separator)
    {
        var start = 0;
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var current = text[i];
            if (quote == '"' && current == '\\' && !escaped) { escaped = true; continue; }
            if (!escaped && quote != '\0' && current == quote) { quote = '\0'; escaped = false; continue; }
            if (quote == '\0' && (current == '"' || current == '\'')) { quote = current; escaped = false; continue; }
            escaped = false;
            if (quote != '\0') continue;
            if (current is '{' or '[') { depth++; continue; }
            if (current is '}' or ']') { depth--; continue; }
            if (current == separator && depth == 0)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        yield return text[start..];
    }

    private static int DelimiterBalance(string text, char open, char close)
    {
        var balance = 0;
        var quote = '\0';
        var escaped = false;
        foreach (var current in text)
        {
            if (quote == '"' && current == '\\' && !escaped) { escaped = true; continue; }
            if (!escaped && quote != '\0' && current == quote) { quote = '\0'; escaped = false; continue; }
            if (quote == '\0' && (current == '"' || current == '\'')) { quote = current; escaped = false; continue; }
            escaped = false;
            if (quote != '\0') continue;
            if (current == open) balance++;
            else if (current == close) balance--;
        }
        return balance;
    }
}

internal sealed class GradleCatalogSet
{
    private sealed record DeclaredCatalogFile(string Namespace, string Path, string SettingsFile, int Line);
    private sealed record UnresolvedCatalogPath(string Namespace, string Expression, string SettingsFile, int Line);

    private readonly Dictionary<string, GradleCatalog> _catalogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GradleCatalog> _parsedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _filesByNamespace = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _missingDeclared = new(StringComparer.Ordinal);
    private readonly List<string> _namespaces = new();
    private readonly List<UnresolvedCatalogPath> _unresolvedPaths = new();

    public IReadOnlyList<string> Namespaces => _namespaces;

    public static GradleCatalogSet Load(ProjectContext context)
    {
        var set = new GradleCatalogSet();
        var declared = new List<DeclaredCatalogFile>();
        var unresolved = new List<UnresolvedCatalogPath>();

        foreach (var settingsFile in new[] { "settings.gradle", "settings.gradle.kts" })
        {
            if (!context.Fs.FileExists(settingsFile)) continue;
            var text = context.Read(settingsFile);
            if (text is null) continue;
            ParseSettings(settingsFile, text, declared, unresolved);
        }
        set._unresolvedPaths.AddRange(unresolved);

        set.EnsureNamespace("libs");
        foreach (var declaration in declared) set.EnsureNamespace(declaration.Namespace);

        var gradleFiles = new List<string>();
        if (context.Fs.FileExists("gradle/libs.versions.toml")) gradleFiles.Add("gradle/libs.versions.toml");
        CollectGradleCatalogs(context, "gradle", gradleFiles, 0);
        foreach (var path in gradleFiles)
            set.AddFileToNamespace("libs", path, context);

        foreach (var declaration in declared)
        {
            if (!context.Fs.FileExists(declaration.Path))
            {
                set.AddMissingDeclared(declaration.Namespace, declaration.Path);
                continue;
            }
            set.AddFileToNamespace(declaration.Namespace, declaration.Path, context);
        }

        return set;
    }

    public void WarnSettingsProblems(ProjectContext context)
    {
        foreach (var problem in _unresolvedPaths)
        {
            context.Warn("catalog-path-unresolved",
                $"Could not read Gradle version catalog path '{problem.Expression}': only a simple literal relative .toml path is supported.",
                problem.SettingsFile, problem.Line);
        }
    }

    public bool HasCatalog(string ns) =>
        _filesByNamespace.TryGetValue(ns, out var files) && files.Count > 0;

    public IReadOnlyList<string> MissingDeclaredFor(string ns) =>
        _missingDeclared.TryGetValue(ns, out var files) ? files : [];

    public string? PrimaryFile(string ns)
    {
        if (!_filesByNamespace.TryGetValue(ns, out var files) || files.Count == 0) return null;
        return files[0];
    }

    public GradleCatalogPlugin? FindPlugin(string ns, string alias)
    {
        if (!_catalogs.TryGetValue(ns, out var catalog)) return null;
        if (catalog.Plugins.TryGetValue(alias, out var exact)) return exact;
        var normalized = GradleCatalogSyntax.NormalizeAlias(alias);
        foreach (var (key, value) in catalog.Plugins)
        {
            if (string.Equals(GradleCatalogSyntax.NormalizeAlias(key), normalized, StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    public GradleCatalogLibrary? FindLibrary(string ns, string alias)
    {
        if (!_catalogs.TryGetValue(ns, out var catalog)) return null;
        if (catalog.Libraries.TryGetValue(alias, out var exact)) return exact;
        var normalized = GradleCatalogSyntax.NormalizeAlias(alias);
        foreach (var (key, value) in catalog.Libraries)
        {
            if (string.Equals(GradleCatalogSyntax.NormalizeAlias(key), normalized, StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    public GradleCatalogBundle? FindBundle(string ns, string alias)
    {
        if (!_catalogs.TryGetValue(ns, out var catalog)) return null;
        if (catalog.Bundles.TryGetValue(alias, out var exact)) return exact;
        var normalized = GradleCatalogSyntax.NormalizeAlias(alias);
        foreach (var (key, value) in catalog.Bundles)
        {
            if (string.Equals(GradleCatalogSyntax.NormalizeAlias(key), normalized, StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    public GradleVersionResolution ResolveVersion(string ns, string sourceFile, GradleVersionSpec spec)
    {
        if (spec.Problem is not null)
            return new(null, sourceFile, spec.Line, true, spec.Problem);
        if (spec.Literal is not null)
            return new(spec.Literal, sourceFile, spec.Line, spec.Declared, null);
        if (spec.Ref is null)
            return new(null, sourceFile, spec.Line, spec.Declared, null);

        GradleCatalogVersionValue? found = null;
        if (_parsedFiles.TryGetValue(sourceFile, out var sourceCatalog))
            found = FindVersionInCatalog(sourceCatalog, spec.Ref);
        found ??= FindVersionInNamespace(ns, spec.Ref);
        if (found is null)
            return new(null, sourceFile, spec.Line, true, $"version reference '{spec.Ref}' was not found");
        if (!found.IsResolved)
            return new(null, found.SourceFile, found.Line, true, found.Problem ?? "version reference could not be resolved");
        return new(found.Value, found.SourceFile, found.Line, true, null);
    }

    public GradleVersionResolution ResolveVersionAlias(string ns, string alias)
    {
        var found = FindVersionInNamespace(ns, alias);
        if (found is null)
            return new(null, PrimaryFile(ns), null, true, $"version alias '{alias}' was not found");
        if (!found.IsResolved)
            return new(null, found.SourceFile, found.Line, true, found.Problem ?? "version alias could not be resolved");
        return new(found.Value, found.SourceFile, found.Line, true, null);
    }

    private GradleCatalogVersionValue? FindVersionInNamespace(string ns, string name)
    {
        if (!_catalogs.TryGetValue(ns, out var catalog)) return null;
        return FindVersionInCatalog(catalog, name);
    }

    private static GradleCatalogVersionValue? FindVersionInCatalog(GradleCatalog catalog, string name)
    {
        if (catalog.Versions.TryGetValue(name, out var exact)) return exact;
        var normalized = GradleCatalogSyntax.NormalizeAlias(name);
        foreach (var (key, value) in catalog.Versions)
        {
            if (string.Equals(GradleCatalogSyntax.NormalizeAlias(key), normalized, StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    private static void CollectGradleCatalogs(ProjectContext context, string directory, List<string> files, int depth)
    {
        if (depth > 4) return;
        foreach (var name in context.Fs.ListFiles(directory, "*.toml").OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (directory == "gradle" && string.Equals(name, "libs.versions.toml", StringComparison.OrdinalIgnoreCase))
                continue;
            var path = directory + "/" + name;
            if (!files.Contains(path, StringComparer.OrdinalIgnoreCase)) files.Add(path);
        }
        foreach (var child in context.Fs.ListDirectories(directory).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (child.StartsWith('.')) continue;
            CollectGradleCatalogs(context, directory + "/" + child, files, depth + 1);
        }
    }

    private void EnsureNamespace(string ns)
    {
        if (_catalogs.ContainsKey(ns)) return;
        _catalogs[ns] = new GradleCatalog();
        _filesByNamespace[ns] = new List<string>();
        _namespaces.Add(ns);
    }

    private void AddFileToNamespace(string ns, string path, ProjectContext context)
    {
        EnsureNamespace(ns);
        var files = _filesByNamespace[ns];
        if (files.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        files.Add(path);

        if (!_parsedFiles.TryGetValue(path, out var parsed))
        {
            var text = context.Read(path);
            if (text is null) return;
            parsed = GradleCatalogParser.ParseFile(path, text);
            _parsedFiles[path] = parsed;
        }
        MergeInto(_catalogs[ns], parsed);
    }

    private void AddMissingDeclared(string ns, string path)
    {
        EnsureNamespace(ns);
        if (!_missingDeclared.TryGetValue(ns, out var missing))
        {
            missing = new List<string>();
            _missingDeclared[ns] = missing;
        }
        if (!missing.Contains(path, StringComparer.OrdinalIgnoreCase)) missing.Add(path);
    }

    private static void MergeInto(GradleCatalog target, GradleCatalog source)
    {
        foreach (var (key, value) in source.Versions) target.Versions.TryAdd(key, value);
        foreach (var (key, value) in source.Plugins) target.Plugins.TryAdd(key, value);
        foreach (var (key, value) in source.Libraries) target.Libraries.TryAdd(key, value);
        foreach (var (key, value) in source.Bundles) target.Bundles.TryAdd(key, value);
    }

    private static void ParseSettings(string settingsFile, string text,
        List<DeclaredCatalogFile> declared, List<UnresolvedCatalogPath> unresolved)
    {
        var scopeStart = 0;
        var scopeEnd = text.Length;
        var catalogsMatch = GradleCatalogSyntax.Rx(@"\bversionCatalogs\s*\{").Match(text);
        if (catalogsMatch.Success)
        {
            var open = catalogsMatch.Index + catalogsMatch.Length - 1;
            var close = FindMatchingDelimiter(text, open, '{', '}');
            if (close > open)
            {
                scopeStart = open + 1;
                scopeEnd = close;
            }
        }

        var scope = text[scopeStart..scopeEnd];
        var createRegex = GradleCatalogSyntax.Rx(@"\bcreate\s*\(\s*(?<q>[""'])(?<name>[A-Za-z_][A-Za-z0-9_]*)\k<q>\s*\)\s*\{");
        var fromRegex = GradleCatalogSyntax.Rx(@"\bfrom\s*\(\s*files\s*\(");
        var createRanges = new List<(int Start, int End)>();

        foreach (Match match in createRegex.Matches(scope))
        {
            if (IsCommentAt(scope, match.Index)) continue;
            var open = match.Index + match.Length - 1;
            var close = FindMatchingDelimiter(scope, open, '{', '}');
            if (close <= open) close = scope.Length;
            createRanges.Add((match.Index, close));

            var block = scope[(open + 1)..close];
            var blockOffset = scopeStart + open + 1;
            var ns = match.Groups["name"].Value;
            foreach (Match fromMatch in fromRegex.Matches(block))
            {
                if (IsCommentAt(block, fromMatch.Index)) continue;
                ParseFromFilesMatch(block, fromMatch, blockOffset, ns, settingsFile, text, declared, unresolved);
            }
        }

        foreach (Match fromMatch in fromRegex.Matches(scope))
        {
            if (IsCommentAt(scope, fromMatch.Index)) continue;
            if (createRanges.Any(range => fromMatch.Index >= range.Start && fromMatch.Index < range.End)) continue;
            ParseFromFilesMatch(scope, fromMatch, scopeStart, "libs", settingsFile, text, declared, unresolved);
        }
    }

    private static bool IsCommentAt(string source, int index)
    {
        var lineStart = source.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        if (index == 0) lineStart = 0;
        var prefix = source[lineStart..index];
        return prefix.Contains("//", StringComparison.Ordinal);
    }

    private static void ParseFromFilesMatch(string source, Match match, int sourceOffset, string ns,
        string settingsFile, string settingsText,
        List<DeclaredCatalogFile> declared, List<UnresolvedCatalogPath> unresolved)
    {
        var openParenForFiles = match.Index + match.Length - 1;
        var closeParenForFiles = FindMatchingDelimiter(source, openParenForFiles, '(', ')');
        if (closeParenForFiles < 0) return;

        var expression = source[(openParenForFiles + 1)..closeParenForFiles].Trim();
        var line = ParserText.LineOf(settingsText, sourceOffset + match.Index);
        if (GradleCatalogSyntax.TrySimpleRelativeTomlPath(expression, out var path))
            declared.Add(new DeclaredCatalogFile(ns, path, settingsFile, line));
        else
            unresolved.Add(new UnresolvedCatalogPath(ns, expression, settingsFile, line));
    }

    private static int FindMatchingDelimiter(string text, int openIndex, char open, char close)
    {
        if (openIndex < 0 || openIndex >= text.Length) return -1;
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        for (var i = openIndex; i < text.Length; i++)
        {
            var current = text[i];
            if (quote == '"' && current == '\\' && !escaped) { escaped = true; continue; }
            if (!escaped && quote != '\0' && current == quote) { quote = '\0'; escaped = false; continue; }
            if (quote == '\0' && (current == '"' || current == '\'')) { quote = current; escaped = false; continue; }
            escaped = false;
            if (quote != '\0') continue;

            if (current == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    var newline = text.IndexOf('\n', i + 2);
                    if (newline < 0) return -1;
                    i = newline;
                    continue;
                }
                if (text[i + 1] == '*')
                {
                    var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) return -1;
                    i = end + 1;
                    continue;
                }
            }

            if (current == open) depth++;
            else if (current == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
}
