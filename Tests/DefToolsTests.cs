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

        var counts = data.GetProperty("loadedContentPackCounts");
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

        // 来源 mod（有效 Def 来自后加载的 ModA）：仅返回 "包名 (Source)"。
        Assert.Equal("Author.ModA (Local)", data.GetProperty("mod").GetString());

        Assert.EndsWith("Override.xml", data.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);

        // 补丁数：defName 级 1（PatchOperationAdd 谓词）、类型级 1（Defs/ThingDef 无谓词）。
        Assert.Equal(1, data.GetProperty("patchCount").GetInt32());
        Assert.Equal(1, data.GetProperty("typeLevelPatchCount").GetInt32());

        // 多来源 → definingSources 列出全部来源（loadOrder 升序：Core 在前，ModA 在后；mod 仅包名+来源）。
        var sources = data.GetProperty("definingSources");
        Assert.Equal(2, sources.GetArrayLength());
        Assert.Equal("ludeon.rimworld (Game)", sources[0].GetProperty("mod").GetString());
        Assert.Equal(0, sources[0].GetProperty("loadOrder").GetInt32());
        Assert.Equal("Author.ModA (Local)", sources[1].GetProperty("mod").GetString());
        Assert.Equal(1, sources[1].GetProperty("loadOrder").GetInt32());
        Assert.True(sources[1].TryGetProperty("filePath", out _));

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
        Assert.Equal("ludeon.rimworld (Game)", data.GetProperty("mod").GetString());
        Assert.False(data.TryGetProperty("definingSources", out _));

        // 继承 label：Sword 自身有 label，不受父影响。
        Assert.Equal("sword", data.GetProperty("label").GetString());
        Assert.Equal(1, data.GetProperty("inheritanceDepth").GetInt32());
    }

    // ------------------------------------------------------------------
    // get_def_template
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefTemplate_ReturnsRawTemplateXml()
    {
        var json = GetDefTemplateTool.GetDefTemplate(name: "BaseMeleeWeapon");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("count").GetInt32());

        var t = data.GetProperty("templates")[0];
        Assert.Equal("BaseMeleeWeapon", t.GetProperty("name").GetString());
        Assert.Equal("ThingDef", t.GetProperty("type").GetString());
        Assert.True(t.GetProperty("isAbstract").GetBoolean());
        Assert.Equal("ludeon.rimworld (Game)", t.GetProperty("mod").GetString());
        Assert.EndsWith("Base.xml", t.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        // Name-only 模板无 defName → 字段省略。
        Assert.False(t.TryGetProperty("defName", out _));

        // 未继承的原始 XML：含模板自身内容，但不含任何子 Def 追加的内容。
        var xml = t.GetProperty("xml").GetString()!;
        Assert.Contains("BaseMeleeWeapon", xml);
        Assert.Contains("<label>base knife</label>", xml);
        Assert.Contains("<li>c1</li>", xml);
        Assert.DoesNotContain("<li>m1</li>", xml);
        Assert.DoesNotContain("<li>k1</li>", xml);
    }

    [Fact]
    public void GetDefTemplate_DefNameMode_ReturnsRawDefXml()
    {
        // defName 模式：MeleeWeapon_Knife 有 Core 与 ModA 两个来源 → count=2（loadOrder 升序：Core 在前）。
        var json = GetDefTemplateTool.GetDefTemplate(defName: "MeleeWeapon_Knife");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.Equal(2, data.GetProperty("templates").GetArrayLength());

        var core = data.GetProperty("templates")[0];
        Assert.Equal("MeleeWeapon_Knife", core.GetProperty("defName").GetString());
        Assert.Equal("ludeon.rimworld (Game)", core.GetProperty("mod").GetString());
        Assert.EndsWith($"Defs{System.IO.Path.DirectorySeparatorChar}Weapons.xml", core.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        // 纯 Def（无 Name 属性）→ name 字段省略。
        Assert.False(core.TryGetProperty("name", out _));

        var modA = data.GetProperty("templates")[1];
        Assert.Equal("Author.ModA (Local)", modA.GetProperty("mod").GetString());

        // 继承前的原始 XML：Core 自身定义了 statBases/MoveSpeed=2 与 comps k1。
        var coreXml = core.GetProperty("xml").GetString()!;
        Assert.Contains("<label>core knife</label>", coreXml);
        Assert.Contains("<MoveSpeed>2</MoveSpeed>", coreXml);
        Assert.Contains("<li>k1</li>", coreXml);
        // ModA 原始 XML 未定义 statBases/MoveSpeed（该值来自继承 BaseMeleeWeapon）→ 证明返回的是继承前数据。
        var modAXml = modA.GetProperty("xml").GetString()!;
        Assert.Contains("<label>mod knife</label>", modAXml);
        Assert.DoesNotContain("<MoveSpeed>", modAXml);
        Assert.Contains("<li>m1</li>", modAXml);
    }

    [Fact]
    public void GetDefTemplate_DefNameMode_TypeFilter_And_Errors()
    {
        // defName 存在但类型过滤后为空 → def_not_found。
        var typeMismatch = JsonDocument.Parse(GetDefTemplateTool.GetDefTemplate(defName: "MeleeWeapon_Knife", type: "RecipeDef"));
        Assert.Equal("error", typeMismatch.RootElement.GetProperty("status").GetString());
        Assert.Equal("def_not_found", typeMismatch.RootElement.GetProperty("error").GetProperty("code").GetString());
        typeMismatch.Dispose();

        // defName 不存在 → def_not_found。
        var notFound = JsonDocument.Parse(GetDefTemplateTool.GetDefTemplate(defName: "NoSuchDef"));
        Assert.Equal("def_not_found", notFound.RootElement.GetProperty("error").GetProperty("code").GetString());
        notFound.Dispose();

        // 同时传 name 与 defName → invalid_argument。
        var both = JsonDocument.Parse(GetDefTemplateTool.GetDefTemplate(name: "BaseMeleeWeapon", defName: "Knife"));
        Assert.Equal("invalid_argument", both.RootElement.GetProperty("error").GetProperty("code").GetString());
        both.Dispose();
    }

    [Fact]
    public void GetDefTemplate_TypeFilterFiltersTemplates()
    {
        // 模板类型是 ThingDef，指定 RecipeDef → 过滤后为空 → name_not_found。
        var json = GetDefTemplateTool.GetDefTemplate(name: "BaseMeleeWeapon", type: "RecipeDef");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal("name_not_found", root.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void GetDefTemplate_Errors()
    {
        // name 为空 → invalid_argument。
        var empty = JsonDocument.Parse(GetDefTemplateTool.GetDefTemplate());
        Assert.Equal("error", empty.RootElement.GetProperty("status").GetString());
        Assert.Equal("invalid_argument", empty.RootElement.GetProperty("error").GetProperty("code").GetString());
        empty.Dispose();

        // name 不存在 → name_not_found。
        var notFound = JsonDocument.Parse(GetDefTemplateTool.GetDefTemplate(name: "NoSuchName"));
        Assert.Equal("error", notFound.RootElement.GetProperty("status").GetString());
        Assert.Equal("name_not_found", notFound.RootElement.GetProperty("error").GetProperty("code").GetString());
        notFound.Dispose();
    }

    // ------------------------------------------------------------------
    // get_def_data：错误路径
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefData_Errors_NotFoundAndEmptyDefName()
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

        // 不传 defName → invalid_argument（查询模板请用 get_def_template）。
        var neither = JsonDocument.Parse(GetDefDataTool.GetDefData());
        Assert.Equal("invalid_argument", neither.RootElement.GetProperty("error").GetProperty("code").GetString());
        neither.Dispose();
    }

    // ------------------------------------------------------------------
    // get_def_patches
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefPatches_DefNameLevelFirst_MatchLevel_TypeLevelIncluded()
    {
        // 类型级补丁始终包含（includeTypeLevel 参数已移除，固定为 true）。
        var json = GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("MeleeWeapon_Knife", data.GetProperty("defName").GetString());
        Assert.Equal("ThingDef", data.GetProperty("type").GetString());
        Assert.Equal(2, data.GetProperty("total").GetInt32());
        Assert.Equal(1, data.GetProperty("defNameLevelCount").GetInt32());
        Assert.Equal(1, data.GetProperty("typeLevelCount").GetInt32());
        Assert.Equal(2, data.GetProperty("patches").GetArrayLength());

        // defName 级在前。
        var p0 = data.GetProperty("patches")[0];
        Assert.Equal("PatchOperationAdd", p0.GetProperty("operation").GetString());
        Assert.Equal("defName", p0.GetProperty("matchLevel").GetString());
        Assert.Single(p0.GetProperty("xpaths").EnumerateArray());
        Assert.Equal("Defs/ThingDef[defName=\"MeleeWeapon_Knife\"]/statBases", p0.GetProperty("xpaths")[0].GetString());
        Assert.Equal("ludeon.rimworld (Game)", p0.GetProperty("mod").GetString());
        Assert.EndsWith("CorePatch.xml", p0.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PatchOperationAdd", p0.GetProperty("xml").GetString()!);

        // type 级在后。
        Assert.Equal("type", data.GetProperty("patches")[1].GetProperty("matchLevel").GetString());
        Assert.Equal("PatchOperationReplace", data.GetProperty("patches")[1].GetProperty("operation").GetString());
    }

    [Fact]
    public void GetDefPatches_LimitClamp_And_EmptyDefName()
    {
        // limit=1 截断返回列表但 total 保持完整。
        var json = GetDefPatchesTool.GetDefPatches("MeleeWeapon_Knife", limit: 1);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.Single(data.GetProperty("patches").EnumerateArray());
        Assert.Equal(2, data.GetProperty("total").GetInt32());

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
        // 输出不回显输入参数（query/regex/type/mod 等），只含结果字段。
        Assert.Equal(4, data.GetProperty("count").GetInt32());
        Assert.Equal(4, data.GetProperty("totalMatches").GetInt32());
        // 分页剩余条数：全部返回时 remaining=0。
        Assert.Equal(0, data.GetProperty("remaining").GetInt32());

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
        Assert.Equal(1, data1.GetProperty("count").GetInt32());
        Assert.Equal("Recipe_Knife", data1.GetProperty("results")[0].GetProperty("defName").GetString());
        byType.Dispose();

        // mod 过滤：仅有效来源为 Core 的 def（ModA 覆盖的 MeleeWeapon_Knife 被排除）。
        var byMod = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", mod: "ludeon.rimworld"));
        var data2 = byMod.RootElement.GetProperty("data");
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

        // limit：0 = 全部，999 → 50（超出实际命中则返回全部）。
        var low = JsonDocument.Parse(SearchDefsTool.SearchDefs("knife", limit: 0));
        Assert.Equal(4, low.RootElement.GetProperty("data").GetProperty("count").GetInt32());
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
    // search_def_templates
    // ------------------------------------------------------------------

    [Fact]
    public void SearchDefTemplates_IdentifierScoring()
    {
        // "BaseMeleeWeapon"：模板 Name 精确 100 + 3 个子节点 ParentName 精确 100 → count=4（同分按标识符字典序）。
        var exact = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon"));
        using (exact)
        {
            Assert.Equal("ok", exact.RootElement.GetProperty("status").GetString());
            var data = exact.RootElement.GetProperty("data");
            Assert.Equal(4, data.GetProperty("count").GetInt32());
            Assert.Equal(4, data.GetProperty("totalMatches").GetInt32());
            var results = data.GetProperty("results").EnumerateArray().ToList();
            Assert.All(results, r => Assert.Equal(100, r.GetProperty("matchScore").GetInt32()));
            // 模板自身：Name-only，无 defName、无 parentName。
            Assert.Equal("BaseMeleeWeapon", results[0].GetProperty("name").GetString());
            Assert.False(results[0].TryGetProperty("defName", out _));
            Assert.False(results[0].TryGetProperty("parentName", out _));
            // 子节点：defName 命中，parentName 指明继承父模板。
            Assert.Equal("MeleeWeapon_Knife", results[1].GetProperty("defName").GetString());
            Assert.Equal("ludeon.rimworld", results[1].GetProperty("packageId").GetString());
            Assert.Equal("BaseMeleeWeapon", results[1].GetProperty("parentName").GetString());
            Assert.Equal("Author.ModA", results[2].GetProperty("packageId").GetString());
            Assert.Equal("MeleeWeapon_Sword", results[3].GetProperty("defName").GetString());
            Assert.Equal("BaseMeleeWeapon", results[3].GetProperty("parentName").GetString());
        }

        // "MeleeWeapon"：defName 前缀 80（MeleeWeapon_Knife 两个来源 + MeleeWeapon_Sword）> Name 包含 60（BaseMeleeWeapon）→ count=4。
        var contains = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("MeleeWeapon"));
        using (contains)
        {
            var data = contains.RootElement.GetProperty("data");
            Assert.Equal(4, data.GetProperty("count").GetInt32());
            var results = data.GetProperty("results").EnumerateArray().ToList();
            Assert.Equal("MeleeWeapon_Knife", results[0].GetProperty("defName").GetString());
            Assert.Equal(80, results[0].GetProperty("matchScore").GetInt32());
            Assert.Equal("ludeon.rimworld", results[0].GetProperty("packageId").GetString());
            Assert.Equal("Author.ModA", results[1].GetProperty("packageId").GetString());
            Assert.Equal("MeleeWeapon_Sword", results[2].GetProperty("defName").GetString());
            Assert.Equal(60, results[3].GetProperty("matchScore").GetInt32());
            Assert.Equal("BaseMeleeWeapon", results[3].GetProperty("name").GetString());
        }

        // "base"：Name 前缀 80（模板）+ ParentName 前缀 80（3 个子节点）→ count=4。
        var prefix = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("base"));
        using (prefix)
        {
            var data = prefix.RootElement.GetProperty("data");
            Assert.Equal(4, data.GetProperty("count").GetInt32());
            var results = data.GetProperty("results").EnumerateArray().ToList();
            Assert.All(results, r => Assert.Equal(80, r.GetProperty("matchScore").GetInt32()));
            Assert.Equal("BaseMeleeWeapon", results[0].GetProperty("name").GetString());
        }

        // "knife"：只按 defName/Name/ParentName 匹配——defName 精确 100（Knife）+ defName 包含 60（MeleeWeapon_Knife×2、Recipe_Knife）；
        // label 命中（Dagger 的 "Knife of the Dagger"、BaseMeleeWeapon 的 "base knife"）不再计入 → count=4。
        var byId = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("knife"));
        using (byId)
        {
            var data = byId.RootElement.GetProperty("data");
            Assert.Equal(4, data.GetProperty("count").GetInt32());
            var results = data.GetProperty("results").EnumerateArray().ToList();
            Assert.Equal("Knife", results[0].GetProperty("defName").GetString());
            Assert.Equal(100, results[0].GetProperty("matchScore").GetInt32());
            Assert.Equal("Combat Knife", results[0].GetProperty("label").GetString());
            Assert.All(results.Skip(1), r => Assert.Equal(60, r.GetProperty("matchScore").GetInt32()));
            Assert.Equal(new[] { "MeleeWeapon_Knife", "MeleeWeapon_Knife", "Recipe_Knife" },
                results.Skip(1).Select(r => r.GetProperty("defName").GetString()).ToArray());
            // 全部结果都是标识符命中，无 label-only 命中项。
            Assert.All(results, r => Assert.True(r.TryGetProperty("defName", out _)));
        }
    }

    [Fact]
    public void SearchDefTemplates_TypeModFilters_Regex_And_Limit()
    {
        // type 过滤：模板是 ThingDef，指定 RecipeDef → 空结果（不报错）。
        var byType = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon", type: "RecipeDef"));
        using (byType)
        {
            Assert.Equal("ok", byType.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, byType.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        }

        // mod 过滤：Core 下命中模板（Name）+ MeleeWeapon_Knife/Sword（ParentName）→ count=3；无效 mod → mod_not_found。
        var byMod = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon", mod: "ludeon.rimworld"));
        using (byMod)
        {
            Assert.Equal(3, byMod.RootElement.GetProperty("data").GetProperty("count").GetInt32());
            Assert.Equal("ludeon.rimworld", byMod.RootElement.GetProperty("data").GetProperty("results")[0].GetProperty("packageId").GetString());
        }

        var badMod = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon", mod: "NoSuchPack"));
        using (badMod)
        {
            Assert.Equal("mod_not_found", badMod.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // regex：^Base 命中模板 Name 与 3 个子节点 ParentName → count=4，各 50 分；无效正则 → invalid_regex。
        var regex = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("^Base", regex: true));
        using (regex)
        {
            var data = regex.RootElement.GetProperty("data");
            Assert.Equal(4, data.GetProperty("count").GetInt32());
            Assert.All(data.GetProperty("results").EnumerateArray(), r => Assert.Equal(50, r.GetProperty("matchScore").GetInt32()));
        }

        var badRegex = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("[", regex: true));
        using (badRegex)
        {
            Assert.Equal("invalid_regex", badRegex.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // limit：0 = 全部；超出命中数返回全部（此处均 count=4）。
        var low = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon", limit: 0));
        using (low)
        {
            Assert.Equal(4, low.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        }

        var high = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("BaseMeleeWeapon", limit: 999));
        using (high)
        {
            Assert.Equal(4, high.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        }
    }

    [Fact]
    public void SearchDefTemplates_XPathMode()
    {
        // @Name 谓词命中模板节点：matchedDefCount=0（无有效 Def）/count/totalMatches 均 1，无 matchScore 字段。
        var xpath = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]", xpath: true));
        using (xpath)
        {
            Assert.Equal("ok", xpath.RootElement.GetProperty("status").GetString());
            var data = xpath.RootElement.GetProperty("data");
            Assert.Equal(0, data.GetProperty("matchedDefCount").GetInt32());
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            Assert.Equal(1, data.GetProperty("totalMatches").GetInt32());
            var r0 = data.GetProperty("results")[0];
            Assert.Equal("BaseMeleeWeapon", r0.GetProperty("name").GetString());
            Assert.Equal("ThingDef", r0.GetProperty("type").GetString());
            Assert.Equal("base knife", r0.GetProperty("label").GetString());
            Assert.Equal("ludeon.rimworld", r0.GetProperty("packageId").GetString());
            Assert.False(r0.TryGetProperty("matchScore", out _), "xpath 模式结果不应含 matchScore 字段");
        }

        // 基于普通元素（label）的谓词同样可命中模板。
        var byLabel = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[label=\"base knife\"]", xpath: true));
        using (byLabel)
        {
            var data = byLabel.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            Assert.Equal("BaseMeleeWeapon", data.GetProperty("results")[0].GetProperty("name").GetString());
        }

        // defName 谓词命中具体 Def（继承前原始节点）：Knife 仅 Core 一个来源 → count=1，matchedDefCount=1，结果含 defName 且无 matchScore。
        var byDefName = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[defName=\"Knife\"]", xpath: true));
        using (byDefName)
        {
            var data = byDefName.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("matchedDefCount").GetInt32());
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            var r0 = data.GetProperty("results")[0];
            Assert.Equal("Knife", r0.GetProperty("defName").GetString());
            Assert.Equal("ThingDef", r0.GetProperty("type").GetString());
            Assert.Equal("Combat Knife", r0.GetProperty("label").GetString());
            Assert.False(r0.TryGetProperty("name", out _));
            Assert.False(r0.TryGetProperty("matchScore", out _));
        }

        // @ParentName 谓词命中继承该模板的子节点：3 个原始节点（MeleeWeapon_Knife Core/ModA + MeleeWeapon_Sword）。
        // matchedDefCount 为去重后的有效 Def 标识符数（MeleeWeapon_Knife 两个来源合一 → 2）。
        var byParent = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]", xpath: true));
        using (byParent)
        {
            var data = byParent.RootElement.GetProperty("data");
            Assert.Equal(2, data.GetProperty("matchedDefCount").GetInt32());
            Assert.Equal(3, data.GetProperty("count").GetInt32());
            var results = data.GetProperty("results").EnumerateArray().ToList();
            Assert.All(results, r => Assert.Equal("BaseMeleeWeapon", r.GetProperty("parentName").GetString()));
            Assert.Equal(new[] { "MeleeWeapon_Knife", "MeleeWeapon_Knife", "MeleeWeapon_Sword" },
                results.Select(r => r.GetProperty("defName").GetString()).ToArray());
        }
    }

    [Fact]
    public void SearchDefTemplates_Errors()
    {
        // 空 query → invalid_argument。
        var empty = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates(""));
        using (empty)
        {
            Assert.Equal("invalid_argument", empty.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // 无效 xpath → invalid_xpath。
        var badXpath = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[", xpath: true));
        using (badXpath)
        {
            Assert.Equal("invalid_xpath", badXpath.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // xpath 模式带未知 mod → mod_not_found。
        var badMod = JsonDocument.Parse(SearchDefTemplatesTool.SearchDefTemplates("Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]", xpath: true, mod: "NoSuchPack"));
        using (badMod)
        {
            Assert.Equal("mod_not_found", badMod.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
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
        Assert.Equal(4, data.GetProperty("count").GetInt32());
        Assert.Equal(4, data.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "Dagger", "Knife", "MeleeWeapon_Knife", "MeleeWeapon_Sword" },
            data.GetProperty("defNames").EnumerateArray().Select(e => e.GetString()).ToArray());

        // mod 过滤：仅有效来源为 Core 的 def。
        var coreOnly = JsonDocument.Parse(ListDefsByTypeTool.ListDefsByType("ThingDef", mod: "ludeon.rimworld"));
        var data2 = coreOnly.RootElement.GetProperty("data");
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

    // ------------------------------------------------------------------
    // list_def_types
    // ------------------------------------------------------------------

    [Fact]
    public void ListDefTypes_List_ModFilter_Paging()
    {
        var json = ListDefTypesTool.ListDefTypes();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.Equal(2, data.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "RecipeDef", "ThingDef" },
            data.GetProperty("types").EnumerateArray().Select(e => e.GetString()).ToArray());

        // mod 过滤：仅保留存在该来源有效 Def 的类型。
        var coreOnly = JsonDocument.Parse(ListDefTypesTool.ListDefTypes(mod: "ludeon.rimworld"));
        Assert.Equal(2, coreOnly.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        coreOnly.Dispose();

        // ModA 仅提供 MeleeWeapon_Knife（覆盖 Core）→ 只有 ThingDef。
        var modAOnly = JsonDocument.Parse(ListDefTypesTool.ListDefTypes(mod: "Author.ModA"));
        var data2 = modAOnly.RootElement.GetProperty("data");
        Assert.Equal(1, data2.GetProperty("count").GetInt32());
        Assert.Equal(new[] { "ThingDef" },
            data2.GetProperty("types").EnumerateArray().Select(e => e.GetString()).ToArray());
        modAOnly.Dispose();

        // 分页：limit=1, offset=1。
        var page = JsonDocument.Parse(ListDefTypesTool.ListDefTypes(limit: 1, offset: 1));
        var data3 = page.RootElement.GetProperty("data");
        Assert.Equal(1, data3.GetProperty("count").GetInt32());
        Assert.Equal(2, data3.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "ThingDef" },
            data3.GetProperty("types").EnumerateArray().Select(e => e.GetString()).ToArray());
        page.Dispose();
    }

    [Fact]
    public void ListDefTypes_Errors()
    {
        // mod 无效 → mod_not_found。
        var badMod = JsonDocument.Parse(ListDefTypesTool.ListDefTypes(mod: "nope"));
        Assert.Equal("mod_not_found", badMod.RootElement.GetProperty("error").GetProperty("code").GetString());
        badMod.Dispose();

        // offset < 0 → invalid_argument。
        var badOffset = JsonDocument.Parse(ListDefTypesTool.ListDefTypes(offset: -1));
        Assert.Equal("invalid_argument", badOffset.RootElement.GetProperty("error").GetProperty("code").GetString());
        badOffset.Dispose();
    }
}
