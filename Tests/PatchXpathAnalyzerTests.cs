using System.Xml.Linq;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

public class PatchXpathAnalyzerTests
{
    private static XElement Operation(string innerXml, string className = "Verse.PatchOperationAdd")
        => XElement.Parse($"""<Operation Class="{className}">{innerXml}</Operation>""");

    [Theory]
    [InlineData("""Defs/ThingDef[@defName="MeleeWeapon_Knife"]""", "MeleeWeapon_Knife")]
    [InlineData("""Defs/ThingDef[@defName='MeleeWeapon_Knife']""", "MeleeWeapon_Knife")]
    [InlineData("""Defs/ThingDef[defName="MeleeWeapon_Knife"]""", "MeleeWeapon_Knife")]
    [InlineData("""Defs/ThingDef[defName='MeleeWeapon_Knife']""", "MeleeWeapon_Knife")]
    [InlineData("""Defs/ThingDef[@defName = "MeleeWeapon_Knife"]""", "MeleeWeapon_Knife")]
    [InlineData("""Defs/ThingDef[@defName='X']/label""", "X")]
    [InlineData("""Defs/ThingDef[@defName="X"][@abstract="true"]""", "X")]
    public void Analyze_ExtractsDefNamePredicates(string xpath, string expected)
    {
        var result = PatchXpathAnalyzer.Analyze(Operation($"""<xPath>{xpath}</xPath>"""));

        Assert.Single(result.XPaths);
        Assert.Equal(xpath.Trim(), result.XPaths[0]);
        Assert.Contains(expected, result.DefNames);
        Assert.True(result.HasDefNamePredicate);
    }

    [Theory]
    [InlineData("""Defs/ThingDef""", "ThingDef")]
    [InlineData("""Defs/ThingDef[@defName="X"]""", "ThingDef")]
    [InlineData("""Defs/ThingDef[@defName="X"]/statBases""", "ThingDef")]
    [InlineData("""Defs/RecipeDef/ingredients""", "RecipeDef")]
    [InlineData("""/Defs/ThingDef""", "ThingDef")]
    [InlineData("""Defs/ThingDef[@defName="X"]/statBases/MoveSpeed""", "ThingDef")]
    public void Analyze_ExtractsTypeRoot(string xpath, string expected)
    {
        var result = PatchXpathAnalyzer.Analyze(Operation($"""<xPath>{xpath}</xPath>"""));

        Assert.Contains(expected, result.Types);
        Assert.Single(result.Types);
    }

    [Theory]
    [InlineData("""Defs""")]
    [InlineData("""Defs/""")]
    [InlineData("""/Defs""")]
    [InlineData(""" /Defs """)]
    public void Analyze_RootOnlyPath_IsGeneric_WithoutTypesOrDefNames(string xpath)
    {
        var result = PatchXpathAnalyzer.Analyze(Operation($"""<xPath>{xpath}</xPath>"""));

        Assert.Empty(result.Types);
        Assert.Empty(result.DefNames);
        Assert.False(result.HasDefNamePredicate);
        Assert.True(result.IsGeneric);
    }

    [Fact]
    public void Analyze_CollectsNestedXPaths_FromSequenceAndConditional()
    {
        var operation = XElement.Parse(
            """
            <Operation Class="Verse.PatchOperationSequence">
              <operations>
                <li Class="Verse.PatchOperationAdd"><xPath>Defs/ThingDef[@defName="A"]</xPath><value><li>1</li></value></li>
                <li Class="Verse.PatchOperationConditional">
                  <match Class="Verse.PatchOperationTest"><xPath>Defs/ThingDef[@defName='B']/label</xPath></match>
                  <trueClass Class="Verse.PatchOperationAdd"><xPath>Defs/ThingDef[@defName="C"]/description</xPath></trueClass>
                </li>
              </operations>
            </Operation>
            """);

        var result = PatchXpathAnalyzer.Analyze(operation);

        Assert.Equal(3, result.XPaths.Count);
        Assert.Contains("""Defs/ThingDef[@defName="A"]""", result.XPaths);
        Assert.Contains("""Defs/ThingDef[@defName='B']/label""", result.XPaths);
        Assert.Contains("""Defs/ThingDef[@defName="C"]/description""", result.XPaths);
        Assert.Contains("A", result.DefNames);
        Assert.Contains("B", result.DefNames);
        Assert.Contains("C", result.DefNames);
        Assert.Contains("ThingDef", result.Types);
        Assert.True(result.HasDefNamePredicate);
        Assert.False(result.IsGeneric);
    }

    [Fact]
    public void Analyze_TrimsWhitespaceAroundXPath()
    {
        var result = PatchXpathAnalyzer.Analyze(Operation(
            """
            <xPath>
              Defs/ThingDef[@defName="X"]/label
            </xPath>
            """));

        Assert.Equal("""Defs/ThingDef[@defName="X"]/label""", result.XPaths.Single());
    }

    [Fact]
    public void Analyze_MultipleXPaths_AggregatesDefNamesAndTypes()
    {
        var result = PatchXpathAnalyzer.Analyze(Operation(
            """
            <xPath>Defs/ThingDef[@defName="X"]/label</xPath>
            <xPath>Defs/ThingDef[@defName="Y"]/description</xPath>
            <xPath>Defs/RecipeDef</xPath>
            """));

        Assert.Equal(3, result.XPaths.Count);
        Assert.Equal(2, result.DefNames.Count);
        Assert.Contains("X", result.DefNames);
        Assert.Contains("Y", result.DefNames);
        Assert.Equal(2, result.Types.Count);
        Assert.Contains("ThingDef", result.Types);
        Assert.Contains("RecipeDef", result.Types);
    }

    [Fact]
    public void Analyze_DefNames_AreCaseInsensitiveDeduplicated()
    {
        var result = PatchXpathAnalyzer.Analyze(Operation(
            """
            <xPath>Defs/ThingDef[@defName="X"]/label</xPath>
            <xPath>Defs/ThingDef[@defName="x"]/description</xPath>
            """));

        Assert.Single(result.DefNames);
        Assert.Contains("X", result.DefNames);
    }

    [Fact]
    public void Analyze_TypeOnlyPath_IsNotGeneric()
    {
        var result = PatchXpathAnalyzer.Analyze(Operation("""<xPath>Defs/ThingDef</xPath>"""));

        Assert.False(result.IsGeneric);
        Assert.True(result.HasDefNamePredicate == false);
    }

    [Fact]
    public void Analyze_NoXPath_ReturnsEmptyResult()
    {
        var result = PatchXpathAnalyzer.Analyze(XElement.Parse(
            """<Operation Class="Verse.PatchOperationAdd"><value>1</value></Operation>"""));

        Assert.Empty(result.XPaths);
        Assert.Empty(result.DefNames);
        Assert.Empty(result.Types);
        Assert.False(result.HasDefNamePredicate);
        Assert.False(result.IsGeneric);
    }

    [Theory]
    [InlineData("Verse.PatchOperationAdd", "PatchOperationAdd")]
    [InlineData("PatchOperationAdd", "PatchOperationAdd")]
    [InlineData("Verse.PatchOperationSequence", "PatchOperationSequence")]
    [InlineData("Verse.PatchOperationConditional", "PatchOperationConditional")]
    public void ExtractOperationClass_StripsNamespacePrefix(string className, string expected)
    {
        var operation = XElement.Parse($"""<Operation Class="{className}"/>""");
        Assert.Equal(expected, PatchXpathAnalyzer.ExtractOperationClass(operation));
    }

    [Fact]
    public void ExtractOperationClass_MissingClass_ReturnsEmpty()
    {
        var operation = XElement.Parse("""<Operation/>""");
        Assert.Equal(string.Empty, PatchXpathAnalyzer.ExtractOperationClass(operation));
    }
}
