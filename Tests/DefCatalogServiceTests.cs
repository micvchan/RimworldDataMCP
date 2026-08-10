using System.Xml.Linq;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>DefCatalogService 数据库构建管线与查询 API 测试（SubTask 3.7）。</summary>
public class DefCatalogServiceTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // ------------------------------------------------------------------
    // 测试环境构造
    // ------------------------------------------------------------------

    private (DefCatalogService Service, ModCatalogService Mods, string GameDir) CreateService(string gameVersion = "1.5.4104")
    {
        var gameDir = _temp.CreateDir("game");
        _temp.CreateFileIn(gameDir, "Version.txt", gameVersion);
        var workshopDir = _temp.CreateDir("workshop");
        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            WorkshopDir = workshopDir,
            UserDataDirOverride = Path.Combine(_temp.Path, "no-user-data"),
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var locator = new RimworldLocator(options);
        var mods = new ModCatalogService(locator);
        return (new DefCatalogService(locator, mods), mods, gameDir);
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

    private static void WriteXml(TempFolder temp, string packDir, string relativePath, string content)
        => temp.CreateFileIn(packDir, relativePath, content);

    // ------------------------------------------------------------------
    // 来源覆盖与有效 Def
    // ------------------------------------------------------------------

    [Fact]
    public void EffectiveDef_ModWithHigherLoadOrderWins()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Core Knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef></Defs>""");
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        WriteXml(_temp, modA, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Mod Knife</label><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.ModA"); // Core=0, ModA=1

        var db = service.GetDatabase();
        // 忽略大小写查找；(类型, defName) 复合键，loadOrder 大者（ModA）生效。
        var def = db.EffectiveDefs[new DefTypeNameKey("ThingDef", "WEAPON_KNIFE")];
        Assert.Equal("Author.ModA", def.Pack.PackageId);
        Assert.Equal("Mod Knife", def.Label);
        Assert.Equal(1, db.Stats.DefCount); // 同一 defName 多来源合并为 1 个有效 Def

        // DefsByDefName 保留全部来源，按 (loadOrder, File) 升序。
        var all = db.DefsByDefName["Weapon_Knife"];
        Assert.Equal(2, all.Count);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.ModA" }, all.Select(d => d.Pack.PackageId).ToArray());

        // 查询 API 大小写不敏感。
        Assert.Same(def, service.GetDefByDefName("weapon_knife"));
    }

    [Fact]
    public void EffectiveDefs_CrossTypeSameDefName_Independent()
    {
        // RimWorld 语义：defName 仅在同一 Def 类型内唯一，不同类型可重名（如 BiomeDef/FeatureDef 同为 TemperateForest）。
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Biomes.xml",
            """<Defs><BiomeDef><defName>SharedName</defName><label>shared biome</label></BiomeDef></Defs>""");
        WriteXml(_temp, core, "Defs/Features.xml",
            """<Defs><FeatureDef><defName>SharedName</defName><label>shared feature</label></FeatureDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        var db = service.GetDatabase();
        // 两个类型的同名 Def 各自独立生效。
        Assert.True(db.EffectiveDefs.ContainsKey(new DefTypeNameKey("BiomeDef", "SharedName")));
        Assert.True(db.EffectiveDefs.ContainsKey(new DefTypeNameKey("FeatureDef", "SharedName")));
        Assert.Equal(2, db.Stats.DefCount); // 跨类型同名按 2 个有效 Def 计数
        // 各自归入所属类型的 defName 列表。
        Assert.Contains("SharedName", db.DefNamesByType["BiomeDef"]);
        Assert.Contains("SharedName", db.DefNamesByType["FeatureDef"]);

        // 未指定 type 时歧义 → def_ambiguous。
        var ex = Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("SharedName"));
        Assert.Equal("def_ambiguous", ex.Code);
        // 指定 type 精确解析。
        Assert.Equal("BiomeDef", service.GetDefByDefName("SharedName", type: "BiomeDef").Type);
        Assert.Equal("FeatureDef", service.GetDefByDefName("SharedName", type: "FeatureDef").Type);
        // 指定不存在的类型 → def_not_found（附实际类型提示）。
        var ex2 = Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("SharedName", type: "HediffDef"));
        Assert.Equal("def_not_found", ex2.Code);
        Assert.Contains("BiomeDef", ex2.Message);
    }

    [Fact]
    public void XPathQuery_CrossTypeSameDefName_ResolvesToMatchedType()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Biomes.xml",
            """<Defs><BiomeDef><defName>SharedName</defName><label>shared biome</label></BiomeDef></Defs>""");
        WriteXml(_temp, core, "Defs/Features.xml",
            """<Defs><FeatureDef><defName>SharedName</defName><label>shared feature</label></FeatureDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        // xpath 命中哪个类型就返回该类型的有效 Def，不再跨类型漂移。
        var biome = service.QueryDefsByXPath("""Defs/BiomeDef[defName="SharedName"]""");
        Assert.Single(biome.Defs);
        Assert.Equal("BiomeDef", biome.Defs[0].Type);

        var feature = service.QueryDefsByXPath("""Defs/FeatureDef[defName="SharedName"]""");
        Assert.Single(feature.Defs);
        Assert.Equal("FeatureDef", feature.Defs[0].Type);

        // 原始节点查询同样按命中类型过滤。
        var nodes = service.QueryTemplatesByXPath("""Defs/BiomeDef[defName="SharedName"]""");
        Assert.Single(nodes.Nodes);
        Assert.Equal("BiomeDef", nodes.Nodes[0].Type);
    }

    [Fact]
    public void EffectiveDef_GamePackWithHigherLoadOrderWins()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Core Knife</label></ThingDef></Defs>""");
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        WriteXml(_temp, modA, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Mod Knife</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "Author.ModA", "ludeon.rimworld"); // ModA=0, Core=1

        // 游戏包与 mod 同序：mod 先加载（loadOrder 0），Core 后加载（loadOrder 1）→ Core 生效。
        var def = service.GetDefByDefName("Weapon_Knife");
        Assert.Equal("ludeon.rimworld", def.Pack.PackageId);
        Assert.Equal("Core Knife", def.Label);
    }

    [Fact]
    public void DefName_ElementForm_RimWorld16FormatParsed()
    {
        // 真实 RimWorld 1.6 起 defName 为直接子元素（<defName>X</defName>）而非属性，
        // 抽象标记属性名为 Abstract="True"（回归：真实 1.6 数据此前解析出 defCount=0）。
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef Name="BaseGun" Abstract="True"><label>base gun</label></ThingDef><ThingDef ParentName="BaseGun"><defName>Gun_Knife</defName><label>knife</label></ThingDef></Defs>""");

        var db = service.GetDatabase();
        // 元素形式的 defName 应被识别（大小写不敏感查找）。
        var def = db.EffectiveDefs[new DefTypeNameKey("ThingDef", "gun_knife")];
        Assert.Equal("Gun_Knife", def.DefName);
        Assert.Equal("BaseGun", def.ParentName);
        Assert.Equal("knife", def.Label);
        Assert.Equal(1, db.Stats.DefCount);

        // 属性形式 defName 仍兼容（1.5 及以前）。
        var template = db.TemplatesByName["BaseGun"].Single();
        Assert.True(template.IsAbstract); // Abstract="True" 属性应被识别
    }

    // ------------------------------------------------------------------
    // 统一加载顺序
    // ------------------------------------------------------------------

    [Fact]
    public void LoadOrder_ActiveModOrderDeterminesLoadOrder_GameNotFixedFirst()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.A", "A");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModB", "Author.B", "B");
        WriteModsConfig(_temp, gameDir, "Author.B", "ludeon.rimworld", "Author.A");

        var db = service.GetDatabase();
        Assert.Equal(3, db.ContentPacks.Count);
        Assert.Equal(new[] { "Author.B", "ludeon.rimworld", "Author.A" }, db.ContentPacks.Select(p => p.PackageId).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, db.ContentPacks.Select(p => p.LoadOrder).ToArray());
        // 全部在 activeOrder 中 → 全部激活。
        Assert.All(db.ContentPacks, p => Assert.True(p.IsActive));
    }

    [Fact]
    public void LoadOrder_UnlistedModExcluded_IncludeInactiveAddsToTail()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.A", "A");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModC", "Author.C", "C"); // 未激活
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.A");

        var stateExclude = service.Initialize(includeInactive: false);
        Assert.Equal(1, stateExclude.GamePackCount);
        Assert.Equal(1, stateExclude.LocalPackCount);
        var dbExclude = service.GetDatabase();
        Assert.Equal(2, dbExclude.ContentPacks.Count);
        Assert.DoesNotContain(dbExclude.ContentPacks, p => p.PackageId == "Author.C");

        // includeInactive=true：未激活 mod 追加队尾（内部重载取含未激活的库；查询 API 默认仅激活）。
        var stateInclude = service.Initialize(includeInactive: true);
        Assert.Equal(2, stateInclude.LocalPackCount);
        var dbInclude = service.GetDatabase(version: null, includeInactive: true);
        Assert.Equal(3, dbInclude.ContentPacks.Count);
        var modC = dbInclude.ContentPacks.Single(p => p.PackageId == "Author.C");
        Assert.Equal(2, modC.LoadOrder); // 追加队尾
        Assert.False(modC.IsActive);
        Assert.True(stateInclude.ActiveModsKnown);
    }

    [Fact]
    public void LoadOrder_ModsConfigMissing_FallbackOrder()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ZMod", "Author.Z", "Z");
        WriteMod(_temp, Path.Combine(gameDir, "Mods"), "AMod", "Author.A", "A");
        var workshopDir = _temp.CreateDir("workshop");
        WriteMod(_temp, workshopDir, "WMod", "Author.W", "W");
        // 不写 ModsConfig.xml。

        var state = service.Initialize();
        Assert.False(state.ActiveModsKnown);
        var db = service.GetDatabase();
        // 兜底：游戏包（官方顺序）→ 本地 mod（目录名）→ 创意工坊 mod（目录名）。
        Assert.Equal(
            new[] { "ludeon.rimworld", "Author.A", "Author.Z", "Author.W" },
            db.ContentPacks.Select(p => p.PackageId).ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3 }, db.ContentPacks.Select(p => p.LoadOrder).ToArray());
        Assert.All(db.ContentPacks, p => Assert.True(p.IsActive));
        Assert.Equal(1, state.GamePackCount);
        Assert.Equal(2, state.LocalPackCount);
        Assert.Equal(1, state.WorkshopPackCount);
    }

    // ------------------------------------------------------------------
    // 继承 XML（跨包父节点）
    // ------------------------------------------------------------------

    [Fact]
    public void Inheritance_CrossPackParent_ResolvedXmlMergesCorrectly()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "TemplateA", "Author.TemplateA", "Template A");
        WriteXml(_temp, modA, "Defs/Base.xml",
            """<Defs><ThingDef Name="BaseWeapon" Abstract="true"><label>Base Weapon</label><statBases><MoveSpeed>1</MoveSpeed></statBases><comps><li>a</li></comps></ThingDef></Defs>""");
        var modB = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "DefB", "Author.DefB", "Def B");
        WriteXml(_temp, modB, "Defs/Weapon.xml",
            """<Defs><ThingDef ParentName="BaseWeapon"><defName>Weapon_X</defName><label>X</label><statBases Inherit="False"><MoveSpeed>5</MoveSpeed></statBases><comps><li>b</li></comps></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.TemplateA", "Author.DefB");

        var def = service.GetDefByDefName("Weapon_X");
        var resolved = service.GetResolvedXml(def)!;

        Assert.Equal("X", resolved.Element("label")!.Value);
        // Inherit="False" 整体替换：父的 statBases 被清空。
        var statBases = resolved.Element("statBases")!;
        Assert.Single(statBases.Elements());
        Assert.Equal("5", statBases.Element("MoveSpeed")!.Value);
        Assert.Null(statBases.Element("MeleeDodgeChance"));
        // li 追加：父与子的 li 均保留。
        Assert.Equal(new[] { "a", "b" }, resolved.Element("comps")!.Elements("li").Select(e => e.Value).ToArray());

        // 模板自身为父节点：ParentName 关联正确。
        Assert.Equal("BaseWeapon", def.ParentName);
        Assert.Equal(new[] { "BaseWeapon" }, def.ParentChain);
        Assert.Equal(1, def.InheritanceDepth);

        // 记忆化：再次调用返回同一实例。
        Assert.Same(resolved, service.GetResolvedXml(def));
    }

    // ------------------------------------------------------------------
    // 补丁查询
    // ------------------------------------------------------------------

    [Fact]
    public void Patches_DefNameAndTypeLevel_CountsAndOrdering()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>Knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef><ThingDef><defName>Weapon_Sword</defName><label>Sword</label></ThingDef></Defs>""");
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/All.xml",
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
              <Operation Class="PatchOperationAdd">
                <xPath>Defs/ThingDef[defName='Weapon_Sword']/label</xPath>
                <value>sword</value>
              </Operation>
            </Patch>
            """);
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        // defName 级（谓词命中）+ type 级（Defs/ThingDef）始终返回。
        var res = service.GetPatchesForDef("weapon_knife", limit: 5);
        Assert.Equal(2, res.Total);
        Assert.Equal(1, res.DefNameLevelCount);
        Assert.Equal(1, res.TypeLevelCount);
        Assert.Equal(2, res.Patches.Count);
        Assert.Equal("PatchOperationAdd", res.Patches[0].Operation);        // defName 级在前
        Assert.Equal("PatchOperationReplace", res.Patches[1].Operation);    // type 级在后
        Assert.Equal(new[] { "Author.Patch" }, res.Patches.Select(p => p.Pack.PackageId).Distinct().ToArray());

        // 其他 defName：defName 级命中（单引号谓词）+ type 级（无谓词的 Defs/ThingDef 补丁）。
        var sword = service.GetPatchesForDef("Weapon_Sword");
        Assert.Equal(2, sword.Total);
        Assert.Equal(1, sword.DefNameLevelCount);
        Assert.Equal(1, sword.TypeLevelCount);
        Assert.Equal("PatchOperationAdd", sword.Patches[0].Operation); // defName 级在前
        Assert.Equal("PatchOperationReplace", sword.Patches[1].Operation); // type 级在后

        // limit 截断。
        var limited = service.GetPatchesForDef("weapon_knife", limit: 1);
        Assert.Single(limited.Patches);
        Assert.Equal(2, limited.Total);
    }

    [Fact]
    public void Patches_TypeLevel_FilteredToActuallyAffecting()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef Name="ResourceBase"><label>resource</label><stuffProps><categories><li>Woody</li></categories></stuffProps></ThingDef>
              <ThingDef Name="PlantBase"><label>plant</label><stuffProps><categories><li>Plant</li></categories></stuffProps></ThingDef>
              <ThingDef ParentName="ResourceBase"><defName>Wood</defName><label>wood</label></ThingDef>
              <ThingDef ParentName="PlantBase"><defName>Tree</defName><label>tree</label></ThingDef>
            </Defs>
            """);
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/All.xml",
            """
            <Patch>
              <Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[@Name="ResourceBase"]/stuffProps</xPath><value>x</value></Operation>
              <Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[@Name="PlantBase"]/stuffProps</xPath><value>y</value></Operation>
            </Patch>
            """);
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        // Wood 继承 ResourceBase：只返回命中其祖先模板的补丁，PlantBase 的无关补丁被滤掉。
        var wood = service.GetPatchesForDef("Wood");
        Assert.Equal(1, wood.Total);
        Assert.Equal(0, wood.DefNameLevelCount);
        Assert.Equal(1, wood.TypeLevelCount);
        Assert.Equal("Defs/ThingDef[@Name=\"ResourceBase\"]/stuffProps", wood.Patches[0].XPaths.Single());

        // Tree 继承 PlantBase：反之。
        var tree = service.GetPatchesForDef("Tree");
        Assert.Equal(1, tree.Total);
        Assert.Equal("Defs/ThingDef[@Name=\"PlantBase\"]/stuffProps", tree.Patches[0].XPaths.Single());
    }

    [Fact]
    public void Patches_PatchFileStats_And_Fingerprint()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/A.xml", """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="A"]/label</xPath><value>x</value></Operation></Patch>""");
        WriteXml(_temp, modP, "Patches/B.xml", """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="A"]/label</xPath><value>y</value></Operation></Patch>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        var db = service.GetDatabase();
        Assert.Equal(2, db.Stats.PatchOperationCount);
        Assert.Equal(2, db.Stats.PatchFileCount); // 去重补丁文件数
        Assert.Equal(2, db.Fingerprint.Files.Count(f => f.IsPatch));
        Assert.Equal(2, db.Fingerprint.Files.Count); // 仅 PatchMod 的 2 个 Patches 文件（Core 无 Defs）
    }

    [Fact]
    public void Patches_MultiDefPredicate_MatchesBothDefNames()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_A</defName><label>A</label></ThingDef><ThingDef><defName>Weapon_B</defName><label>B</label></ThingDef></Defs>""");
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/All.xml",
            """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[defName="Weapon_A" or defName="Weapon_B"]/label</xPath><value>x</value></Operation></Patch>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        var forA = service.GetPatchesForDef("Weapon_A");
        Assert.Equal(1, forA.Total);
        Assert.Equal(1, forA.DefNameLevelCount);

        var forB = service.GetPatchesForDef("Weapon_B");
        Assert.Equal(1, forB.Total);
        Assert.Equal(1, forB.DefNameLevelCount);
    }

    [Fact]
    public void Patches_CodeResolvedXpath_ReportedButNotMatched()
    {
        // {DEF} 等占位符 xpath 由游戏运行时传给 C# 代码解析，静态无法判定作用 Def：
        // 不产生补丁关联（不出现在 patches 结果），但必须统计数量并给样例供 get_def_patches 提示。
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_Knife</defName><label>knife</label></ThingDef></Defs>""");
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/CS.xml",
            """
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xPath>{DEF}/statBases</xPath>
                <value><li><MoveSpeed>9</MoveSpeed></li></value>
              </Operation>
              <Operation Class="PatchOperationAdd">
                <xPath>Defs/ThingDef[defName="Weapon_Knife"]/label</xPath>
                <value>knife!</value>
              </Operation>
            </Patch>
            """);
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        // 占位符补丁不计入命中；正常补丁照常命中。
        var res = service.GetPatchesForDef("weapon_knife", limit: 5);
        Assert.Single(res.Patches);
        Assert.Equal(1, res.Total);
        Assert.Equal(1, res.DefNameLevelCount);

        // 占位符补丁被统计并给出样例。
        Assert.Equal(1, res.CodeResolvedPatchCount);
        var sample = Assert.Single(res.CodeResolvedSamples!);
        Assert.Equal("Author.Patch", sample.Pack.PackageId);
        Assert.Contains(sample.XPaths, x => DefCatalogService.HasCodeResolvedXpath(x));

        // 判定辅助：仅含 {…} 占位符的 xpath 为 true。
        Assert.True(DefCatalogService.HasCodeResolvedXpath("{DEF}/tools/li[label=\"head\"]"));
        Assert.True(DefCatalogService.HasCodeResolvedXpath("Defs/ThingDef[defName=\"X\"]/comps/li[Class=\"Comp_{DEF}\"]"));
        Assert.False(DefCatalogService.HasCodeResolvedXpath("Defs/ThingDef[defName=\"X\"]/statBases"));
    }

    [Fact]
    public void Patches_ConditionPredicate_SubsetIsDefNameLevel()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>Weapon_Slow</defName><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>
              <ThingDef><defName>Weapon_Fast</defName><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef>
            </Defs>
            """);
        var modP = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "PatchMod", "Author.Patch", "Patch");
        WriteXml(_temp, modP, "Patches/All.xml",
            """<Patch><Operation Class="PatchOperationAdd"><xPath>Defs/ThingDef[statBases/MoveSpeed > 5]</xPath><value>x</value></Operation></Patch>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Patch");

        var fast = service.GetPatchesForDef("Weapon_Fast");
        Assert.Equal(1, fast.DefNameLevelCount);
        Assert.Equal(0, fast.TypeLevelCount);

        var slow = service.GetPatchesForDef("Weapon_Slow");
        Assert.Equal(0, slow.Total);
    }

    // ------------------------------------------------------------------
    // 直接 xpath 检索（游戏式 SelectNodes）
    // ------------------------------------------------------------------

    [Fact]
    public void QueryDefsByXPath_MatchesMultipleDefs_TypeLevel_ModFilter_Limit()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>Weapon_Knife</defName><label>Knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>
              <ThingDef><defName>Weapon_Sword</defName><label>Sword</label><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef>
              <RecipeDef><defName>Recipe_Knife</defName></RecipeDef>
            </Defs>
            """);
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.ModA", "Mod A");
        WriteXml(_temp, modA, "Defs/More.xml",
            """<Defs><ThingDef><defName>Weapon_Dagger</defName><label>Dagger</label><statBases><MoveSpeed>9</MoveSpeed></statBases></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.ModA");

        // 条件命中子集（多 Def）。
        var multi = service.QueryDefsByXPath("Defs/ThingDef[statBases/MoveSpeed > 5]");
        Assert.Equal(2, multi.Total);
        // 命中的均为有效 Def（无 Name 属性）→ 模板计数为 0。
        Assert.Equal(0, multi.MatchedTemplateCount);
        var multiNames = multi.Defs.Select(d => d.DefName).ToList();
        Assert.Contains("Weapon_Sword", multiNames);
        Assert.Contains("Weapon_Dagger", multiNames);

        // 类型级：命中该类型全部 Def（含多个来源）。
        var typeLevel = service.QueryDefsByXPath("Defs/ThingDef");
        Assert.Equal(3, typeLevel.Total);

        // mod 后置过滤：只返回 Core 的 ThingDef。
        var modFiltered = service.QueryDefsByXPath("Defs/ThingDef", mod: "ludeon.rimworld");
        Assert.Equal(2, modFiltered.Total);
        Assert.All(modFiltered.Defs, d => Assert.Equal("ludeon.rimworld", d.Pack.PackageId));

        // limit 截断：total 不截断。
        var limited = service.QueryDefsByXPath("Defs/ThingDef", limit: 2);
        Assert.Equal(2, limited.Defs.Count);
        Assert.Equal(3, limited.Total);
    }

    [Fact]
    public void QueryDefsByXPath_UnknownMod_ThrowsModNotFound()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml", """<Defs><ThingDef><defName>Weapon_Knife</defName></ThingDef></Defs>""");

        var ex = Assert.Throws<ToolErrorException>(() => service.QueryDefsByXPath("Defs/ThingDef", mod: "No.Such.Mod"));
        Assert.Equal("mod_not_found", ex.Code);
    }

    [Fact]
    public void QueryDefsByXPath_InvalidXPath_ThrowsInvalidXpath()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml", """<Defs><ThingDef><defName>Weapon_Knife</defName></ThingDef></Defs>""");

        var ex = Assert.Throws<ToolErrorException>(() => service.QueryDefsByXPath("Defs/ThingDef["));
        Assert.Equal("invalid_xpath", ex.Code);
    }

    // ------------------------------------------------------------------
    // search_defs 评分排序（内存实现）
    // ------------------------------------------------------------------

    [Fact]
    public void Search_RanksExactOverPrefixOverContains()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef>
              <ThingDef><defName>Knife</defName><label>Combat Knife</label></ThingDef>
              <ThingDef><defName>KnifeSharpener</defName><label>Sharpener</label></ThingDef>
              <ThingDef><defName>Sword</defName><label>Knife of the Sword</label></ThingDef>
              <RecipeDef><defName>Recipe_Knife</defName><label>Make Knife</label></RecipeDef>
            </Defs>
            """);
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        var r = service.SearchDefs("knife", limit: 10);
        Assert.Equal(5, r.Total);
        // defName 精确(100) > defName 前缀(80) > defName 包含(60, 同分按 defName 字典序) > label 包含(30)。
        Assert.Equal(
            new[] { "Knife", "KnifeSharpener", "Recipe_Knife", "Weapon_Knife", "Sword" },
            r.Items.Select(i => i.Def.DefName).ToArray());
        Assert.Equal(100, r.Items[0].Score);

        // 默认 limit=5 且全部命中时返回全部。
        var rDefault = service.SearchDefs("knife");
        Assert.Equal(5, rDefault.Items.Count);
    }

    [Fact]
    public void Search_TypeAndModFilters_AndRegex()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>Weapon_Knife</defName><label>Knife</label></ThingDef>
              <RecipeDef><defName>Recipe_Knife</defName><label>Make Knife</label></RecipeDef>
            </Defs>
            """);
        var modB = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModB", "Author.B", "B");
        WriteXml(_temp, modB, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Weapon_B</defName><label>Knife B</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.B");

        // type 过滤（忽略大小写）。
        var byType = service.SearchDefs("knife", type: "recipeDef");
        Assert.Single(byType.Items);
        Assert.Equal("Recipe_Knife", byType.Items[0].Def.DefName);

        // mod 过滤：PackageId 与 DirectoryName 均可。
        var byMod = service.SearchDefs("knife", mod: "ludeon.rimworld");
        Assert.Equal(2, byMod.Total);
        var byDir = service.SearchDefs("knife", mod: "ModB");
        Assert.Single(byDir.Items);
        Assert.Equal("Weapon_B", byDir.Items[0].Def.DefName);

        // 无效 mod → mod_not_found。
        var ex = Assert.Throws<ToolErrorException>(() => service.SearchDefs("knife", mod: "NoSuchPack"));
        Assert.Equal("mod_not_found", ex.Code);

        // 正则模式：label 命中与 defName 命中。
        var regex = service.SearchDefs("^Weapon", useRegex: true, limit: 10);
        Assert.Equal(2, regex.Total);
        Assert.Contains(regex.Items, i => i.Def.DefName == "Weapon_Knife");

        // 无效正则 → invalid_regex。
        var exRegex = Assert.Throws<ToolErrorException>(() => service.SearchDefs("[", useRegex: true));
        Assert.Equal("invalid_regex", exRegex.Code);
        Assert.NotEmpty(exRegex.Hints);

        // limit clamp。
        var clamped = service.SearchDefs("knife", limit: 999);
        Assert.Equal(3, clamped.Items.Count); // 总命中 3，clamp 上限 50 不影响
        Assert.Equal(3, clamped.Total);
    }

    // ------------------------------------------------------------------
    // list_defs_by_type
    // ------------------------------------------------------------------

    [Fact]
    public void ListByType_Listing_ModFilter_Paging_Errors()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>a_knife</defName><label>A</label></ThingDef>
              <ThingDef><defName>b_knife</defName><label>B</label></ThingDef>
              <RecipeDef><defName>r1</defName><label>R1</label></RecipeDef>
            </Defs>
            """);
        var modB = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModB", "Author.B", "B");
        WriteXml(_temp, modB, "Defs/Things.xml",
            """<Defs><ThingDef><defName>m_knife</defName><label>M</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.B");

        // 类型忽略大小写；defName 忽略大小写排序。
        var all = service.ListDefsByType("thingdef");
        Assert.Equal(3, all.Total);
        Assert.Equal(new[] { "a_knife", "b_knife", "m_knife" }, all.DefNames);

        // mod 过滤（包名）。
        var coreOnly = service.ListDefsByType("ThingDef", mod: "ludeon.rimworld");
        Assert.Equal(2, coreOnly.Total);
        Assert.Equal(new[] { "a_knife", "b_knife" }, coreOnly.DefNames);

        // limit/offset 分页。
        var page = service.ListDefsByType("ThingDef", limit: 2, offset: 1);
        Assert.Equal(3, page.Total);
        Assert.Equal(new[] { "b_knife", "m_knife" }, page.DefNames);

        // type_not_found。
        var exType = Assert.Throws<ToolErrorException>(() => service.ListDefsByType("NoType"));
        Assert.Equal("type_not_found", exType.Code);

        // mod_not_found。
        var exMod = Assert.Throws<ToolErrorException>(() => service.ListDefsByType("ThingDef", mod: "nope"));
        Assert.Equal("mod_not_found", exMod.Code);
    }

    // ------------------------------------------------------------------
    // list_def_types
    // ------------------------------------------------------------------

    [Fact]
    public void ListTypes_Listing_ModFilter_Paging_Errors()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Things.xml",
            """
            <Defs>
              <ThingDef><defName>a_knife</defName><label>A</label></ThingDef>
              <RecipeDef><defName>r1</defName><label>R1</label></RecipeDef>
            </Defs>
            """);
        var modB = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModB", "Author.B", "B");
        WriteXml(_temp, modB, "Defs/Things.xml",
            """<Defs><ThingDef><defName>m_knife</defName><label>M</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.B");

        // 类型忽略大小写排序、去重。
        var all = service.ListDefTypes();
        Assert.Equal(2, all.Total);
        Assert.Equal(new[] { "RecipeDef", "ThingDef" }, all.Types);

        // mod 过滤（包名）。
        var coreOnly = service.ListDefTypes(mod: "ludeon.rimworld");
        Assert.Equal(2, coreOnly.Total);
        Assert.Equal(new[] { "RecipeDef", "ThingDef" }, coreOnly.Types);

        var modBOnly = service.ListDefTypes(mod: "Author.B");
        Assert.Equal(1, modBOnly.Total);
        Assert.Equal(new[] { "ThingDef" }, modBOnly.Types);

        // limit/offset 分页。
        var page = service.ListDefTypes(limit: 1, offset: 1);
        Assert.Equal(2, page.Total);
        Assert.Equal(new[] { "ThingDef" }, page.Types);

        // mod_not_found。
        var exMod = Assert.Throws<ToolErrorException>(() => service.ListDefTypes(mod: "nope"));
        Assert.Equal("mod_not_found", exMod.Code);
    }

    // ------------------------------------------------------------------
    // 版本选择
    // ------------------------------------------------------------------

    [Fact]
    public void VersionSelection_DifferentVersionDirs_CollectDifferently()
    {
        var (service, _, gameDir) = CreateService("1.5.4104");
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "1.5/Defs/Five.xml",
            """<Defs><ThingDef><defName>V15_Def</defName><label>1.5</label></ThingDef></Defs>""");
        WriteXml(_temp, core, "1.6/Defs/Six.xml",
            """<Defs><ThingDef><defName>V16_Def</defName><label>1.6</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        var db15 = service.GetDatabase("1.5");
        Assert.True(db15.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "V15_Def")));
        Assert.False(db15.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "V16_Def")));

        var db16 = service.GetDatabase("1.6");
        Assert.True(db16.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "V16_Def")));
        Assert.False(db16.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "V15_Def")));

        // 默认版本 = 游戏当前版本 1.5。
        var dbCurrent = service.GetDatabase();
        Assert.True(dbCurrent.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "V15_Def")));
        Assert.Equal("1.5", dbCurrent.Version);
    }

    // ------------------------------------------------------------------
    // 错误码
    // ------------------------------------------------------------------

    [Fact]
    public void Errors_DefNotFound_And_NameNotFound()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, Path.Combine(gameDir, "Data", "Core"), "Defs/Things.xml",
            """<Defs><ThingDef><defName>Knife</defName><label>K</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        var exDef = Assert.Throws<ToolErrorException>(() => service.GetDefByDefName("NoSuchDef"));
        Assert.Equal("def_not_found", exDef.Code);
        Assert.NotEmpty(exDef.Hints);

        var exPatches = Assert.Throws<ToolErrorException>(() => service.GetPatchesForDef("NoSuchDef"));
        Assert.Equal("def_not_found", exPatches.Code);

        var exName = Assert.Throws<ToolErrorException>(() => service.GetTemplatesByName("NoSuchName"));
        Assert.Equal("name_not_found", exName.Code);
        Assert.NotEmpty(exName.Hints);
    }

    [Fact]
    public void Errors_InvalidVersion_And_GameVersionUnknown()
    {
        var (service, _, _) = CreateService();

        var exInvalid = Assert.Throws<ToolErrorException>(() => service.ResolveVersionKey("abc"));
        Assert.Equal("invalid_version", exInvalid.Code);

        var exInvalidBuild = Assert.Throws<ToolErrorException>(() => service.ResolveVersionKey("1.6.abc"));
        Assert.Equal("invalid_version", exInvalidBuild.Code);

        // 显式版本 "1.6.4871"（含 build）合法，归一化为 "1.6"。
        Assert.Equal("1.6", service.ResolveVersionKey("1.6.4871"));
        Assert.Equal("1.5", service.ResolveVersionKey("current"));
        Assert.Equal("1.5", service.ResolveVersionKey(null));

        // game_version_unknown：无 Version.txt 的有效游戏目录。
        var gameDir = _temp.CreateDir("game-noversion");
        _temp.CreateDir("game-noversion", "RimWorldWin64_Data"); // 有效游戏标记（*_Data）但无 Version.txt
        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var locator = new RimworldLocator(options);
        var svc = new DefCatalogService(locator, new ModCatalogService(locator));
        var exUnknown = Assert.Throws<ToolErrorException>(() => svc.GetDatabase());
        Assert.Equal("game_version_unknown", exUnknown.Code);
    }

    // ------------------------------------------------------------------
    // 并行解析与索引正确性
    // ------------------------------------------------------------------

    [Fact]
    public void Index_MultiFileMultiPack_AllIndexesCorrect()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/A.xml",
            """<Defs><ThingDef Name="CoreTemplate"><defName>Core_Def</defName><label>Core Def</label></ThingDef></Defs>""");
        WriteXml(_temp, core, "Defs/B.xml",
            """<Defs><RecipeDef><defName>Core_Recipe</defName><label>CR</label></RecipeDef></Defs>""");
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ModA", "Author.A", "A");
        WriteXml(_temp, modA, "Defs/C.xml",
            """<Defs><ThingDef ParentName="CoreTemplate"><defName>Core_Def</defName><label>Mod Core</label><statBases><MoveSpeed>3</MoveSpeed></statBases></ThingDef><ThingDef><defName>Mod_Only</defName></ThingDef></Defs>""");
        WriteXml(_temp, modA, "Defs/D.xml",
            """<Defs><ThingDef><defName>Mod_Only2</defName></ThingDef><BuildingDef><defName>B1</defName></BuildingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.A");

        var db = service.GetDatabase();

        // DefsByDefName：忽略大小写，(loadOrder, File) 升序。
        Assert.Equal(2, db.DefsByDefName["core_def"].Count);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.A" }, db.DefsByDefName["CORE_DEF"].Select(d => d.Pack.PackageId).ToArray());

        // EffectiveDefs：(类型, defName) 复合键，loadOrder 最大者（ModA 覆盖 Core）。
        Assert.Equal("Author.A", db.EffectiveDefs[new DefTypeNameKey("ThingDef", "Core_Def")].Pack.PackageId);
        Assert.Equal("Mod Core", db.EffectiveDefs[new DefTypeNameKey("ThingDef", "Core_Def")].Label);

        // 同时是 Def 与模板的节点产生两条记录。
        Assert.Single(db.Defs, d => d.DefName == "Core_Def" && d.Name == "CoreTemplate");
        Assert.Single(db.Templates, t => t.Name == "CoreTemplate" && t.DefName == "Core_Def");

        // TemplatesByName：忽略大小写，loadOrder 升序。
        var templates = db.TemplatesByName["coretemplate"];
        Assert.Single(templates);
        Assert.Equal("CoreTemplate", templates[0].Name);

        // DefNamesByType：仅有效 defName，忽略大小写排序。
        Assert.Equal(new[] { "Core_Def", "Mod_Only", "Mod_Only2" }, db.DefNamesByType["ThingDef"]);
        Assert.Equal(new[] { "Core_Recipe" }, db.DefNamesByType["recipeDef"]);
        Assert.Equal(new[] { "B1" }, db.DefNamesByType["BuildingDef"]);

        // Stats。
        Assert.Equal(1, db.Stats.GamePackCount);
        Assert.Equal(1, db.Stats.LocalPackCount);
        Assert.Equal(0, db.Stats.WorkshopPackCount);
        Assert.Equal(5, db.Stats.DefCount); // Core_Def, Core_Recipe, Mod_Only, Mod_Only2, B1
        Assert.Equal(1, db.Stats.TemplateCount);
        Assert.Equal(3, db.Stats.TypeCount);

        // Fingerprint。
        Assert.Equal("1.5", db.Fingerprint.Version);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.A" }, db.Fingerprint.ContentPackOrder);
        Assert.Equal(new[] { "ludeon.rimworld", "Author.A" }, db.Fingerprint.ActiveOrder);
        Assert.Equal(4, db.Fingerprint.Files.Count);
    }

    // ------------------------------------------------------------------
    // 父链 / 深度 / label
    // ------------------------------------------------------------------

    [Fact]
    public void ParentChain_Depth_And_EffectiveLabel_Inheritance()
    {
        var (service, _, gameDir) = CreateService();
        var core = WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, core, "Defs/Base.xml",
            """<Defs><ThingDef Name="Base"><label>Base Label</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef></Defs>""");
        var modA = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "MidA", "Author.Mid", "Mid");
        WriteXml(_temp, modA, "Defs/Mid.xml",
            """<Defs><ThingDef Name="Mid" ParentName="Base"><statBases><MoveSpeed>2</MoveSpeed></statBases></ThingDef></Defs>""");
        var modB = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "ChildB", "Author.Child", "Child");
        WriteXml(_temp, modB, "Defs/Child.xml",
            """<Defs><ThingDef ParentName="Mid"><defName>Child</defName><label>Child Label</label></ThingDef><ThingDef ParentName="Mid"><defName>Child2</defName></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld", "Author.Mid", "Author.Child");

        var child = service.GetDefByDefName("Child");
        // 父链最根祖先在前；深度 = ParentName 跳数。
        Assert.Equal(new[] { "Base", "Mid" }, child.ParentChain);
        Assert.Equal(2, child.InheritanceDepth);
        // OwnLabel 优先。
        Assert.Equal("Child Label", child.Label);

        // 无 OwnLabel：沿父链找最近祖先的 OwnLabel（Mid 无 OwnLabel → Base）。
        var child2 = service.GetDefByDefName("Child2");
        Assert.Equal(new[] { "Base", "Mid" }, child2.ParentChain);
        Assert.Equal(2, child2.InheritanceDepth);
        Assert.Equal("Base Label", child2.Label);

        // 模板同样计算有效 label。
        var mid = service.GetTemplatesByName("Mid")[0];
        Assert.Equal("Base Label", mid.Label);

        // 顶层模板 label 即自身 OwnLabel。
        var baseTemplate = service.GetTemplatesByName("Base")[0];
        Assert.Equal("Base Label", baseTemplate.Label);
    }

    // ------------------------------------------------------------------
    // 混合场景：未激活 mod 的文件不被收集
    // ------------------------------------------------------------------

    [Fact]
    public void InactiveMod_FilesNotCollected_UnlessIncludeInactive()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        var inact = WriteMod(_temp, Path.Combine(gameDir, "Mods"), "InactiveMod", "Author.Inact", "Inactive");
        WriteXml(_temp, inact, "Defs/Things.xml",
            """<Defs><ThingDef><defName>Hidden_Def</defName><label>H</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld"); // InactiveMod 未激活

        var db = service.GetDatabase();
        Assert.False(db.EffectiveDefs.ContainsKey(new DefTypeNameKey("ThingDef", "Hidden_Def")));
        Assert.DoesNotContain(db.Fingerprint.Files, f => f.PackId == "Author.Inact");
    }

    [Fact]
    public void Initialize_ReturnsFullState_WithBuildDurationAndCachePath()
    {
        var (service, _, gameDir) = CreateService();
        WriteGamePack(_temp, gameDir, "Core", "ludeon.rimworld", "Core");
        WriteXml(_temp, Path.Combine(gameDir, "Data", "Core"), "Defs/Things.xml",
            """<Defs><ThingDef><defName>Knife</defName><label>K</label></ThingDef></Defs>""");
        WriteModsConfig(_temp, gameDir, "ludeon.rimworld");

        var state = service.Initialize();
        Assert.Equal("full", state.UpdateMode);
        Assert.Equal("1.5", state.Version);
        Assert.Equal(1, state.GamePackCount);
        Assert.Equal(1, state.DefCount);
        Assert.True(state.BuildDurationMs >= 0);
        Assert.True(state.ActiveModsKnown);
        Assert.EndsWith("defdb.db", state.CachePath, StringComparison.OrdinalIgnoreCase);

        // 懒初始化：查询 API 自动构建。
        Assert.NotNull(service.GetDefByDefName("Knife"));

        // forceRefresh 同样全量构建（本期语义）。
        var state2 = service.Initialize(forceRefresh: true);
        Assert.Equal("full", state2.UpdateMode);
        Assert.Equal(1, state2.DefCount);
    }
}
