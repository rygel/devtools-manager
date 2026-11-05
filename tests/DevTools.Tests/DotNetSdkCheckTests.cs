using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class DotNetSdkCheckTests
{
    // Output of `dotnet sdk check` captured on the development machine (the .NET SDKs table and the start of the runtimes table).
    private const string Output = """
        .NET SDKs:
        Version       Status                                
        ----------------------------------------------------
        8.0.427       .NET 8.0 is going out of support soon.
        10.0.114      Up to date.                           
        10.0.203      Patch 10.0.204 is available.          
        10.0.204      Up to date.                           
        10.0.402      Patch 10.0.403 is available.          
        10.0.403      Up to date.                           

        .NET Runtimes:
        Name                              Version      Status                                
        -------------------------------------------------------------------------------------
        Microsoft.NETCore.App             5.0.8        .NET 5.0 is out of support.           
        Microsoft.NETCore.App             10.0.13      Patch 10.0.14 is available.           
        """;

    [Fact]
    public void ReadsEverySdkRowWithItsStatusAndNoRuntimeRows()
    {
        var entries = DotNetSdkCheck.Parse(Output);
        Assert.Equal(6, entries.Count);
        Assert.Equal(("8.0.427", ".NET 8.0 is going out of support soon.", (string?)null), (entries[0].Version, entries[0].Status, entries[0].LatestPatch));
        Assert.Equal(("10.0.203", "Patch 10.0.204 is available.", "10.0.204"), (entries[2].Version, entries[2].Status, entries[2].LatestPatch));
        Assert.Equal(("10.0.403", "Up to date.", (string?)null), (entries[5].Version, entries[5].Status, entries[5].LatestPatch));
    }

    [Fact]
    public void OnlyPatchStatusesCountAsAvailablePatches()
    {
        var entries = DotNetSdkCheck.Parse(Output);
        Assert.Equal(["10.0.203", "10.0.402"], entries.Where(entry => entry.PatchAvailable).Select(entry => entry.Version));
    }

    [Fact]
    public void OutputWithoutAnSdkTableGivesNothing() =>
        Assert.Empty(DotNetSdkCheck.Parse(".NET Runtimes:\nName  Version  Status\n"));
}
