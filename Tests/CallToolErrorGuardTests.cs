using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>CallToolErrorGuard 核心逻辑测试（schema 解析 / 相似建议 / 格式化）。</summary>
public class CallToolErrorGuardTests
{
    private static McpServerTool ToolOf(Type toolType, string methodName)
    {
        var method = toolType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)
            ?? throw new ArgumentException($"找不到静态方法 {methodName}");
        return McpServerTool.Create(method);
    }

    [Fact]
    public void BuildSchemas_FromDiTools_ParsesRequiredAndTypes()
    {
        var services = new ServiceCollection();
        services.AddSingleton(ToolOf(typeof(GetModInfoTool), nameof(GetModInfoTool.GetModInfo)));
        services.AddSingleton(ToolOf(typeof(GetGameInfoTool), nameof(GetGameInfoTool.GetGameInfo)));
        using var provider = services.BuildServiceProvider();

        var schemas = CallToolErrorGuard.BuildSchemas(provider);

        Assert.Equal(2, schemas.Count);

        // get_mod_info：必填 mod(string)、可选 version(string)、可选 groupByVersion(boolean)。
        var modInfo = Assert.Single(schemas, kv => kv.Key == "get_mod_info").Value;
        Assert.Equal(3, modInfo.Count);
        var mod = Assert.Single(modInfo, p => p.Name == "mod");
        Assert.True(mod.Required);
        Assert.Equal("string", mod.TypeDisplay);
        var version = Assert.Single(modInfo, p => p.Name == "version");
        Assert.False(version.Required);
        Assert.Equal("string", version.TypeDisplay);
        var groupByVersion = Assert.Single(modInfo, p => p.Name == "groupByVersion");
        Assert.False(groupByVersion.Required);
        Assert.Equal("boolean", groupByVersion.TypeDisplay);

        // get_game_info：无参数 → 空 schema。
        var gameInfo = Assert.Single(schemas, kv => kv.Key == "get_game_info").Value;
        Assert.Empty(gameInfo);
    }

    [Fact]
    public void BuildSchemas_NullServices_ReturnsEmpty()
    {
        var schemas = CallToolErrorGuard.BuildSchemas(null);
        Assert.Empty(schemas);
    }

    [Fact]
    public void ExtractSchemaType_HandlesStringType()
    {
        using var doc = JsonDocument.Parse("""{"type":"string"}""");
        Assert.Equal("string", CallToolErrorGuard.ExtractSchemaType(doc.RootElement));
    }

    [Fact]
    public void ExtractSchemaType_HandlesNullableArrayType()
    {
        // 可空 string 的 SDK schema：type 为 ["string","null"] 数组 → 应取 string。
        using var doc = JsonDocument.Parse("""{"type":["string","null"]}""");
        Assert.Equal("string", CallToolErrorGuard.ExtractSchemaType(doc.RootElement));
    }

    [Fact]
    public void ExtractSchemaType_HandlesAnyOf()
    {
        using var doc = JsonDocument.Parse("""{"anyOf":[{"type":"integer"},{"type":"null"}]}""");
        Assert.Equal("integer", CallToolErrorGuard.ExtractSchemaType(doc.RootElement));
    }

    [Fact]
    public void ExtractSchemaType_UnknownSchema_ReturnsQuestionMark()
    {
        using var doc = JsonDocument.Parse("{}");
        Assert.Equal("?", CallToolErrorGuard.ExtractSchemaType(doc.RootElement));
    }

    [Fact]
    public void ParseInputSchema_ParsesRequiredAndTypes()
    {
        using var doc = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "query": { "type": "string" },
                "limit": { "type": "integer" }
              },
              "required": ["query"]
            }
            """);

        var infos = CallToolErrorGuard.ParseInputSchema(doc.RootElement);

        Assert.Equal(2, infos.Count);
        var query = Assert.Single(infos, p => p.Name == "query");
        Assert.True(query.Required);
        Assert.Equal("string", query.TypeDisplay);
        var limit = Assert.Single(infos, p => p.Name == "limit");
        Assert.False(limit.Required);
        Assert.Equal("integer", limit.TypeDisplay);
    }

    [Fact]
    public void FindSuggestion_ExactCaseInsensitive_Match()
    {
        var candidates = new[] { "mod", "version", "groupByVersion" };
        Assert.Equal("mod", CallToolErrorGuard.FindSuggestion("MOD", candidates));
    }

    [Fact]
    public void FindSuggestion_NearMiss_ReturnsSuggestion()
    {
        var candidates = new[] { "mod", "version", "groupByVersion" };
        Assert.Equal("mod", CallToolErrorGuard.FindSuggestion("modd", candidates));
    }

    [Fact]
    public void FindSuggestion_FarAway_ReturnsNull()
    {
        var candidates = new[] { "mod", "version", "groupByVersion" };
        Assert.Null(CallToolErrorGuard.FindSuggestion("packageId", candidates));
    }

    [Fact]
    public void FormatSchema_Empty_ReportsNoParameters()
    {
        Assert.Equal("（本工具无参数）", CallToolErrorGuard.FormatSchema([]));
    }

    [Fact]
    public void FormatSchema_Null_ReportsUnknown()
    {
        Assert.Equal("（未知工具）", CallToolErrorGuard.FormatSchema(null));
    }

    [Fact]
    public void Levenshtein_BasicDistances()
    {
        Assert.Equal(0, CallToolErrorGuard.Levenshtein("mod", "mod"));
        Assert.Equal(1, CallToolErrorGuard.Levenshtein("mod", "modd"));
        Assert.Equal(3, CallToolErrorGuard.Levenshtein("kitten", "sitting"));
    }
}
