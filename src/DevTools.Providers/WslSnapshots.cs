using System.Text;
using System.Text.Json;
using DevTools.Core.Model;

namespace DevTools.Providers;

/// <summary>Read separately indexed WSL environments using fixed shell code and separately passed arguments.</summary>
public sealed class WslSnapshots(IProcessRunner? runner = null)
{
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Shared;

    public (IReadOnlyList<string> Names, string? Error) List()
    {
        var result = _runner.Run("wsl.exe", ["--list", "--quiet"], TimeSpan.FromSeconds(10), outputEncoding: Encoding.Unicode);
        if (!result.Succeeded) return ([], result.Error ?? (string.IsNullOrWhiteSpace(result.StdErr)
            ? $"WSL discovery failed with exit code {result.ExitCode}." : result.StdErr.Trim()));
        return (result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => name.Trim('\uFEFF', '\0')).Where(name => name.Length > 0).ToArray(), null);
    }

    public (IndexSnapshot? Snapshot, string? Error) Load(string distribution)
    {
        var result = RunInDistribution(distribution, ["snapshot", "--json"]);
        if (!result.Succeeded) return (null, "Could not read the WSL index. Install devtools in this distribution and run a scan. " + (result.Error ?? result.StdErr.Trim()));
        var snapshot = CliJson.Read<IndexSnapshot>(result.StdOut);
        if (snapshot is null) return (null, "The WSL command did not return a valid index.");
        return snapshot.EnvironmentName == "WSL: " + distribution
            ? (snapshot, null)
            : (null, "The index does not identify the selected WSL distribution.");
    }

    public (string? Script, string? Error) Environment(string distribution, string projectPath)
    {
        var result = RunInDistribution(distribution, ["env", projectPath, "--shell", "sh"]);
        return result.Succeeded ? (result.StdOut, null) : (null, result.Error ?? result.StdErr.Trim());
    }

    public (bool Succeeded, string Message) Verify(string distribution, string toolchainPath)
    {
        var result = RunInDistribution(distribution, ["verify-toolchain", toolchainPath, "--yes"]);
        return (result.Succeeded, result.Succeeded ? result.StdOut.Trim() : Failure(result));
    }

    public (bool Succeeded, string Message) Scan(string distribution, bool measure, bool noProbe = false)
    {
        var arguments = new List<string> { "scan", "--json" };
        if (measure) arguments.Add("--measure");
        if (noProbe) arguments.Add("--no-probe");
        var result = RunInDistribution(distribution, arguments, TimeSpan.FromMinutes(3));
        return (result.Succeeded, result.Succeeded ? "WSL scan completed." : Failure(result));
    }

    public (InstallPlan? Plan, string? Error) InstallationPlan(string distribution)
    {
        var result = RunInDistribution(distribution, ["install", "--json"]);
        if (!result.Succeeded) return (null, Failure(result));
        var plan = CliJson.Read<InstallPlan>(result.StdOut);
        return plan is null ? (null, "The WSL installation plan could not be read.") : (plan, null);
    }

    public (bool Succeeded, string Message) Install(string distribution, PlannedStep step)
    {
        if (step.Manual) return (false, step.Hint ?? "This step requires manual action.");
        var result = RunInDistribution(distribution, ["install", "--tool", step.Tool, "--version", step.Version,
            "--plan", step.Plan, "--apply", "--yes", "--json"], TimeSpan.FromMinutes(11));
        return Applied(result, _ => "WSL installation completed; rescan to refresh inventory.");
    }

    public (CliMigrationPlan? Plan, string? Error) MigrationPlan(string distribution, MigrationOptions options)
    {
        var result = RunInDistribution(distribution, MigrationArguments(options, apply: false, token: null), TimeSpan.FromMinutes(3));
        if (!result.Succeeded) return (null, Failure(result));
        var plan = CliJson.Read<CliMigrationPlan>(result.StdOut);
        return plan is null || string.IsNullOrEmpty(plan.Plan) || plan.Edits is null || plan.Skipped is null
            ? (null, "The WSL migration plan is incomplete; update the WSL CLI.")
            : (plan, null);
    }

    public (bool Succeeded, string Message) Migrate(string distribution, MigrationOptions options, string token)
    {
        var result = RunInDistribution(distribution, MigrationArguments(options, apply: true, token), TimeSpan.FromMinutes(3));
        return Applied(result, applied => $"Updated {applied.Items.Count} WSL files; rescan to refresh the index." +
            (applied.BackupDirectory is null ? "" : " Backups: " + applied.BackupDirectory));
    }

    private static List<string> MigrationArguments(MigrationOptions options, bool apply, string? token)
    {
        var arguments = new List<string> { "migrate", ToolKinds.Display(options.Tool), "--to", options.Target, "--json" };
        if (options.From is not null) { arguments.Add("--from"); arguments.Add(options.From); }
        if (options.IncludeRanges) arguments.Add("--include-ranges");
        if (apply) { arguments.Add("--apply"); arguments.Add("--yes"); arguments.Add("--plan"); arguments.Add(token ?? ""); }
        return arguments;
    }

    public (IReadOnlyList<CliCleanupTarget> Targets, string? Error) CleanupPlan(string distribution, string projectPath)
    {
        var result = RunInDistribution(distribution, ["prune", "--project", projectPath, "--measure", "--json"], TimeSpan.FromMinutes(2));
        if (!result.Succeeded) return ([], Failure(result));
        var plan = CliJson.Read<CliCleanupPlan>(result.StdOut);
        if (plan?.Targets is null) return ([], "The WSL cleanup plan could not be read.");
        return plan.Targets.Any(t => string.IsNullOrEmpty(t.Path) || string.IsNullOrEmpty(t.Plan))
            ? ([], "The WSL cleanup plan is incomplete.")
            : (plan.Targets, null);
    }

    public (bool Succeeded, string Message) Cleanup(string distribution, string projectPath, CliCleanupTarget target)
    {
        var name = target.Path.Split('/').LastOrDefault() ?? "";
        if (!target.Available || !ArtifactCleanup.IsKnownName(name)) return (false, "The WSL cleanup target is unavailable or unsupported.");
        var result = RunInDistribution(distribution, ["prune", "--project", projectPath, "--artifact", name,
            "--apply", "--yes", "--plan", target.Plan, "--json"], TimeSpan.FromMinutes(3));
        return Applied(result, _ => "Moved the selected WSL target to trash.");
    }

    /// <summary>
    /// Reads a reviewed command's <see cref="CliApplied{TItem}"/>. The CLI exits non-zero when a step
    /// failed or the plan was refused, so the JSON error is preferred over the process output.
    /// </summary>
    private static (bool Succeeded, string Message) Applied(ProcessResult result, Func<CliApplied<JsonElement>, string> success)
    {
        var applied = result.Error is null && !result.TimedOut ? CliJson.Read<CliApplied<JsonElement>>(result.StdOut) : null;
        if (applied is null)
            return result.Succeeded
                ? (false, "The WSL command completed but did not return a valid result; check its audit log.")
                : (false, Failure(result));
        if (applied.Succeeded && result.Succeeded) return (true, success(applied));
        return (false, applied.Error ?? Failure(result));
    }

    private static string Failure(ProcessResult result) => result.Error ?? result.Combined.Trim();

    private ProcessResult RunInDistribution(string distribution, IReadOnlyList<string> arguments, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(20);
        const string command = "if [ -z \"$DOTNET_ROOT\" ] && [ -x \"$HOME/.dotnet/dotnet\" ]; then export DOTNET_ROOT=\"$HOME/.dotnet\"; fi; seconds=$1; shift; if [ -n \"$DEVTOOLS_WSL_BINARY\" ]; then exec timeout \"$seconds\" \"$DEVTOOLS_WSL_BINARY\" \"$@\"; elif [ -x \"$HOME/.local/bin/devtools\" ]; then exec timeout \"$seconds\" \"$HOME/.local/bin/devtools\" \"$@\"; else exec timeout \"$seconds\" devtools \"$@\"; fi";
        var wslArguments = new List<string> { "--distribution", distribution, "--exec", "/bin/sh", "-c", command, "devtools", Math.Max(1, (int)limit.TotalSeconds - 5).ToString(System.Globalization.CultureInfo.InvariantCulture) };
        wslArguments.AddRange(arguments);
        return _runner.Run("wsl.exe", wslArguments, limit);
    }
}
