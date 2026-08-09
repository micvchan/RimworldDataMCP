using System.Xml.Linq;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

public class XmlInheritanceResolverTests
{
    private static void Register(
        XmlInheritanceResolver resolver, string name, string? parentName,
        int loadOrder, string? packKey, string sourceKey, string xml)
    {
        resolver.Register(name, parentName, loadOrder, packKey, sourceKey, XElement.Parse(xml), xml);
    }

    [Fact]
    public void InheritFalse_ReplacesParentElementEntirely()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><statBases><MoveSpeed>1</MoveSpeed><MeleeDodgeChance>0.5</MeleeDodgeChance></statBases></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><statBases Inherit="False"><MoveSpeed>5</MoveSpeed></statBases></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        var statBases = resolved.Element("statBases")!;
        Assert.Equal("5", statBases.Element("MoveSpeed")!.Value);
        Assert.Single(statBases.Elements());
        Assert.Null(statBases.Element("MeleeDodgeChance"));
        Assert.Null(statBases.Attribute("Inherit")); // Inherit 属性本身不复制
    }

    [Fact]
    public void ScalarText_OverwritesParentValue()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><label>Base Label</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><label>Knife</label></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        Assert.Equal("Knife", resolved.Element("label")!.Value);
        // 未被子覆盖的元素保留。
        Assert.Equal("1", resolved.Element("statBases")!.Element("MoveSpeed")!.Value);
    }

    [Fact]
    public void Li_Elements_AreAppended()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><comps><li>a</li><li>b</li></comps></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><comps><li>c</li></comps></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        // 父与子的 <li> 均保留（追加）。
        Assert.Equal(new[] { "a", "b", "c" }, resolved.Element("comps")!.Elements("li").Select(e => e.Value).ToArray());
    }

    [Theory]
    [InlineData("descriptionHyperlinks")]
    [InlineData("forcedTraits")]
    [InlineData("disallowedTraitsWithDegree")]
    [InlineData("agreeableTraits")]
    [InlineData("disagreeableTraits")]
    [InlineData("nullifyingTraitDegrees")]
    public void AllowDuplicateNodes_FieldElements_AreAppended(string fieldName)
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            $"""<ThingDef Name="Base"><{fieldName}><Item>0</Item></{fieldName}></ThingDef>""");
        var childXml = $"""<ThingDef Name="Knife" ParentName="Base"><{fieldName}><Item>1</Item></{fieldName}></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        // [XmlInheritanceAllowDuplicateNodes] 容器内的元素直接追加，不递归合并覆盖。
        Assert.Equal(new[] { "0", "1" },
            resolved.Element(fieldName)!.Elements("Item").Select(e => e.Value).ToArray());
    }

    [Fact]
    public void SameNameElements_RecursivelyMerge()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><statBases><MoveSpeed>1</MoveSpeed><MeleeDodgeChance>0.5</MeleeDodgeChance></statBases></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><statBases><MoveSpeed>5</MoveSpeed><ArmorRating>10</ArmorRating></statBases></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        var statBases = resolved.Element("statBases")!;
        Assert.Equal("5", statBases.Element("MoveSpeed")!.Value);          // 子覆盖父
        Assert.Equal("0.5", statBases.Element("MeleeDodgeChance")!.Value); // 父保留
        Assert.Equal("10", statBases.Element("ArmorRating")!.Value);       // 子新增
    }

    [Fact]
    public void EmptyElement_ClearsParentContent_WhenParentHasNoElements()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><label>Base Label</label></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><label/></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        Assert.Equal(string.Empty, resolved.Element("label")!.Value);
        Assert.Empty(resolved.Element("label")!.Nodes());
    }

    [Fact]
    public void EmptyElement_KeepsParentElements_WhenParentHasElements()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><comps><li>a</li></comps></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><comps/></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        // 子空元素不覆盖父的复杂结构。
        Assert.Equal(new[] { "a" }, resolved.Element("comps")!.Elements("li").Select(e => e.Value).ToArray());
    }

    [Fact]
    public void ParentSelection_TakesHighestLoadOrder_NotAfterChild()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "BaseX", null, 0, "mod.a", "a.xml",
            """<ThingDef Name="BaseX"><label>FromA</label></ThingDef>""");
        Register(resolver, "BaseX", null, 10, "mod.c", "c.xml",
            """<ThingDef Name="BaseX"><label>FromC</label></ThingDef>""");
        var childXml = """<ThingDef Name="B" ParentName="BaseX"><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""";
        Register(resolver, "B", "BaseX", 5, "mod.b", "b.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 5, "mod.b")!;

        // 候选 loadOrder <= 5 中最大者（mod.a，0）；mod.c（10）晚于子节点，不作父候选。
        Assert.Equal("FromA", resolved.Element("label")!.Value);
    }

    [Fact]
    public void ParentSelection_Ties_KeepFirstRegistered()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "BaseX", null, 5, "mod.a", "a.xml",
            """<ThingDef Name="BaseX"><label>FromA</label></ThingDef>""");
        Register(resolver, "BaseX", null, 5, "mod.c", "c.xml",
            """<ThingDef Name="BaseX"><label>FromC</label></ThingDef>""");
        var childXml = """<ThingDef Name="B" ParentName="BaseX"><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""";
        Register(resolver, "B", "BaseX", 7, "mod.b", "b.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 7, "mod.b")!;

        // 相同 loadOrder 取先注册者。
        Assert.Equal("FromA", resolved.Element("label")!.Value);
    }

    [Fact]
    public void ParentSelection_EqualLoadOrder_IsCandidate()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "BaseX", null, 7, "mod.c", "c.xml",
            """<ThingDef Name="BaseX"><label>FromC</label></ThingDef>""");
        var childXml = """<ThingDef Name="B" ParentName="BaseX"><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""";
        Register(resolver, "B", "BaseX", 7, "mod.b", "b.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 7, "mod.b")!;

        // loadOrder == 子节点 loadOrder 仍为候选。
        Assert.Equal("FromC", resolved.Element("label")!.Value);
    }

    [Fact]
    public void Attributes_AreCopiedFromChild_OnTopLevelMerge()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base" Abstract="true" SomeAttr="old"><label>Base</label></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base" Abstract="false"><label>Knife</label></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        Assert.Equal("Knife", resolved.Attribute("Name")!.Value);
        Assert.Equal("Base", resolved.Attribute("ParentName")!.Value);
        Assert.Equal("false", resolved.Attribute("Abstract")!.Value); // 子属性覆盖父
        Assert.Null(resolved.Attribute("SomeAttr"));                  // 父独有属性被清空
    }

    [Fact]
    public void SamePack_DuplicateName_KeepsFirstRegistered()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Dup", null, 0, "mod.x", "f1.xml",
            """<ThingDef Name="Dup"><label>First</label></ThingDef>""");
        Register(resolver, "Dup", null, 0, "mod.x", "f2.xml",
            """<ThingDef Name="Dup"><label>Second</label></ThingDef>""");

        var nodes = resolver.GetNodesByName("Dup");
        Assert.Single(nodes);
        Assert.Equal("First", nodes[0].Node!.Element("label")!.Value);
    }

    [Fact]
    public void DifferentPack_SameName_BothRegistered()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Dup", null, 0, "mod.a", "a.xml",
            """<ThingDef Name="Dup"><label>A</label></ThingDef>""");
        Register(resolver, "Dup", null, 1, "mod.b", "b.xml",
            """<ThingDef Name="Dup"><label>B</label></ThingDef>""");

        Assert.Equal(2, resolver.GetNodesByName("Dup").Count);
        Assert.True(resolver.AnyNamed("Dup"));
        Assert.False(resolver.AnyNamed("Missing"));
    }

    [Fact]
    public void NullPackKey_DoesNotDeduplicate()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Dup", null, 0, null, "f1.xml",
            """<ThingDef Name="Dup"><label>A</label></ThingDef>""");
        Register(resolver, "Dup", null, 0, null, "f2.xml",
            """<ThingDef Name="Dup"><label>B</label></ThingDef>""");

        Assert.Equal(2, resolver.GetNodesByName("Dup").Count);
    }

    [Fact]
    public void MayRequireSkippedByCaller_NodeIsNotUsableAsParent()
    {
        // MayRequire 判定在调用方：未满足时调用方不调用 Register，因此该 Name 无父候选。
        var resolver = new XmlInheritanceResolver();
        Assert.Null(resolver.GetBestParentFor("Missing", 0));

        var childXml = """<ThingDef Name="X" ParentName="Missing"><label>X</label></ThingDef>""";
        Register(resolver, "X", "Missing", 1, "mod.x", "x.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.x")!;
        Assert.Equal("X", resolved.Attribute("Name")!.Value); // 无父时原样返回
        Assert.Equal("X", resolved.Element("label")!.Value);
    }

    [Fact]
    public void CyclicParentChain_ReturnsPartialResult_WithoutInfiniteLoop()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "A", "B", 0, "mod.x", "a.xml",
            """<ThingDef Name="A" ParentName="B"><label>A</label></ThingDef>""");
        Register(resolver, "B", "A", 0, "mod.x", "b.xml",
            """<ThingDef Name="B" ParentName="A"><label>B</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""");

        var aNode = resolver.GetNodesByName("A")[0].Node!;
        var resolved = resolver.Resolve(aNode, 0, "mod.x");

        Assert.NotNull(resolved);                                  // 不抛异常
        Assert.Equal("A", resolved!.Attribute("Name")!.Value);     // 返回已合并的部分结果
        Assert.Equal("A", resolved.Element("label")!.Value);
        Assert.NotNull(resolved.Element("statBases"));             // 环上其他节点的内容已合并
    }

    [Fact]
    public void GetBestParentFor_ReturnsRegisteredNode_WithoutForcingParse()
    {
        var resolver = new XmlInheritanceResolver();
        // 缓存加载场景：仅给 RawXml（且损坏）——GetBestParentFor 不应触发解析，Node 惰性解析失败返回 null 而不抛。
        resolver.Register("Broken", null, 0, "mod.x", "broken.xml", null, "<not-xml>");

        var parent = resolver.GetBestParentFor("Broken", 0);

        Assert.NotNull(parent);
        Assert.IsType<RegisteredInheritanceNode>(parent);
        Assert.Equal(0, parent!.LoadOrder);
        Assert.Equal("mod.x", parent.PackKey);
        Assert.Equal("broken.xml", parent.SourceKey);
        Assert.Null(parent.Node);
    }

    [Fact]
    public void Resolve_DoesNotMutateRegisteredNodes()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><label>Knife</label></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var knifeNode = resolver.GetNodesByName("Knife")[0].Node!;
        resolver.Resolve(knifeNode, 1, "mod.knife");

        // 注册的原始节点未被合并修改（深拷贝语义）。
        var baseNode = resolver.GetNodesByName("Base")[0].Node!;
        Assert.Equal("Base", baseNode.Attribute("Name")!.Value);
        Assert.Single(baseNode.Elements());
        Assert.Equal("1", baseNode.Element("statBases")!.Element("MoveSpeed")!.Value);

        var knifeStill = resolver.GetNodesByName("Knife")[0].Node!;
        Assert.Equal("Knife", knifeStill.Attribute("Name")!.Value);
        Assert.Single(knifeStill.Elements());
        Assert.Null(knifeStill.Element("statBases"));
    }

    [Fact]
    public void Register_NullNode_ResolvesLazilyFromRawXml()
    {
        var resolver = new XmlInheritanceResolver();
        // 缓存加载场景：node 为 null，仅给 RawXml。
        resolver.Register("Base", null, 0, "ludeon.rimworld", "base.xml", null,
            """<ThingDef Name="Base"><label>Base Label</label></ThingDef>""");

        var node = resolver.GetNodesByName("Base")[0].Node;
        Assert.NotNull(node);
        Assert.Equal("Base", node!.Attribute("Name")!.Value);
        Assert.Equal("Base Label", node.Element("label")!.Value);
    }

    [Fact]
    public void Resolve_WorksWithRawXmlOnlyRegistration()
    {
        var resolver = new XmlInheritanceResolver();
        // 父节点仅以 RawXml 注册（模拟缓存加载），仍能完整参与继承解析。
        resolver.Register("Base", null, 0, "ludeon.rimworld", "base.xml", null,
            """<ThingDef Name="Base"><label>Base Label</label><statBases><MoveSpeed>1</MoveSpeed></statBases></ThingDef>""");
        var childXml = """<ThingDef Name="Knife" ParentName="Base"><label>Knife</label></ThingDef>""";
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml", childXml);

        var resolved = resolver.Resolve(XElement.Parse(childXml), 1, "mod.knife")!;

        Assert.Equal("Knife", resolved.Element("label")!.Value);
        Assert.Equal("1", resolved.Element("statBases")!.Element("MoveSpeed")!.Value);
    }

    [Fact]
    public void UnregisterSource_RemovesNodes_FromParentSelection()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><label>Base</label></ThingDef>""");
        Register(resolver, "Knife", "Base", 1, "mod.knife", "knife.xml",
            """<ThingDef Name="Knife" ParentName="Base"><label>Knife</label></ThingDef>""");

        Assert.NotNull(resolver.GetBestParentFor("Base", 1));

        resolver.UnregisterSource("base.xml");

        Assert.Null(resolver.GetBestParentFor("Base", 1)); // 注销后不再可作父节点
        Assert.Empty(resolver.GetNodesByName("Base"));
        Assert.Single(resolver.GetNodesByName("Knife"));   // 其他来源不受影响
    }

    [Fact]
    public void Clear_RemovesAllRegistrations()
    {
        var resolver = new XmlInheritanceResolver();
        Register(resolver, "Base", null, 0, "ludeon.rimworld", "base.xml",
            """<ThingDef Name="Base"><label>Base</label></ThingDef>""");

        Assert.True(resolver.AnyNamed("Base"));
        resolver.Clear();
        Assert.False(resolver.AnyNamed("Base"));
        Assert.Empty(resolver.GetNodesByName("Base"));
        Assert.Null(resolver.GetBestParentFor("Base", 0));
    }
}
