using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

public class RimworldLocatorTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Locate_WithSteamRootOverride_FindsGameAndWorkshop()
    {
        var steamRoot = _temp.CreateDir("steam");
        var lib1 = _temp.CreateDir("lib1");
        var gameDir = _temp.CreateDir("lib1", "steamapps", "common", "RimWorld");
        var workshopDir = _temp.CreateDir("lib1", "steamapps", "workshop", "content", "294100");

        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        _temp.CreateFileIn(steamRoot, "steamapps/libraryfolders.vdf",
            $"\"libraryfolders\"\n{{\n\t\"0\"\n\t{{\n\t\t\"path\"\t\t\"{lib1.Replace("\\", "\\\\")}\"\n\t}}\n}}");

        var options = new RimworldLocatorOptions { SteamRootOverride = steamRoot };
        var install = new RimworldLocator(options).Locate();

        Assert.Equal(gameDir, install.GameDir);
        Assert.Equal(workshopDir, install.WorkshopDir);
        Assert.Equal("Assembly-CSharp.dll", install.AssemblyFile);
        Assert.Equal("steam-root-override", install.DetectionSource);
    }

    [Fact]
    public void Locate_ManagedDir_FoundWhenAssemblyExists()
    {
        var steamRoot = _temp.CreateDir("steam");
        var gameDir = _temp.CreateDir("steam", "steamapps", "common", "RimWorld");
        var managed = _temp.CreateDir("steam", "steamapps", "common", "RimWorld", "RimWorldWin64_Data", "Managed");
        _temp.CreateFileIn(managed, "Assembly-CSharp.dll", "dummy");

        var install = new RimworldLocator(new RimworldLocatorOptions { SteamRootOverride = steamRoot }).Locate();
        Assert.Equal(gameDir, install.GameDir);
        Assert.Equal(managed, install.ManagedDir);
    }

    [Fact]
    public void Locate_ExplicitGameDir_PriorityOverSteamDetection()
    {
        var steamRoot = _temp.CreateDir("steam");
        var detectedGame = _temp.CreateDir("steam", "steamapps", "common", "RimWorld");
        _temp.CreateFileIn(detectedGame, "Version.txt", "1.5.4104");

        var explicitGame = _temp.CreateDir("explicit-game");
        _temp.CreateFileIn(explicitGame, "Version.txt", "1.5.4104");

        var options = new RimworldLocatorOptions
        {
            SteamRootOverride = steamRoot,
            GameDir = explicitGame
        };
        var install = new RimworldLocator(options).Locate();

        Assert.Equal(explicitGame, install.GameDir);
        Assert.Equal("command-line-arg", install.DetectionSource);
    }

    [Fact]
    public void Locate_ExplicitInvalidGameDir_Throws()
    {
        var options = new RimworldLocatorOptions
        {
            GameDir = Path.Combine(_temp.Path, "does-not-exist")
        };

        var ex = Assert.Throws<ToolErrorException>(() => new RimworldLocator(options).Locate());
        Assert.Equal("rimworld_not_found", ex.Code);
    }

    [Fact]
    public void Locate_ExplicitInvalidWorkshopDir_Throws()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            WorkshopDir = Path.Combine(_temp.Path, "no-workshop")
        };

        var ex = Assert.Throws<ToolErrorException>(() => new RimworldLocator(options).Locate());
        Assert.Equal("rimworld_not_found", ex.Code);
    }

    [Fact]
    public void Locate_CandidatePathFallback_WhenNoSteamFound()
    {
        var gameDir = _temp.CreateDir("custom-game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

        var options = new RimworldLocatorOptions
        {
            UseRegistry = false,
            UseDefaultCandidates = false,
            CandidatePaths = { gameDir }
        };
        var install = new RimworldLocator(options).Locate();

        Assert.Equal(gameDir, install.GameDir);
        Assert.Equal("default-path", install.DetectionSource);
    }

    [Fact]
    public void Locate_NothingFound_ThrowsWithCheckedLocations()
    {
        var options = new RimworldLocatorOptions
        {
            UseRegistry = false,
            UseDefaultCandidates = false
        };

        var ex = Assert.Throws<ToolErrorException>(() => new RimworldLocator(options).Locate());
        Assert.Equal("rimworld_not_found", ex.Code);
        Assert.NotEmpty(ex.Hints);
    }

    [Fact]
    public void FromCommandLine_ParsesArgs()
    {
        var options = RimworldLocatorOptions.FromCommandLine(new[]
        {
            "--game-dir", @"C:\Games\RimWorld",
            @"--workshop-dir=D:\Steam\workshop",
            "--steam-root", @"D:\Steam"
        });

        Assert.Equal(@"C:\Games\RimWorld", options.GameDir);
        Assert.Equal(@"D:\Steam\workshop", options.WorkshopDir);
        Assert.Equal(@"D:\Steam", options.SteamRootOverride);
    }

    [Fact]
    public void ReadGameVersion_ParsesFullVersion()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.6.4871 rev590");

        var version = RimworldLocator.ReadGameVersion(gameDir);

        Assert.NotNull(version);
        Assert.Equal("1.6.4871", version.VersionString);
        Assert.Equal("1.6.4871 rev590", version.VersionStringWithRev);
        Assert.Equal("1.6", version.VersionStringWithoutBuild);
        Assert.Equal(1, version.Major);
        Assert.Equal(6, version.Minor);
        Assert.Equal(4871, version.Build);
        Assert.Equal(590, version.Revision);
        Assert.Equal(Path.Combine(gameDir, "Version.txt"), version.SourceFile);
    }

    [Fact]
    public void ReadGameVersion_ParsesWithoutBuildOrRev()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5");

        var version = RimworldLocator.ReadGameVersion(gameDir);

        Assert.NotNull(version);
        Assert.Equal("1.5", version.VersionString);
        Assert.Equal("1.5", version.VersionStringWithRev);
        Assert.Equal("1.5", version.VersionStringWithoutBuild);
        Assert.Null(version.Build);
        Assert.Null(version.Revision);
    }

    [Fact]
    public void ReadGameVersion_SkipsBlankLines()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "\r\n\n1.4.3271 rev751\r\n");

        var version = RimworldLocator.ReadGameVersion(gameDir);

        Assert.NotNull(version);
        Assert.Equal("1.4.3271", version.VersionString);
        Assert.Equal(4, version.Minor);
    }

    [Fact]
    public void ReadGameVersion_MissingFile_ReturnsNull()
    {
        var gameDir = _temp.CreateDir("game");
        Assert.Null(RimworldLocator.ReadGameVersion(gameDir));
    }

    [Fact]
    public void ReadGameVersion_InvalidContent_ReturnsNull()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "not-a-version");
        Assert.Null(RimworldLocator.ReadGameVersion(gameDir));
    }

    [Fact]
    public void Locate_IncludesParsedGameVersion()
    {
        var steamRoot = _temp.CreateDir("steam");
        var gameDir = _temp.CreateDir("steam", "steamapps", "common", "RimWorld");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.6.4871 rev590");

        var install = new RimworldLocator(new RimworldLocatorOptions { SteamRootOverride = steamRoot }).Locate();

        Assert.NotNull(install.Version);
        Assert.Equal("1.6", install.Version.VersionStringWithoutBuild);
        Assert.Equal(6, install.Version.Minor);
    }
}
