using System.Text.Json;
using System.Text.RegularExpressions;
using DevTools.Cli;
using DevTools.Core.Model;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

[Collection("Console output")]
public sealed class SupportCommandTests
{
    private static string Run(params string[] arguments)
    {
        var original = Console.Out;
        var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            var exit = Program.Main(arguments).GetAwaiter().GetResult();
            Assert.Equal(0, exit);
        }
        finally
        {
            Console.SetOut(original);
        }

        return output.ToString();
    }

    private static string StripAnsi(string text) => Regex.Replace(text, "\u001b\\[[0-9;]*m", "");

    private static string Section(string output, string heading, string nextHeading)
    {
        var start = output.IndexOf("\n  " + heading + "  ", StringComparison.Ordinal);
        Assert.True(start >= 0, $"missing {heading} section:\n{output}");
        var end = output.IndexOf("\n  " + nextHeading + "  ", start, StringComparison.Ordinal);
        Assert.True(end > start, $"missing {nextHeading} section after {heading}");
        return output[start..end];
    }

    private static Dictionary<string, List<string>> MigrationRows(string section)
    {
        var rows = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var rawLine in section.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (!line.StartsWith("    ", StringComparison.Ordinal)) continue;
            Assert.True(line.Length > 16, "short migration row: " + line);
            var tool = line[4..14].Trim();
            var files = line[16..].Split(" · ", StringSplitOptions.RemoveEmptyEntries)
                .Select(file => file.Trim())
                .Where(file => file.Length > 0)
                .ToList();
            Assert.False(rows.ContainsKey(tool), "duplicate migration row for " + tool);
            rows[tool] = files;
        }

        return rows;
    }

    private static HashSet<string> ToolRowItems(string section)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in section.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (!line.StartsWith("      ", StringComparison.Ordinal) || line.Length <= 18) continue;
            foreach (var item in line[18..].Split(" · ", StringSplitOptions.RemoveEmptyEntries))
            {
                var name = item.Trim();
                if (name.Length > 0) items.Add(name);
            }
        }

        return items;
    }

    [Fact]
    public void TextMigrationSectionIsGeneratedFromFilesForAndIncludesDenoAndGradle()
    {
        var output = StripAnsi(Run("support"));
        var rows = MigrationRows(Section(output, "migration", "version syntax"));

        var expected = ToolKinds.All.Where(tool => MigrationPlanner.FilesFor(tool).Count > 0).ToList();
        Assert.Contains(ToolKind.Deno, expected);
        Assert.Contains(ToolKind.Gradle, expected);
        Assert.Equal(expected.Select(ToolKinds.Display).OrderBy(name => name), rows.Keys.OrderBy(name => name));
        foreach (var tool in expected)
            Assert.Equal(MigrationPlanner.FilesFor(tool), rows[ToolKinds.Display(tool)]);
    }

    [Fact]
    public void JsonMigrationListMatchesFilesForForEveryTool()
    {
        using var document = JsonDocument.Parse(Run("support", "--json"));
        var migration = document.RootElement.GetProperty("migration").EnumerateArray().ToDictionary(
            entry => entry.GetProperty("tool").GetString()!,
            entry => entry.GetProperty("files").EnumerateArray().Select(file => file.GetString()!).ToList());

        var expected = ToolKinds.All.Where(tool => MigrationPlanner.FilesFor(tool).Count > 0).ToList();
        Assert.Contains(ToolKind.Deno, expected);
        Assert.Contains(ToolKind.Gradle, expected);
        Assert.Equal(expected.Select(ToolKinds.Display).OrderBy(name => name), migration.Keys.OrderBy(name => name));
        foreach (var tool in expected)
            Assert.Equal(MigrationPlanner.FilesFor(tool).ToArray(), migration[ToolKinds.Display(tool)].ToArray());
    }

    [Fact]
    public void JsonToolCategoriesFollowInventoryProvidersAndInstallManagerRegistration()
    {
        using var document = JsonDocument.Parse(Run("support", "--json"));
        var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(ToolKinds.All.Count, tools.Count);

        var inventoried = ToolchainInventory.CreateDefault(allowProbing: false).Tools.ToHashSet();
        var managed = ToolKinds.All.Where(VersionManagers.IsInstallable).ToHashSet();

        foreach (var tool in ToolKinds.All)
        {
            var expectedCategory = inventoried.Contains(tool) ? "inventoried"
                : managed.Contains(tool) ? "managed"
                : "advisory";

            var entry = tools.Single(item => item.GetProperty("tool").GetString() == ToolKinds.Display(tool));
            Assert.Equal(expectedCategory, entry.GetProperty("category").GetString());
            Assert.Equal(inventoried.Contains(tool), entry.GetProperty("inventoried").GetBoolean());
            Assert.Equal(ToolKinds.DisplayEcosystem(ToolKinds.EcosystemOf(tool)), entry.GetProperty("ecosystem").GetString());
        }

        var advisory = tools
            .Where(item => item.GetProperty("category").GetString() == "advisory")
            .Select(item => item.GetProperty("tool").GetString())
            .OrderBy(name => name)
            .ToList();
        Assert.Equal(
            ToolKinds.All.Where(tool => !inventoried.Contains(tool) && !managed.Contains(tool))
                .Select(ToolKinds.Display)
                .OrderBy(name => name),
            advisory);
    }

    [Fact]
    public void TextToolsSectionSeparatesInventoriedToolsFromAdvisoryTools()
    {
        var output = StripAnsi(Run("support"));
        var section = Section(output, "tools", "version managers");
        var inventoryStart = section.IndexOf("    inventoried  ", StringComparison.Ordinal);
        var advisoryStart = section.IndexOf("    advisory  ", StringComparison.Ordinal);
        Assert.True(inventoryStart >= 0, "missing inventoried label");
        Assert.True(advisoryStart > inventoryStart, "missing advisory label");
        Assert.Contains("not inventoried or installed", section[advisoryStart..]);

        var inventoried = ToolchainInventory.CreateDefault(allowProbing: false).Tools.ToHashSet();
        var managed = ToolKinds.All.Where(VersionManagers.IsInstallable).ToHashSet();

        Assert.Equal(
            ToolKinds.All.Where(tool => inventoried.Contains(tool)).Select(ToolKinds.Display).OrderBy(name => name),
            ToolRowItems(section[inventoryStart..advisoryStart]).OrderBy(name => name));
        Assert.Equal(
            ToolKinds.All.Where(tool => !inventoried.Contains(tool) && !managed.Contains(tool))
                .Select(ToolKinds.Display).OrderBy(name => name),
            ToolRowItems(section[advisoryStart..]).OrderBy(name => name));
    }
}
