using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>
/// Task 6-9 工具测试：通过 ServiceLocator 测试缝直接调用 5 个 Def 工具静态方法，
/// 用 JsonDocument 断言响应结构与错误码（字段可能因 null 被省略，断言前用 TryGetProperty 探测）。
/// </summary>
public class DefToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ServiceProvider _provider;

    public DefToolsTests()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");

        // 游戏包 Core：模板 + 具体 Def + 补丁。
        var coreDir = Path.Combine(gameDir, "Data", "Core");
        Directory.CreateDirectory(Path.Combine(coreDir, "About"));
        File.WriteAllText(Path.Combine(coreDir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Core</name><packageId>ludeon.rimworld</packageId></ModMetaData>""");
        _temp.CreateFileIn(coreDir, "Defs/Base.xml",
            """<Defs><ThingDef Name="BaseMeleeWeapon" isAbstract="true"><label>base knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases><comps><li>c1</li></comps></ThingDef></Defs>""");
        _temp.CreateFileIn(coreDir, "Defs/Weapons.xml",
            """
            <Defs>
              <ThingDef><defName>Knife</defName><label>Combat Knife</label></ThingDef>
              <ThingDef ParentName="BaseMeleeWeapon"><defName>MeleeWeapon_Knife</defName><label>core knife</label><statBases><MoveSpeed>2</MoveSpeed></statBases><comps><li>k1</li></comps></ThingDef>
              <ThingDef ParentName="BaseMeleeWeapon"><defName>MeleeWeapon_Sword</defName><label>sword</label></ThingDef>
              <ThingDef><defName>Dagger</defName><label>Knife of the Dagger</label></ThingDef>
              <RecipeDef><defName>Recipe_Knife</defName><label>make knife</label></RecipeDef>
            </Defs>
            """);
        _temp.CreateFileIn(coreDir, "Patches/CorePatch.xml",
            """
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xPath>Defs/ThingDef[defName="MeleeWeapon_Knife"]/statBases</xPath>
                <value><li><MeleeDodgeChance>0.1</MeleeDodgeChance></li></value>
              </Operation>
              <Operation Class="Verse.PatchOperationReplace">
                <xPath>Defs/ThingDef</xPath>
                <value><li>other</li></value>
              </Operation>
            </Patch>
            """);

        // 本地 mod ModA：覆盖 Core 的同名 def（ModsConfig 中后加载 → 生效）。
        var modADir = Path.Combine(gameDir, "Mods", "ModA");
        Directory.CreateDirectory(Path.Combine(modADir, "About"));
        File.WriteAllText(Path.Combine(modADir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Mod A</name><packageId>Author.ModA</packageId></ModMetaData>""");
        _temp.CreateFileIn(modADir, "Defs/Override.xml",
            """<Defs><ThingDef ParentName="BaseMeleeWeapon"><defName>MeleeWeapon_Knife</defName><label>mod knife</label><comps><li>m1</li></comps></ThingDef></Defs>""");

        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.ModA</li>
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
        services.AddSingleton(new DefCacheStore(Path.Combine(_temp.Path, "cache")));
        services.AddSingleton<DefCatalogService>();
        _provider = services.BuildServiceProvider();
        ServiceLocator.SetTestProvider(_provider);
    }

    public void Dispose()
    {
        ServiceLocator.SetTestProvider(null);
        // 释放 SQLite 连接池，避免缓存文件被锁。
        SqliteConnection.ClearAllPools();
        _provider.Dispose();
        _temp.Dispose();
    }

    // ------------------------------------------------------------------
    // initialize_def_database
    // ------------------------------------------------------------------

    [Fact]
    public void InitializeDefDatabase_FirstFull_SecondCacheHit_ForceRefreshFull()
    {
        // verbose=true 输出完整详情（patchFileCount/typeCount/buildDurationMs/activeModsKnown/cachePath 仅 verbose 返回）。
        var json = InitializeDefDatabaseTool.InitializeDefDatabase(verbose: true);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("1.5", data.GetProperty("version").GetString());
        Assert.Equal("full", data.GetProperty("updateMode").GetString());

        var counts = data.GetProperty("contentPackCounts");
        Assert.Equal(1, counts.GetProperty("game").GetInt32());
        Assert.Equal(1, counts.GetProperty("local").GetInt32());
        Assert.Equal(0, counts.GetProperty("workshop").GetInt32());

        Assert.Equal(5, data.GetProperty("defCount").GetInt32());
        Assert.Equal(1, data.GetProperty("templateCount").GetInt32());
        Assert.Equal(2, data.GetProperty("patchOperationCount").GetInt32());
        Assert.Equal(1, data.GetProperty("patchFileCount").GetInt32());
        Assert.Equal(2, data.GetProperty("typeCount").GetInt32());
        Assert.True(data.GetProperty("buildDurationMs").GetInt32() >= 0);
        Assert.True(data.GetProperty("activeModsKnown").GetBoolean());
        Assert.EndsWith("defdb.db", data.GetProperty("cachePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        // 全量构建时文件变化列表不输出。
        Assert.False(data.TryGetProperty("changedFiles", out _));

        // 再次调用：指纹一致 → cache-hit，无变化文件列表；默认输出仅含 LLM 摘要（无 verbose 字段）。
        var second = JsonDocument.Parse(InitializeDefDatabaseTool.InitializeDefDatabase());
        Assert.Equal("cache-hit", second.RootElement.GetProperty("data").GetProperty("updateMode").GetString());
        Assert.Equal(5, second.RootElement.GetProperty("data").GetProperty("defCount").GetInt32());
        Assert.False(second.RootElement.GetProperty("data").TryGetProperty("cachePath", out _),
            "默认输出不应含 verbose 字段 cachePath");
        second.Dispose();

        // forceRefresh=true → 全量重建。
        var forced = JsonDocument.Parse(InitializeDefDatabaseTool.InitializeDefDatabase(forceRefresh: true));
        Assert.Equal("full", forced.RootElement.GetProperty("data").GetProperty("updateMode").GetString());
        forced.Dispose();
    }

    // ------------------------------------------------------------------
    // get_def_data：defName 模式
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefData_DefNameMode_InheritedXmlAndFullMetadata()
    {
        var json = GetDefDataTool.GetDefData(defName: "MeleeWeapon_Knife");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");

        Assert.Equal("MeleeWeapon_Knife", data.GetProperty("defName").GetString());
        Assert.Equal("ThingDef", data.GetProperty("type").GetString());
        Assert.Equal("mod knife", data.GetProperty("label").GetString());
        Assert.False(data.GetProperty("isAbstract").GetBoolean());
        Assert.Equal("BaseMeleeWeapon", data.GetProperty("parentName").GetString());
        Assert.Equal(1, data.GetProperty("inheritanceDepth").GetInt32());

        var chain = data.GetProperty("parentChain").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "BaseMeleeWeapon" }, chain);

        // 来源 mod（有效 Def 来自后加载的 ModA）。
        var mod = data.GetProperty("mod");
        Assert.Equal("Author.ModA", mod.GetProperty("packageId").GetString());
        Assert.Equal("Mod A", mod.GetProperty("name").GetString());
        Assert.Equal("ModA", mod.GetProperty("directoryName").GetString());
        Assert.Equal("Local", mod.GetProperty("source").GetString());
        Assert.EndsWith("ModA", mod.GetProperty("path").GetString()!, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Defs/Override.xml", data.GetProperty("file").GetString());
        Assert.EndsWith("Override.xml", data.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);

        // 补丁数：defName 级 1（PatchOperationAdd 谓词）、类型级 1（Defs/ThingDef 无谓词）。
        Assert.Equal(1, data.GetProperty("patchCount").GetInt32());
        Assert.Equal(1, data.GetProperty("typeLevelPatchCount").GetInt32());

        // 多来源 → definingSources 列出全部来源（loadOrder 升序：Core 在前，ModA 在后）。
        var sources = data.GetProperty("definingSources");
        Assert.Equal(2, sources.GetArrayLength());
        Assert.Equal("ludeon.rimworld", sources[0].GetProperty("packageId").GetString());
        Assert.Equal("Game", sources[0].GetProperty("source").GetString());
        Assert.Equal(0, sources[0].GetProperty("loadOrder").GetInt32());
        Assert.Equal("Author.ModA", sources[1].GetProperty("packageId").GetString());
        Assert.Equal(1, sources[1].GetProperty("loadOrder").GetInt32());
        Assert.True(sources[1].TryGetProperty("file", out _));

        // 继承合并后的 XML：自身 label、父 statBases（标量继承）、comps 追加（父 c1 + 子 m1）。
        var xml = data.GetProperty("xml").GetString()!;
        Assert.Contains("<label>mod knife</label>", xml);
        Assert.Contains("<MoveSpeed>1</MoveSpeed>", xml);
        Assert.Contains("<li>c1</li>", xml);
        Assert.Contains("<li>m1</li>", xml);
        // 自身未覆盖 statBases → 不含 Core 版的 MoveSpeed=2。
        Assert.DoesNotContain("<MoveSpeed>2</MoveSpeed>", xml);
    }

    [Fact]
    public void GetDefData_DefNameMode_SingleSourceOmitsDefiningSources()
    {
        // MeleeWeapon_Sword 仅 Core 定义 → 不输出 definingSources。
        var json = GetDefDataTool.GetDefData(defName: "MeleeWeapon_Sword");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("MeleeWeapon_Sword", data.GetProperty("defName").GetString());
        Assert.Equal("sword", data.GetProperty("label").GetString());
        Assert.Equal("ludeon.rimworld", data.GetProperty("mod").GetProperty("packageId").GetString());
        Assert.False(data.TryGetProperty("definingSources", out _));

        // 继承 label：Sword 自身有 label，不受父影响。
        Assert.Equal("sword", data.GetProperty("label").GetString());
        Assert.Equal(1, data.GetProperty("inheritanceDepth").GetInt32());
    }

    // ------------------------------------------------------------------
    // get_def_data：name 模式
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefData_NameMode_ReturnsRawTemplateXml()
    {
        var json = GetDefDataTool.GetDefData(name: "BaseMeleeWeapon");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("BaseMeleeWeapon", data.GetProperty("name").GetString());
        Assert.Equal(1, data.GetProperty("count").GetInt32());

        var t = data.GetProperty("templates")[0];
        Assert.Equal("BaseMeleeWeapon", t.GetProperty("name").GetString());
        Assert.Equal("ThingDef", t.GetProperty("type").GetString());
        Assert.True(t.GetProperty("isAbstract").GetBoolean());
        Assert.Equal("ludeon.rimworld", t.GetProperty("mod").GetProperty("packageId").GetString());
        Assert.Equal("Defs/Base.xml", t.GetProperty("file").GetString());
        Assert.EndsWith("Base.xml", t.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);

        // 未继承的原始 XML：含模板自身内容，但不含任何子 Def 追加的内容。
        var xml = t.GetProperty("xml").GetString()!;
        Assert.Contains("BaseMeleeWeapon", xml);
        Assert.Contains("<label>base knife</label>", xml);
        Assert.Contains("<li>c1</li>", xml);
        Assert.DoesNotContain("<li>m1</li>", xml);
        Assert.DoesNotContain("<li>k1</li>", xml);
    }

    [Fact]
    public void GetDefData_NameMode_TypeFilterFiltersTemplates()
    {
        // 模板类型是 ThingDef，指定 RecipeDef → 过滤后为空 → name_not_found。
        var json = GetDefDataTool.GetDefData(name: "BaseMeleeWeapon", type: "RecipeDef");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal("name_not_found", root.GetProperty("error").GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // get_def_data：错误路径
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefData_Errors_NotFoundAndExclusiveArguments()
    {
        // defName 不存在 → def_not_found。
        var notFound = JsonDocument.Parse(GetDefDataTool.GetDefData(defName: "NoSuchDef"));
        Assert.Equal("error", notFound.RootElement.GetProperty("status").GetString());
        Assert.Equal("def_not_found", notFound.RootElement.GetProperty("error").GetProperty("code").GetString());
        notFound.Dispose();

        // defName 存在但类型不匹配 → def_not_found。
        var typeMismatch = JsonDocument.Parse(GetDefDataTool.GetDefData(defName: "MeleeWeapon_Knife", type: "RecipeDef"));
        Assert.Equal("def_not_found", typeMismatch.RootElement.GetProperty("error").GetProperty("code").GetString());
        typeMismatch.Dispose();

        // name 不存在 → name_not_found。
        var nameNotFound = JsonDocument.Parse(GetDefDataTool.GetDefData(name: "NoSuchName"));
        Assert.Equal("name_not_found", nameNotFound.RootElement.GetProperty("error").GetProperty("code").GetString());
        nameNotFound.Dispose();

        // 参数互斥：都不传 / 都传 → invalid_argument。
        var neither = JsonDocument.Parse(GetDefDataTool.GetDefData());
        Assert.Equal("invalid_argument", neither.RootElement.GetProperty("error").GetProperty("code").GetString());
        neither.Dispose();

        var both = JsonDocument.Parse(GetDefDataTool.GetDefData(defName: "Knife", name: "BaseMeleeWeapon"));
        Assert.Equal("invalid_argument", both.RootElement.GetProperty("error").GetProperty("code").GetString());
        both.Dispose();
    }

    // ------------------------------------------------------------------
    // get_def_patches
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefPatches_DefNameLevelFirst_MatchLevel_TypeLevelToggle()
    {
        // 默认 includeTypeLevel=false：仅 defName 级。
        var json = GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("MeleeWeapon_Knife", data.GetProperty("defName").GetString());
        Assert.Equal("ThingDef", data.GetProperty("type").GetString());
        Assert.Equal(1, data.GetProperty("total").GetInt32());
        Assert.Equal(1, data.GetProperty("defNameLevelCount").GetInt32());
        Assert.Equal(0, data.GetProperty("typeLevelCount").GetInt32());
        Assert.Equal(5, data.GetProperty("limit").GetInt32());
        Assert.False(data.GetProperty("includeTypeLevel").GetBoolean());

        var p0 = data.GetProperty("patches")[0];
        Assert.Equal("PatchOperationAdd", p0.GetProperty("operation").GetString());
        Assert.Equal("defName", p0.GetProperty("matchLevel").GetString());
        Assert.Single(p0.GetProperty("xpaths").EnumerateArray());
        Assert.Equal("Defs/ThingDef[defName=\"MeleeWeapon_Knife\"]/statBases", p0.GetProperty("xpaths")[0].GetString());
        Assert.Equal("ludeon.rimworld", p0.GetProperty("mod").GetProperty("packageId").GetString());
        Assert.Equal("Patches/CorePatch.xml", p0.GetProperty("file").GetString());
        Assert.EndsWith("CorePatch.xml", p0.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PatchOperationAdd", p0.GetProperty("xml").GetString()!);

        // includeTypeLevel=true：追加类型级补丁，matchLevel=type，defName 级在前。
        var withType = JsonDocument.Parse(GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife", includeTypeLevel: true));
        var data2 = withType.RootElement.GetProperty("data");
        Assert.Equal(2, data2.GetProperty("total").GetInt32());
        Assert.Equal(1, data2.GetProperty("defNameLevelCount").GetInt32());
        Assert.Equal(1, data2.GetProperty("typeLevelCount").GetInt32());
        Assert.Equal(2, data2.GetProperty("patches").GetArrayLength());
        Assert.Equal("defName", data2.GetProperty("patches")[0].GetProperty("matchLevel").GetString());
        Assert.Equal("type", data2.GetProperty("patches")[1].GetProperty("matchLevel").GetString());
        Assert.Equal("PatchOperationReplace", data2.GetProperty("patches")[1].GetProperty("operation").GetString());
        Assert.True(data2.GetProperty("includeTypeLevel").GetBoolean());
        withType.Dispose();
    }

    [Fact]
    public void GetDefPatches_LimitClamp_And_EmptyDefName()
    {
        // limit=1 截断返回列表但 total 保持完整；limit 回显收敛后的值。
        var json = GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife", limit: 1, includeTypeLevel: true);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("limit").GetInt32());
        Assert.Single(data.GetProperty("patches").EnumerateArray());
        Assert.Equal(2, data.GetProperty("total").GetInt32());

        // limit 超界 clamp 到 50。
        var clamped = JsonDocument.Parse(GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife", limit: 999, includeTypeLevel: true));
        Assert.Equal(50, clamped.RootElement.GetProperty("data").GetProperty("limit").GetInt32());
        clamped.Dispose();

        // 空 defName → invalid_argument。
        var empty = JsonDocument.Parse(GetDefPatchesTool.GetDefPatches(""));
        Assert.Equal("invalid_argument", empty.RootElement.GetProperty("error").GetProperty("code").GetString());
        empty.Dispose();

        // 不存在的 defName → def_not_found。
        var missing = JsonDocument.Parse(GetDefPatchesTool.GetDefPatches("NoSuchDef"));
        Assert.Equal("def_not_found", missing.RootElement.GetProperty("error").GetProperty("code").GetString());
        missing.Dispose();
    }

    // ------------------------------------------------------------------
    // search_defs
    // ------------------------------------------------------------------

    [Fact]
    public void SearchDefs_ScoringOrder_And_Counts()
    {
        var json = SearchDefsTool.SearchDefs("knife");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("knife", data.GetProperty("query").GetString());
        Assert.False(data.GetProperty("regex").GetBoolean());
        Assert.Equal(4, data.GetProperty("count").GetInt32());
        Assert.Equal(4, data.GetProperty("totalMatches").GetInt32());
        // type/mod 未传 → 省略。
        Assert.False(data.TryGetProperty("type", out _));
        Assert.False(data.TryGetProperty("mod", out _));

        var results = data.GetProperty("results");
        // 排序：defName 精确 100 > defName 包含 60（同分按 defName 字典序）> label 包含 30。
        Assert.Equal(new[] { "Knife", "MeleeWeapon_Knife", "Recipe_Knife", "Dagger" },
            results.EnumerateArray().Select(e => e.GetProperty("defName").GetString()).ToArray());
        Assert.Equal(100, results[0].GetProperty("matchScore").GetInt32());
        Assert.Equal(60, results[1].GetProperty("matchScore").GetInt32());
        // "Knife of the Dagger" 以 "Knife" 开头 → label 前缀 40。
        Assert.Equal(40, results[3].GetProperty("matchScore").GetInt32());
        Assert.Equal("Knife of the Dagger", results[3].GetProperty("label").GetString());
        Assert.Equal("ludeon.rimworld", results[0].GetProperty("packageId").GetString());
        Assert.Equal("ThingDef", results[0].GetProperty("type").GetString());
    }

    [Fact]
    public void SearchDefs_TypeModFilters_InvalidRegex_LimitClamp()
    {
        // type 过滤（忽略大小写）。
        var byType = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", type: "recipeDef"));
        var data1 = byType.RootElement.GetProperty("data");
        Assert.Equal("recipeDef", data1.GetProperty("type").GetString());
        Assert.Equal(1, data1.GetProperty("count").GetInt32());
        Assert.Equal("Recipe_Knife", data1.GetProperty("results")[0].GetProperty("defName").GetString());
        byType.Dispose();

        // mod 过滤：仅有效来源为 Core 的 def（ModA 覆盖的 MeleeWeapon_Knife 被排除）。
        var byMod = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", mod: "ludeon.rimworld"));
        var data2 = byMod.RootElement.GetProperty("data");
        Assert.Equal("ludeon.rimworld", data2.GetProperty("mod").GetString());
        Assert.Equal(3, data2.GetProperty("count").GetInt32());
        Assert.DoesNotContain(data2.GetProperty("results").EnumerateArray(),
            e => e.GetProperty("defName").GetString() == "MeleeWeapon_Knife");
        byMod.Dispose();

        // 无效 mod → mod_not_found。
        var badMod = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", mod: "NoSuchPack"));
        Assert.Equal("mod_not_found", badMod.RootElement.GetProperty("error").GetProperty("code").GetString());
        badMod.Dispose();

        // 无效正则 → invalid_regex。
        var badRegex = JsonDocument.Parse(SearchDefsTool.SearchDefs("[", regex: true));
        Assert.Equal("invalid_regex", badRegex.RootElement.GetProperty("error").GetProperty("code").GetString());
        badRegex.Dispose();

        // 正则模式正常工作：^Melee 命中 MeleeWeapon_Knife 与 MeleeWeapon_Sword（同分按 defName 字典序）。
        var regex = JsonDocument.Parse(SearchDefsTool.SearchDefs("^Melee", regex: true));
        Assert.Equal(2, regex.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal("MeleeWeapon_Knife", regex.RootElement.GetProperty("data").GetProperty("results")[0].GetProperty("defName").GetString());
        regex.Dispose();

        // limit clamp：0 → 1，999 → 50（超出实际命中则返回全部）。
        var low = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", limit: 0));
        Assert.Equal(1, low.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal("Knife", low.RootElement.GetProperty("data").GetProperty("results")[0].GetProperty("defName").GetString());
        low.Dispose();

        var high = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", limit: 999));
        Assert.Equal(4, high.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        high.Dispose();

        // 空 query → invalid_argument。
        var empty = JsonDocument.Parse(SearchDefsTool.SearchDefs(""));
        Assert.Equal("invalid_argument", empty.RootElement.GetProperty("error").GetProperty("code").GetString());
        empty.Dispose();
    }

    // ------------------------------------------------------------------
    // list_defs_by_type
    // ------------------------------------------------------------------

    [Fact]
    public void ListDefsByType_List_ModFilter_Paging()
    {
        var json = ListDefsByTypeTool.ListDefsByType("ThingDef");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("ThingDef", data.GetProperty("type").GetString());
        Assert.Equal(4, data.GetProperty("count").GetInt32());
        Assert.Equal(4, data.GetProperty("total").GetInt32());
        Assert.Equal(0, data.GetProperty("offset").GetInt32());
        Assert.Equal(new[] { "Dagger", "Knife", "MeleeWeapon_Knife", "MeleeWeapon_Sword" },
            data.GetProperty("defNames").EnumerateArray().Select(e => e.GetString()).ToArray());

        // mod 过滤：仅有效来源为 Core 的 def。
        var coreOnly = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("ThingDef", mod: "ludeon.rimworld"));
        var data2 = coreOnly.RootElement.GetProperty("data");
        Assert.Equal("ludeon.rimworld", data2.GetProperty("mod").GetString());
        Assert.Equal(3, data2.GetProperty("count").GetInt32());
        Assert.Equal(3, data2.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "Dagger", "Knife", "MeleeWeapon_Sword" },
            data2.GetProperty("defNames").EnumerateArray().Select(e => e.GetString()).ToArray());
        coreOnly.Dispose();

        // 分页：limit=2, offset=1。
        var page = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("ThingDef", limit: 2, offset: 1));
        var data3 = page.RootElement.GetProperty("data");
        Assert.Equal(2, data3.GetProperty("count").GetInt32());
        Assert.Equal(4, data3.GetProperty("total").GetInt32());
        Assert.Equal(1, data3.GetProperty("offset").GetInt32());
        Assert.Equal(new[] { "Knife", "MeleeWeapon_Knife" },
            data3.GetProperty("defNames").EnumerateArray().Select(e => e.GetString()).ToArray());
        page.Dispose();

        // 类型忽略大小写。
        var lower = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("thingdef"));
        Assert.Equal(4, lower.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        lower.Dispose();
    }

    [Fact]
    public void ListDefsByType_Errors()
    {
        // 类型不存在 → type_not_found。
        var noType = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("NoSuchType"));
        Assert.Equal("type_not_found", noType.RootElement.GetProperty("error").GetProperty("code").GetString());
        noType.Dispose();

        // mod 无效 → mod_not_found。
        var badMod = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("ThingDef", mod: "nope"));
        Assert.Equal("mod_not_found", badMod.RootElement.GetProperty("error").GetProperty("code").GetString());
        badMod.Dispose();

        // offset < 0 → invalid_argument。
        var badOffset = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("ThingDef", offset: -1));
        Assert.Equal("invalid_argument", badOffset.RootElement.GetProperty("error").GetProperty("code").GetString());
        badOffset.Dispose();

        // 空 type → invalid_argument。
        var emptyType = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType(""));
        Assert.Equal("invalid_argument", emptyType.RootElement.GetProperty("error").GetProperty("code").GetString());
        emptyType.Dispose();
    }
}
