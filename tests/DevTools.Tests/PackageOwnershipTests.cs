using System.Text;
using DevTools.Core.Model;
using DevTools.Providers;
using Xunit;

namespace DevTools.Tests;

public sealed class PackageOwnershipTests
{
    private static PackageOwner? FromPath(string path) => PackageOwnership.FromPath(path, _ => false);

    private const string WingetListOutput =
        "Name         Id                      Version Source\r\n" +
        "----------------------------------------------------\r\n" +
        "RipGrep MSVC BurntSushi.ripgrep.MSVC 16.0.0  winget\r\n";

    [Theory]
    [InlineData("/opt/homebrew/Cellar/node/22.1.0/bin/node", "brew", "node")]
    [InlineData("/home/linuxbrew/.linuxbrew/Cellar/pnpm/9.1.0/bin/pnpm", "brew", "pnpm")]
    [InlineData("/usr/local/Cellar/openjdk@21/21.0.2/bin/java", "brew", "openjdk@21")]
    public void HomebrewIsReadFromTheCellarFolder(string path, string manager, string formula)
    {
        var owner = FromPath(path);
        Assert.Equal(new PackageOwner(manager, formula), owner);
    }

    [Theory]
    [InlineData(@"C:\Users\Me\scoop\apps\nodejs\current\node.exe", "scoop", "nodejs")]
    [InlineData(@"C:\Users\Me\scoop\apps\python\3.12.4\python.exe", "scoop", "python")]
    public void ScoopIsReadFromTheAppsFolder(string path, string manager, string app) =>
        Assert.Equal(new PackageOwner(manager, app), FromPath(path));

    [Fact]
    public void ChocolateyIsReadFromTheLibFolder() =>
        Assert.Equal(new PackageOwner("choco", "nodejs-lts"),
            FromPath(@"C:\ProgramData\chocolatey\lib\nodejs-lts\tools\node.exe"));

    [Fact]
    public void AScoopShimIsFollowedToItsAppFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-shim-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = Path.Combine(root, "scoop", "apps", "nodejs", "current", "node.exe");
            var shims = Path.Combine(root, "scoop", "shims");
            Directory.CreateDirectory(shims);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(Path.Combine(shims, "node.shim"), "path = \"" + target + "\"\r\n");

            var owner = PackageOwnership.FromPath(Path.Combine(shims, "node.exe"), File.Exists);
            Assert.Equal(new PackageOwner("scoop", "nodejs"), owner);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ScoopShimTargetIsReadFromItsPathLine()
    {
        const string contents = "path = \"C:\\Users\\Me\\scoop\\apps\\nodejs\\current\\node.exe\"\r\nshim = \"...\"\r\n";
        Assert.Equal(@"C:\Users\Me\scoop\apps\nodejs\current\node.exe", PackageOwnership.ParseShimTarget(contents));
    }

    [Fact]
    public void AnUnmanagedPathIsNotClaimedByAnyone() =>
        Assert.Null(FromPath(@"C:\Program Files\nodejs\node.exe"));

    [Theory]
    [InlineData("BurntSushi.ripgrep.MSVC_Microsoft.Winget.Source_8wekyb3d8bbwe", "BurntSushi.ripgrep.MSVC")]
    [InlineData("DenoLand.Deno_Microsoft.Winget.Source_8wekyb3d8bbwe", "DenoLand.Deno")]
    [InlineData("Python.Python.3.12_winget_8wekyb3d8bbwe", "Python.Python.3.12")]
    public void WingetPackageIdsComeOnlyFromTheStructuredPackageFolder(string folder, string packageId) =>
        Assert.Equal(packageId, PackageOwnership.ParseWingetPackageFolder(folder));

    [Theory]
    [InlineData("Python")]
    [InlineData("Python.Python.3.12")]
    [InlineData("NoDotId_Microsoft.Winget.Source_8wekyb3d8bbwe")]
    [InlineData("Python.Python.3.12_Microsoft.Winget.Source")]
    [InlineData("Python.Python.3.12_Microsoft.Winget.Source_short")]
    [InlineData("Tool_Microsoft.Winget.Source_8wekyb3d8bbwe")]
    public void AmbiguousOrVagueWingetFoldersGiveNoPackageId(string folder) =>
        Assert.Null(PackageOwnership.ParseWingetPackageFolder(folder));

    [Fact]
    public void AWingetPackagesFolderIsOwnedByWinget() =>
        Assert.Equal(new PackageOwner("winget", "DenoLand.Deno"),
            FromPath(@"C:\Users\Me\AppData\Local\Microsoft\WinGet\Packages\DenoLand.Deno_Microsoft.Winget.Source_8wekyb3d8bbwe\deno.exe"));

    [Fact]
    public void AVagueFolderUnderWingetPackagesIsNotClaimed() =>
        Assert.Null(FromPath(@"C:\Users\Me\AppData\Local\Microsoft\WinGet\Packages\Deno\deno.exe"));

    [Fact]
    public void AWingetLinkNameAloneDoesNotIdentifyThePackage() =>
        Assert.Null(FromPath(@"C:\Users\Me\AppData\Local\Microsoft\WinGet\Links\deno.exe"));

    [Fact]
    public void AWingetLinkIsFollowedToItsPackageFolder()
    {
        const string link = @"C:\Users\Me\AppData\Local\Microsoft\WinGet\Links\deno.exe";
        const string target = @"C:\Users\Me\AppData\Local\Microsoft\WinGet\Packages\DenoLand.Deno_Microsoft.Winget.Source_8wekyb3d8bbwe\deno.exe";
        Assert.Equal(new PackageOwner("winget", "DenoLand.Deno"),
            PackageOwnership.FromPath(link, _ => false, _ => target));
    }

    [Fact]
    public void AWingetLinkToAVagueTargetIsNotClaimed()
    {
        const string link = @"C:\Users\Me\AppData\Local\Microsoft\WinGet\Links\deno.exe";
        Assert.Null(PackageOwnership.FromPath(link, _ => false,
            _ => @"C:\Users\Me\AppData\Local\Microsoft\WinGet\Packages\Deno\deno.exe"));
    }

    [Fact]
    public void WingetListIdsComeFromTheEnglishIdColumn() =>
        Assert.Equal(["BurntSushi.ripgrep.MSVC"], PackageOwnership.ParseWingetList(WingetListOutput));

    [Fact]
    public void WingetListWithMultipleRowsReadsEachId()
    {
        var header = "Name".PadRight(13) + "Id".PadRight(24) + "Version".PadRight(8) + "Source";
        var output = header + "\r\n" +
                     new string('-', header.Length) + "\r\n" +
                     "RipGrep MSVC ".PadRight(13) + "BurntSushi.ripgrep.MSVC".PadRight(24) + "16.0.0".PadRight(8) + "winget\r\n" +
                     "Deno".PadRight(13) + "DenoLand.Deno".PadRight(24) + "2.9.9".PadRight(8) + "winget\r\n";
        Assert.Equal(["BurntSushi.ripgrep.MSVC", "DenoLand.Deno"], PackageOwnership.ParseWingetList(output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Some warning, no table here\r\n")]
    [InlineData("Nom          Id                      Version Source\r\n")]
    public void UnrecognisedWingetListOutputGivesNoIds(string output) =>
        Assert.Empty(PackageOwnership.ParseWingetList(output));

    [Fact]
    public void WingetOwnershipIsConfirmedByAnExactWingetListRow()
    {
        var runner = new FakeRunner(WingetListOutput);
        var owner = PackageOwnership.ConfirmWinget("BurntSushi.ripgrep.MSVC", runner, _ => @"C:\winget.exe");
        Assert.Equal(new PackageOwner("winget", "BurntSushi.ripgrep.MSVC"), owner);
        Assert.Equal(["--id", "BurntSushi.ripgrep.MSVC", "-e"], runner.Arguments!.Skip(1).Take(3));
    }

    [Fact]
    public void WingetListWithoutTheExactIdDoesNotConfirm()
    {
        var runner = new FakeRunner(WingetListOutput);
        Assert.Null(PackageOwnership.ConfirmWinget("DenoLand.Deno", runner, _ => @"C:\winget.exe"));
    }

    [Fact]
    public void AFailedWingetQueryDoesNotConfirm()
    {
        var runner = new FakeRunner(WingetListOutput, exitCode: 1);
        Assert.Null(PackageOwnership.ConfirmWinget("BurntSushi.ripgrep.MSVC", runner, _ => @"C:\winget.exe"));
    }

    [Fact]
    public void MissingWingetDoesNotConfirmOrRunACommand()
    {
        var runner = new FakeRunner(WingetListOutput);
        Assert.Null(PackageOwnership.ConfirmWinget("BurntSushi.ripgrep.MSVC", runner, _ => null));
        Assert.Null(runner.Arguments);
    }

    [Theory]
    [InlineData("nodejs:amd64: /usr/bin/node\n", "nodejs")]
    [InlineData("libc6:amd64: /lib/x86_64-linux-gnu/libc.so.6\n", "libc6")]
    public void DpkgPackageIsTheNameBeforeTheFirstColon(string output, string package) =>
        Assert.Equal(package, PackageOwnership.ParseDpkg(output));

    [Fact]
    public void DpkgWithNoOwnerGivesNothing() =>
        Assert.Null(PackageOwnership.ParseDpkg("dpkg-query: no path found matching pattern /opt/x\n"));

    [Fact]
    public void RpmPackageIsTheFirstLine() =>
        Assert.Equal("nodejs-22.1.0-1.fc41.x86_64", PackageOwnership.ParseRpm("nodejs-22.1.0-1.fc41.x86_64\n"));

    [Fact]
    public void RpmSayingNotOwnedGivesNothing() =>
        Assert.Null(PackageOwnership.ParseRpm("file /opt/x is not owned by any package\n"));

    [Fact]
    public void PacmanReadsTheOwningPackage() =>
        Assert.Equal("nodejs", PackageOwnership.ParsePacman("/usr/bin/node is owned by nodejs 22.1.0-1\n"));

    [Fact]
    public void PacmanWithNoOwnerGivesNothing() =>
        Assert.Null(PackageOwnership.ParsePacman("error: No package owns /opt/x\n"));

    [Theory]
    [InlineData(ToolKind.Jdk, "java")]
    [InlineData(ToolKind.Rustc, "rustc")]
    [InlineData(ToolKind.DotNetSdk, "dotnet")]
    [InlineData(ToolKind.Node, "node")]
    public void EachToolIsProbedUnderItsOwnExecutableName(ToolKind tool, string executable) =>
        Assert.Equal(executable, UpdatePlanner.ExecutableFor(tool));

    [Fact]
    public void AHomebrewOwnedToolUsesHomebrewsUpgrade()
    {
        var toolchain = new Toolchain { Tool = ToolKind.Node, Version = "22.1.0", Path = "/x", Manager = "system" };
        var step = UpdatePlanner.OwnedStep(toolchain, "Node.js", new PackageOwner("brew", "node"));
        Assert.Equal("brew", step.FileName);
        Assert.Equal(["upgrade", "node"], step.Arguments);
    }

    [Fact]
    public void AScoopOwnedToolUsesScoopUpdate()
    {
        var toolchain = new Toolchain { Tool = ToolKind.Node, Version = "22.1.0", Path = "/x", Manager = "system" };
        var step = UpdatePlanner.OwnedStep(toolchain, "Node.js", new PackageOwner("scoop", "nodejs"));
        Assert.Equal("scoop", step.FileName);
        Assert.Equal(["update", "nodejs"], step.Arguments);
    }

    [Theory]
    [InlineData("apt", "sudo apt-get")]
    [InlineData("dnf", "sudo dnf")]
    [InlineData("pacman", "sudo pacman")]
    [InlineData("choco", "choco upgrade")]
    public void PackagesNeedingRootOrElevationAreManualWithTheCommandShown(string manager, string expected)
    {
        var toolchain = new Toolchain { Tool = ToolKind.Node, Version = "22.1.0", Path = "/x", Manager = "system" };
        var step = UpdatePlanner.OwnedStep(toolchain, "Node.js", new PackageOwner(manager, "nodejs"));
        Assert.True(step.Manual);
        Assert.Contains(expected, step.Hint);
    }

    [Fact]
    public void AWingetOwnedToolGetsTheElevatedWingetUpgradeAsAManualStep()
    {
        var toolchain = new Toolchain { Tool = ToolKind.Deno, Version = "2.9.9", Path = "/x", Manager = "system" };
        var step = UpdatePlanner.OwnedStep(toolchain, "Deno", new PackageOwner("winget", "DenoLand.Deno"));
        Assert.True(step.Manual);
        Assert.Null(step.FileName);
        Assert.Contains("elevated shell", step.Hint);
        Assert.Contains("winget upgrade --id DenoLand.Deno -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity", step.Hint);
    }

    [Theory]
    [InlineData("Python311", "3.11")]
    [InlineData("Python313", "3.13")]
    [InlineData("Launcher", null)]
    [InlineData("3.11", null)]
    public void PythonInstallFolderNamesAreReadAsMajorDotMinor(string folder, string? version) =>
        Assert.Equal(version, PythonInstallFolders.Parse(folder));

    private sealed class FakeRunner : IProcessRunner
    {
        private readonly string _output;
        private readonly int _exitCode;

        public FakeRunner(string output, int exitCode = 0)
        {
            _output = output;
            _exitCode = exitCode;
        }

        public IReadOnlyList<string>? Arguments { get; private set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, Encoding? outputEncoding = null,
            CancellationToken cancellationToken = default)
        {
            Arguments = arguments;
            return new ProcessResult { ExitCode = _exitCode, StdOut = _output };
        }
    }
}
