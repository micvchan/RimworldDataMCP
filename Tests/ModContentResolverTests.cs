using System.Xml.Linq;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

public class ModContentResolverTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TryParseVersionString_ParsesMajorMinor()
    {
        Assert.True(ModContentResolver.TryParseVersionString("1.6", out var v16));
        Assert.Equal(new Version(1, 6), v16);
        Assert.True(ModContentResolver.TryParseVersionString("1.6.4871", out var vFull));
        Assert.Equal(new Version(1, 6), vFull);

        Assert.False(ModContentResolver.TryParseVersionString("abc", out _));
        Assert.False(ModContentResolver.TryParseVersionString("1", out _));
        Assert.False(ModContentResolver.TryParseVersionString("", out _));
        Assert.False(ModContentResolver.TryParseVersionString("1.x", out _));
    }

    [Fact]
    public void Parse_LoadFoldersXml_HandlesGroupsAttributesAndRoot()
    {
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            """
            <loadFolders>
              <v1.5>
                <li>/</li>
                <li IfModActive="brrainz.harmony, ludeon.rimworld">Patched</li>
                <li IfModNotActive="bad.mod">Compat</li>
              </v1.5>
              <default>
                <li>Common</li>
              </default>
            </loadFolders>
            """));

        Assert.NotNull(config);
        Assert.True(config.HasDefinedVersions);
        Assert.Equal(new[] { "1.5", "default" }, config.DefinedVersions().OrderBy(x => x).ToArray());

        var v15 = config.FoldersForVersion("1.5");
        Assert.NotNull(v15);
        Assert.Equal(3, v15.Count);
        Assert.Equal("", v15[0].FolderName); // "/" → 根目录
        Assert.Equal("Patched", v15[1].FolderName);
        Assert.Equal(new[] { "brrainz.harmony", "ludeon.rimworld" }, v15[1].RequiredAnyOfPackageIds);
        Assert.Equal(new[] { "bad.mod" }, v15[2].DisallowedAnyOfPackageIds);

        Assert.NotNull(config.FoldersForVersion("default"));
        Assert.Null(config.FoldersForVersion("1.4"));
    }

    [Fact]
    public void Parse_EmptyOrMissing_ReturnsNull()
    {
        Assert.Null(LoadFoldersConfig.Parse(null));
        Assert.Null(LoadFoldersConfig.Parse(XElement.Parse("<loadFolders/>")));
        Assert.Null(LoadFoldersConfig.ParseFromFile(_temp.Path));
    }

    [Fact]
    public void ParseFromFile_ReadsModRoot_AndAboutFallback()
    {
        var root = _temp.CreateDir("mod");
        File.WriteAllText(Path.Combine(root, "LoadFolders.xml"),
            "<loadFolders><v1.5><li>OneFive</li></v1.5></loadFolders>");
        Assert.Equal("1.5", LoadFoldersConfig.ParseFromFile(root)!.DefinedVersions().Single());

        var root2 = _temp.CreateDir("mod2");
        Directory.CreateDirectory(Path.Combine(root2, "About"));
        File.WriteAllText(Path.Combine(root2, "About", "LoadFolders.xml"),
            "<loadFolders><v1.4><li>OneFour</li></v1.4></loadFolders>");
        Assert.Equal("1.4", LoadFoldersConfig.ParseFromFile(root2)!.DefinedVersions().Single());
    }

    [Fact]
    public void ShouldLoad_ActivatesAccordingToActiveMods()
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "brrainz.harmony" };

        Assert.True(new LoadFolderRule { FolderName = "A" }.ShouldLoad(active));
        Assert.True(new LoadFolderRule { FolderName = "A", RequiredAnyOfPackageIds = new() { "x.y", "brrainz.harmony" } }.ShouldLoad(active));
        Assert.False(new LoadFolderRule { FolderName = "A", RequiredAnyOfPackageIds = new() { "x.y" } }.ShouldLoad(active));
        Assert.True(new LoadFolderRule { FolderName = "A", RequiredAllOfPackageIds = new() { "brrainz.harmony" } }.ShouldLoad(active));
        Assert.False(new LoadFolderRule { FolderName = "A", RequiredAllOfPackageIds = new() { "brrainz.harmony", "x.y" } }.ShouldLoad(active));
        Assert.False(new LoadFolderRule { FolderName = "A", DisallowedAnyOfPackageIds = new() { "brrainz.harmony" } }.ShouldLoad(active));
        Assert.True(new LoadFolderRule { FolderName = "A", DisallowedAnyOfPackageIds = new() { "x.y" } }.ShouldLoad(active));

        // 激活状态未知（null）→ 全部视为可加载。
        Assert.True(new LoadFolderRule { FolderName = "A", RequiredAnyOfPackageIds = new() { "x.y" } }.ShouldLoad(null));

        // 忽略 "@版本" 后缀（对应游戏 GetActiveModWithIdentifier(ignorePostfix: true)）。
        Assert.True(new LoadFolderRule { FolderName = "A", RequiredAnyOfPackageIds = new() { "brrainz.harmony@1.6" } }.ShouldLoad(active));
    }

    [Fact]
    public void ResolveLoadFolders_Auto_ExactThenCommonThenRoot()
    {
        var root = _temp.CreateDir("mod");
        Directory.CreateDirectory(Path.Combine(root, "1.6"));
        Directory.CreateDirectory(Path.Combine(root, "Common"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 6), "1.6.4871", null, null);

        Assert.Equal("1.6", r.ResolvedVersion);
        Assert.Equal(new[] { "1.6", "Common", "root" }, r.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void ResolveLoadFolders_Auto_FallbackHighestCompatible()
    {
        var root = _temp.CreateDir("mod");
        Directory.CreateDirectory(Path.Combine(root, "1.4"));
        Directory.CreateDirectory(Path.Combine(root, "1.3"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 5), "1.5.4104", null, null);

        Assert.Equal("1.4", r.ResolvedVersion);
    }

    [Fact]
    public void ResolveLoadFolders_Auto_AllAboveTarget_TakesSmallest()
    {
        var root = _temp.CreateDir("mod");
        Directory.CreateDirectory(Path.Combine(root, "1.6"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 5), "1.5.4104", null, null);

        Assert.Equal("1.6", r.ResolvedVersion);
    }

    [Fact]
    public void ResolveLoadFolders_Auto_NoVersionFolders_OnlyRoot()
    {
        var root = _temp.CreateDir("mod");

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 6), "1.6.4871", null, null);

        Assert.Null(r.ResolvedVersion);
        Assert.Equal(new[] { "root" }, r.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void ResolveLoadFolders_Config_ExactVersionMatch_OnlyConfigFolders()
    {
        var root = _temp.CreateDir("mod");
        Directory.CreateDirectory(Path.Combine(root, "1.6"));
        Directory.CreateDirectory(Path.Combine(root, "Common"));
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            "<loadFolders><v1.6.4871><li>1.6</li></v1.6.4871></loadFolders>"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 6), "1.6.4871", config, null);

        // loadFolders 生效时只加载配置目录，不含 Common/根目录。
        Assert.Equal("1.6.4871", r.ResolvedVersion);
        Assert.Equal(new[] { "1.6" }, r.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void ResolveLoadFolders_Config_FallbackToHighestDefined()
    {
        var root = _temp.CreateDir("mod");
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            "<loadFolders><v1.4><li>OneFour</li></v1.4><v1.5><li>OneFive</li></v1.5></loadFolders>"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 6), "1.6.4871", config, null);

        Assert.Equal("1.5", r.ResolvedVersion);
        Assert.Equal(new[] { "OneFive" }, r.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void ResolveLoadFolders_Config_DefaultFallback()
    {
        var root = _temp.CreateDir("mod");
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            "<loadFolders><default><li>Common</li></default></loadFolders>"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 6), "1.6.4871", config, null);

        Assert.Equal("default", r.ResolvedVersion);
        Assert.Equal(new[] { "Common" }, r.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void ResolveLoadFolders_Config_NoMatch_FallsThroughToAuto()
    {
        var root = _temp.CreateDir("mod");
        Directory.CreateDirectory(Path.Combine(root, "1.5"));
        // 配置只有 1.6 组（高于目标 1.5），且无 default → 落到自动解析。
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            "<loadFolders><v1.6><li>OneSix</li></v1.6></loadFolders>"));

        var r = ModContentResolver.ResolveLoadFolders(root, new Version(1, 5), "1.5.4104", config, null);

        Assert.Equal("1.5", r.ResolvedVersion);
    }

    [Fact]
    public void ResolveLoadFolders_Config_FiltersByActiveMods_AndLastItemWins()
    {
        var root = _temp.CreateDir("mod");
        var config = LoadFoldersConfig.Parse(XElement.Parse(
            "<loadFolders><v1.5><li>Always</li><li IfModActive=\"brrainz.harmony\">NeedsHarmony</li></v1.5></loadFolders>"));

        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "brrainz.harmony" };
        var withActive = ModContentResolver.ResolveLoadFolders(root, new Version(1, 5), "1.5.4104", config, active);
        // 与游戏 AddFolders 一致：列表反向遍历，最后的 <li> 优先级最高。
        Assert.Equal(new[] { "NeedsHarmony", "Always" }, withActive.Folders.Select(f => f.Folder).ToArray());

        var withoutActive = ModContentResolver.ResolveLoadFolders(root, new Version(1, 5), "1.5.4104", config, new HashSet<string>());
        Assert.Equal(new[] { "Always" }, withoutActive.Folders.Select(f => f.Folder).ToArray());
    }

    [Fact]
    public void CollectContentFiles_RecursesAndFilters()
    {
        var root = _temp.CreateDir("mod");
        var asmDir = Path.Combine(root, "Assemblies");
        Directory.CreateDirectory(asmDir);
        File.WriteAllText(Path.Combine(asmDir, "a.dll"), "");
        File.WriteAllText(Path.Combine(asmDir, "b.txt"), "");
        Directory.CreateDirectory(Path.Combine(asmDir, "Sub"));
        File.WriteAllText(Path.Combine(asmDir, "Sub", "c.dll"), "");

        var dlls = ModContentResolver.CollectContentFiles(root, "Assemblies", "*.dll");
        Assert.Equal(2, dlls.Count);
        Assert.Contains(dlls, p => p.EndsWith("c.dll", StringComparison.OrdinalIgnoreCase));

        var all = ModContentResolver.CollectContentFiles(root, "Assemblies");
        Assert.Equal(3, all.Count);

        Assert.Empty(ModContentResolver.CollectContentFiles(root, "Defs"));
    }

    [Fact]
    public void CollectLanguageFolders_ReturnsDirsThenTars()
    {
        var root = _temp.CreateDir("mod");
        var langsDir = Path.Combine(root, "Languages");
        Directory.CreateDirectory(Path.Combine(langsDir, "English"));
        Directory.CreateDirectory(Path.Combine(langsDir, "ChineseSimplified (简体中文)"));
        var tarPath = Path.Combine(langsDir, "French (Français).tar");
        File.WriteAllText(tarPath, "");

        var folders = ModContentResolver.CollectLanguageFolders(root);

        // 顺序：真实目录在前，tar 在后（目录间顺序不保证）。
        Assert.Equal(3, folders.Count);
        Assert.Equal(2, folders.Take(2).Count(f => !f.IsTar));
        Assert.True(folders.Take(2).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(new[] { "English", "ChineseSimplified (简体中文)" }));
        Assert.Equal("French (Français)", folders[2].Name); // tar 名去 ".tar" 后缀
        Assert.True(folders[2].IsTar);
        Assert.Equal(Path.GetFullPath(tarPath), folders[2].Path);
    }

    [Fact]
    public void CollectLanguageFolders_MissingLanguagesDir_ReturnsEmpty()
    {
        var root = _temp.CreateDir("mod");
        Assert.Empty(ModContentResolver.CollectLanguageFolders(root));
    }
}
