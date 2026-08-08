using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>通过 ServiceLocator 测试缝验证工具层的 JSON 输出。</summary>
public class ToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ServiceProvider _provider;

    public ToolsTests()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

        WriteMod(gameDir, "ModA", "Author.A", "Mod A");
        WriteMod(gameDir, "ModB", "Author.B", "Mod B");
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.A</li>
              </activeMods>
            </ModsConfigData>
            """);

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UserDataDirOverride = Path.Combine(_temp.Path, "no-user-data"),
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<RimworldLocator>();
        services.AddSingleton<ModCatalogService>();
        _provider = services.BuildServiceProvider();
        ServiceLocator.SetTestProvider(_provider);
    }

    public void Dispose()
    {
        ServiceLocator.SetTestProvider(null);
        _provider.Dispose();
        _temp.Dispose();
    }

    private void WriteMod(string gameDir, string modDirName, string packageId, string name)
    {
        var modDir = Path.Combine(gameDir, "Mods", modDirName);
        Directory.CreateDirectory(Path.Combine(modDir, "About"));
        File.WriteAllText(Path.Combine(modDir, "About", "About.xml"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>{name}</name>
              <packageId>{packageId}</packageId>
            </ModMetaData>
            """);
    }

    [Fact]
    public void ListMods_Default_OnlyActivePackageIds()
    {
        var json = ListModsTool.ListMods();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("activeOnly").GetBoolean());

        var mods = data.GetProperty("mods").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "Author.A" }, mods);
        Assert.Equal(1, data.GetProperty("count").GetInt32());
    }

    [Fact]
    public void ListMods_IncludeInactive_ShowsAllPackageIds()
    {
        var json = ListModsTool.ListMods(includeInactive: true);
        using var doc = JsonDocument.Parse(json);

        var data = doc.RootElement.GetProperty("data");
        Assert.False(data.GetProperty("activeOnly").GetBoolean());
        var mods = data.GetProperty("mods").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(2, mods.Count);
        Assert.Contains("Author.B", mods);
    }

    [Fact]
    public void ListMods_Verbose_ShowsFullData()
    {
        var json = ListModsTool.ListMods(includeInactive: true, verbose: true);
        using var doc = JsonDocument.Parse(json);

        var data = doc.RootElement.GetProperty("data");
        var mods = data.GetProperty("mods");
        Assert.Equal(2, mods.GetArrayLength());

        var first = mods[0];
        Assert.True(first.TryGetProperty("packageId", out _));
        Assert.True(first.TryGetProperty("name", out _));
        Assert.True(first.TryGetProperty("directoryName", out _));
        Assert.True(first.TryGetProperty("source", out _));
        Assert.True(first.TryGetProperty("path", out _));
        Assert.True(first.TryGetProperty("isActive", out _));
        Assert.True(first.GetProperty("isActive").GetBoolean() || first.GetProperty("isActive").ValueKind == JsonValueKind.False);

        Assert.True(data.TryGetProperty("gameDir", out _));
        Assert.True(data.TryGetProperty("modsConfigPath", out _));
        Assert.True(data.TryGetProperty("duplicates", out _));
    }

    [Fact]
    public void ListMods_WithoutModsConfig_FallsBackToAllMods()
    {
        var gameDir = _temp.CreateDir("game2");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(gameDir, "ModA", "Author.A", "A");
        WriteMod(gameDir, "ModB", "Author.B", "B");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UserDataDirOverride = Path.Combine(_temp.Path, "no-user-data"),
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<RimworldLocator>();
        services.AddSingleton<ModCatalogService>();
        using var provider = services.BuildServiceProvider();
        ServiceLocator.SetTestProvider(provider);
        try
        {
            var json = ListModsTool.ListMods();
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            Assert.False(data.GetProperty("activeOnly").GetBoolean());
            Assert.False(data.GetProperty("activeModsKnown").GetBoolean());
            Assert.Equal(2, data.GetProperty("mods").GetArrayLength());
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }

    [Fact]
    public void GetUserDataDir_ReturnsOverrideAndModsConfigPath()
    {
        var userDataDir = _temp.CreateDir("user-data");
        _temp.CreateFileIn(userDataDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>ludeon.rimworld</li></activeMods></ModsConfigData>");

        var options = new RimworldLocatorOptions
        {
            UserDataDirOverride = userDataDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<RimworldLocator>();
        services.AddSingleton<ModCatalogService>();
        using var provider = services.BuildServiceProvider();
        ServiceLocator.SetTestProvider(provider);
        try
        {
            var json = GetUserDataDirTool.GetUserDataDir();
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(userDataDir, data.GetProperty("userDataDir").GetString());
            Assert.Equal(Path.Combine(userDataDir, "Config", "ModsConfig.xml"), data.GetProperty("modsConfigPath").GetString());
            Assert.True(data.GetProperty("userDataExists").GetBoolean());
            Assert.True(data.GetProperty("modsConfigExists").GetBoolean());
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }

    [Fact]
    public void SearchMods_ReturnsRankedResults()
    {
        var json = SearchModsTool.SearchMods("Author");
        using var doc = JsonDocument.Parse(json);

        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetProperty("totalMatches").GetInt32());
        Assert.Equal(2, data.GetProperty("count").GetInt32());

        var first = data.GetProperty("mods")[0];
        Assert.Equal("Author.A", first.GetProperty("packageId").GetString());
        Assert.Equal(80, first.GetProperty("matchScore").GetInt32());
        Assert.True(first.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public void SearchMods_InvalidRegex_ReturnsStructuredError()
    {
        var json = SearchModsTool.SearchMods("[", regex: true);
        using var doc = JsonDocument.Parse(json);

        var root = doc.RootElement;
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal("invalid_regex", root.GetProperty("error").GetProperty("code").GetString());
    }
}
