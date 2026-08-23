using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>
/// 本地化测试：语言发现（游戏优先顺序/legacy 目录名）、Keyed/DefInjected 覆盖（mod 加载顺序）、
/// 激活/默认语言与回退链、search_defs 翻译搜索（label/description、description 低于 label）、
/// get_def_data 注入、find_translation/list_languages 工具、缓存 round-trip 与语言文件增量。
/// </summary>
public abstract class LocalizationTestBase : IDisposable
{
    protected readonly TempFolder _temp = new();
    protected readonly ServiceProvider _provider;
    protected string GameDir { get; }
    protected string ModADir { get; }

    protected LocalizationTestBase(string? prefsLanguage = null, bool plainChineseFirst = false)
    {
        GameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(GameDir, "Version.txt", "1.5.4104");

        var coreDir = Path.Combine(GameDir, "Data", "Core");
        Directory.CreateDirectory(Path.Combine(coreDir, "About"));
        File.WriteAllText(Path.Combine(coreDir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Core</name><packageId>ludeon.rimworld</packageId></ModMetaData>""");
        _temp.CreateFileIn(coreDir, "Defs/Weapons.xml",
            """
            <Defs>
              <ThingDef><defName>Knife</defName><label>Combat Knife</label></ThingDef>
              <ThingDef><defName>MeleeWeapon_Knife</defName><label>core knife</label><description>a sharp blade</description></ThingDef>
              <ThingDef><defName>SharpThing</defName><label>sharp thing</label></ThingDef>
            </Defs>
            """);
        WriteLanguageInfo(coreDir, "English", "English");
        _temp.CreateFileIn(coreDir, "Languages/English/Keyed/UI.xml",
            "<LanguageData><Greeting>Hello</Greeting></LanguageData>");
        _temp.CreateFileIn(coreDir, "Languages/English/DefInjected/ThingDef/MeleeWeapon_Knife.xml",
            "<LanguageData><MeleeWeapon_Knife.label>Knife (EN)</MeleeWeapon_Knife.label></LanguageData>");
        // 中文目录名：plainChineseFirst 时 Core 用简体名、ModA 用带括号名；否则反之（两种发现顺序都并入同一语言）。
        var coreZhDir = plainChineseFirst ? "ChineseSimplified" : "ChineseSimplified (简体中文)";
        var modAZhDir = plainChineseFirst ? "ChineseSimplified (简体中文)" : "ChineseSimplified";
        _temp.CreateFileIn(coreDir, $"Languages/{coreZhDir}/Keyed/Legacy.xml",
            "<LanguageData><LegacyKey>遗留</LegacyKey></LanguageData>");

        ModADir = Path.Combine(GameDir, "Mods", "ModA");
        Directory.CreateDirectory(Path.Combine(ModADir, "About"));
        File.WriteAllText(Path.Combine(ModADir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Mod A</name><packageId>Author.ModA</packageId></ModMetaData>""");
        _temp.CreateFileIn(ModADir, "Defs/Override.xml",
            """<Defs><ThingDef><defName>MeleeWeapon_Knife</defName><label>mod knife</label><description>a mod sharp knife</description></ThingDef></Defs>""");
        _temp.CreateFileIn(ModADir, "Languages/English/Keyed/UI.xml",
            "<LanguageData><Greeting>Hello from ModA</Greeting></LanguageData>");
        _temp.CreateFileIn(ModADir, $"Languages/{modAZhDir}/Keyed/ChineseSimplified.xml",
            "<LanguageData><Greeting>你好</Greeting></LanguageData>");
        _temp.CreateFileIn(ModADir, $"Languages/{modAZhDir}/DefInjected/ThingDef/MeleeWeapon_Knife.xml",
            "<LanguageData><MeleeWeapon_Knife.label>小刀</MeleeWeapon_Knife.label><MeleeWeapon_Knife.description>锋利的刀</MeleeWeapon_Knife.description></LanguageData>");

        _temp.CreateFileIn(GameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.ModA</li>
              </activeMods>
            </ModsConfigData>
            """);

        var userDataDir = _temp.CreateDir("user-data");
        if (prefsLanguage != null)
        {
            Directory.CreateDirectory(Path.Combine(userDataDir, "Config"));
            File.WriteAllText(Path.Combine(userDataDir, "Config", "Prefs.xml"),
                $"""<?xml version="1.0" encoding="utf-8"?><PreferencesData><langFolderName>{prefsLanguage}</langFolderName></PreferencesData>""");
        }

        var options = new RimworldLocatorOptions
        {
            GameDir = GameDir,
            UserDataDirOverride = userDataDir,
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

    protected DefCatalogService Catalog => _provider.GetRequiredService<DefCatalogService>();

    protected static void WriteLanguageInfo(string packRoot, string folderName, string friendlyNameEnglish)
    {
        var dir = Path.Combine(packRoot, "Languages", folderName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "LanguageInfo.xml"),
            $"""<?xml version="1.0" encoding="utf-8"?><LanguageInfo><friendlyNameNative>{friendlyNameEnglish}</friendlyNameNative><friendlyNameEnglish>{friendlyNameEnglish}</friendlyNameEnglish></LanguageInfo>""");
    }

    public void Dispose()
    {
        ServiceLocator.SetTestProvider(null);
        SqliteConnection.ClearAllPools();
        _provider.Dispose();
        _temp.Dispose();
    }
}

public class LocalizationTests : LocalizationTestBase
{
    public LocalizationTests() : base(null) { }

    // ------------------------------------------------------------------
    // 语言发现与合并（Task 1）
    // ------------------------------------------------------------------

    [Fact]
    public void LanguageDiscovery_LegacyFolderName_MergesIntoOneLanguage()
    {
        var langs = Catalog.GetLanguages(null);
        // Core 的 "ChineseSimplified (简体中文)" 与 ModA 的 "ChineseSimplified" 合并为同一语言（folderName 取首次发现目录名）。
        Assert.Equal(2, langs.Count);
        var zh = langs.Single(l => l.FriendlyNameEnglish == "ChineseSimplified");
        Assert.Equal("ChineseSimplified (简体中文)", zh.FolderName);
        Assert.Equal(2, zh.Dirs.Count);
        // English 元数据来自首个命中目录的 LanguageInfo.xml。
        Assert.Equal("English", langs.Single(l => l.FolderName == "English").FriendlyNameEnglish);
    }

    [Fact]
    public void MultiLoadFolder_SameLanguageAcrossFolders_AllTranslationsIndexed()
    {
        // 回归：mod 经 LoadFolders.xml 定义多个加载目录（"/"、"1.5"、"1.5/Ideology"），各目录都带
        // ChineseSimplified 语言目录。此前按目录名去重只登记首个（1.5/Ideology），主目录（1.5）的翻译
        // 文件因反推不出语言目录被静默丢弃；修复后按路径登记全部语言目录，两个目录的翻译都应生效。
        var modB = _temp.CreateDir("game", "Mods", "ModB");
        _temp.CreateFileIn(modB, "About/About.xml",
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Mod B</name><packageId>Author.ModB</packageId></ModMetaData>""");
        _temp.CreateFileIn(modB, "LoadFolders.xml",
            """
            <loadFolders>
              <v1.5>
                <li>/</li>
                <li>1.5</li>
                <li IfModActive="ludeon.rimworld">1.5/Ideology</li>
              </v1.5>
            </loadFolders>
            """);
        // 主加载目录（"1.5"，加载顺序靠后）的翻译——修复前被丢弃。
        _temp.CreateFileIn(modB, "1.5/Languages/ChineseSimplified/DefInjected/ThingDef/MainThing.xml",
            "<LanguageData><MainThing.label>主目录机械冲压机</MainThing.label></LanguageData>");
        // 副加载目录（"1.5/Ideology"，加载顺序靠前）的翻译——修复前唯一登记，仍应生效。
        _temp.CreateFileIn(modB, "1.5/Ideology/Languages/ChineseSimplified/DefInjected/StyleCategoryDef/SubStyle.xml",
            "<LanguageData><SubStyle.label>副目录样式</SubStyle.label></LanguageData>");

        _temp.CreateFileIn(GameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.ModA</li>
                <li>Author.ModB</li>
              </activeMods>
            </ModsConfigData>
            """);

        var zh = Catalog.ResolveLanguage(null, "ChineseSimplified")!;
        Assert.Equal("ChineseSimplified (简体中文)", zh.FolderName);

        // 主加载目录的翻译必须被索引（ThingDef）。
        var (main, _) = Catalog.SearchDefInjected("MainThing", false, null, zh, 10);
        var mainEntry = main.FirstOrDefault(m => m.Entry.DefName == "MainThing");
        Assert.NotNull(mainEntry);
        Assert.Equal("ThingDef", mainEntry.Entry.DefType);
        Assert.Equal("主目录机械冲压机", mainEntry.Entry.Value);

        // 副加载目录的翻译仍生效（StyleCategoryDef）。
        var (sub, _) = Catalog.SearchDefInjected("SubStyle", false, null, zh, 10);
        var subEntry = sub.FirstOrDefault(m => m.Entry.DefName == "SubStyle");
        Assert.NotNull(subEntry);
        Assert.Equal("StyleCategoryDef", subEntry.Entry.DefType);
        Assert.Equal("副目录样式", subEntry.Entry.Value);
    }

    [Fact]
    public void KeyedOverride_FollowsModLoadOrder()
    {
        var english = Catalog.ResolveLanguage(null, "English")!;
        var (items, total) = Catalog.SearchKeyed("Greeting", null, english, 5);
        Assert.Equal(1, total);
        // ModA 后加载 → 覆盖 Core 的 Greeting。
        Assert.Equal("Hello from ModA", items[0].Entry.Value);
        Assert.Equal("Author.ModA", items[0].Entry.Pack.PackageId);
        Assert.EndsWith("Languages/English/Keyed/UI.xml", items[0].Entry.File, StringComparison.OrdinalIgnoreCase);
        Assert.True(items[0].Entry.Line > 0);

        // ChineseSimplified 的 Greeting 来自 ModA。
        var zh = Catalog.ResolveLanguage(null, "ChineseSimplified")!;
        var (zhItems, _) = Catalog.SearchKeyed("Greeting", null, zh, 5);
        Assert.Equal("你好", zhItems[0].Entry.Value);
    }

    // ------------------------------------------------------------------
    // search_defs：翻译后 label / description（Task 3）
    // ------------------------------------------------------------------

    [Fact]
    public void SearchDefs_TranslatedLabel_ByLanguage()
    {
        // 中文注入 label → 命中 MeleeWeapon_Knife。
        var zh = Catalog.SearchDefs("小刀", language: "ChineseSimplified");
        Assert.Equal(1, zh.Total);
        Assert.Equal("MeleeWeapon_Knife", zh.Items[0].Def.DefName);
        Assert.Equal("小刀", Catalog.GetTranslatedLabelAndDescription(zh.Items[0].Def, null, "ChineseSimplified").Label);

        // 默认语言 English 的注入（Core English DefInjected）→ 命中。
        var en = Catalog.SearchDefs("Knife (EN)", language: "English");
        Assert.Equal(1, en.Total);
        Assert.Equal("MeleeWeapon_Knife", en.Items[0].Def.DefName);
    }

    [Fact]
    public void SearchDefs_TranslatedDescription()
    {
        var r = Catalog.SearchDefs("锋利的刀", language: "ChineseSimplified");
        Assert.Equal(1, r.Total);
        Assert.Equal("MeleeWeapon_Knife", r.Items[0].Def.DefName);
        Assert.Equal("锋利的刀", Catalog.GetTranslatedLabelAndDescription(r.Items[0].Def, null, "ChineseSimplified").Description);
    }

    [Fact]
    public void SearchDefs_DescriptionScoredBelowLabel()
    {
        // "sharp"：SharpThing defName 前缀（80）> SharpThing label（30）> MeleeWeapon_Knife description（15）。
        var r = Catalog.SearchDefs("sharp", language: "English");
        Assert.Equal(new[] { "SharpThing", "MeleeWeapon_Knife" }, r.Items.Select(m => m.Def.DefName).ToArray());
        Assert.Equal(80, r.Items[0].Score);
        Assert.Equal(15, r.Items[1].Score);
    }

    [Fact]
    public void SearchDefs_InvalidLanguage_ReturnsLanguageNotFound()
    {
        var json = SearchDefsTool.SearchDefs("knife", language: "NoSuchLang");
        using var doc = ToolDoc.Parse(json);
        // status 字段已移除：失败时正文 = { code, message, details, hints, durationMs }。
        Assert.Equal("language_not_found", doc.RootElement.GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // get_def_data：注入翻译（Task 3）
    // ------------------------------------------------------------------

    [Fact]
    public void GetDefData_InjectTranslation_ChineseLabelAndDescription()
    {
        var json = GetDefDataTool.GetDefData(defName: "MeleeWeapon_Knife", injectTranslation: true, language: "ChineseSimplified");
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        var xml = data.GetProperty("xml").GetString()!;
        Assert.Contains("<label>小刀</label>", xml);
        Assert.Contains("<description>锋利的刀</description>", xml);
        Assert.Equal("ChineseSimplified", data.GetProperty("translationLanguage").GetString());
    }

    [Fact]
    public void GetDefData_DefaultNoInjection_OmitsTranslationLanguage()
    {
        var json = GetDefDataTool.GetDefData(defName: "MeleeWeapon_Knife");
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        Assert.Contains("<label>mod knife</label>", data.GetProperty("xml").GetString()!);
        Assert.False(data.TryGetProperty("translationLanguage", out _));
    }

    // ------------------------------------------------------------------
    // find_translation（Task 4）
    // ------------------------------------------------------------------

    [Fact]
    public void FindTranslation_Keyed_KeyExact_ValueContains()
    {
        // 中文：key 精确命中 Greeting（默认 Keyed，defInjected=false）。
        var zh = FindTranslationTool.FindTranslation("Greeting", language: "ChineseSimplified");
        using var doc1 = ToolDoc.Parse(zh);
        var m0 = doc1.RootElement.GetProperty("matches")[0];
        Assert.Equal("keyed", m0.GetProperty("kind").GetString());
        Assert.Equal("Greeting", m0.GetProperty("key").GetString());
        Assert.Equal("你好", m0.GetProperty("value").GetString());
        Assert.Equal("ChineseSimplified", m0.GetProperty("language").GetString());
        Assert.Equal(100, m0.GetProperty("matchScore").GetInt32());
        Assert.Equal("Author.ModA (Local)", m0.GetProperty("mod").GetString());
        Assert.EndsWith("ChineseSimplified.xml", m0.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        doc1.Dispose();

        // 中文：value 包含命中。
        var zh2 = ToolDoc.Parse(FindTranslationTool.FindTranslation("你好", language: "ChineseSimplified"));
        Assert.Equal(40, zh2.RootElement.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        zh2.Dispose();

        // 默认激活语言（无 prefs → English）：key 包含命中 Greeting（"eet"）。
        var en = ToolDoc.Parse(FindTranslationTool.FindTranslation("eet"));
        var data2 = en.RootElement;
        Assert.Equal("Hello from ModA", data2.GetProperty("matches")[0].GetProperty("value").GetString());
        Assert.Equal(60, data2.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        en.Dispose();

        // value 包含命中（"Hello" 不在 key 中，仅在 value 中）。
        var en2 = ToolDoc.Parse(FindTranslationTool.FindTranslation("Hello"));
        Assert.Equal(40, en2.RootElement.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        en2.Dispose();
    }

    [Fact]
    public void FindTranslation_Keyed_Regex()
    {
        // regex：key 正则 ^Greeting$ 精确命中（50 分）。
        var en = ToolDoc.Parse(FindTranslationTool.FindTranslation("^Greeting$", regex: true, language: "English"));
        var data = en.RootElement;
        Assert.Equal("keyed", data.GetProperty("kind").GetString());
        Assert.Equal(1, data.GetProperty("totalMatches").GetInt32());
        Assert.Equal(50, data.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        en.Dispose();

        // 无效正则 → invalid_regex。
        var bad = ToolDoc.Parse(FindTranslationTool.FindTranslation("[", regex: true, language: "English"));
        Assert.Equal("invalid_regex", bad.RootElement.GetProperty("code").GetString());
        bad.Dispose();
    }

    [Fact]
    public void FindTranslation_DefInjected_DefNameAndField()
    {
        // defName 精确命中（100 分）→ English 注入 label。
        var en = ToolDoc.Parse(FindTranslationTool.FindTranslation("MeleeWeapon_Knife", defInjected: true, language: "English"));
        var data = en.RootElement;
        Assert.Equal("defInjected", data.GetProperty("kind").GetString());
        var m0 = data.GetProperty("matches")[0];
        Assert.Equal("MeleeWeapon_Knife", m0.GetProperty("defName").GetString());
        Assert.Equal("ThingDef", m0.GetProperty("defType").GetString());
        Assert.Equal("label", m0.GetProperty("field").GetString());
        Assert.Equal("Knife (EN)", m0.GetProperty("value").GetString());
        Assert.Equal(100, m0.GetProperty("matchScore").GetInt32());
        Assert.EndsWith($"DefInjected{System.IO.Path.DirectorySeparatorChar}ThingDef{System.IO.Path.DirectorySeparatorChar}MeleeWeapon_Knife.xml", m0.GetProperty("filePath").GetString()!, StringComparison.OrdinalIgnoreCase);
        en.Dispose();

        // 中文：value 包含命中（25 分）。
        var zh = ToolDoc.Parse(FindTranslationTool.FindTranslation("锋利的", defInjected: true, language: "ChineseSimplified"));
        var zhData = zh.RootElement;
        Assert.Equal("锋利的刀", zhData.GetProperty("matches")[0].GetProperty("value").GetString());
        Assert.Equal(25, zhData.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        zh.Dispose();
    }

    [Fact]
    public void FindTranslation_DefInjected_Regex()
    {
        // regex：defName 正则 ^Melee 命中（50 分）。
        var en = ToolDoc.Parse(FindTranslationTool.FindTranslation("^Melee", defInjected: true, regex: true, language: "English"));
        var data = en.RootElement;
        Assert.Equal(1, data.GetProperty("totalMatches").GetInt32());
        Assert.Equal(50, data.GetProperty("matches")[0].GetProperty("matchScore").GetInt32());
        en.Dispose();
    }

    [Fact]
    public void FindTranslation_InvalidLanguage_Error()
    {
        var json = FindTranslationTool.FindTranslation("x", language: "NoSuchLang");
        using var doc = ToolDoc.Parse(json);
        Assert.Equal("language_not_found", doc.RootElement.GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // list_languages（Task 4）
    // ------------------------------------------------------------------

    [Fact]
    public void ListLanguages_ReturnsFriendlyNames_ActiveIsDefaultEnglish()
    {
        var json = ListLanguagesTool.ListLanguages();
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        Assert.Equal(new[] { "ChineseSimplified", "English" },
            data.GetProperty("languages").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.Equal("English", data.GetProperty("activeLanguage").GetString());
    }

    [Fact]
    public void ListLanguages_ModFilter_FiltersBySource_InvalidModErrors()
    {
        // 追加仅含 English 的 ModB 并加入激活列表（ModA/Core 已含 English + ChineseSimplified）。
        var modBDir = Path.Combine(GameDir, "Mods", "ModB");
        Directory.CreateDirectory(Path.Combine(modBDir, "About"));
        File.WriteAllText(Path.Combine(modBDir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Mod B</name><packageId>Author.ModB</packageId></ModMetaData>""");
        _temp.CreateFileIn(modBDir, "Languages/English/Keyed/UI.xml",
            "<LanguageData><Greeting>Hello from B</Greeting></LanguageData>");
        _temp.CreateFileIn(GameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.ModA</li>
                <li>Author.ModB</li>
              </activeMods>
            </ModsConfigData>
            """);

        // 服务层：无过滤 → 2 语言；过滤 ModB → 仅 English；过滤 Core → 两者皆有。
        Assert.Equal(2, Catalog.GetLanguages(null).Count);
        Assert.Equal(new[] { "English" },
            Catalog.GetLanguages(null, "Author.ModB").Select(l => l.FriendlyNameEnglish).ToArray());
        Assert.Equal(new[] { "ChineseSimplified", "English" },
            Catalog.GetLanguages(null, "ludeon.rimworld").Select(l => l.FriendlyNameEnglish).ToArray());

        // 工具层：mod 过滤 + 激活语言不变。
        var json = ListLanguagesTool.ListLanguages(mod: "Author.ModB");
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        Assert.Equal(new[] { "English" },
            data.GetProperty("languages").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(1, data.GetProperty("count").GetInt32());
        Assert.Equal("English", data.GetProperty("activeLanguage").GetString());

        // mod 无效 → mod_not_found。
        var bad = ListLanguagesTool.ListLanguages(mod: "NoSuchPack");
        using var badDoc = ToolDoc.Parse(bad);
        Assert.Equal("mod_not_found", badDoc.RootElement.GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // 缓存 round-trip 与语言文件增量（Task 2）
    // ------------------------------------------------------------------

    [Fact]
    public void Initialize_CacheHit_ThenKeyedChange_Incremental()
    {
        var s1 = Catalog.Initialize();
        Assert.Equal("full", s1.UpdateMode);
        Assert.Equal(2, s1.LanguageCount);
        // 惰性加载：无 prefs 时仅默认语言 English 预载入内存索引；中文按需加载（KeyedCount 只统计已加载语言）。
        Assert.Equal(1, s1.KeyedCount);

        // 惰性加载验证：中文未预载，首次查询按需合并（同进程内用保留贡献，零 I/O）。
        var zh0 = Catalog.ResolveLanguage(null, "ChineseSimplified")!;
        var (zh0Items, _) = Catalog.SearchKeyed("Greeting", null, zh0, 5);
        Assert.Single(zh0Items);
        Assert.Equal("你好", zh0Items[0].Entry.Value);

        var s2 = Catalog.Initialize();
        Assert.Equal("cache-hit", s2.UpdateMode);

        // 修改 ModA 中文 Keyed 文件（长度变化 → 指纹变化）。
        var zhFile = Path.Combine(ModADir, "Languages", "ChineseSimplified", "Keyed", "ChineseSimplified.xml");
        File.WriteAllText(zhFile, "<LanguageData><Greeting>你好呀</Greeting></LanguageData>");

        var s3 = Catalog.Initialize();
        Assert.Equal("incremental", s3.UpdateMode);
        Assert.Contains(s3.ChangedFiles!, f => f.Contains("ChineseSimplified.xml"));

        var zh = Catalog.ResolveLanguage(null, "ChineseSimplified")!;
        var (items, _) = Catalog.SearchKeyed("Greeting", null, zh, 5);
        Assert.Single(items);
        Assert.Equal("你好呀", items[0].Entry.Value);
        // 同语言旧值（你好）被覆盖后不再单独生效（子串仍会匹配到新值）。
        var (sub, _) = Catalog.SearchKeyed("你好", null, zh, 5);
        Assert.Single(sub);
        Assert.Equal("你好呀", sub[0].Entry.Value);
    }

    /// <summary>
    /// 回归（问题1）：惰性语言重解析必须使用目标库自身文件集（随 includeInactive 隔离），
    /// 而非共享的最近一次 Discover——否则先构建仅激活、再查询含未激活库的惰性语言，
    /// 会漏掉（或反向泄漏）未激活 mod 的翻译。
    /// </summary>
    [Fact]
    public void LazyLoad_IncludeInactive_ReparseUsesOwnDbFileSet()
    {
        // ModB 未激活（不在 ModsConfig activeMods 中），仅 includeInactive=true 的库含其语言文件。
        var modBDir = Path.Combine(GameDir, "Mods", "ModB");
        Directory.CreateDirectory(Path.Combine(modBDir, "About"));
        File.WriteAllText(Path.Combine(modBDir, "About", "About.xml"),
            """<?xml version="1.0" encoding="utf-8"?><ModMetaData><name>Mod B</name><packageId>Author.ModB</packageId></ModMetaData>""");
        Directory.CreateDirectory(Path.Combine(modBDir, "Languages", "ChineseSimplified", "Keyed"));
        File.WriteAllText(Path.Combine(modBDir, "Languages", "ChineseSimplified", "Keyed", "ModB.xml"),
            "<LanguageData><Greeting>你好来自ModB</Greeting><ModBKey>未激活专属</ModBKey></LanguageData>");

        // 先构建 includeInactive=true（库键 version#inactive，含 ModB），再构建仅激活——
        // 旧实现下共享 _lastDiscovery 会停留在仅激活文件集，导致含未激活库的惰性重解析漏掉 ModB。
        Catalog.Initialize(includeInactive: true);
        Catalog.Initialize(includeInactive: false);

        // 中文为惰性语言（无 prefs 时仅默认 English eager）：含未激活库重解析应含 ModB 条目。
        var zhInactive = Catalog.ResolveLanguage(null, "ChineseSimplified", includeInactive: true)!;
        var (inactiveItems, _) = Catalog.SearchKeyed("ModBKey", null, zhInactive, 5, includeInactive: true);
        Assert.Contains(inactiveItems, i => i.Entry.Key == "ModBKey" && i.Entry.Value == "未激活专属");

        // 仅激活库重解析不应含未激活 mod 的翻译（隔离语义）。
        var zhActive = Catalog.ResolveLanguage(null, "ChineseSimplified", includeInactive: false)!;
        var (activeItems, _) = Catalog.SearchKeyed("ModBKey", null, zhActive, 5, includeInactive: false);
        Assert.DoesNotContain(activeItems, i => i.Entry.Key == "ModBKey");
        // 激活 mod 的中文翻译仍在（ModA 覆盖 Greeting）。
        var (greeting, _) = Catalog.SearchKeyed("Greeting", null, zhActive, 5, includeInactive: false);
        Assert.Equal("你好", greeting[0].Entry.Value);
    }
}

public class LocalizationActiveLanguageTests : LocalizationTestBase
{
    public LocalizationActiveLanguageTests() : base("ChineseSimplified (简体中文)") { }

    [Fact]
    public void ActiveLanguage_FromPrefs_Chinese()
    {
        var (active, source) = Catalog.GetActiveLanguage(null);
        Assert.Equal("prefs", source);
        Assert.Equal("ChineseSimplified", active!.FriendlyNameEnglish);

        var json = ListLanguagesTool.ListLanguages();
        using var doc = ToolDoc.Parse(json);
        Assert.Equal("ChineseSimplified", doc.RootElement.GetProperty("activeLanguage").GetString());
    }

    [Fact]
    public void SearchDefs_DefaultLanguage_IsActive()
    {
        // 未传 language → 激活语言（中文）。
        var r = Catalog.SearchDefs("小刀");
        Assert.Equal(1, r.Total);
        Assert.Equal("MeleeWeapon_Knife", r.Items[0].Def.DefName);

        // 显式 language=english（大小写不敏感）→ English 注入。
        var en = Catalog.SearchDefs("Knife (EN)", language: "english");
        Assert.Equal(1, en.Total);
    }

    [Fact]
    public void GetDefData_InjectTranslation_DefaultLanguage_IsActive()
    {
        var json = GetDefDataTool.GetDefData(defName: "MeleeWeapon_Knife", injectTranslation: true);
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        Assert.Contains("<label>小刀</label>", data.GetProperty("xml").GetString()!);
        Assert.Equal("ChineseSimplified", data.GetProperty("translationLanguage").GetString());
    }
}

/// <summary>简体名目录先被发现（与带括号目录相反的顺序），仍应并入同一语言；prefs 存带括号名也应命中。</summary>
public class LocalizationPlainFirstMergeTests : LocalizationTestBase
{
    // prefs 存带括号名（"ChineseSimplified (简体中文)"），而合并后 canonical folderName 为简体名 → 经目录名解析命中。
    public LocalizationPlainFirstMergeTests() : base("ChineseSimplified (简体中文)", plainChineseFirst: true) { }

    [Fact]
    public void PlainNameFirst_LegacyDirMerges_IntoOneLanguage()
    {
        var langs = Catalog.GetLanguages(null);
        Assert.Equal(2, langs.Count);
        var zh = langs.Single(l => l.FriendlyNameEnglish == "ChineseSimplified");
        Assert.Equal("ChineseSimplified", zh.FolderName);
        Assert.Equal(2, zh.Dirs.Count);

        // 中文 Keyed/DefInjected 仍可查询。
        var (items, _) = Catalog.SearchKeyed("Greeting", null, zh, 5);
        Assert.Equal("你好", items[0].Entry.Value);
        var r = Catalog.SearchDefs("小刀", language: "ChineseSimplified");
        Assert.Equal("MeleeWeapon_Knife", r.Items[0].Def.DefName);

        // 激活语言解析：prefs 的带括号名（目录名）应命中合并后的语言。
        var (active, source) = Catalog.GetActiveLanguage(null);
        Assert.Equal("prefs", source);
        Assert.Equal("ChineseSimplified", active!.FriendlyNameEnglish);

        // list_languages 不出现同名条目，激活语言为 ChineseSimplified。
        var json = ListLanguagesTool.ListLanguages();
        using var doc = ToolDoc.Parse(json);
        var data = doc.RootElement;
        Assert.Equal(new[] { "ChineseSimplified", "English" },
            data.GetProperty("languages").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(2, data.GetProperty("count").GetInt32());
        Assert.Equal("ChineseSimplified", data.GetProperty("activeLanguage").GetString());
    }
}
