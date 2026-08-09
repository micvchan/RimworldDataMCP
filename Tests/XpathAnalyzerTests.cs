using System.Xml.Linq;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>XpathAnalyzer 游戏式 XPath 求值测试（统一 Defs 文档 + SelectNodes 语义；defName 为子元素，与真实游戏数据一致）。</summary>
public class XpathAnalyzerTests
{
    /// <summary>defName 为子元素（<defName>X</defName>，与游戏 1.6 数据一致）。</summary>
    private static XpathDefNode Def(string defName, string innerXml = "", string type = "ThingDef")
        => new() { DefName = defName, Type = type, RawXml = $"<{type}><defName>{defName}</defName>{innerXml}</{type}>" };

    /// <summary>仅 Name 模板节点（Name 为根元素属性，与游戏模板数据一致）。</summary>
    private static XpathDefNode Template(string name, string innerXml = "", string type = "ThingDef")
        => new() { Name = name, Type = type, RawXml = $"<{type} Name=\"{name}\">{innerXml}</{type}>" };

    private static XpathAnalyzer Analyzer(params XpathDefNode[] nodes) => new(nodes);

    // ------------------------------------------------------------------
    // 单个 Def 命中（子元素 defName 谓词形式）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("""Defs/ThingDef[defName="Knife"]""")]
    [InlineData("""Defs/ThingDef[defName='Knife']""")]
    [InlineData("""Defs/ThingDef[defName = "Knife"]""")]
    public void Match_ElementDef_PredicateForms(string xpath)
    {
        var analyzer = Analyzer(Def("Knife", "<statBases><MoveSpeed>1</MoveSpeed></statBases>"));
        var r = analyzer.Match(xpath);

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Contains("Knife", r.DefNames);
        Assert.Contains("ThingDef", r.Types);
        Assert.True(r.HasDefNamePredicate);
    }

    [Fact]
    public void Match_AttributePredicateOnElementFormDef_NoMatch()
    {
        // defName 是子元素而非属性 → [@defName="X"] 不命中（与游戏 SelectNodes 一致）。
        var analyzer = Analyzer(Def("Knife"));
        var r = analyzer.Match("""Defs/ThingDef[@defName="Knife"]""");
        Assert.True(r.IsValid);
        Assert.Empty(r.DefNames);
    }

    // ------------------------------------------------------------------
    // 多个 Def 命中
    // ------------------------------------------------------------------

    [Fact]
    public void Match_MultiDef_OrPredicate()
    {
        var analyzer = Analyzer(Def("A"), Def("B"), Def("C"));
        var r = analyzer.Match("""Defs/ThingDef[defName="A" or defName="B"]""");

        Assert.True(r.IsValid);
        Assert.Equal(2, r.MatchedNodeCount);
        Assert.Equal(2, r.DefNames.Count);
        Assert.Contains("A", r.DefNames);
        Assert.Contains("B", r.DefNames);
        Assert.DoesNotContain("C", r.DefNames);
    }

    [Fact]
    public void Match_ConditionPredicate_Subset()
    {
        var analyzer = Analyzer(
            Def("Slow", "<statBases><MoveSpeed>1</MoveSpeed></statBases>"),
            Def("Fast", "<statBases><MoveSpeed>9</MoveSpeed></statBases>"));
        var r = analyzer.Match("Defs/ThingDef[statBases/MoveSpeed > 5]");

        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Single(r.DefNames);
        Assert.Contains("Fast", r.DefNames);
        Assert.False(r.HasDefNamePredicate);
    }

    [Fact]
    public void Match_ContainsFunction()
    {
        var analyzer = Analyzer(
            Def("A", "<description>sharp blade</description>"),
            Def("B", "<description>blunt stick</description>"));
        var r = analyzer.Match("Defs/ThingDef[contains(description, 'sharp')]");

        Assert.Single(r.DefNames);
        Assert.Contains("A", r.DefNames);
    }

    [Fact]
    public void Match_CombinedPredicates_And_ElementValues()
    {
        var analyzer = Analyzer(
            Def("VFEFactory_AutomatedAssembler", "<category>Building</category>"),
            Def("VFEFactory_Conveyor", "<category>Building</category>"),
            Def("MeleeWeapon_Knife", "<category>Item</category>"));
        var r = analyzer.Match("""Defs/ThingDef[category="Building" and contains(defName, "Factory")]""");

        Assert.True(r.IsValid);
        Assert.Equal(2, r.MatchedNodeCount);
        Assert.Contains("VFEFactory_AutomatedAssembler", r.DefNames);
        Assert.Contains("VFEFactory_Conveyor", r.DefNames);
    }

    [Fact]
    public void Match_CombinedPredicates_Chained()
    {
        var analyzer = Analyzer(
            Def("VFEFactory_AutomatedAssembler", "<category>Building</category>"),
            Def("VFEFactory_Conveyor", "<category>Building</category>"),
            Def("MeleeWeapon_Knife", "<category>Item</category>"));
        var r = analyzer.Match("""Defs/ThingDef[category="Building"][contains(defName, "Factory")]""");

        Assert.True(r.IsValid);
        Assert.Equal(2, r.MatchedNodeCount);
        Assert.Contains("VFEFactory_AutomatedAssembler", r.DefNames);
        Assert.Contains("VFEFactory_Conveyor", r.DefNames);
    }

    // ------------------------------------------------------------------
    // 后代路径 / 文本节点命中 → 解析回所属 Def
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("""Defs/ThingDef[defName="Knife"]/label""")]
    [InlineData("""Defs/ThingDef[defName="Knife"]/statBases/MoveSpeed""")]
    [InlineData("""Defs/ThingDef[defName="Knife"]/label/text()""")]
    public void Match_DescendantPath_ResolvesToOwningDef(string xpath)
    {
        var analyzer = Analyzer(Def("Knife", "<label>knife</label><statBases><MoveSpeed>1</MoveSpeed></statBases>"));
        var r = analyzer.Match(xpath);

        Assert.True(r.IsValid);
        Assert.Contains("Knife", r.DefNames);
        Assert.Contains("ThingDef", r.Types);
    }

    // ------------------------------------------------------------------
    // 类型级 / 根路径 / 无命中 / 无效 xpath / 大小写
    // ------------------------------------------------------------------

    [Fact]
    public void Match_TypeRoot_MatchesAllDefsOfType()
    {
        var analyzer = Analyzer(Def("Knife"), Def("Sword"), Def("Bread"));
        var r = analyzer.Match("Defs/ThingDef");

        Assert.True(r.IsValid);
        Assert.Equal(3, r.MatchedNodeCount);
        Assert.Equal(3, r.DefNames.Count);
        Assert.Single(r.Types);
        Assert.Contains("ThingDef", r.Types);
        Assert.False(r.HasDefNamePredicate);
    }

    [Fact]
    public void Match_RootDefs_NoDefAssociation()
    {
        var analyzer = Analyzer(Def("A"));
        var r = analyzer.Match("Defs");

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Empty(r.DefNames);
        Assert.Empty(r.Types);
    }

    [Fact]
    public void Match_NoMatch_ReturnsEmpty()
    {
        var analyzer = Analyzer(Def("A"));
        var r = analyzer.Match("""Defs/ThingDef[defName="Nope"]""");

        Assert.True(r.IsValid);
        Assert.Equal(0, r.MatchedNodeCount);
        Assert.Empty(r.DefNames);
        Assert.Empty(r.Types);
    }

    [Fact]
    public void Match_InvalidXPath_ReturnsInvalid()
    {
        var analyzer = Analyzer(Def("A"));
        var r = analyzer.Match("Defs/ThingDef[");

        Assert.False(r.IsValid);
        Assert.Empty(r.DefNames);
        Assert.Empty(r.Types);
    }

    [Fact]
    public void Match_ElementNameCaseSensitive()
    {
        var analyzer = Analyzer(Def("A"));
        var r = analyzer.Match("Defs/thingdef");

        Assert.True(r.IsValid);
        Assert.Empty(r.DefNames);
    }

    [Fact]
    public void Match_AbstractAttributePredicate()
    {
        var analyzer = Analyzer(
            Def("X"),
            new XpathDefNode { DefName = "Y", Type = "ThingDef", RawXml = """<ThingDef abstract="true"><defName>Y</defName></ThingDef>""" });
        var r = analyzer.Match("""Defs/ThingDef[defName="Y"][@abstract="true"]""");

        Assert.True(r.IsValid);
        Assert.Single(r.DefNames);
        Assert.Contains("Y", r.DefNames);
    }

    // ------------------------------------------------------------------
    // 模板 Name 跟踪
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("""Defs/ThingDef[@Name="BaseMeleeWeapon"]""")]
    [InlineData("""Defs/ThingDef[@Name='BaseMeleeWeapon']""")]
    public void Match_NameOnlyTemplate_NamePredicate(string xpath)
    {
        var analyzer = Analyzer(Template("BaseMeleeWeapon", "<label>base melee</label>"));
        var r = analyzer.Match(xpath);

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Empty(r.DefNames);
        Assert.Contains("BaseMeleeWeapon", r.TemplateNames);
    }

    [Fact]
    public void Match_DefWithName_PopulatesBothDefAndTemplateNames()
    {
        // 同一节点既是 Def 又有模板 Name。
        var analyzer = Analyzer(new XpathDefNode
        {
            DefName = "Knife",
            Name = "BaseMeleeWeapon",
            Type = "ThingDef",
            RawXml = """<ThingDef Name="BaseMeleeWeapon"><defName>Knife</defName></ThingDef>"""
        });
        var r = analyzer.Match("""Defs/ThingDef[@Name="BaseMeleeWeapon"]""");

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Contains("Knife", r.DefNames);
        Assert.Contains("BaseMeleeWeapon", r.TemplateNames);
    }

    [Fact]
    public void Match_PureDef_TemplateNamesEmpty()
    {
        var analyzer = Analyzer(Def("Knife"));
        var r = analyzer.Match("""Defs/ThingDef[defName="Knife"]""");

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Contains("Knife", r.DefNames);
        Assert.Empty(r.TemplateNames);
    }

    [Fact]
    public void Match_Template_ElementPredicate()
    {
        var analyzer = Analyzer(Template("BaseMeleeWeapon", "<label>base knife</label>"));
        var r = analyzer.Match("""Defs/ThingDef[label="base knife"]""");

        Assert.True(r.IsValid);
        Assert.Equal(1, r.MatchedNodeCount);
        Assert.Empty(r.DefNames);
        Assert.Contains("BaseMeleeWeapon", r.TemplateNames);
    }

    // ------------------------------------------------------------------
    // 文档构建
    // ------------------------------------------------------------------

    [Fact]
    public void DefNamesByType_GroupsDefRecordsOnly()
    {
        var analyzer = Analyzer(
            Def("A", type: "ThingDef"),
            new XpathDefNode { Type = "ThingDef", RawXml = """<ThingDef Name="BaseT"/>""" },
            Def("R", type: "RecipeDef"));

        Assert.Equal(2, analyzer.DefNamesByType.Count);
        Assert.Contains("A", analyzer.DefNamesByType["ThingDef"]);
        Assert.Contains("R", analyzer.DefNamesByType["RecipeDef"]);
        Assert.Single(analyzer.DefNamesByType["ThingDef"]); // 模板不计入 defName
    }

    // ------------------------------------------------------------------
    // CollectXPaths / ExtractOperationClass（自旧 PatchXpathAnalyzer 迁移）
    // ------------------------------------------------------------------

    private static XElement Operation(string innerXml, string className = "Verse.PatchOperationAdd")
        => XElement.Parse($"""<Operation Class="{className}">{innerXml}</Operation>""");

    [Fact]
    public void CollectXPaths_CollectsNested_FromSequenceAndConditional()
    {
        var operation = XElement.Parse(
            """
            <Operation Class="Verse.PatchOperationSequence">
              <operations>
                <li Class="Verse.PatchOperationAdd"><xPath>Defs/ThingDef[defName="A"]</xPath><value><li>1</li></value></li>
                <li Class="Verse.PatchOperationConditional">
                  <match Class="Verse.PatchOperationTest"><xPath>Defs/ThingDef[defName='B']/label</xPath></match>
                  <trueClass Class="Verse.PatchOperationAdd"><xPath>Defs/ThingDef[defName="C"]/description</xPath></trueClass>
                </li>
              </operations>
            </Operation>
            """);

        var xpaths = XpathAnalyzer.CollectXPaths(operation);

        Assert.Equal(3, xpaths.Count);
        Assert.Contains("""Defs/ThingDef[defName="A"]""", xpaths);
        Assert.Contains("""Defs/ThingDef[defName='B']/label""", xpaths);
        Assert.Contains("""Defs/ThingDef[defName="C"]/description""", xpaths);
    }

    [Fact]
    public void CollectXPaths_TrimsWhitespace()
    {
        var operation = Operation("""
            <xPath>
              Defs/ThingDef[defName="X"]/label
            </xPath>
            """);
        Assert.Equal("""Defs/ThingDef[defName="X"]/label""", XpathAnalyzer.CollectXPaths(operation).Single());
    }

    [Fact]
    public void CollectXPaths_NoXPath_ReturnsEmpty()
    {
        Assert.Empty(XpathAnalyzer.CollectXPaths(Operation("<value>1</value>")));
    }

    [Theory]
    [InlineData("Verse.PatchOperationAdd", "PatchOperationAdd")]
    [InlineData("PatchOperationAdd", "PatchOperationAdd")]
    [InlineData("Verse.PatchOperationSequence", "PatchOperationSequence")]
    [InlineData("Verse.PatchOperationConditional", "PatchOperationConditional")]
    public void ExtractOperationClass_StripsNamespacePrefix(string className, string expected)
    {
        var operation = XElement.Parse($"""<Operation Class="{className}"/>""");
        Assert.Equal(expected, XpathAnalyzer.ExtractOperationClass(operation));
    }

    [Fact]
    public void ExtractOperationClass_MissingClass_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, XpathAnalyzer.ExtractOperationClass(XElement.Parse("""<Operation/>""")));
    }
}
