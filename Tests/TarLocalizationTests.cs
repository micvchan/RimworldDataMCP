using System.Formats.Tar;
using System.Text.Json;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>
/// tar 语言包（RimWorld 1.5+ 官方语言格式：Languages/&lt;语言名&gt;.tar）适配测试：
/// 语言发现（friendlyNameEnglish 来自归档内 LanguageInfo.xml）、Keyed/DefInjected 解析（行号/虚拟路径）、
/// ResolveLanguage 三种标识匹配、find_translation 工具链路、缓存 round-trip 与 tar 变化增量。
/// </summary>
public class TarLocalizationTests : LocalizationTestBase
{
    private const string TarFolderName = "TarLingo (рус)";

    private readonly string _tarPath;

    public TarLocalizationTests() : base(null)
    {
        _tarPath = Path.Combine(GameDir, "Data", "Core", "Languages", $"{TarFolderName}.tar");
        WriteTarLanguage(_tarPath);
    }

    /// <summary>用 TarFile.CreateFromDirectory 生成真实 ustar tar（目录内容与官方语言包同构：条目位于归档根）。</summary>
    private void WriteTarLanguage(string tarPath, string greeting = "Привет")
    {
        var sourceDir = Path.Combine(_temp.Path, "tar-src", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "Keyed"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "DefInjected", "ThingDef"));
        File.WriteAllText(Path.Combine(sourceDir, "LanguageInfo.xml"),
            """<?xml version="1.0" encoding="utf-8"?><LanguageInfo><friendlyNameEnglish>TarLingo Full Name</friendlyNameEnglish></LanguageInfo>""");
        File.WriteAllText(Path.Combine(sourceDir, "Keyed", "UI.xml"),
            $"<LanguageData><Greeting>{greeting}</Greeting></LanguageData>");
        File.WriteAllText(Path.Combine(sourceDir, "DefInjected", "ThingDef", "MeleeWeapon_Knife.xml"),
            "<LanguageData><MeleeWeapon_Knife.label>Нож</MeleeWeapon_Knife.label></LanguageData>");
        // CreateFromDirectory 要求目标不存在（FileMode.CreateNew）；重写前先删除旧 tar。
        if (File.Exists(tarPath)) File.Delete(tarPath);
        TarFile.CreateFromDirectory(sourceDir, tarPath, includeBaseDirectory: false);
        Directory.Delete(sourceDir, recursive: true);
    }

    [Fact]
    public void TarLanguage_DiscoveredWithTarPath()
    {
        var langs = Catalog.GetLanguages(null);
        var lang = langs.Single(l => l.FriendlyNameEnglish == "TarLingo Full Name");
        Assert.Equal(TarFolderName, lang.FolderName);
        var dir = Assert.Single(lang.Dirs);
        Assert.Equal(Path.GetFullPath(_tarPath), dir.TarPath);
        Assert.Equal(Path.GetFullPath(_tarPath), dir.Path);
    }

    [Fact]
    public void TarLanguage_KeyedAndDefInjected_SearchableWithVirtualPaths()
    {
        var lang = Catalog.ResolveLanguage(null, "TarLingo Full Name")!;

        var (keyed, totalKeyed) = Catalog.SearchKeyed("Greeting", null, lang, 5);
        Assert.Equal(1, totalKeyed);
        Assert.Equal("Привет", keyed[0].Entry.Value);
        Assert.Equal($"Languages/{TarFolderName}/Keyed/UI.xml", keyed[0].Entry.File);
        Assert.Contains(".tar!/", keyed[0].Entry.FilePath, StringComparison.Ordinal);
        Assert.True(keyed[0].Entry.Line > 0);

        var (inj, totalInj) = Catalog.SearchDefInjected("MeleeWeapon_Knife", false, null, lang, 5);
        Assert.Equal(1, totalInj);
        Assert.Equal("label", inj[0].Entry.Field);
        Assert.Equal("Нож", inj[0].Entry.Value);
        Assert.Contains(".tar!/", inj[0].Entry.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveLanguage_MatchesFriendlyFolderAndLegacyNames()
    {
        var langs = Catalog.GetLanguages(null);
        var lang = langs.Single(l => l.FriendlyNameEnglish == "TarLingo Full Name");

        Assert.Same(lang, Catalog.ResolveLanguage(null, "TarLingo Full Name")); // friendlyNameEnglish
        Assert.Same(lang, Catalog.ResolveLanguage(null, TarFolderName));        // folderName
        Assert.Same(lang, Catalog.ResolveLanguage(null, "TarLingo"));           // legacyFolderName（去括号）
    }

    [Fact]
    public void FindTranslation_ReturnsTarEntries()
    {
        var json = FindTranslationTool.FindTranslation(
            query: "Привет", defInjected: false, regex: false, language: "TarLingo Full Name");
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("keyed", data.GetProperty("kind").GetString());
        Assert.Equal(1, data.GetProperty("count").GetInt32());
        var m = data.GetProperty("matches")[0];
        Assert.Equal("Greeting", m.GetProperty("key").GetString());
        Assert.Equal("Привет", m.GetProperty("value").GetString());
        Assert.Contains(".tar!/", m.GetProperty("filePath").GetString(), StringComparison.Ordinal);
        Assert.Equal("ludeon.rimworld", m.GetProperty("mod").GetProperty("packageId").GetString());
    }

    [Fact]
    public void Initialize_CacheHit_TarLanguagePersists()
    {
        var s1 = Catalog.Initialize();
        Assert.Equal("full", s1.UpdateMode);
        Assert.Equal(3, s1.LanguageCount); // English + ChineseSimplified + TarLingo
        Assert.Contains(Catalog.GetLanguages(null), l => l.FriendlyNameEnglish == "TarLingo Full Name");

        var s2 = Catalog.Initialize();
        Assert.Equal("cache-hit", s2.UpdateMode);
        Assert.Equal(3, s2.LanguageCount);
        Assert.Contains(Catalog.GetLanguages(null), l => l.FriendlyNameEnglish == "TarLingo Full Name");

        // cache-hit 后生效条目仍指向 tar 内虚拟路径。
        var lang = Catalog.ResolveLanguage(null, "TarLingo Full Name")!;
        var (keyed, _) = Catalog.SearchKeyed("Greeting", null, lang, 5);
        Assert.Equal("Привет", keyed[0].Entry.Value);
        Assert.Contains(".tar!/", keyed[0].Entry.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void Initialize_TarContentChanged_Incremental()
    {
        Catalog.Initialize();

        // 重写 tar（内容变化 → 指纹变化）→ 语言文件变化 → 增量路径重解析全部语言。
        WriteTarLanguage(_tarPath, "Привет обновлён");

        var s3 = Catalog.Initialize();
        Assert.Equal("incremental", s3.UpdateMode);
        Assert.Contains(s3.ChangedFiles!, f => f.Contains("TarLingo"));

        var lang = Catalog.ResolveLanguage(null, "TarLingo Full Name")!;
        var (keyed, _) = Catalog.SearchKeyed("Greeting", null, lang, 5);
        Assert.Single(keyed);
        Assert.Equal("Привет обновлён", keyed[0].Entry.Value);
    }
}
