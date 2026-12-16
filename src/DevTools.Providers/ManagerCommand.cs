using System.Text.Json.Serialization;

namespace DevTools.Providers;

/// <summary>
/// One documented version-manager command as an argv array, or, when it cannot run unattended,
/// the instruction to show instead. Never a shell string (DESIGN.md §10.3 rule 9).
/// </summary>
public sealed record ManagerCommand
{
    /// <summary>What the command does, e.g. <c>Reinstall node 20.11.0 (manager fnm)</c>.</summary>
    public string Description { get; init; } = "";

    /// <summary>The executable; null when the command must be run by hand.</summary>
    public string? FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>For a manual command: what to do by hand.</summary>
    public string? Instruction { get; init; }

    [JsonIgnore]
    public bool Runnable => FileName is not null;

    [JsonIgnore]
    public string Display => FileName is null
        ? Instruction ?? Description
        : FileName + (Arguments.Count == 0 ? "" : " " + string.Join(' ', Arguments));

    public static ManagerCommand Run(string description, string fileName, IReadOnlyList<string> arguments) =>
        new() { Description = description, FileName = fileName, Arguments = arguments };

    public static ManagerCommand Manual(string description, string instruction) =>
        new() { Description = description, Instruction = instruction };
}
