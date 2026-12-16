using DevTools.Providers;

namespace DevTools.Cli;

/// <summary>
/// The one dry-run/apply gate for every command that changes the machine: install, update, prune,
/// clean-cache, undo, sync, pin, migrate and default (DESIGN.md §10.1).
/// Without --apply it shows the plan and its token and changes nothing. With --apply it hands
/// --yes and --plan to the execution, whose <c>ActionExecutor</c> refuses a missing confirmation
/// or a changed token. JSON output is never preceded by text, and every outcome uses
/// <see cref="CliApplied{TItem}"/>: exit 0 succeeded, 1 a step failed, 2 refused.
/// </summary>
internal static partial class Commands
{
    /// <summary>What a dry run shows. <paramref name="Token"/> null means there is nothing to apply.</summary>
    private sealed record Review(object Json, Action Write, string? Token, int ExitCode = 0);

    /// <summary>Flags that select how a command runs rather than what its plan contains, left out of the apply hint.</summary>
    private static readonly HashSet<string> RunFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "apply", "yes", "plan", "diff", "limit", "check", "refresh"
    };

    private static int Reviewed<TItem>(Args args, Func<Review> review,
        Func<bool, string?, CliApplied<TItem>> apply, Action<TItem> writeItem, Action<CliApplied<TItem>>? after = null)
    {
        if (!args.Has("apply"))
        {
            var plan = review();
            if (args.Json)
            {
                JsonOut.Write(plan.Json);
                return plan.ExitCode;
            }

            plan.Write();
            Out.Line();
            Out.Line(Out.DimText("  dry run — nothing was changed."));
            if (plan.Token is not null) Out.Line(Out.DimText("  apply it: ") + ApplyCommand(args, plan.Token));
            Out.Line();
            return plan.ExitCode;
        }

        var applied = apply(args.Has("yes"), args.Value("plan"));
        if (!applied.Succeeded && applied.Items.Count == 0) applied = applied with { Refused = true };

        if (args.Json)
        {
            JsonOut.Write(applied);
        }
        else if (applied.Refused)
        {
            Out.Line(Out.RedText("refused: ") + applied.Error);
        }
        else
        {
            foreach (var item in applied.Items) writeItem(item);
            if (applied.Items.Count == 0) Out.Line("  " + Out.GreenText("nothing to change."));
            if (applied.Error is not null) Out.Line(Out.RedText("  " + applied.Error));
            if (applied.BackupDirectory is not null) Out.Line(Out.DimText("  backups: " + applied.BackupDirectory));
            after?.Invoke(applied);
        }

        return applied.Succeeded ? 0 : applied.Refused ? 2 : 1;
    }

    /// <summary>A command refused before it had a plan: bad arguments, no index, no single matching target.</summary>
    private static int Refuse(Args args, string error)
    {
        if (args.Json) JsonOut.Write(new CliApplied<object> { Refused = true, Error = error });
        else Out.Line(Out.RedText("refused: ") + error);
        return 2;
    }

    private static CliApplied<TItem> Applied<TItem>(bool succeeded, IReadOnlyList<TItem> items, string? error,
        string? backupDirectory = null) =>
        new() { Succeeded = succeeded, Items = items, Error = error, BackupDirectory = backupDirectory };

    /// <summary>The command the user ran, with the same filters, plus --apply --yes --plan TOKEN.</summary>
    private static string ApplyCommand(Args args, string token)
    {
        var parts = new List<string> { "devtools", args.Command };
        parts.AddRange(args.Positional.Select(Quote));
        foreach (var (name, value) in args.Flags)
        {
            if (RunFlags.Contains(name)) continue;
            parts.Add("--" + name);
            if (value is not null && value != "true") parts.Add(Quote(value));
        }

        parts.AddRange(["--apply", "--yes", "--plan", token]);
        return string.Join(' ', parts);
    }

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '$' or '`' or ';' or '&' or '|')
            ? value
            : "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
