using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace RimworldDataServer.Tests;

/// <summary>
/// 工具调用结果 → JSON 文档的测试辅助，兼容旧测试的 JsonDocument.Parse 用法。
/// Parse(string) 直接透传；Parse(CallToolResult) 提取 text 正文解析：
/// 成功响应正文 = data 序列化（durationMs 并入顶层）；失败响应正文 = { code, message, details, hints, durationMs }。
/// </summary>
public static class ToolDoc
{
    public static JsonDocument Parse(string json) => JsonDocument.Parse(json);

    public static JsonDocument Parse(CallToolResult result)
    {
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        return JsonDocument.Parse(text);
    }
}
