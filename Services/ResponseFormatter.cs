using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;

namespace RimworldDataServer.Services;

/// <summary>
/// 工具响应格式化：正文即内容本身，不再包裹 { status, data, durationMs } 信封。
/// 成功响应：正文 = data 序列化（durationMs 并入顶层），IsError=false；
/// 错误响应：正文 = { code, message, details, hints, durationMs }，IsError=true，
/// 字段语义分工（避免重复）：code 为机器可读类别，message 为简短摘要，
/// details 为详细/结构化信息，hints 为补救建议；
/// 成功/失败状态由 MCP 协议的 CallToolResult.IsError 表达。
/// </summary>
public static class ResponseFormatter
{
    private static readonly JsonSerializerOptions DefaultOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>成功响应：正文 = data 序列化（durationMs 并入顶层），IsError=false。</summary>
    public static CallToolResult Success<T>(T data, double durationMs)
    {
        return Text(MergeData(data, durationMs), isError: false);
    }

    /// <summary>成功响应（无数据）：正文 = { durationMs }，IsError=false。</summary>
    public static CallToolResult Success(double durationMs)
    {
        return Text(new JsonObject { ["durationMs"] = durationMs }, isError: false);
    }

    /// <summary>
    /// 错误响应：正文 = { code, message, details, hints, durationMs }，IsError=true。
    /// 字段语义分工（避免重复）：message 为简短可读摘要；details 为详细/结构化信息；
    /// hints 为补救建议（推荐工具 + 建议重试参数 + 说明），无建议时不传。
    /// </summary>
    public static CallToolResult Error(string code, string message, object? details = null, IEnumerable<ToolErrorHint>? hints = null, double durationMs = 0)
    {
        var node = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        };
        if (details is not null)
            node["details"] = JsonSerializer.SerializeToNode(details, DefaultOptions);
        if (hints is not null)
        {
            var arr = new JsonArray();
            foreach (var hint in hints)
            {
                var item = new JsonObject { ["tool"] = hint.Tool };
                if (hint.Arguments is not null)
                    item["arguments"] = JsonSerializer.SerializeToNode(hint.Arguments, DefaultOptions);
                if (hint.Reason is not null)
                    item["reason"] = hint.Reason;
                arr.Add(item);
            }
            node["hints"] = arr;
        }
        node["durationMs"] = durationMs;
        return Text(node, isError: true);
    }

    /// <summary>执行操作并返回响应；异常映射为结构化错误（IsError=true）。</summary>
    public static CallToolResult TryExecute<T>(Func<T> operation)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return Success(operation(), stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (ToolErrorException ex)
        {
            return Error(ex.Code, ex.Message, ex.DetailsPayload, ex.Hints, stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (ArgumentException ex)
        {
            // ex.Message 已为具体可读说明（如 "name 不能为空。"），直接作为 message 摘要，避免空泛英文。
            return Error("invalid_argument", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (InvalidOperationException ex)
        {
            return Error("invalid_operation", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return Error("internal_error", "Internal error", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>把 data 序列化为 JSON 并把 durationMs 并入顶层；data 为 null 时正文仅 { durationMs }，非对象时以 { value, durationMs } 呈现。</summary>
    private static JsonObject MergeData<T>(T data, double durationMs)
    {
        if (data is null)
            return new JsonObject { ["durationMs"] = durationMs };

        var node = JsonSerializer.SerializeToNode(data, DefaultOptions);
        if (node is JsonObject obj)
        {
            obj["durationMs"] = durationMs;
            return obj;
        }
        return new JsonObject
        {
            ["value"] = node?.DeepClone(),
            ["durationMs"] = durationMs
        };
    }

    private static CallToolResult Text(JsonNode node, bool isError)
    {
        return new CallToolResult
        {
            IsError = isError,
            Content = new ContentBlock[] { new TextContentBlock { Text = node.ToJsonString(DefaultOptions) } }
        };
    }
}
