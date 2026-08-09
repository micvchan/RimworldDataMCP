using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>通过 ServiceLocator 测试缝验证工具层的 JSON 输出。</summary>
public class ToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ServiceProvider _provider;
    private readonly string _gameDir;

    public ToolsTests()
    {
        var gameDir = _temp.CreateDir("game");
        _gameDir = gameDir;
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
        services.AddSingleton<DefCatalogService>();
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
        Assert.True(doc.RootElement.TryGetProperty("durationMs", out var durationMs));
        Assert.True(durationMs.GetDouble() >= 0, "响应应返回消耗毫秒数 durationMs");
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
    public void GetGameInfo_IncludesUserDataDir()
    {
        var userDataDir = _temp.CreateDir("user-data");
        _temp.CreateFileIn(userDataDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>ludeon.rimworld</li></activeMods></ModsConfigData>");
        var gameDir = _temp.CreateDir("game-ud");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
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
            var json = GetGameInfoTool.GetGameInfo();
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            var userData = data.GetProperty("userData");
            Assert.Equal(userDataDir, userData.GetProperty("userDataDir").GetString());
            Assert.Equal(Path.Combine(userDataDir, "Config"), userData.GetProperty("configDir").GetString());
            Assert.Equal(Path.Combine(userDataDir, "Config", "ModsConfig.xml"), userData.GetProperty("modsConfigPath").GetString());
            Assert.True(userData.GetProperty("userDataExists").GetBoolean());
            Assert.True(userData.GetProperty("modsConfigExists").GetBoolean());
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }

    [Fact]
    public void GetGameInfo_UserDataDirMissing_ReportsExistsFalse()
    {
        // UserDataDirOverride 指向不存在的目录：userData 仍返回，但存在标记为 false。
        var gameDir = _temp.CreateDir("game-ud2");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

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
            var json = GetGameInfoTool.GetGameInfo();
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            var userData = data.GetProperty("userData");
            Assert.False(userData.GetProperty("userDataExists").GetBoolean());
            Assert.False(userData.GetProperty("modsConfigExists").GetBoolean());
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

    [Fact]
    public void GetGameInfo_IncludesGameVersion()
    {
        var json = GetGameInfoTool.GetGameInfo();
        using var doc = JsonDocument.Parse(json);

        var data = doc.RootElement.GetProperty("data");
        var version = data.GetProperty("gameVersion");
        Assert.Equal("1.5.4104", version.GetProperty("versionString").GetString());
        Assert.Equal("1.5", version.GetProperty("versionStringWithoutBuild").GetString());
        Assert.Equal(1, version.GetProperty("major").GetInt32());
        Assert.Equal(5, version.GetProperty("minor").GetInt32());
        Assert.Equal(4104, version.GetProperty("build").GetInt32());
        Assert.True(version.TryGetProperty("sourceFile", out _));
    }

    [Fact]
    public void GetModAssemblies_CurrentVersionAndGroups()
    {
        var gameDir = _temp.CreateDir("game3");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(gameDir, "ModC", "Author.C", "Mod C");
        foreach (var rel in new[] { "Assemblies/Core.dll", "1.5/Assemblies/OneFive.dll", "1.6/Assemblies/OneSix.dll", "Common/Assemblies/Shared.dll" })
        {
            var file = Path.Combine(gameDir, "Mods", "ModC", rel);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
        }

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
            // 默认：按当前版本 1.5 解析 → 1.5 + Common + root，排除 1.6。
            var json = GetModAssembliesTool.GetModAssemblies("ModC");
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("1.5", data.GetProperty("resolvedVersion").GetString());
            Assert.Equal("1.5.4104", data.GetProperty("gameVersion").GetProperty("versionString").GetString());
            Assert.Equal(3, data.GetProperty("count").GetInt32());
            var names = data.GetProperty("assemblies").EnumerateArray()
                .Select(e => Path.GetFileName(e.GetString()!)).OrderBy(x => x).ToList();
            Assert.Equal(new[] { "Core.dll", "OneFive.dll", "Shared.dll" }, names);

            // groupByVersion=true → 按加载目录分组（优先级：版本目录 > Common > 根目录）。
            var grouped = GetModAssembliesTool.GetModAssemblies("ModC", groupByVersion: true);
            using var gdoc = JsonDocument.Parse(grouped);
            var gdata = gdoc.RootElement.GetProperty("data");
            var folders = gdata.GetProperty("groups").EnumerateArray()
                .Select(e => e.GetProperty("folder").GetString()).ToList();
            Assert.Equal(new[] { "1.5", "Common", "root" }, folders);
            Assert.Equal(1, gdata.GetProperty("groups")[0].GetProperty("count").GetInt32());
            Assert.Equal(3, gdata.GetProperty("count").GetInt32());

            // 显式指定版本 1.6 → 1.6 + Common + root，排除 1.5。
            var explicitJson = GetModAssembliesTool.GetModAssemblies("ModC", version: "1.6");
            using var edoc = JsonDocument.Parse(explicitJson);
            var edata = edoc.RootElement.GetProperty("data");
            Assert.Equal("1.6", edata.GetProperty("resolvedVersion").GetString());
            Assert.Equal(3, edata.GetProperty("count").GetInt32());
            var explicitNames = edata.GetProperty("assemblies").EnumerateArray()
                .Select(e => Path.GetFileName(e.GetString()!)).OrderBy(x => x).ToList();
            Assert.Equal(new[] { "Core.dll", "OneSix.dll", "Shared.dll" }, explicitNames);

            // 非法版本 → invalid_version。
            var invalid = GetModAssembliesTool.GetModAssemblies("ModC", version: "abc");
            using var idoc = JsonDocument.Parse(invalid);
            Assert.Equal("error", idoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("invalid_version", idoc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }

    [Fact]
    public void GetModAssemblies_LoadFoldersConfig_OverridesAutoResolution()
    {
        var gameDir = _temp.CreateDir("game-lf");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(gameDir, "ModLF", "Author.LF", "LF");
        var modDir = Path.Combine(gameDir, "Mods", "ModLF");
        File.WriteAllText(Path.Combine(modDir, "LoadFolders.xml"),
            """
            <loadFolders>
              <v1.5>
                <li>OneFive</li>
              </v1.5>
            </loadFolders>
            """);
        foreach (var rel in new[] { "OneFive/Assemblies/LF.dll", "1.5/Assemblies/Auto.dll", "Assemblies/Root.dll" })
        {
            var file = Path.Combine(modDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
        }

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
            // loadFolders 配置优先：只加载 OneFive，忽略自动版本目录与根目录。
            var json = GetModAssembliesTool.GetModAssemblies("ModLF", groupByVersion: true);
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("1.5", data.GetProperty("resolvedVersion").GetString());
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            var folders = data.GetProperty("groups").EnumerateArray()
                .Select(e => e.GetProperty("folder").GetString()).ToList();
            Assert.Equal(new[] { "OneFive" }, folders);
            var names = data.GetProperty("assemblies").EnumerateArray()
                .Select(e => Path.GetFileName(e.GetString()!)).ToList();
            Assert.Equal(new[] { "LF.dll" }, names);
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }

    // ------------------------------------------------------------------
    // search_defs xpath 模式
    // ------------------------------------------------------------------

    private void WriteDefsToModA(string content)
    {
        var modADir = Path.Combine(_gameDir, "Mods", "ModA");
        Directory.CreateDirectory(Path.Combine(modADir, "Defs"));
        File.WriteAllText(Path.Combine(modADir, "Defs", "Things.xml"), content);
    }

    [Fact]
    public void SearchDefs_XPathMode_ReturnsMatchedDefs()
    {
        WriteDefsToModA(
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label><statBases><MoveSpeed>6</MoveSpeed></statBases></ThingDef><ThingDef><defName>Weapon_Sword</defName><label>Sword</label><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef></Defs>""");

        // 单 Def 命中。
        var json = SearchDefsTool.SearchDefs(query: """Defs/ThingDef[defName="Weapon_Knife"]""", xpath: true);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("matchedNodeCount").GetInt32());
        Assert.Equal(1, data.GetProperty("count").GetInt32());
        Assert.Equal(1, data.GetProperty("totalMatches").GetInt32());
        Assert.Equal("Weapon_Knife", data.GetProperty("results")[0].GetProperty("defName").GetString());

        // 条件命中多 Def。
        var multi = SearchDefsTool.SearchDefs(query: "Defs/ThingDef[statBases/MoveSpeed > 5]", xpath: true);
        using var mdoc = JsonDocument.Parse(multi);
        var mdata = mdoc.RootElement.GetProperty("data");
        Assert.Equal(2, mdata.GetProperty("totalMatches").GetInt32());
        var names = mdata.GetProperty("results").EnumerateArray()
            .Select(e => e.GetProperty("defName").GetString()).ToList();
        Assert.Contains("Weapon_Sword", names);
    }

    [Fact]
    public void SearchDefs_XPathMode_ModFilter_And_InvalidXPath()
    {
        WriteDefsToModA("""<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef></Defs>""");

        // 未知 mod → mod_not_found。
        var badMod = SearchDefsTool.SearchDefs(query: "Defs/ThingDef", xpath: true, mod: "No.Such.Mod");
        using var bdoc = JsonDocument.Parse(badMod);
        Assert.Equal("error", bdoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("mod_not_found", bdoc.RootElement.GetProperty("error").GetProperty("code").GetString());

        // 无效 xpath → invalid_xpath。
        var badXpath = SearchDefsTool.SearchDefs(query: "Defs/ThingDef[", xpath: true);
        using var xdoc = JsonDocument.Parse(badXpath);
        Assert.Equal("error", xdoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("invalid_xpath", xdoc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void ListModsAndGetModAssemblies_IncludeGameContentPacks()
    {
        var gameDir = _temp.CreateDir("game-gp");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(gameDir, "ModA", "Author.A", "A");
        // 游戏本体内容包 Core。
        var coreDir = Path.Combine(gameDir, "Data", "Core");
        Directory.CreateDirectory(Path.Combine(coreDir, "About"));
        File.WriteAllText(Path.Combine(coreDir, "About", "About.xml"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>Core</name>
              <packageId>ludeon.rimworld</packageId>
            </ModMetaData>
            """);
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>ludeon.rimworld</li><li>Author.A</li></activeMods></ModsConfigData>");
        // 游戏本体 Managed 目录（托管代码所在）。
        var managedDir = Path.Combine(gameDir, "RimWorldWin64_Data", "Managed");
        Directory.CreateDirectory(managedDir);
        foreach (var dll in new[] { "Assembly-CSharp.dll", "UnityEngine.CoreModule.dll" })
            File.WriteAllText(Path.Combine(managedDir, dll), "dummy");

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
            // list_mods 默认（激活模式）包含原版 Core。
            var listJson = ListModsTool.ListMods();
            using var ldoc = JsonDocument.Parse(listJson);
            var ldata = ldoc.RootElement.GetProperty("data");
            var pkgIds = ldata.GetProperty("mods").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("ludeon.rimworld", pkgIds);
            Assert.Contains("Author.A", pkgIds);

            // verbose 模式：Core 的 source=Game、directoryName=Core、isActive=true。
            var verboseJson = ListModsTool.ListMods(includeInactive: true, verbose: true);
            using var vdoc = JsonDocument.Parse(verboseJson);
            var vdata = vdoc.RootElement.GetProperty("data");
            var core = vdata.GetProperty("mods").EnumerateArray()
                .Single(m => m.GetProperty("packageId").GetString() == "ludeon.rimworld");
            Assert.Equal("Game", core.GetProperty("source").GetString());
            Assert.Equal("Core", core.GetProperty("directoryName").GetString());
            Assert.True(core.GetProperty("isActive").GetBoolean());

            // get_mod_assemblies：原版内容包直接返回特殊响应（kind=game_content_pack），程序集取自游戏 Managed 目录。
            var asmJson = GetModAssembliesTool.GetModAssemblies("Core");
            using var adoc = JsonDocument.Parse(asmJson);
            Assert.Equal("ok", adoc.RootElement.GetProperty("status").GetString());
            var adata = adoc.RootElement.GetProperty("data");
            Assert.Equal("game_content_pack", adata.GetProperty("kind").GetString());
            Assert.Equal("Game", adata.GetProperty("mod").GetProperty("source").GetString());
            Assert.Equal(managedDir, adata.GetProperty("managedDir").GetString());
            Assert.Equal("Assembly-CSharp.dll", adata.GetProperty("assemblyFile").GetString());
            Assert.Equal(2, adata.GetProperty("count").GetInt32());
            var asmNames = adata.GetProperty("assemblies").EnumerateArray()
                .Select(e => Path.GetFileName(e.GetString()!)).OrderBy(x => x).ToList();
            Assert.Equal(new[] { "Assembly-CSharp.dll", "UnityEngine.CoreModule.dll" }, asmNames);
        }
        finally
        {
            ServiceLocator.SetTestProvider(_provider);
        }
    }
}
