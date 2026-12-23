using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevTools.Providers;

/// <summary>
/// The JSON the devtools CLI writes, and the one serializer both the CLI and its readers use.
/// The desktop app reads a WSL distribution through this contract (<see cref="WslSnapshots"/>),
/// so a field renamed on one side fails the round-trip tests instead of a user's cleanup.
/// </summary>
public static class CliJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Null when the text is not JSON of that shape.</summary>
    public static T? Read<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Options); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
    }
}

/// <summary>
/// The outcome of every reviewed command's <c>--apply --json</c> (install, update, prune,
/// clean-cache, undo, sync, pin, migrate, default), and of a command refused before it ran.
/// <see cref="Refused"/> means nothing ran: missing <c>--yes</c>, a changed plan token, or a plan
/// that could not be built. Exit codes follow: 0 succeeded, 1 a step failed, 2 refused.
/// </summary>
public sealed record CliApplied<TItem>
{
    public bool Refused { get; init; }

    public bool Succeeded { get; init; }

    public string? Error { get; init; }

    /// <summary>Where byte-exact backups of edited files went, when the plan edited files.</summary>
    public string? BackupDirectory { get; init; }

    /// <summary>One result per step that ran or was recorded, in plan order.</summary>
    public IReadOnlyList<TItem> Items { get; init; } = [];
}

/// <summary><c>devtools prune --json</c>: the reclaimable build-artifact directories and the plan token for all of them.</summary>
public sealed record CliCleanupPlan(string Plan, IReadOnlyList<CliCleanupTarget> Targets);

/// <summary>One artifact directory. <see cref="Plan"/> is the token that applies this directory alone.</summary>
public sealed record CliCleanupTarget(string Project, string Path, long? SizeBytes, string Plan, bool Available);

/// <summary><c>devtools migrate TOOL --to V --json</c>: every pin-file edit the migration would write.</summary>
public sealed record CliMigrationPlan(
    string Tool,
    string Target,
    string Plan,
    int Projects,
    IReadOnlyList<CliMigrationEdit> Edits,
    IReadOnlyList<string> Skipped);

public sealed record CliMigrationEdit(
    string Project,
    string ProjectPath,
    string Path,
    string RelativePath,
    string Change,
    string Before,
    string After);
