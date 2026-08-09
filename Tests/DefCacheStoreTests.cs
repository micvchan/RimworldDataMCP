using Microsoft.Data.Sqlite;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>DefCacheStore SQLite 持久化层 + 增量更新引擎测试（SubTask 4.9）。</summary>
public class DefCacheStoreTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // ------------------------------------------------------------------
    // 测试环境构造
    // ------------------------------------------------------------------

    private sealed class TestEnv : IDisposable
    {
        public TestEnv(string gameVersion = "1.5.4104")
        {
            GameDir = Temp.CreateDir("game");
            Temp.CreateFileIn(GameDir, "Version.txt", gameVersion);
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
        }

        public TempFolder Temp { get; } = new();
        public string GameDir { get; }
        public string CacheDir { get; }
        public DefCacheStore Store { get; }
        public RimworldLocator Locator { get; }
        public ModCatalogService Mods { get; }

        /// <summary>同一缓存目录的新服务（模拟重启）。</summary>
        public DefCatalogService NewService()
            => new(Locator, Mods, new DefCacheStore(CacheDir));

        public void Dispose()
        {
            // 释放 SQLite 连接池，避免锁住缓存文件。
            SqliteConnection.ClearAllPools();
            Temp.Dispose();
        }
    }

    private static string WriteGamePack(TempFolder temp, string gameDir, string dirName, string packageId, string name)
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

    private static string WriteMod(TempFolder temp, string rootDir, string modDirName, string packageId, string name)
    {
        var modDir = Path.Combine(rootDir, modDirName);
        Directory.CreateDirectory(Path.Combine(modDir, "About"));
        File.WriteAllText(Path.Combine(modDir, "About", "About.xml"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ModMetaData>
              <name>{name}</name>
              <packageId>{packageId}</packageId>
            </ModMetaData>
            """);
        return modDir;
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

    private static string WriteXml(TempFolder temp, string packDir, string relativePath, string content)
        => temp.CreateFileIn(packDir, relativePath, content);

    /// <summary>改写文件内容并显式修改 mtime，确保 stat 指纹变化。</summary>
    private static void RewriteFile(string path, string content)
    {
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(3));
    }

    /// <summary>标准布局：Core 与 ModA 各自定义一个 Weapon_Knife（ModA 后加载生效）。</summary>
    private static (string CoreDir, string ModADir) WriteStandardLayout(TempFolder temp, string gameDir)
    {
        var core = WriteGamePack(temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Core Knife</label></ThingDef></Defs>""");
        var modA = WriteMod(temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        WriteXml(temp, modA, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Mod Knife</label></ThingDef></Defs>""");
        WriteModsConfig(temp, gameDir, "ludeon.rimworld", "Author.ModA");
        return (core, modA);
    }

    // ------------------------------------------------------------------
    // round-trip / cache-hit / 重复初始化
    // ------------------------------------------------------------------

    [Fact]
    public void RoundTrip_SecondService_CacheHit_NoXmlParsing()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        var state1 = s1.Initialize();
        Assert.Equal("full", state1.UpdateMode);
        Assert.Equal(env.Store.CachePath, state1.CachePath);
        Assert.True(state1.ActiveModsKnown);
        Assert.Equal("Mod Knife", s1.GetDefByDefName("Weapon_Knife").Label);

        // 同一缓存目录新建服务（模拟重启）→ cache-hit，不解析任何文件。
        var s2 = env.NewService();
        var state2 = s2.Initialize();
        Assert.Equal("cache-hit", state2.UpdateMode);
        Assert.Null(s2.LastParsedFiles);
        Assert.Equal(1, state2.DefCount);
        Assert.Equal(1, state2.GamePackCount);
        Assert.Equal(1, state2.LocalPackCount);
        Assert.Equal(0, state2.TemplateCount); // 布局无模板
        var db2 = s2.GetDatabase();
        Assert.Equal("Mod Knife", s2.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.ModA" }, db2.ContentPacks.Select(p => p.PackageId).ToArray());

        // 重复初始化（无变化）→ 仍 cache-hit。
        var state3 = s2.Initialize();
        Assert.Equal("cache-hit", state3.UpdateMode);
    }

    // ------------------------------------------------------------------
    // 文件内容变化 → 文件级增量，只重解析受影响文件
    // ------------------------------------------------------------------

    [Fact]
    public void ChangedFile_Incremental_ReparsesOnlyThatFile()
    {
        using var env = new TestEnv();
        var (_, modA) = WriteStandardLayout(env.Temp, env.GameDir);
        var thingsPath = Path.Combine(modA, "Defs", "Things.xml");

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);

        // 改写 ModA 的 Things.xml（内容 + mtime 均变化）。
        RewriteFile(thingsPath,
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Mod Knife v2</label><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef></Defs>""");

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Equal(new[] { "Defs/Things.xml" }, state.ChangedFiles);
        Assert.Empty(state.AddedFiles ?? new List<string>());
        Assert.Empty(state.RemovedFiles ?? new List<string>());
        Assert.Equal(new[] { "Defs/Things.xml" }, service.LastParsedFiles);
        var def = service.GetDefByDefName("Weapon_Knife");
        Assert.Equal("Mod Knife v2", def.Label);

        // 再次初始化（无变化）→ cache-hit。
        var state2 = service.Initialize();
        Assert.Equal("cache-hit", state2.UpdateMode);
    }

    // ------------------------------------------------------------------
    // 文件增/删 → 有效 Def 重算（回退次高来源）
    // ------------------------------------------------------------------

    [Fact]
    public void AddedRemovedFile_EffectiveDefRecalculated()
    {
        using var env = new TestEnv();
        var (_, modA) = WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);

        // 新增文件（键 "Defs/ZNew.xml" 排在 "Defs/Things.xml" 之后 → 新记录生效）。
        var newPath = WriteXml(env.Temp, modA, "Defs/ZNew.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>New Knife</label></ThingDef></Defs>""");

        var stateAdd = service.Initialize();
        Assert.Equal("incremental", stateAdd.UpdateMode);
        Assert.Equal(new[] { "Defs/ZNew.xml" }, stateAdd.AddedFiles);
        Assert.Empty(stateAdd.ChangedFiles ?? new List<string>());
        Assert.Empty(stateAdd.RemovedFiles ?? new List<string>());
        Assert.Equal(new[] { "Defs/ZNew.xml" }, service.LastParsedFiles);
        Assert.Equal("New Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(3, service.GetDatabase().DefsByDefName["Weapon_Knife"].Count); // Core + ModA×2

        // 删除 → 有效 Def 回退到原来源（同包原文件）。
        File.Delete(newPath);
        var stateRemove = service.Initialize();
        Assert.Equal("incremental", stateRemove.UpdateMode);
        Assert.Equal(new[] { "Defs/ZNew.xml" }, stateRemove.RemovedFiles);
        Assert.Empty(stateRemove.ChangedFiles ?? new List<string>());
        Assert.Empty(stateRemove.AddedFiles ?? new List<string>());
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(2, service.GetDatabase().DefsByDefName["Weapon_Knife"].Count); // Core + ModA
    }

    // ------------------------------------------------------------------
    // 模板变更 → 继承后代 label/父链/深度更新
    // ------------------------------------------------------------------

    [Fact]
    public void TemplateChange_PropagatesLabel_Chain_Depth()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(env.Temp, core, "Defs/Base.xml",
            """<Defs><ThingDef Name="BaseT"><label>Base Label</label></ThingDef></Defs>""");
        var modA = WriteMod(env.Temp, Path.Combine(env.GameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        var thingsPath = WriteXml(env.Temp, modA, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef Name="MidT"><label>Mid Label</label></ThingDef>
              <ThingDef ParentName="MidT"><defName>ChildDef</defName></ThingDef>
            </Defs>
            """);
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.ModA");

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();

        var before = service.GetDefByDefName("ChildDef");
        Assert.Equal(new[] { "MidT" }, before.ParentChain);
        Assert.Equal(1, before.InheritanceDepth);
        Assert.Equal("Mid Label", before.Label);

        // 修改模板：MidT 增加 ParentName="BaseT"（Core 模板，loadOrder 更小）。
        RewriteFile(thingsPath,
            """
            <Defs>
              <ThingDef Name="MidT" ParentName="BaseT"/>
              <ThingDef ParentName="MidT"><defName>ChildDef</defName></ThingDef>
            </Defs>
            """);

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Equal(new[] { "Defs/Things.xml" }, state.ChangedFiles);

        var after = service.GetDefByDefName("ChildDef");
        Assert.Equal(new[] { "BaseT", "MidT" }, after.ParentChain);
        Assert.Equal(2, after.InheritanceDepth);
        Assert.Equal("Base Label", after.Label);
        // 模板自身 label 也更新。
        var midT = service.GetTemplatesByName("MidT")[0];
        Assert.Equal("Base Label", midT.Label);
    }

    // ------------------------------------------------------------------
    // 内容包顺序变化 → 索引级更新（不解析 XML）
    // ------------------------------------------------------------------

    [Fact]
    public void PackOrderChange_IndexLevelUpdate_NoFileParsing()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir); // 初始 Core=0, ModA=1 → ModA 生效

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Equal("Author.ModA", service.GetDefByDefName("Weapon_Knife").Pack.PackageId);

        // 交换 ModsConfig 顺序：ModA=0, Core=1 → Core 生效（文件集合与内容均未变）。
        WriteModsConfig(env.Temp, env.GameDir, "Author.ModA", "ludeon.rimworld");

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Null(state.ChangedFiles);
        Assert.Null(state.AddedFiles);
        Assert.Null(state.RemovedFiles);
        Assert.Null(service.LastParsedFiles);

        var def = service.GetDefByDefName("Weapon_Knife");
        Assert.Equal("ludeon.rimworld", def.Pack.PackageId);
        Assert.Equal("Core Knife", def.Label);
        Assert.Equal(
            new[] { "Author.ModA", "ludeon.rimworld" },
            service.GetDatabase().ContentPacks.Select(p => p.PackageId).ToArray());

        // 顺序已持久化：再次初始化 → cache-hit。
        var state2 = service.Initialize();
        Assert.Equal("cache-hit", state2.UpdateMode);
    }

    // ------------------------------------------------------------------
    // forceRefresh → 全量重建
    // ------------------------------------------------------------------

    [Fact]
    public void ForceRefresh_FullRebuild_ThenCacheHit()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        var hit1 = service.Initialize();
        Assert.Equal("cache-hit", hit1.UpdateMode);

        var state = service.Initialize(forceRefresh: true);
        Assert.Equal("full", state.UpdateMode);
        Assert.Equal(1, state.DefCount);
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);

        // 重写后缓存再次命中。
        var hit2 = service.Initialize();
        Assert.Equal("cache-hit", hit2.UpdateMode);
    }

    // ------------------------------------------------------------------
    // 损坏缓存 → 全量重建
    // ------------------------------------------------------------------

    [Fact]
    public void CorruptedCache_FallsBackToFullRebuild()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.True(env.Store.Has("1.5"));

        // 破坏缓存文件（写入垃圾字节，同时清掉 WAL 边车文件，模拟缓存整体损坏）。
        File.WriteAllBytes(env.Store.CachePath, "GARBAGE_NOT_A_SQLITE_DB".Select(c => (byte)c).ToArray());
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = env.Store.CachePath + suffix;
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }

        // Has / TryReadStoredFingerprint 容错返回 false/null。
        Assert.False(env.Store.Has("1.5"));
        Assert.Null(env.Store.TryReadStoredFingerprint("1.5"));

        // 全量重建成功。
        var state = service.Initialize();
        Assert.Equal("full", state.UpdateMode);
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.True(env.Store.Has("1.5"));

        // 重建后的缓存可正常命中。
        var hit = service.Initialize();
        Assert.Equal("cache-hit", hit.UpdateMode);
    }

    // ------------------------------------------------------------------
    // DefCacheStore 低层 API（指纹读取 / 删除）
    // ------------------------------------------------------------------

    [Fact]
    public void PatchPersistence_RoundTripThroughCache()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(env.Temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef></Defs>""");
        var modP = WriteMod(env.Temp, Path.Combine(env.GameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(env.Temp, modP, "Patches/All.xml",
            """
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xPath>Defs/ThingDef[defName="Weapon_Knife"]/statBases</xPath>
                <value><li><MoveSpeed>9</MoveSpeed></li></value>
              </Operation>
              <Operation Class="Verse.PatchOperationReplace">
                <xPath>Defs/ThingDef</xPath>
                <value><li>other</li></value>
              </Operation>
            </Patch>
            """);
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.Patch");

        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        s1.Initialize();
        var full = s1.GetPatchesForDef("Weapon_Knife", limit: 5);
        Assert.Equal(2, full.Total);
        Assert.Equal(1, full.DefNameLevelCount);
        Assert.Equal(1, full.TypeLevelCount);
        Assert.Equal("PatchOperationAdd", full.Patches[0].Operation);
        Assert.Equal(new[] { "Weapon_Knife" }, full.Patches[0].MatchedDefNames.ToArray());

        // 缓存命中路径（不解析 XML）：补丁记录与 xpath/defName/类型索引完全还原。
        var s2 = env.NewService();
        var state = s2.Initialize();
        Assert.Equal("cache-hit", state.UpdateMode);
        var cached = s2.GetPatchesForDef("Weapon_Knife", limit: 5);
        Assert.Equal(full.Total, cached.Total);
        Assert.Equal(full.DefNameLevelCount, cached.DefNameLevelCount);
        Assert.Equal(full.TypeLevelCount, cached.TypeLevelCount);
        Assert.Equal("PatchOperationAdd", cached.Patches[0].Operation);
        Assert.Equal(new[] { "Weapon_Knife" }, cached.Patches[0].MatchedDefNames.ToArray());
        Assert.Equal(new[] { "ThingDef" }, cached.Patches[0].MatchedTypes.ToArray());
        Assert.Single(cached.Patches[0].XPaths);
    }

    [Fact]
    public void Incremental_PatchIndex_RebuiltForCacheHit()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        var thingsPath = WriteXml(env.Temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef></Defs>""");
        var modP = WriteMod(env.Temp, Path.Combine(env.GameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        var patchPath = WriteXml(env.Temp, modP, "Patches/All.xml",
            """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="Weapon_Knife"]/label</xPath><value>x</value></Operation></Patch>""");
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.Patch");

        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        s1.Initialize();
        Assert.Equal(1, s1.GetPatchesForDef("Weapon_Knife").DefNameLevelCount);

        // 改补丁目标为 Sword + 新增 Sword def → 文件级增量（changed 补丁按全量 defs 重算并重写索引）。
        RewriteFile(thingsPath,
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef><ThingDef><defName>Weapon_Sword</defName><label>Sword</label></ThingDef></Defs>""");
        RewriteFile(patchPath,
            """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="Weapon_Sword"]/label</xPath><value>s</value></Operation></Patch>""");

        var state = s1.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Equal(1, s1.GetPatchesForDef("Weapon_Sword").DefNameLevelCount);
        Assert.Equal(0, s1.GetPatchesForDef("Weapon_Knife").DefNameLevelCount);

        // 重启（新服务实例 + 同缓存）→ cache-hit 读到重算后的补丁关联。
        var s2 = env.NewService();
        Assert.Equal("cache-hit", s2.Initialize().UpdateMode);
        Assert.Equal(1, s2.GetPatchesForDef("Weapon_Sword").DefNameLevelCount);
        Assert.Equal(0, s2.GetPatchesForDef("Weapon_Knife").DefNameLevelCount);
    }

    [Fact]
    public void Store_FingerprintReadAndDelete()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();

        var fp = env.Store.TryReadStoredFingerprint("1.5");
        Assert.NotNull(fp);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.ModA" }, fp!.ContentPackOrder);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.ModA" }, fp.ActiveOrder);
        Assert.Equal(2, fp.Files.Count); // Core 1 + ModA 1
        var modFile = fp.Files.Single(f => f.PackId == "Author.ModA");
        Assert.Equal("Defs/Things.xml", modFile.Key);
        Assert.True(modFile.Length > 0);
        Assert.False(modFile.IsPatch);

        // 不存在的版本 → null。
        Assert.Null(env.Store.TryReadStoredFingerprint("9.9"));

        // Delete 删除该版本全部数据。
        env.Store.Delete("1.5");
        Assert.False(env.Store.Has("1.5"));
        Assert.Null(env.Store.TryReadStoredFingerprint("1.5"));
    }

    [Fact]
    public void Store_ApplyFileChanges_RowLevelSemantics()
    {
        using var env = new TestEnv();
        var (_, modA) = WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();

        // 直接向存储追加一个文件的变化（行级语义）。
        var added = new FileChange
        {
            PackId = "Author.ModA",
            File = "Defs/Extra.xml",
            Kind = ChangeKind.Added,
            Fingerprint = new FileFingerprint
            {
                PackId = "Author.ModA",
                Key = "Defs/Extra.xml",
                Path = Path.Combine(modA, "Defs", "Extra.xml"),
                Length = 10,
                MtimeUtcTicks = DateTime.UtcNow.Ticks,
                IsPatch = false
            },
            Defs = new List<DefRecord>
            {
                new()
                {
                    DefName = "Extra_Def",
                    Name = null,
                    Type = "ThingDef",
                    Pack = service.GetDatabase().ContentPacks.Single(p => p.PackageId == "Author.ModA"),
                    File = "Defs/Extra.xml",
                    FilePath = Path.Combine(modA, "Defs", "Extra.xml"),
                    OwnLabel = "Extra",
                    ParentName = null,
                    IsAbstract = false,
                    MayRequire = null,
                    RawXml = """<ThingDef><defName>Extra_Def</defName><label>Extra</label></ThingDef>""",
                    Seq = 0
                }
            }
        };

        env.Store.ApplyFileChanges("1.5", new[] { added });

        var fp = env.Store.TryReadStoredFingerprint("1.5")!;
        Assert.Contains(fp.Files, f => f.Key == "Defs/Extra.xml");
        var rows = env.Store.ReadAllRows("1.5");
        Assert.Contains(rows.Defs, d => d.DefName == "Extra_Def");
    }

    // ------------------------------------------------------------------
    // 懒加载（查询工具自动初始化）：缓存优先
    // ------------------------------------------------------------------

    /// <summary>
    /// 重启后不经显式 Initialize，直接查询（懒加载）→ 应走缓存命中路径，不解析任何 XML 文件。
    /// 这是「重启后懒加载性能」的行为级保障：缓存命中时解析文件数为 0（慢的是一致性开销，不是 XML 解析）。
    /// </summary>
    [Fact]
    public void LazyLoad_AfterRestart_UsesCache_NoXmlParsing()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        // 第一次初始化：全量构建并写入缓存。
        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        Assert.Equal("full", s1.Initialize().UpdateMode);

        // 模拟重启：同一缓存目录新建服务，不经 Initialize 直接查询。
        var s2 = env.NewService();
        Assert.Null(s2.LastParsedFiles); // 尚未做任何构建

        var def = s2.GetDefByDefName("Weapon_Knife");
        Assert.NotNull(def);
        Assert.Equal("Mod Knife", def.Label);          // 结果正确（ModA 后加载覆盖 Core）
        Assert.Equal("Author.ModA", def.Pack.PackageId);
        Assert.Null(s2.LastParsedFiles);               // 懒加载命中缓存：解析文件数为 0

        // 懒加载后的数据库可继续正常查询（内存命中）。
        Assert.Equal("Mod Knife", s2.GetDefByDefName("Weapon_Knife").Label);
    }

    /// <summary>无缓存存储（测试/纯内存场景）→ 懒加载走全量构建（会解析文件）。</summary>
    [Fact]
    public void LazyLoad_WithoutCacheStore_FullBuildParsesFiles()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods); // 无 cacheStore
        var def = service.GetDefByDefName("Weapon_Knife");

        Assert.NotNull(def);
        Assert.Equal("Mod Knife", def.Label);
        Assert.NotNull(service.LastParsedFiles);       // 全量构建解析了文件
        Assert.Contains("Defs/Things.xml", service.LastParsedFiles);
    }

    /// <summary>缓存缺失（首次使用）→ 懒加载全量构建并写入缓存，之后重启可缓存命中。</summary>
    [Fact]
    public void LazyLoad_CacheMissing_BuildsAndPersists()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);
        Assert.False(env.Store.Has("1.5")); // 缓存尚不存在

        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        var def = s1.GetDefByDefName("Weapon_Knife"); // 懒加载：未命中 → 全量构建
        Assert.NotNull(def);
        Assert.Equal("Mod Knife", def.Label);
        Assert.NotNull(s1.LastParsedFiles);
        Assert.True(env.Store.Has("1.5")); // 构建结果已写入缓存

        // 重启后 → cache-hit。
        var s2 = env.NewService();
        Assert.Equal("cache-hit", s2.Initialize().UpdateMode);
        Assert.Null(s2.LastParsedFiles);
        Assert.Equal("Mod Knife", s2.GetDefByDefName("Weapon_Knife").Label);
    }

    /// <summary>懒加载结果与显式 Initialize 后的结果一致（继承合并 XML 等价）。</summary>
    [Fact]
    public void LazyLoad_ResultConsistentWithExplicitInitialize()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        var lazy = s1.GetDefByDefName("Weapon_Knife");      // 懒加载
        var lazyXml = s1.GetResolvedXml(lazy)?.ToString();

        s1.Initialize();                                     // 显式初始化（缓存命中）
        var explicitDef = s1.GetDefByDefName("Weapon_Knife");
        var explicitXml = s1.GetResolvedXml(explicitDef)?.ToString();

        Assert.Equal(explicitDef.Label, lazy.Label);
        Assert.Equal(explicitDef.ParentChain, lazy.ParentChain);
        Assert.Equal(explicitXml, lazyXml);
    }

    // ------------------------------------------------------------------
    // 查询默认只查已激活内容（includeInactive 与查询隔离）
    // ------------------------------------------------------------------

    /// <summary>构造 Core（激活）+ ModA（激活）+ ModB（未激活，不在 ModsConfig）布局。</summary>
    private static string WriteInactiveModLayout(TempFolder temp, string gameDir)
    {
        WriteStandardLayout(temp, gameDir);
        var modB = WriteMod(temp, Path.Combine(gameDir, "Mods"), "ModB", "Author.ModB", "Mod B");
        WriteXml(temp, modB, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Dagger</defName><label>Dagger</label></ThingDef></Defs>""");
        return modB;
    }

    /// <summary>显式 includeInactive=true 初始化后，查询（GetDatabase）仍只返回已激活内容。</summary>
    [Fact]
    public void Query_AfterInactiveInitialize_ReturnsOnlyActiveContent()
    {
        using var env = new TestEnv();
        WriteInactiveModLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);

        // 显式包含未激活：DefCount=2（Weapon_Knife 唯一 defName + ModB 的 Weapon_Dagger）。
        var stateInc = service.Initialize(includeInactive: true);
        Assert.Equal(2, stateInc.DefCount);

        // 查询路径固定「仅激活」：未激活 mod 的 Def 不可见，激活 Def 正常可见。
        Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("Weapon_Dagger"));
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(
            new[] { "ludeon.rimworld", "Author.ModA" },
            service.GetDatabase().ContentPacks.Select(p => p.PackageId).ToArray());

        // 再次显式 includeInactive=true → 仍含未激活内容（两种模式在缓存中各自正确）。
        var stateInc2 = service.Initialize(includeInactive: true);
        Assert.Equal(2, stateInc2.DefCount);
    }

    /// <summary>查询方法支持 includeInactive=true：显式传入后可见未激活 mod 的 Def/类型/语言。</summary>
    [Fact]
    public void Query_WithIncludeInactive_SeesInactiveContent()
    {
        using var env = new TestEnv();
        WriteInactiveModLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize(includeInactive: true);

        // 未激活 ModB 的 Def：默认不可见，显式 includeInactive=true 可见。
        Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("Weapon_Dagger"));
        Assert.Equal("Dagger", service.GetDefByDefName("Weapon_Dagger", includeInactive: true).Label);

        // ListDefsByType / ListDefTypes：includeInactive=true 时纳入未激活来源。
        var defsByType = service.ListDefsByType("ThingDef", version: null, includeInactive: true);
        Assert.Contains("Weapon_Dagger", defsByType.DefNames);
        var defsByTypeActive = service.ListDefsByType("ThingDef");
        Assert.DoesNotContain("Weapon_Dagger", defsByTypeActive.DefNames);

        var defTypes = service.ListDefTypes(includeInactive: true);
        Assert.Contains("ThingDef", defTypes.Types);

        // SearchDefs：includeInactive=true 时搜索命中未激活 Def。
        var search = service.SearchDefs("Weapon_Dagger", limit: 10, includeInactive: true);
        Assert.Contains(search.Items, m => m.Def.DefName == "Weapon_Dagger");
    }

    /// <summary>重启后懒加载查询：即使缓存是 includeInactive=true 写入的，查询也只返回已激活内容。</summary>
    [Fact]
    public void LazyLoad_AfterInactiveCache_ReturnsOnlyActiveContent()
    {
        using var env = new TestEnv();
        WriteInactiveModLayout(env.Temp, env.GameDir);

        // 以 includeInactive=true 构建并写入缓存（含未激活 ModB）。
        var s1 = new DefCatalogService(env.Locator, env.Mods, env.Store);
        Assert.Equal(2, s1.Initialize(includeInactive: true).DefCount);

        // 模拟重启：懒加载查询 → 仅激活内容。
        var s2 = env.NewService();
        Assert.Throws<ToolErrorException>(() => s2.GetDefByDefName("Weapon_Dagger"));
        Assert.Equal("Mod Knife", s2.GetDefByDefName("Weapon_Knife").Label);

        // 两种模式分开缓存：懒加载查询全量构建了「仅激活」缓存，显式 Initialize 状态一致
        // （含未激活的缓存仍保留在 "#inactive" 键下，不被覆盖）。
        Assert.Equal(1, s2.Initialize().DefCount);
        Assert.Throws<ToolErrorException>(() => s2.GetDefByDefName("Weapon_Dagger"));
    }

    // ------------------------------------------------------------------
    // 增量更新边缘情况
    // ------------------------------------------------------------------

    /// <summary>
    /// 文件级增量 + 内容包顺序同时变化：ApplyFileChanges 与 UpdateContentPacksAndMeta 都要执行
    /// （Initialize 文件级分支尾部 packOrderChanged 时补写内容包/元数据）。
    /// </summary>
    [Fact]
    public void FileChangeAndPackOrderChange_CombinedIncremental()
    {
        using var env = new TestEnv();
        var (_, modA) = WriteStandardLayout(env.Temp, env.GameDir); // 初始 Core=0, ModA=1 → ModA 生效

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Equal("Author.ModA", service.GetDefByDefName("Weapon_Knife").Pack.PackageId);

        // 同时发生：ModA 文件内容变化（新增 Def）+ ModsConfig 顺序交换（Core 后加载生效）。
        RewriteFile(Path.Combine(modA, "Defs", "Things.xml"),
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Mod Knife v2</label></ThingDef><ThingDef><defName>Weapon_Dagger</defName><label>Dagger</label></ThingDef></Defs>""");
        WriteModsConfig(env.Temp, env.GameDir, "Author.ModA", "ludeon.rimworld"); // ModA=0, Core=1

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        // 文件级产物：changed 文件被重解析。
        Assert.Equal(new[] { "Defs/Things.xml" }, state.ChangedFiles);
        Assert.Empty(state.AddedFiles ?? new List<string>());
        Assert.Empty(state.RemovedFiles ?? new List<string>());
        Assert.Equal(new[] { "Defs/Things.xml" }, service.LastParsedFiles);
        // 内容包顺序变化产物：新顺序已持久化并生效。
        Assert.Equal(
            new[] { "Author.ModA", "ludeon.rimworld" },
            service.GetDatabase().ContentPacks.Select(p => p.PackageId).ToArray());
        // 顺序交换 → Weapon_Knife 生效来源回退到 Core；文件变化 → 新增 Def 可见。
        Assert.Equal("ludeon.rimworld", service.GetDefByDefName("Weapon_Knife").Pack.PackageId);
        Assert.Equal("Core Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal("Author.ModA", service.GetDefByDefName("Weapon_Dagger").Pack.PackageId);
        Assert.Equal("Dagger", service.GetDefByDefName("Weapon_Dagger").Label);

        // 顺序已持久化：再次初始化 → cache-hit。
        Assert.Equal("cache-hit", service.Initialize().UpdateMode);
    }

    /// <summary>
    /// 模板变化走内存复用增量路径（reusedPrevDb）时，须失效全部 Resolved 缓存
    /// （未变文件中的 Def 是共享实例，其 Resolved 若未清空会返回旧继承结果）。
    /// </summary>
    [Fact]
    public void TemplateChange_MemoryReuse_ResolvedXmlRefreshed()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(env.Temp, core, "Defs/Base.xml",
            """<Defs><ThingDef Name="BaseT"><label>Base Label</label></ThingDef></Defs>""");
        var modA = WriteMod(env.Temp, Path.Combine(env.GameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        WriteXml(env.Temp, modA, "Defs/Templates.xml",
            """<Defs><ThingDef Name="MidT"><label>Mid Label</label></ThingDef></Defs>""");
        // ChildDef 在独立（不变化）的文件中：增量重建时是共享实例，继承链挂在 MidT 上。
        WriteXml(env.Temp, modA, "Defs/Child.xml",
            """<Defs><ThingDef ParentName="MidT"><defName>ChildDef</defName></ThingDef></Defs>""");
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.ModA");

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();

        var before = service.GetDefByDefName("ChildDef");
        var beforeXml = service.GetResolvedXml(before)!.ToString();
        Assert.Contains("Mid Label", beforeXml);

        // 修改模板：MidT 增加 ParentName="BaseT" 且去掉自身 label。
        RewriteFile(Path.Combine(modA, "Defs", "Templates.xml"),
            """<Defs><ThingDef Name="MidT" ParentName="BaseT"/></Defs>""");

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Equal(new[] { "Defs/Templates.xml" }, state.ChangedFiles);
        Assert.Equal(new[] { "Defs/Templates.xml" }, service.LastParsedFiles);

        // 共享 DefRecord 的 Resolved 缓存已失效：同一实例重新解析出新的继承结果。
        var afterXml = service.GetResolvedXml(before)!.ToString();
        Assert.DoesNotContain("Mid Label", afterXml);
        Assert.Contains("Base Label", afterXml);
        Assert.Equal(new[] { "BaseT", "MidT" }, service.GetDefByDefName("ChildDef").ParentChain);
        Assert.Equal("Base Label", service.GetDefByDefName("ChildDef").Label);
        // Child.xml 未变，仍是同一 DefRecord 实例（内存复用）。
        Assert.Same(before, service.GetDefByDefName("ChildDef"));
    }

    /// <summary>
    /// 纯删除（removed-only）增量：删除唯一来源文件 → Def 消失、补丁关联失效；
    /// 无 changed/added 时 LastParsedFiles 为空列表（非 null）；重新添加后 Def 与补丁关联恢复。
    /// </summary>
    [Fact]
    public void RemoveOnlySourceFile_DefDisappears_LastParsedFilesEmpty()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        var thingsPath = WriteXml(env.Temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef></Defs>""");
        var modP = WriteMod(env.Temp, Path.Combine(env.GameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(env.Temp, modP, "Patches/All.xml",
            """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="Weapon_Knife"]/label</xPath><value>x</value></Operation></Patch>""");
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.Patch");

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.NotNull(service.GetDefByDefName("Weapon_Knife"));
        Assert.Equal(1, service.GetPatchesForDef("Weapon_Knife").DefNameLevelCount);

        // 删除唯一来源文件 → def 消失；纯删除无解析文件 → LastParsedFiles 为空列表（非 null）。
        File.Delete(thingsPath);
        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Equal(new[] { "Defs/Things.xml" }, state.RemovedFiles);
        Assert.Empty(state.ChangedFiles ?? new List<string>());
        Assert.Empty(state.AddedFiles ?? new List<string>());
        Assert.Empty(service.LastParsedFiles!); // 纯删除：空列表（非 null），区别于索引级更新的 null
        Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("Weapon_Knife"));
        Assert.Throws<ToolErrorException>(() => service.GetPatchesForDef("Weapon_Knife"));
        Assert.False(service.GetDatabase().DefsByDefName.ContainsKey("Weapon_Knife"));

        // 重新添加 → def 恢复，补丁关联（定向重算）恢复。
        WriteXml(env.Temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef></Defs>""");
        var state2 = service.Initialize();
        Assert.Equal("incremental", state2.UpdateMode);
        Assert.Equal(new[] { "Defs/Things.xml" }, state2.AddedFiles);
        Assert.Empty(state2.ChangedFiles ?? new List<string>());
        Assert.Empty(state2.RemovedFiles ?? new List<string>());
        Assert.Equal("Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(1, service.GetPatchesForDef("Weapon_Knife").DefNameLevelCount);

        // 最终状态 → cache-hit。
        Assert.Equal("cache-hit", service.Initialize().UpdateMode);
    }

    /// <summary>
    /// 激活顺序变化但文件未变（ModsConfig 引用了未安装 mod）→ 走索引级更新（不解析 XML），
    /// 与内容包顺序变化的索引级更新为同一分支但由 activeOrderChanged 触发。
    /// </summary>
    [Fact]
    public void ActiveOrderChangeWithoutFileChange_IndexLevelUpdate()
    {
        using var env = new TestEnv();
        WriteStandardLayout(env.Temp, env.GameDir);

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);

        // ModsConfig 追加一个未安装 mod 的条目：激活顺序变化，但文件集合与内容包顺序均不变。
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld", "Author.ModA", "Missing.Mod");

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Null(state.ChangedFiles);
        Assert.Null(state.AddedFiles);
        Assert.Null(state.RemovedFiles);
        Assert.Null(service.LastParsedFiles); // 不解析任何 XML

        // 内容包顺序未变：Def 结果与顺序不变。
        Assert.Equal("Mod Knife", service.GetDefByDefName("Weapon_Knife").Label);
        Assert.Equal(
            new[] { "ludeon.rimworld", "Author.ModA" },
            service.GetDatabase().ContentPacks.Select(p => p.PackageId).ToArray());

        // 新的激活顺序已持久化：再次初始化 → cache-hit。
        Assert.Equal("cache-hit", service.Initialize().UpdateMode);
    }

    /// <summary>
    /// 新增语言目录（语言文件 Added）→ languageChanged → ParseAllLanguages 重解析全部语言文件，
    /// 新语言与 Keyed 条目生效并落库（重启后 cache-hit 仍可见）。
    /// </summary>
    [Fact]
    public void AddedLanguageDir_NewLanguageAppears_Incremental()
    {
        using var env = new TestEnv();
        var core = WriteGamePack(env.Temp, env.GameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(env.Temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef></Defs>""");
        // 初始仅 English（需要任意 Keyed 文件使其成为已发现语言）。
        var coreDir = Path.Combine(env.GameDir, "Data", "Core");
        Directory.CreateDirectory(Path.Combine(coreDir, "Languages", "English"));
        WriteXml(env.Temp, core, "Languages/English/Keyed/UI.xml",
            "<LanguageData><Greeting>Hello</Greeting></LanguageData>");
        WriteModsConfig(env.Temp, env.GameDir, "ludeon.rimworld");

        var service = new DefCatalogService(env.Locator, env.Mods, env.Store);
        service.Initialize();
        Assert.Single(service.GetLanguages(null));

        // 新增语言目录（Deutsch）：语言文件 Added → 语言级增量。
        WriteXml(env.Temp, core, "Languages/Deutsch/Keyed/UI.xml",
            "<LanguageData><Greeting>Hallo</Greeting></LanguageData>");

        var state = service.Initialize();
        Assert.Equal("incremental", state.UpdateMode);
        Assert.Contains(state.AddedFiles ?? new List<string>(), f => f.Contains("Deutsch/Keyed/UI.xml"));
        Assert.Empty(state.ChangedFiles ?? new List<string>());
        Assert.Empty(state.RemovedFiles ?? new List<string>());

        var langs = service.GetLanguages(null);
        Assert.Equal(2, langs.Count);
        var deutsch = langs.First(l => l.FolderName == "Deutsch");
        Assert.True(deutsch.FriendlyNameEnglish == "Deutsch");
        var (items, total) = service.SearchKeyed("Hallo", null, deutsch, 5);
        Assert.Equal(1, total);
        Assert.Equal("Hallo", items[0].Entry.Value);

        // 语言与 Keyed 已落库：重启后 cache-hit 仍可见。
        var s2 = env.NewService();
        Assert.Equal("cache-hit", s2.Initialize().UpdateMode);
        var d2 = s2.GetLanguages(null).First(l => l.FolderName == "Deutsch");
        var (items2, total2) = s2.SearchKeyed("Hallo", null, d2, 5);
        Assert.Equal(1, total2);
        Assert.Equal("Hallo", items2[0].Entry.Value);
    }
}
