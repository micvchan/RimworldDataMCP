using Microsoft.Data.Sqlite;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>search_defs 搜索加速（SQLite LIKE + FTS5 候选）测试（Task 5 / SubTask 5.2）。</summary>
public class DefSearchAccelerationTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        // 释放 SQLite 句柄，避免锁住缓存文件。
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // ------------------------------------------------------------------
    // 测试环境构造
    // ------------------------------------------------------------------

    /// <summary>
    /// 标准布局：Core（ludeon.rimworld，8 个 Def，覆盖 defName/label 前缀、包含、精确命中形态）
    /// + ModA（Author.ModA，2 个 Def）。
    /// Service：带 DefCacheStore 且已 Initialize（全量构建并写入 SQLite + defs_fts）；
    /// MemoryService：无缓存（纯内存对照）。
    /// </summary>
    private sealed class TestEnv : IDisposable
    {
        public TestEnv()
        {
            GameDir = Temp.CreateDir("game");
            Temp.CreateFileIn(GameDir, "Version.txt", "1.5.4104");
            var workshopDir = Temp.CreateDir("workshop");
            var options = new RimworldLocatorOptions
            {
                GameDir = GameDir,
                WorkshopDir = workshopDir,
                UserDataDirOverride = Path.Combine(Temp.Path, "no-user-data"),
                UseRegistry = false,
                UseDefaultCandidates = false
            };
            Locator = new RimworldLocator(options);
            Mods = new ModCatalogService(Locator);
            CacheDir = Temp.CreateDir("cache");
            Store = new DefCacheStore(CacheDir);

            WriteStandardLayout(Temp, GameDir);

            Service = new DefCatalogService(Locator, Mods, Store);
            Service.Initialize(); // 全量构建并写入 SQLite（含 defs_fts）。
            MemoryService = new DefCatalogService(Locator, Mods);
            MemoryService.Initialize(); // 无缓存：纯内存构建。
        }

        public TempFolder Temp { get; } = new();
        public string GameDir { get; }
        public string CacheDir { get; }
        public DefCacheStore Store { get; }
        public RimworldLocator Locator { get; }
        public ModCatalogService Mods { get; }
        public DefCatalogService Service { get; }
        public DefCatalogService MemoryService { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Temp.Dispose();
        }
    }

    private static void WriteGamePack(TempFolder temp, string gameDir, string dirName, string packageId, string name)
    {
        var packDir = Path.Combine(gameDir, "Data", dirName);
        Directory.CreateDirectory(Path.Combine(packDir, "About"));
        File.WriteAllText(Path.Combine(packDir, "About", "About.xml"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>{name}</name>
              <packageId>{packageId}</packageId>
            </ModMetaData>
            """);
    }

    private static void WriteMod(TempFolder temp, string gameDir, string modDirName, string packageId, string name)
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

    private static void WriteModsConfig(TempFolder temp, string gameDir, params string[] activeOrder)
    {
        var lis = string.Join("\n", activeOrder.Select(o => $"    <li>{o}</li>"));
        temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
            {lis}
              </activeMods>
            </ModsConfigData>
            """);
    }

    private static void WriteXml(TempFolder temp, string packDir, string relativePath, string content)
        => temp.CreateFileIn(packDir, relativePath, content);

    private static void WriteStandardLayout(TempFolder temp, string gameDir)
    {
        WriteGamePack(temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(temp, Path.Combine(gameDir, "Data", "Core"), "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>MeleeWeapon_Knife</defName><label>Knife</label></ThingDef>
              <ThingDef><defName>MeleeWeapon_Sword</defName><label>Sword</label></ThingDef>
              <ThingDef><defName>Kitchen_Knife</defName><label>Kitchen Knife</label></ThingDef>
              <ThingDef><defName>Sword</defName><label>Melee Sword</label></ThingDef>
              <ThingDef><defName>PointyStick</defName><label>Pointy Sword</label></ThingDef>
              <ThingDef><defName>Stick</defName><label>Pointy Stick</label></ThingDef>
              <ThingDef><defName>Blade</defName><label>Knife</label></ThingDef>
              <RecipeDef><defName>Recipe_Knife</defName><label>Make Knife</label></RecipeDef>
            </Defs>
            """);
        WriteMod(temp, gameDir, "ModA", "Author.ModA", "Mod A");
        WriteXml(temp, Path.Combine(gameDir, "Mods", "ModA"), "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>Mod_Melee_Thing</defName><label>Mod Melee Thing</label></ThingDef>
              <BuildingDef><defName>Melee_Training_Dummy</defName><label>Dummy</label></BuildingDef>
            </Defs>
            """);
        WriteModsConfig(temp, gameDir, "ludeon.rimworld", "Author.ModA");
    }

    /// <summary>断言两个路径的结果完全一致：Total、defName 顺序、score 序列。</summary>
    private static void AssertSameResult(SearchResult expected, SearchResult actual)
    {
        Assert.Equal(expected.Total, actual.Total);
        Assert.Equal(
            expected.Items.Select(i => i.Def.DefName).ToArray(),
            actual.Items.Select(i => i.Def.DefName).ToArray());
        Assert.Equal(
            expected.Items.Select(i => i.Score).ToArray(),
            actual.Items.Select(i => i.Score).ToArray());
    }

    // ------------------------------------------------------------------
    // 一致性：SQLite 加速路径 == 内存路径（同一 query/type/mod/limit）
    // ------------------------------------------------------------------

    [Fact]
    public void FtsTrigram_IsAvailable_ForAcceleration()
    {
        using var env = new TestEnv();
        // 环境 SQLite ≥ 3.34 时 FTS 使用 trigram 分词（label 子串加速的前提）。
        Assert.True(env.Store.FtsTrigram);
    }

    [Fact]
    public void DefNamePrefix_And_LabelPrefix_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("Melee", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode); // 加速生效
        var memory = env.MemoryService.SearchDefs("Melee", limit: 10);
        AssertSameResult(memory, sqlite);
        // defName 前缀 80；Sword 仅 label 前缀（FTS 来源）40。
        Assert.Equal(80, sqlite.Items.First(i => i.Def.DefName == "MeleeWeapon_Knife").Score);
        Assert.Equal(40, sqlite.Items.First(i => i.Def.DefName == "Sword").Score);
        Assert.Equal(5, sqlite.Total);
    }

    [Fact]
    public void DefNameContains_And_LabelExact_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("Knife", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var memory = env.MemoryService.SearchDefs("Knife", limit: 10);
        AssertSameResult(memory, sqlite);
        // defName 包含 60；Blade 仅 label 精确（FTS 来源）50。
        Assert.Equal(60, sqlite.Items.First(i => i.Def.DefName == "Kitchen_Knife").Score);
        Assert.Equal(50, sqlite.Items.First(i => i.Def.DefName == "Blade").Score);
        // 排序：60 分组按 defName 升序，50 分组随后。
        Assert.Equal(
            new[] { "Kitchen_Knife", "MeleeWeapon_Knife", "Recipe_Knife", "Blade" },
            sqlite.Items.Select(i => i.Def.DefName).ToArray());
    }

    [Fact]
    public void LabelContains_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("Sword", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var memory = env.MemoryService.SearchDefs("Sword", limit: 10);
        AssertSameResult(memory, sqlite);
        // Sword 精确 100；MeleeWeapon_Sword defName 包含 60；PointyStick 仅 label 包含（FTS 来源）30。
        Assert.Equal("Sword", sqlite.Items[0].Def.DefName);
        Assert.Equal(100, sqlite.Items[0].Score);
        Assert.Equal(30, sqlite.Items.First(i => i.Def.DefName == "PointyStick").Score);
    }

    [Fact]
    public void LabelPrefix_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("Pointy", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var memory = env.MemoryService.SearchDefs("Pointy", limit: 10);
        AssertSameResult(memory, sqlite);
        Assert.Equal(80, sqlite.Items.First(i => i.Def.DefName == "PointyStick").Score); // defName 前缀
        Assert.Equal(40, sqlite.Items.First(i => i.Def.DefName == "Stick").Score);       // label 前缀（FTS 来源）
    }

    [Fact]
    public void ShortQuery_FallsBackToMemory_ResultStillCorrect()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("kn", limit: 10);
        Assert.Equal("memory", env.Service.LastSearchMode); // 长度 < 3 → 回退内存（保证一致性）
        var memory = env.MemoryService.SearchDefs("kn", limit: 10);
        AssertSameResult(memory, sqlite);
        Assert.Equal(4, sqlite.Total);
    }

    [Fact]
    public void TypeFilter_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("Melee", type: "ThingDef", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var memory = env.MemoryService.SearchDefs("Melee", type: "ThingDef", limit: 10);
        AssertSameResult(memory, sqlite);
        Assert.DoesNotContain(sqlite.Items, i => i.Def.DefName == "Melee_Training_Dummy"); // BuildingDef 被排除
        Assert.Equal(4, sqlite.Total);

        var onlyBuilding = env.Service.SearchDefs("Melee", type: "BuildingDef", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        Assert.Equal("Melee_Training_Dummy", Assert.Single(onlyBuilding.Items).Def.DefName);
    }

    [Fact]
    public void ModFilter_PackageId_And_DirectoryName_Consistent_And_Accelerated()
    {
        using var env = new TestEnv();
        var byPackage = env.Service.SearchDefs("Melee", mod: "Author.ModA", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var byDir = env.Service.SearchDefs("Melee", mod: "ModA", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        var memory = env.MemoryService.SearchDefs("Melee", mod: "Author.ModA", limit: 10);
        AssertSameResult(memory, byPackage);
        AssertSameResult(byPackage, byDir);
        // ModA 的两个 def：Melee_Training_Dummy 与 Mod_Melee_Thing（同分按 defName 升序）。
        Assert.Equal(new[] { "Melee_Training_Dummy", "Mod_Melee_Thing" },
            byPackage.Items.Select(i => i.Def.DefName).ToArray());
        Assert.Equal(2, byPackage.Total);
    }

    // ------------------------------------------------------------------
    // 加速生效 / 回退判定
    // ------------------------------------------------------------------

    [Fact]
    public void Union_DefNameAndLabelSources_BothHitDifferentDefs()
    {
        using var env = new TestEnv();
        // "Melee"：MeleeWeapon_Knife 等仅 defName（LIKE 来源）命中，Sword 仅 label（FTS 来源）命中。
        var sqlite = env.Service.SearchDefs("Melee", limit: 10);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        Assert.Contains(sqlite.Items, i => i.Def.DefName == "MeleeWeapon_Knife" && i.Score == 80);
        Assert.Contains(sqlite.Items, i => i.Def.DefName == "Sword" && i.Score == 40);
        Assert.Equal(5, sqlite.Total);
    }

    [Fact]
    public void RegexMode_FallsBackToMemory()
    {
        using var env = new TestEnv();
        var sqlite = env.Service.SearchDefs("^Melee", useRegex: true, limit: 10);
        Assert.Equal("memory", env.Service.LastSearchMode); // 正则不走索引
        var memory = env.MemoryService.SearchDefs("^Melee", useRegex: true, limit: 10);
        AssertSameResult(memory, sqlite);
        Assert.Equal(4, sqlite.Total); // 3 个 defName（^Melee）+ Sword 的 label（^Melee）；Mod_Melee_Thing 以 "Mod" 开头不匹配
    }

    [Fact]
    public void NoCacheService_FallsBackToMemory_ResultsConsistent()
    {
        using var env = new TestEnv();
        var memory = env.MemoryService.SearchDefs("Melee", limit: 10);
        Assert.Equal("memory", env.MemoryService.LastSearchMode); // 无 cacheStore → 内存
        var sqlite = env.Service.SearchDefs("Melee", limit: 10);
        AssertSameResult(memory, sqlite);
    }

    [Fact]
    public void Limit_IsClamped_And_TotalReflectsAllHits()
    {
        using var env = new TestEnv();
        var limited = env.Service.SearchDefs("Melee", limit: 2);
        Assert.Equal("sqlite", env.Service.LastSearchMode);
        Assert.Equal(2, limited.Items.Count);
        Assert.Equal(5, limited.Total); // Total = 全部命中数，不受 limit 影响
        var memory = env.MemoryService.SearchDefs("Melee", limit: 2);
        AssertSameResult(memory, limited);
    }

    [Fact]
    public void InvalidMod_ThrowsModNotFound_OnAcceleratedPath()
    {
        using var env = new TestEnv();
        var ex = Assert.Throws<ToolErrorException>(() => env.Service.SearchDefs("Melee", mod: "NoSuchPack"));
        Assert.Equal("mod_not_found", ex.Code);
    }
}
