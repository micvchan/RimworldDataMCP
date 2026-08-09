using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

public class ModCatalogServiceTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private (ModCatalogService Service, string GameDir, string WorkshopDir) CreateService()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        var workshopDir = _temp.CreateDir("workshop");

        // UserDataDirOverride 指向不存在的目录，使激活集合读取回退到游戏目录 Config，避免命中真实用户数据。
        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            WorkshopDir = workshopDir,
            UserDataDirOverride = Path.Combine(_temp.Path, "no-user-data")
        };
        var service = new ModCatalogService(new RimworldLocator(options));
        return (service, gameDir, workshopDir);
    }

    private static string WriteMod(TempFolder temp, string gameDir, string modDirName, string packageId, string? name)
    {
        var modDir = Path.Combine(gameDir, "Mods", modDirName);
        Directory.CreateDirectory(Path.Combine(modDir, "About"));
        File.WriteAllText(Path.Combine(modDir, "About", "About.xml"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>{name ?? modDirName}</name>
              <packageId>{packageId}</packageId>
            </ModMetaData>
            """);
        return modDir;
    }

    private static string WriteWorkshopMod(TempFolder temp, string workshopDir, string folderId, string packageId, string? name)
    {
        var modDir = Path.Combine(workshopDir, folderId);
        Directory.CreateDirectory(Path.Combine(modDir, "About"));
        File.WriteAllText(Path.Combine(modDir, "About", "About.xml"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>{name ?? folderId}</name>
              <packageId>{packageId}</packageId>
            </ModMetaData>
            """);
        return modDir;
    }

    /// <summary>在 mod 目录下创建占位程序集文件（相对路径如 "1.5/Assemblies/Foo.dll"）。</summary>
    private static void WriteAsm(string modDir, string relativePath)
    {
        var file = Path.Combine(modDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "dummy");
    }

    [Fact]
    public void Scan_LocalWinsOverWorkshop()
    {
        var (service, gameDir, workshopDir) = CreateService();
        WriteMod(_temp, gameDir, "LocalDupe", "Author.Dupe", "Local Dupe");
        WriteWorkshopMod(_temp, workshopDir, "1234567890", "Author.Dupe", "Workshop Dupe");

        var catalog = service.GetCatalog();

        Assert.Single(catalog.Mods);
        var mod = catalog.Mods[0];
        Assert.Equal("Author.Dupe", mod.PackageId);
        Assert.Equal(ModSource.Local, mod.Source);
        Assert.Equal("LocalDupe", mod.DirectoryName);
        Assert.Empty(catalog.Duplicates);
    }

    [Fact]
    public void Scan_DuplicatePackageId_ReportedInDuplicates()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModOne", "Author.Same", "Mod One");
        WriteMod(_temp, gameDir, "ModTwo", "Author.Same", "Mod Two");

        var catalog = service.GetCatalog();

        // 有效集合内同名包只保留一条。
        Assert.Single(catalog.Mods);
        // 冲突组记录两条。
        var dup = Assert.Single(catalog.Duplicates);
        Assert.Equal("Author.Same", dup.Key);
        Assert.Equal(2, dup.Mods.Count);
    }

    [Fact]
    public void Scan_WorkshopDuplicate_ReportedInDuplicates()
    {
        var (service, _, workshopDir) = CreateService();
        WriteWorkshopMod(_temp, workshopDir, "111111", "Author.OnlyWorkshop", "A");
        WriteWorkshopMod(_temp, workshopDir, "222222", "Author.OnlyWorkshop", "B");

        var catalog = service.GetCatalog();
        Assert.Single(catalog.Mods);
        var dup = Assert.Single(catalog.Duplicates);
        Assert.Equal(2, dup.Mods.Count);
    }

    [Fact]
    public void Scan_ModWithoutPackageId_ListedAndResolvableByDirectoryName()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "NoPackage", "", "No Package");

        var catalog = service.GetCatalog();
        var mod = Assert.Single(catalog.Mods);
        Assert.Null(mod.PackageId);
        Assert.Equal("NoPackage", mod.DirectoryName);
        Assert.Empty(catalog.Duplicates);

        var resolved = service.ResolveMod("NoPackage");
        Assert.Equal("NoPackage", resolved.DirectoryName);
    }

    [Fact]
    public void ResolveMod_ByDirectoryName_And_ByPackageId()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");
        WriteMod(_temp, gameDir, "ModB", "Author.ModB", "Mod B");

        Assert.Equal("ModA", service.ResolveMod("ModA").DirectoryName);
        Assert.Equal("ModA", service.ResolveMod("moda").DirectoryName); // 大小写不敏感
        Assert.Equal("ModB", service.ResolveMod("Author.ModB").DirectoryName);
    }

    [Fact]
    public void ResolveMod_AmbiguousPackageId_Throws()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModOne", "Author.Same", "Mod One");
        WriteMod(_temp, gameDir, "ModTwo", "Author.Same", "Mod Two");

        var ex = Assert.Throws<ToolErrorException>(() => service.ResolveMod("Author.Same"));
        Assert.Equal("ambiguous_mod", ex.Code);
        var details = Assert.IsAssignableFrom<IEnumerable<object>>(ex.DetailsPayload);
        Assert.Equal(2, details.Count());
    }

    [Fact]
    public void ResolveMod_NotFound_Throws()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        var ex = Assert.Throws<ToolErrorException>(() => service.ResolveMod("Nope"));
        Assert.Equal("mod_not_found", ex.Code);
        Assert.NotEmpty(ex.Hints);
    }

    [Fact]
    public void GetAssembliesForVersion_CurrentVersion_UsesVersionFolderAndRoot()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "Assemblies/Core.dll");
        WriteAsm(modDir, "1.5/Assemblies/Version.dll");
        WriteAsm(modDir, "1.6/Assemblies/Future.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        Assert.Equal("current", resolution.RequestedVersion);
        Assert.Equal("1.5", resolution.ResolvedVersion);
        Assert.NotNull(resolution.GameVersion);
        Assert.Equal("1.5", resolution.GameVersion.VersionStringWithoutBuild);
        // 1.6 目录不属于当前版本实际加载范围。
        var names = resolution.EffectiveAssemblies.Select(Path.GetFileName).ToList();
        Assert.Equal(2, resolution.EffectiveAssemblies.Count);
        Assert.Contains("Version.dll", names);
        Assert.Contains("Core.dll", names);
        Assert.DoesNotContain("Future.dll", names);
    }

    [Fact]
    public void GetAssembliesForVersion_FallsBackToHighestCompatibleVersion()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "1.4/Assemblies/Old.dll");
        WriteAsm(modDir, "1.3/Assemblies/Ancient.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        // 无 1.5 目录 → 选最高 ≤ 1.5 的版本目录。
        Assert.Equal("1.4", resolution.ResolvedVersion);
        var names = resolution.EffectiveAssemblies.Select(Path.GetFileName).ToList();
        Assert.Contains("Old.dll", names);
        Assert.DoesNotContain("Ancient.dll", names);
    }

    [Fact]
    public void GetAssembliesForVersion_AllAboveCurrent_TakesSmallest()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "1.6/Assemblies/Future.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        // 所有版本目录均高于当前版本 → 游戏兜底取最小版本目录（与 InitLoadFolders 一致）。
        Assert.Equal("1.6", resolution.ResolvedVersion);
        Assert.Contains("Future.dll", resolution.EffectiveAssemblies.Select(Path.GetFileName));
    }

    [Fact]
    public void GetAssembliesForVersion_ExplicitVersionOverride()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "1.5/Assemblies/OneFive.dll");
        WriteAsm(modDir, "1.6/Assemblies/OneSix.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), "1.6");

        Assert.Equal("1.6", resolution.RequestedVersion);
        Assert.Equal("1.6", resolution.ResolvedVersion);
        Assert.Contains("OneSix.dll", resolution.EffectiveAssemblies.Select(Path.GetFileName));
        Assert.DoesNotContain("OneFive.dll", resolution.EffectiveAssemblies.Select(Path.GetFileName));
    }

    [Fact]
    public void GetAssembliesForVersion_CommonFolderIncluded()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "1.5/Assemblies/Version.dll");
        WriteAsm(modDir, "Common/Assemblies/Shared.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        Assert.Contains("Shared.dll", resolution.EffectiveAssemblies.Select(Path.GetFileName));
        Assert.Contains("Version.dll", resolution.EffectiveAssemblies.Select(Path.GetFileName));
        // Common 目录出现在加载目录列表中。
        Assert.Contains(resolution.Groups, g => g.Folder == "Common");
    }

    [Fact]
    public void GetAssembliesForVersion_HigherPriorityFolderWins()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "Assemblies/Shared.dll");
        WriteAsm(modDir, "1.5/Assemblies/Shared.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        // 同名相对路径：高优先级（版本目录）的 1.5/Assemblies/Shared.dll 生效。
        Assert.Single(resolution.EffectiveAssemblies);
        Assert.Contains(Path.Combine("1.5", "Assemblies", "Shared.dll"),
            resolution.EffectiveAssemblies.Select(a => Path.GetRelativePath(modDir, a)));
    }

    [Fact]
    public void GetAssembliesForVersion_GroupsInPriorityOrder()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        WriteAsm(modDir, "Assemblies/Core.dll");
        WriteAsm(modDir, "1.5/Assemblies/Version.dll");
        WriteAsm(modDir, "Common/Assemblies/Shared.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null);

        Assert.Equal(new[] { "1.5", "Common", "root" }, resolution.Groups.Select(g => g.Folder).ToArray());
        Assert.Equal(3, resolution.Groups.Count);
        Assert.Single(resolution.Groups[0].Assemblies);
        Assert.Equal("1.5", resolution.Groups[0].Path.Split(Path.DirectorySeparatorChar)[^1]);
    }

    [Fact]
    public void GetAssembliesForVersion_NoVersionFolders_OnlyRoot()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModNoAsm", "Author.NoAsm", "No Asm");
        WriteAsm(modDir, "Assemblies/Only.dll");

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("ModNoAsm"), null);

        Assert.Null(resolution.ResolvedVersion);
        Assert.Single(resolution.Groups);
        Assert.Equal("root", resolution.Groups[0].Folder);
        Assert.Single(resolution.EffectiveAssemblies);
    }

    [Fact]
    public void GetAssembliesForVersion_NoAssemblies_ReturnsEmpty()
    {
        var (service, gameDir, _) = CreateService();
        var modDir = WriteMod(_temp, gameDir, "ModNoAsm", "Author.NoAsm", "No Asm");
        Directory.CreateDirectory(Path.Combine(modDir, "1.5", "Defs"));

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("ModNoAsm"), null);

        Assert.Empty(resolution.EffectiveAssemblies);
    }

    [Fact]
    public void GetAssembliesForVersion_InvalidVersion_Throws()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        var ex = Assert.Throws<ToolErrorException>(() => service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), "abc"));
        Assert.Equal("invalid_version", ex.Code);
        Assert.NotEmpty(ex.Hints);
    }

    [Fact]
    public void GetAssembliesForVersion_NoGameVersion_Throws()
    {
        var gameDir = _temp.CreateDir("game-only");
        _temp.CreateDir("game-only", "RimWorldWin64_Data"); // 有效游戏目录（*_Data）但无 Version.txt
        WriteMod(_temp, gameDir, "ModA", "Author.ModA", "Mod A");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var service = new ModCatalogService(new RimworldLocator(options));

        var ex = Assert.Throws<ToolErrorException>(() => service.GetAssembliesForVersion(service.ResolveMod("Author.ModA"), null));
        Assert.Equal("game_version_unknown", ex.Code);
    }

    [Fact]
    public void GetAssembliesForVersion_LoadFoldersConfig_OverridesAutoResolution()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        var modDir = WriteMod(_temp, gameDir, "ModLF", "Author.LF", "LF");
        _temp.CreateFileIn(modDir, "LoadFolders.xml",
            """
            <loadFolders>
              <v1.5>
                <li>OneFive</li>
              </v1.5>
            </loadFolders>
            """);
        WriteAsm(modDir, "OneFive/Assemblies/LF.dll");
        WriteAsm(modDir, "1.5/Assemblies/Auto.dll"); // 自动解析会命中，但 loadFolders 优先
        WriteAsm(modDir, "Assemblies/Root.dll");     // loadFolders 生效时根目录不加载

        var resolution = service.GetAssembliesForVersion(service.ResolveMod("Author.LF"), null);

        Assert.Equal("1.5", resolution.ResolvedVersion);
        Assert.Equal(new[] { "OneFive" }, resolution.Groups.Select(g => g.Folder).ToArray());
        Assert.Equal(new[] { "LF.dll" }, resolution.EffectiveAssemblies.Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void GetAssembliesForVersion_LoadFoldersConfig_IfModActive_RespectsActiveMods()
    {
        var (service, gameDir, _) = CreateService(); // 游戏版本 1.5.4104
        // 提供 ModsConfig.xml，使激活状态可判断（不含 brrainz.harmony）。
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>ludeon.rimworld</li></activeMods></ModsConfigData>");
        var modDir = WriteMod(_temp, gameDir, "ModLF", "Author.LF", "LF");
        _temp.CreateFileIn(modDir, "LoadFolders.xml",
            """
            <loadFolders>
              <v1.5>
                <li>Always</li>
                <li IfModActive="brrainz.harmony">NeedsHarmony</li>
              </v1.5>
            </loadFolders>
            """);
        WriteAsm(modDir, "Always/Assemblies/Always.dll");
        WriteAsm(modDir, "NeedsHarmony/Assemblies/NeedsHarmony.dll");

        var catalog = service.GetCatalog();
        var active = Assert.IsAssignableFrom<HashSet<string>>(catalog.ActivePackageIds);

        // 未激活 brrainz.harmony → 只加载 Always。
        var without = service.GetAssembliesForVersion(service.ResolveMod("Author.LF"), null);
        Assert.Equal(new[] { "Always" }, without.Groups.Select(g => g.Folder).ToArray());

        // 激活 brrainz.harmony → 两个目录都加载（NeedsHarmony 优先级更高）。
        active.Add("brrainz.harmony");
        try
        {
            var with = service.GetAssembliesForVersion(service.ResolveMod("Author.LF"), null);
            Assert.Equal(new[] { "NeedsHarmony", "Always" }, with.Groups.Select(g => g.Folder).ToArray());
        }
        finally
        {
            active.Remove("brrainz.harmony");
        }
    }

    [Fact]
    public void GetCatalog_WithoutWorkshopDir_OnlyScansLocal()
    {
        var gameDir = _temp.CreateDir("game-only");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(_temp, gameDir, "LocalOnly", "Author.LocalOnly", "Local Only");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir, // 无 workshop
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var service = new ModCatalogService(new RimworldLocator(options));

        var catalog = service.GetCatalog();
        var mod = Assert.Single(catalog.Mods);
        Assert.Equal(ModSource.Local, mod.Source);
    }

    [Fact]
    public void WorkshopId_ReadsPublishedFileId()
    {
        var (service, _, workshopDir) = CreateService();
        var modDir = WriteWorkshopMod(_temp, workshopDir, "1234567890", "Author.WS", "WS");
        _temp.CreateFileIn(modDir, "About/PublishedFileId.txt", "9876543210");

        var mod = Assert.Single(service.GetCatalog().Mods);
        Assert.Equal("9876543210", mod.WorkshopId);
    }

    [Fact]
    public void WorkshopId_NullWhenNoPublishedFileId()
    {
        var (service, _, workshopDir) = CreateService();
        WriteWorkshopMod(_temp, workshopDir, "1234567890", "Author.WS", "WS");

        var mod = Assert.Single(service.GetCatalog().Mods);
        Assert.Null(mod.WorkshopId);
    }

    [Fact]
    public void LocalMod_WithPublishedFileId_HasWorkshopId()
    {
        var (service, gameDir, _) = CreateService();
        var modDir = WriteMod(_temp, gameDir, "LocalCopy", "Author.Copy", "Copy");
        _temp.CreateFileIn(modDir, "About/PublishedFileId.txt", "555");

        var mod = Assert.Single(service.GetCatalog().Mods);
        Assert.Equal("555", mod.WorkshopId);
    }

    [Fact]
    public void ActivePackageIds_ReadFromModsConfig()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModA", "Author.A", "A");
        WriteMod(_temp, gameDir, "ModB", "Author.B", "B");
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

        var catalog = service.GetCatalog();
        Assert.True(service.IsActive(service.ResolveMod("Author.A")));
        Assert.False(service.IsActive(service.ResolveMod("Author.B")));
        Assert.Contains("ludeon.rimworld", catalog.ActivePackageIds);
        Assert.NotNull(catalog.ModsConfigPath);
    }

    [Fact]
    public void ModsConfig_UserDataDirTakesPriorityOverGameDir()
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", "1.5.4104");
        WriteMod(_temp, gameDir, "ModA", "Author.A", "A");
        WriteMod(_temp, gameDir, "ModB", "Author.B", "B");

        var userDataDir = _temp.CreateDir("user-data");
        _temp.CreateFileIn(userDataDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>Author.A</li></activeMods></ModsConfigData>");
        _temp.CreateFileIn(gameDir, "Config/ModsConfig.xml",
            "<ModsConfigData><activeMods><li>Author.B</li></activeMods></ModsConfigData>");

        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UserDataDirOverride = userDataDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var service = new ModCatalogService(new RimworldLocator(options));
        var catalog = service.GetCatalog();

        // 用户数据目录的 ModsConfig.xml 优先于游戏目录。
        Assert.True(service.IsActive(service.ResolveMod("Author.A")));
        Assert.False(service.IsActive(service.ResolveMod("Author.B")));
        Assert.StartsWith(userDataDir, catalog.ModsConfigPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActivePackageIds_EmptyWhenNoModsConfig()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "ModA", "Author.A", "A");

        var catalog = service.GetCatalog();
        Assert.False(service.IsActive(service.ResolveMod("Author.A")));
        Assert.Null(catalog.ModsConfigPath);
    }

    [Fact]
    public void SearchMods_RanksExactOverPrefixOverContains()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "Vanilla", "Vanilla.Exact", "Exact");
        WriteMod(_temp, gameDir, "VanillaExpanded", "VanillaExpanded.Foo", "VE Foo");
        WriteMod(_temp, gameDir, "VanillaExt", "Other.VanillaExt", "Other");
        WriteMod(_temp, gameDir, "MyVanillaClone", "ZZZ.VanillaClone", "Clone");

        var (items, total) = service.SearchMods("Vanilla", false, 10);

        Assert.Equal(4, total);
        // 目录名精确匹配排第一，得分 100。
        Assert.Equal("Vanilla.Exact", items[0].Mod.PackageId);
        Assert.Equal(100, items[0].Score);
        // 前缀匹配（80）排在包含匹配（60）之前。
        Assert.True(items[1].Score >= items[2].Score);
        Assert.True(items[2].Score >= items[3].Score);
    }

    [Fact]
    public void SearchMods_RegexMode()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "Alpha", "Author.Alpha", "A");
        WriteMod(_temp, gameDir, "Beta", "Author.Beta", "B");
        WriteMod(_temp, gameDir, "Gamma", "Someone.Gamma", "G");

        var (items, total) = service.SearchMods("^Author\\.[AB]", true, 5);

        Assert.Equal(2, total);
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void SearchMods_InvalidRegex_Throws()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "Alpha", "Author.Alpha", "A");

        var ex = Assert.Throws<ToolErrorException>(() => service.SearchMods("[", true, 5));
        Assert.Equal("invalid_regex", ex.Code);
        Assert.NotEmpty(ex.Hints);
    }

    [Fact]
    public void SearchMods_DefaultLimitAndClamp()
    {
        var (service, gameDir, _) = CreateService();
        for (int i = 1; i <= 7; i++)
            WriteMod(_temp, gameDir, $"TestMod{i:D2}", $"Author.Test{i:D2}", $"T{i}");

        var (defaultItems, defaultTotal) = service.SearchMods("Test", false, 5);
        Assert.Equal(5, defaultItems.Count);
        Assert.Equal(7, defaultTotal);

        var (clampedItems, _) = service.SearchMods("Test", false, 999);
        Assert.Equal(7, clampedItems.Count);
    }

    [Fact]
    public void SearchMods_EmptyQuery_Throws()
    {
        var (service, gameDir, _) = CreateService();
        WriteMod(_temp, gameDir, "Alpha", "Author.Alpha", "A");

        Assert.Throws<ArgumentException>(() => service.SearchMods("", false, 5));
    }

    private static string WriteContentPack(TempFolder temp, string gameDir, string dirName, string packageId, string name)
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
    public void SearchMods_IncludesGameContentPacks()
    {
        var (service, gameDir, _) = CreateService();
        WriteContentPack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteContentPack(_temp, gameDir, "Royalty", "ludeon.rimworld.royalty", "Royalty");

        // 目录名搜索命中原版 Core（Source=Game），形式与 mod 一致。
        var (byDir, _) = service.SearchMods("core", false, 5);
        var core = Assert.Single(byDir);
        Assert.Equal(ModSource.Game, core.Mod.Source);
        Assert.Equal("Core", core.Mod.DirectoryName);
        Assert.Equal("ludeon.rimworld", core.Mod.PackageId);
        Assert.Equal("Core", core.Mod.Name);
        Assert.Equal(100, core.Score);

        // 包名搜索命中官方 DLC。
        var (byPkg, _) = service.SearchMods("ludeon.rimworld.royalty", false, 5);
        Assert.Contains(byPkg, r => r.Mod.Source == ModSource.Game && r.Mod.DirectoryName == "Royalty");
    }

    [Fact]
    public void SearchMods_RegexFindsGameContentPacks()
    {
        var (service, gameDir, _) = CreateService();
        WriteContentPack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteContentPack(_temp, gameDir, "Biotech", "ludeon.rimworld.biotech", "Biotech");

        var (items, total) = service.SearchMods("^ludeon\\.rimworld", true, 5);

        Assert.Equal(2, total);
        Assert.Equal(2, items.Count);
        Assert.All(items, r => Assert.Equal(ModSource.Game, r.Mod.Source));
    }

    [Fact]
    public void ResolveMod_GameContentPack_ResolvesByDirNameAndPackageId()
    {
        var (service, gameDir, _) = CreateService();
        WriteContentPack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteContentPack(_temp, gameDir, "Royalty", "ludeon.rimworld.royalty", "Royalty");

        var byDir = service.ResolveMod("Core");
        Assert.Equal(ModSource.Game, byDir.Source);
        Assert.Equal("ludeon.rimworld", byDir.PackageId);
        Assert.Equal("Core", byDir.DirectoryName);

        var byPkg = service.ResolveMod("ludeon.rimworld.royalty");
        Assert.Equal(ModSource.Game, byPkg.Source);
        Assert.Equal("Royalty", byPkg.DirectoryName);
    }
}
