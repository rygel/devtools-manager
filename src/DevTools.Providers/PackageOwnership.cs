using System.Text.RegularExpressions;

namespace DevTools.Providers;

/// <summary>Which package manager installed an executable, and the package name that manager uses.</summary>
public sealed record PackageOwner(string Manager, string Package);

/// <summary>
/// Works out who owns an executable found on PATH. Homebrew and Scoop are read from the real path
/// (Cellar and apps folders), Chocolatey from its lib folder, winget from its Links/Packages folders
/// confirmed by `winget list`, and apt, rpm and pacman from their package databases. Anything not
/// recognised returns null, and the planner keeps the tool's own command.
/// </summary>
public static partial class PackageOwnership
{
    [GeneratedRegex("""^\s*path\s*=\s*"?(?<path>[^"\r\n]+?)"?\s*$""", RegexOptions.Multiline)]
    private static partial Regex ShimPath();

    [GeneratedRegex(@"/Microsoft/WinGet/Packages/(?<folder>[^/]+)/", RegexOptions.IgnoreCase)]
    private static partial Regex WingetPackagePath();

    [GeneratedRegex(@"/Microsoft/WinGet/Links/(?<name>[^/]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WingetLinkPath();

    // WinGet stores portable packages under
    // Packages/<PackageIdentifier>_<Source>_<PublisherHash>, for example
    // DenoLand.Deno_Microsoft.Winget.Source_8wekyb3d8bbwe.
    [GeneratedRegex(@"^(?<id>[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+)_(?<source>[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)_(?<hash>[A-Za-z0-9]{8,})$")]
    private static partial Regex WingetPackageFolder();

    /// <summary>Resolves symlinks and shims, then asks the owning manager. Probes Linux databases only when needed.</summary>
    public static PackageOwner? Detect(string executable, IProcessRunner? runner = null)
    {
        var real = Resolve(executable);
        var fromPath = FromPath(real, File.Exists);
        if (fromPath is not null)
        {
            // A winget package folder names a candidate package id; confirm it with winget's own
            // installed-package list before treating it as owned. If winget is unavailable or
            // disagrees, fail closed and let the planner use its manual/system route.
            if (fromPath.Manager == "winget" && OperatingSystem.IsWindows())
                return ConfirmWinget(fromPath.Package, runner ?? ProcessRunner.Shared);
            return fromPath;
        }

        if (OperatingSystem.IsWindows()) return null;
        return FromDatabases(real, runner ?? ProcessRunner.Shared);
    }

    /// <summary>
    /// Reads Cellar, Scoop/Chocolatey and winget folders. Pure: the file check and optional
    /// link resolver are injected for tests.
    /// </summary>
    public static PackageOwner? FromPath(string path, Func<string, bool> fileExists, Func<string, string?>? resolveLink = null)
    {
        var normalised = path.Replace('\\', '/');

        var cellar = Regex.Match(normalised, @"/Cellar/(?<formula>[^/]+)/");
        if (cellar.Success) return new PackageOwner("brew", cellar.Groups["formula"].Value);

        var scoopApp = Regex.Match(normalised, @"/scoop/apps/(?<app>[^/]+)/", RegexOptions.IgnoreCase);
        if (scoopApp.Success) return new PackageOwner("scoop", scoopApp.Groups["app"].Value);

        var choco = Regex.Match(normalised, @"/chocolatey/lib/(?<pkg>[^/]+)/", RegexOptions.IgnoreCase);
        if (choco.Success) return new PackageOwner("choco", choco.Groups["pkg"].Value);

        var wingetPackage = WingetPackagePath().Match(normalised);
        if (wingetPackage.Success && ParseWingetPackageFolder(wingetPackage.Groups["folder"].Value) is { } wingetId)
            return new PackageOwner("winget", wingetId);

        // A WinGet Links entry is a symlink. Its name alone does not identify the package;
        // only a resolved target under Packages/ is evidence.
        var wingetLink = WingetLinkPath().Match(normalised);
        if (wingetLink.Success)
        {
            if (resolveLink is null) return null;
            var target = resolveLink(path);
            if (!string.IsNullOrEmpty(target) && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
                return FromPath(target, fileExists, null);
            return null;
        }

        // A Scoop shim is a launcher; the .shim file beside it names the real executable.
        var shim = Regex.Match(normalised, @"/scoop/shims/(?<name>[^/]+?)(\.exe)?$", RegexOptions.IgnoreCase);
        if (shim.Success)
        {
            var shimFile = Path.Combine(Path.GetDirectoryName(path)!, shim.Groups["name"].Value + ".shim");
            if (fileExists(shimFile) && TryReadShimTarget(shimFile) is { } target && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
                return FromPath(target, fileExists);
        }

        return null;
    }

    /// <summary>The target a Scoop shim launches, read from its <c>path = "..."</c> line.</summary>
    public static string? ParseShimTarget(string contents)
    {
        var match = ShimPath().Match(contents);
        return match.Success ? match.Groups["path"].Value.Trim() : null;
    }

    private static string? TryReadShimTarget(string shimFile)
    {
        try { return ParseShimTarget(File.ReadAllText(shimFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>dpkg -S prints "package:amd64: /usr/bin/node". The package is the part before the first colon.</summary>
    public static string? ParseDpkg(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(line) || line.StartsWith("dpkg-query:", StringComparison.Ordinal)) return null;
        var name = line.Split(':')[0].Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>rpm -qf prints the package name and version, for example "nodejs-22.1.0-1.fc41.x86_64".</summary>
    public static string? ParseRpm(string output)
    {
        var line = output.Trim();
        if (line.Length == 0 || line.Contains("not owned", StringComparison.OrdinalIgnoreCase)) return null;
        return line.Split('\n')[0].Trim();
    }

    /// <summary>pacman -Qo prints "/usr/bin/node is owned by nodejs 22.1.0-1".</summary>
    public static string? ParsePacman(string output)
    {
        var match = Regex.Match(output, @"is owned by (?<pkg>\S+)");
        return match.Success ? match.Groups["pkg"].Value : null;
    }

    /// <summary>
    /// A WinGet portable package folder is "&lt;PackageId&gt;_&lt;Source&gt;_&lt;PublisherHash&gt;".
    /// Returns the package id only when the whole folder has that documented shape; a vague
    /// folder name is not enough evidence and returns null.
    /// </summary>
    public static string? ParseWingetPackageFolder(string folderName)
    {
        var match = WingetPackageFolder().Match(folderName.Trim());
        return match.Success ? match.Groups["id"].Value : null;
    }

    /// <summary>
    /// Reads package ids from the fixed-width table printed by <c>winget list</c>. Column offsets
    /// come from the English header (the query passes --output-locale en-US); a missing or
    /// unrecognised header returns no ids rather than guessing.
    /// </summary>
    public static IReadOnlyList<string> ParseWingetList(string output)
    {
        var lines = output.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var headerIndex = Array.FindIndex(lines, line =>
            line.Contains("Name", StringComparison.Ordinal) &&
            line.Contains("Id", StringComparison.Ordinal) &&
            line.Contains("Version", StringComparison.Ordinal));
        if (headerIndex < 0) return [];

        var header = lines[headerIndex];
        var idStart = header.IndexOf("Id", StringComparison.Ordinal);
        var versionStart = header.IndexOf("Version", idStart + 2, StringComparison.Ordinal);
        if (idStart < 0 || versionStart <= idStart) return [];

        var ids = new List<string>();
        for (var i = headerIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Trim().All(character => character is '-' or ' ')) continue;
            if (line.Length < versionStart) continue;

            var id = line[idStart..versionStart].Trim();
            if (id.Length == 0 || id.Any(char.IsWhiteSpace)) continue;
            ids.Add(id);
        }

        return ids;
    }

    /// <summary>
    /// Confirms a candidate package id with <c>winget list --id &lt;id&gt; -e</c>. Returns null
    /// when winget is absent, the query fails, or the exact id is not in the result.
    /// </summary>
    internal static PackageOwner? ConfirmWinget(string packageId, IProcessRunner runner, Func<string, string?>? findExecutable = null)
    {
        var winget = (findExecutable ?? PathSolver.Which)("winget");
        if (winget is null) return null;

        var result = runner.Run(winget,
            ["list", "--id", packageId, "-e", "--disable-interactivity", "--output-locale", "en-US", "--accept-source-agreements"],
            TimeSpan.FromSeconds(10), ProcessRunner.NeutralWorkingDirectory);
        if (!result.Succeeded) return null;

        var listed = ParseWingetList(result.StdOut)
            .FirstOrDefault(id => string.Equals(id, packageId, StringComparison.OrdinalIgnoreCase));
        return listed is null ? null : new PackageOwner("winget", listed);
    }

    private static PackageOwner? FromDatabases(string real, IProcessRunner runner)
    {
        var dpkg = PathSolver.Which("dpkg");
        if (dpkg is not null)
        {
            var result = runner.Run(dpkg, ["-S", real], TimeSpan.FromSeconds(5), ProcessRunner.NeutralWorkingDirectory);
            if (result.Succeeded && ParseDpkg(result.StdOut) is { } package) return new PackageOwner("apt", package);
        }

        var rpm = PathSolver.Which("rpm");
        if (rpm is not null)
        {
            var result = runner.Run(rpm, ["-qf", real], TimeSpan.FromSeconds(5), ProcessRunner.NeutralWorkingDirectory);
            if (result.Succeeded && ParseRpm(result.StdOut) is { } package) return new PackageOwner("dnf", package);
        }

        var pacman = PathSolver.Which("pacman");
        if (pacman is not null)
        {
            var result = runner.Run(pacman, ["-Qo", real], TimeSpan.FromSeconds(5), ProcessRunner.NeutralWorkingDirectory);
            if (result.Succeeded && ParsePacman(result.StdOut) is { } package) return new PackageOwner("pacman", package);
        }

        return null;
    }

    /// <summary>Follows symlinks (Homebrew's bin entries point into Cellar) to the file the manager installed.</summary>
    private static string Resolve(string path)
    {
        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }
}
