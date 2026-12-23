using System.Text.Json.Serialization;

namespace DevTools.Providers;

/// <summary>
/// One documented version-manager command as an argv array, or, when it cannot run unattended,
/// the instruction to show instead. Never a shell string (DESIGN.md §10.3 rule 9).
/// </summary>
public sealed record ManagerCommand
{
    /// <summary>What the command does, shown to the user, e.g. <c>Reinstall node 20.11.0 (manager fnm)</c>.</summary>
    public string Description { get; init; } = "";

    /// <summary>The executable; null when there is no command, only an instruction.</summary>
    public string? FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// True when the argv must be typed by a person: the manager is a shell function (nvm, sdkman) or needs
    /// an elevated shell. The command is shown, never run.
    /// </summary>
    public bool ByHand { get; init; }

    /// <summary>For a command that is not run: what to do by hand.</summary>
    public string? Instruction { get; init; }

    /// <summary>A side effect the user must read before running it, e.g. that it rewrites global configuration.</summary>
    public string? Warning { get; init; }

    [JsonIgnore]
    public bool Runnable => FileName is not null && !ByHand;

    /// <summary>The argv joined for display, or null when there is no command.</summary>
    [JsonIgnore]
    public string? CommandLine => FileName is null
        ? null
        : FileName + (Arguments.Count == 0 ? "" : " " + string.Join(' ', Arguments));

    [JsonIgnore]
    public string Display => Runnable ? CommandLine! : Instruction ?? CommandLine ?? Description;

    public static ManagerCommand Run(string description, string fileName, IReadOnlyList<string> arguments, string? warning = null) =>
        new() { Description = description, FileName = fileName, Arguments = arguments, Warning = warning };

    /// <summary>A command that a person runs: the argv is kept, so it can be shown exactly.</summary>
    public static ManagerCommand Typed(string description, string fileName, IReadOnlyList<string> arguments, string instruction) =>
        new() { Description = description, FileName = fileName, Arguments = arguments, ByHand = true, Instruction = instruction };

    public static ManagerCommand Manual(string description, string instruction) =>
        new() { Description = description, Instruction = instruction };
}
