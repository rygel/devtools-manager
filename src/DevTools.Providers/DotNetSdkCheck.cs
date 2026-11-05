using System.Text.RegularExpressions;

namespace DevTools.Providers;

/// <summary>One installed .NET SDK as reported by <c>dotnet sdk check</c>.</summary>
/// <param name="Version">The installed SDK version.</param>
/// <param name="Status">The status text exactly as the command printed it, such as "Up to date." or "Patch 10.0.204 is available.".</param>
/// <param name="LatestPatch">The newer patch named by the status, or null when the status names none.</param>
public sealed record SdkCheckEntry(string Version, string Status, string? LatestPatch)
{
    public bool PatchAvailable => LatestPatch is not null;
}

/// <summary>
/// Reads the ".NET SDKs" table printed by <c>dotnet sdk check</c>. The .NET entry in endoflife.date lists runtime
/// versions, so SDK patch status can only come from this command.
/// </summary>
public static class DotNetSdkCheck
{
    private static readonly Regex SdkRow = new(@"^(\d+\.\d+\.\d+\S*)\s+(\S.*?)\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex PatchAvailable = new(@"^Patch (\d+\.\d+\.\d+\S*) is available\.?$", RegexOptions.CultureInvariant);

    public static IReadOnlyList<SdkCheckEntry> Parse(string output)
    {
        var result = new List<SdkCheckEntry>();
        var inSdkTable = false;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line == ".NET SDKs:")
            {
                inSdkTable = true;
                continue;
            }

            if (!inSdkTable) continue;
            if (line.Length == 0 || line.StartsWith(".NET Runtimes", StringComparison.Ordinal)) break;
            var row = SdkRow.Match(line);
            if (!row.Success) continue;

            var status = row.Groups[2].Value;
            var patch = PatchAvailable.Match(status);
            result.Add(new SdkCheckEntry(row.Groups[1].Value, status, patch.Success ? patch.Groups[1].Value : null));
        }

        return result;
    }

    /// <summary>Runs <c>dotnet sdk check</c>. Returns the parsed table, or the reason it could not run.</summary>
    public static (IReadOnlyList<SdkCheckEntry>? Entries, string? Error) Run(IProcessRunner runner, string dotnetPath)
    {
        var process = runner.Run(dotnetPath, ["sdk", "check"], TimeSpan.FromMinutes(2));
        if (!process.Succeeded)
            return (null, process.Error ?? (process.TimedOut ? "timed out" : $"exit code {process.ExitCode}: {process.StdErr.Trim()}"));

        var entries = Parse(process.StdOut);
        return entries.Count == 0
            ? (null, "no .NET SDK rows in the output: " + process.StdOut.Trim())
            : (entries, null);
    }
}
