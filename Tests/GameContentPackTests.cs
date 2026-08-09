using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>游戏本体内容包搜寻（GetGameContentPacks）与有序激活列表（GetActiveModOrder）测试。</summary>
public class GameContentPackTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>构造临时游戏目录 + 服务；UserDataDirOverride 指向不存在的目录，避免命中真实用户数据。</summary>
    private (ModCatalogService Service, string GameDir) CreateService()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        var service = new ModCatalogService(new RimworldLocator(new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UserDataDirOverride = Path.Combine(_temp.Path, "no-user-data"),
            UseRegistry = false,
            UseDefaultCandidates = false
        }));
        return (service, gameDir);
    }

    private static string WriteContentPackAbout(string gameDir, string dirName, string packageId, string name)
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
        return packDir;
    }

    [Fact]
    public void GetGameContentPacks_RecognizesCoreAndDlc_WithPackageIdAndName()
    {
        var (service, gameDir) = CreateService();
        WriteContentPackAbout(gameDir, "Core", "ludeon.rimworld", "Core");
        WriteContentPackAbout(gameDir, "Royalty", "ludeon.rimworld.royalty", "Royalty");
        WriteContentPackAbout(gameDir, "Biotech", "ludeon.rimworld.biotech", "Biotech");

        var packs = service.GetGameContentPacks();

        Assert.Equal(3, packs.Count);
        Assert.Equal("ludeon.rimworld", packs[0].PackageId);
        Assert.Equal("Core", packs[0].DirectoryName);
        Assert.Equal("Core", packs[0].Name);
        // 官方 DLC 固定顺序：royalty 在 biotech 前。
        Assert.Equal("ludeon.rimworld.royalty", packs[1].PackageId);
        Assert.Equal("Royalty", packs[1].DirectoryName);
        Assert.Equal("Royalty", packs[1].Name);
        Assert.Equal("ludeon.rimworld.biotech", packs[2].PackageId);
        Assert.Equal("Biotech", packs[2].DirectoryName);
        Assert.Equal("Biotech", packs[2].Name);
    }

    [Fact]
    public void GetGameContentPacks_DefsOnlyDir_WithoutAbout_IsContentPack()
    {
        var (service, gameDir) = CreateService();
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Biotech", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "PatchesOnly", "Patches"));

        var packs = service.GetGameContentPacks();

        Assert.Equal(2, packs.Count);
        Assert.Contains(packs, p => p.DirectoryName == "Biotech");
        Assert.Contains(packs, p => p.DirectoryName == "PatchesOnly");
        // 无 About.xml → packageId 按目录名映射兜底。
        Assert.Equal("ludeon.rimworld.biotech", packs.Single(p => p.DirectoryName == "Biotech").PackageId);
        Assert.Equal("PatchesOnly", packs.Single(p => p.DirectoryName == "PatchesOnly").PackageId);
        Assert.Null(packs.Single(p => p.DirectoryName == "PatchesOnly").Name);
    }

    [Fact]
    public void GetGameContentPacks_IgnoresNonContentPackDirs()
    {
        var (service, gameDir) = CreateService();
        WriteContentPackAbout(gameDir, "Core", "ludeon.rimworld", "Core");
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "SomePack")); // 无 About 无 Defs/Patches

        var packs = service.GetGameContentPacks();

        Assert.Single(packs);
        Assert.Equal("Core", packs[0].DirectoryName);
    }

    [Fact]
    public void GetGameContentPacks_DisplayOrder_CoreFirstThenOfficialDlcThenOthers()
    {
        var (service, gameDir) = CreateService();
        // 目录创建顺序任意，输出顺序必须固定。
        WriteContentPackAbout(gameDir, "Odyssey", "ludeon.rimworld.odyssey", "Odyssey");
        WriteContentPackAbout(gameDir, "Biotech", "ludeon.rimworld.biotech", "Biotech");
        WriteContentPackAbout(gameDir, "Core", "ludeon.rimworld", "Core");
        WriteContentPackAbout(gameDir, "Anomaly", "ludeon.rimworld.anomaly", "Anomaly");
        WriteContentPackAbout(gameDir, "Ideology", "ludeon.rimworld.ideology", "Ideology");
        WriteContentPackAbout(gameDir, "Royalty", "ludeon.rimworld.royalty", "Royalty");
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "ZedPack", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "AlphaPack", "Defs"));

        var packs = service.GetGameContentPacks();

        Assert.Equal(
            new[] { "Core", "Royalty", "Ideology", "Biotech", "Anomaly", "Odyssey", "AlphaPack", "ZedPack" },
            packs.Select(p => p.DirectoryName).ToArray());
    }

    [Fact]
    public void GetGameContentPacks_PackageIdFallback_MapsKnownDirectoryNames()
    {
        var (service, gameDir) = CreateService();
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Core", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Royalty", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Ideology", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Biotech", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Anomaly", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "Odyssey", "Defs"));
        Directory.CreateDirectory(Path.Combine(gameDir, "Data", "MyPack", "Defs"));

        var packs = service.GetGameContentPacks();

        Assert.Equal(7, packs.Count);
        Assert.Equal("ludeon.rimworld", packs.Single(p => p.DirectoryName == "Core").PackageId);
        Assert.Equal("ludeon.rimworld.royalty", packs.Single(p => p.DirectoryName == "Royalty").PackageId);
        Assert.Equal("ludeon.rimworld.ideology", packs.Single(p => p.DirectoryName == "Ideology").PackageId);
        Assert.Equal("ludeon.rimworld.biotech", packs.Single(p => p.DirectoryName == "Biotech").PackageId);
        Assert.Equal("ludeon.rimworld.anomaly", packs.Single(p => p.DirectoryName == "Anomaly").PackageId);
        Assert.Equal("ludeon.rimworld.odyssey", packs.Single(p => p.DirectoryName == "Odyssey").PackageId);
        // 未知目录名原样兜底。
        Assert.Equal("MyPack", packs.Single(p => p.DirectoryName == "MyPack").PackageId);
    }

    [Fact]
    public void GetGameContentPacks_CorruptAbout_TreatedAsMissing()
    {
        var (service, gameDir) = CreateService();
        var packDir = Path.Combine(gameDir, "Data", "Core");
        Directory.CreateDirectory(Path.Combine(packDir, "About"));
        File.WriteAllText(Path.Combine(packDir, "About", "About.xml"), "<broken");
        Directory.CreateDirectory(Path.Combine(packDir, "Defs"));

        var packs = service.GetGameContentPacks();

        var core = Assert.Single(packs);
        Assert.Equal("ludeon.rimworld", core.PackageId); // 目录名映射兜底
        Assert.Null(core.Name);
    }

    [Fact]
    public void GetGameContentPacks_RootPath_IsAbsolute()
    {
        var (service, gameDir) = CreateService();
        WriteContentPackAbout(gameDir, "Core", "ludeon.rimworld", "Core");

        var packs = service.GetGameContentPacks();

        var core = Assert.Single(packs);
        Assert.Equal(Path.GetFullPath(Path.Combine(gameDir, "Data", "Core")), core.RootPath);
    }

    [Fact]
    public void GetActiveModOrder_UserDataDirWinsOverGameDir()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        var userDataDir = _temp.CreateDir("user-data");
        _temp.CreateFileIn(userDataDir, "Config/ModsConfig.xml",
            """
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>Author.A</li>
                <li>ludeon.rimworld.biotech</li>
              </activeMods>
            </ModsConfigData>
            """);
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>ludeon.rimworld</li><li>Author.Z</li></activeMods></ModsConfigData>");

        var service = new ModCatalogService(new RimworldLocator(new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UserDataDirOverride = userDataDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        }));

        var order = service.GetActiveModOrder();

        Assert.NotNull(order);
        // 用户数据目录的 ModsConfig.xml 生效（含游戏包 packageId，保持文档顺序）。
        Assert.Equal(new[] { "ludeon.rimworld", "Author.A", "ludeon.rimworld.biotech" }, order);
    }

    [Fact]
    public void GetActiveModOrder_PreservesDocumentOrder_AndTrimsWhitespace()
    {
        var (service, gameDir) = CreateService();
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ModsConfigData>
              <activeMods>
                <li>ludeon.rimworld</li>
                <li>  Author.A  </li>
                <li></li>
                <li>Author.B</li>
              </activeMods>
            </ModsConfigData>
            """);

        var order = service.GetActiveModOrder();

        Assert.NotNull(order);
        // 空 li 忽略，保留文档顺序，去首尾空白。
        Assert.Equal(new[] { "ludeon.rimworld", "Author.A", "Author.B" }, order);
    }

    [Fact]
    public void GetActiveModOrder_MissingFile_ReturnsNull()
    {
        var (service, _) = CreateService();

        Assert.Null(service.GetActiveModOrder());
    }

    [Fact]
    public void GetActiveModOrder_EmptyActiveMods_ReturnsEmptyList()
    {
        var (service, gameDir) = CreateService();
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods></activeMods></ModsConfigData>");

        var order = service.GetActiveModOrder();

        // 文件存在但 activeMods 为空 → 空列表（非 null）。
        Assert.NotNull(order);
        Assert.Empty(order);
    }

    [Fact]
    public void GetActiveModOrder_CorruptFile_ReturnsNull()
    {
        var (service, gameDir) = CreateService();
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml", "<broken");

        Assert.Null(service.GetActiveModOrder());
    }
}
