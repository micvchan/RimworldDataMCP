using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RimworldDataServer.Services;

/// <summary>
/// CallTool 参数错误守卫：拦截 MCP SDK 层的参数绑定错误，返回与既有工具一致的结构化错误响应。
///
/// 背景：SDK（ModelContextProtocol）对「非 McpException」异常（如必填参数缺失、未知参数名、
/// 参数类型错误）只返回笼统的 "An error occurred invoking 'X'."，不传播细节，导致客户端无法自纠。
/// 本守卫通过 CallToolFilter 在两条路径上兜底：
///  1. 请求侧预校验：对照工具参数 schema，检测未知参数名与缺失的必填参数，直接返回结构化错误
///     （含预期参数清单与相似参数名建议），不进入工具调用；
///  2. 异常侧转换：捕获 SDK 参数绑定异常（ArgumentException / JsonException），转为结构化错误。
/// 工具方法体内的业务校验（如 get_def_template 的 name/defName 二选一）仍由 ResponseFormatter.TryExecute
/// 处理，本守卫不干预；错误响应保持 { status, message, details, error, durationMs } 结构。
/// </summary>
public static class CallToolErrorGuard
{
    /// <summary>单个工具参数的 schema 信息。</summary>
    public sealed record ToolParamInfo(string Name, bool Required, string TypeDisplay);

    private static readonly object Sync = new();
    private static Dictionary<string, IReadOnlyList<ToolParamInfo>>? _schemas;

    /// <summary>
    /// 从 DI 中注册的 McpServerTool 实例提取工具 schema（含 SDK 真实工具名与 InputSchema），
    /// 与 SDK 工具分发完全一致；首次调用时构建并缓存。
    /// </summary>
    private static Dictionary<string, IReadOnlyList<ToolParamInfo>> GetSchemas(IServiceProvider? services)
    {
        var schemas = _schemas;
        if (schemas is not null)
            return schemas;
        lock (Sync)
        {
            schemas = _schemas;
            if (schemas is null)
            {
                schemas = BuildSchemas(services);
                _schemas = schemas;
            }
            return schemas;
        }
    }

    internal static Dictionary<string, IReadOnlyList<ToolParamInfo>> BuildSchemas(IServiceProvider? services)
    {
        var result = new Dictionary<string, IReadOnlyList<ToolParamInfo>>(StringComparer.Ordinal);
        if (services is null)
            return result;
        foreach (var tool in services.GetServices<McpServerTool>())
        {
            var name = tool.ProtocolTool.Name;
            if (string.IsNullOrEmpty(name) || result.ContainsKey(name))
                continue;
            result[name] = ParseInputSchema(tool.ProtocolTool.InputSchema);
        }
        return result;
    }

    internal static IReadOnlyList<ToolParamInfo> ParseInputSchema(JsonElement schema)
    {
        var infos = new List<ToolParamInfo>();
        if (schema.ValueKind != JsonValueKind.Object)
            return infos;

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in requiredElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    required.Add(item.GetString()!);
            }
        }

        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in properties.EnumerateObject())
            {
                infos.Add(new ToolParamInfo(prop.Name, required.Contains(prop.Name), ExtractSchemaType(prop.Value)));
            }
        }
        return infos;
    }

    /// <summary>从 JSON Schema 属性定义中提取类型名（兼容 type 为字符串 / ["string","null"] 数组 / anyOf 的情况）。</summary>
    internal static string ExtractSchemaType(JsonElement propSchema)
    {
        if (propSchema.ValueKind != JsonValueKind.Object)
            return "?";
        if (propSchema.TryGetProperty("type", out var typeElement))
        {
            if (typeElement.ValueKind == JsonValueKind.String)
                return typeElement.GetString()!;
            if (typeElement.ValueKind == JsonValueKind.Array)
            {
                var types = typeElement.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Where(s => s != "null")
                    .ToList();
                return types.Count > 0 ? string.Join("/", types) : "?";
            }
        }
        if (propSchema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in anyOf.EnumerateArray())
            {
                var inner = ExtractSchemaType(item);
                if (inner is not ("?" or "null"))
                    return inner;
            }
        }
        return "?";
    }

    /// <summary>
    /// 请求侧预校验：发现未知参数或缺失必填参数时返回结构化错误结果，否则返回 null 放行。
    /// </summary>
    public static CallToolResult? BuildErrorResult(RequestContext<CallToolRequestParams> request)
    {
        var paramsValue = request.Params;
        if (paramsValue?.Name is null)
            return null;
        var schemas = GetSchemas(request.Server?.Services);
        if (!schemas.TryGetValue(paramsValue.Name, out var schema))
            return null;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var receivedKeys = new HashSet<string>(paramsValue.Arguments?.Keys ?? [], StringComparer.Ordinal);
        var schemaNames = new HashSet<string>(schema.Select(s => s.Name), StringComparer.Ordinal);

        var unknown = receivedKeys.Where(k => !schemaNames.Contains(k)).ToList();
        var missing = schema.Where(s => s.Required && !receivedKeys.Contains(s.Name)).Select(s => s.Name).ToList();
        if (unknown.Count == 0 && missing.Count == 0)
            return null;

        var parts = new List<string>();
        var hints = new List<ToolErrorHint>();
        var hintArgs = (object?)paramsValue.Arguments ?? new Dictionary<string, JsonElement?>();
        if (missing.Count > 0)
        {
            parts.Add("缺少必填参数：" + string.Join("、", missing));
            foreach (var name in missing)
                hints.Add(new ToolErrorHint(paramsValue.Name, hintArgs, $"缺少必填参数 '{name}'。"));
        }
        if (unknown.Count > 0)
        {
            var tips = unknown.Select(u =>
            {
                var sug = FindSuggestion(u, schemaNames);
                return sug is null ? $"'{u}'" : $"'{u}'（是否想传 '{sug}'？）";
            });
            parts.Add("未知参数：" + string.Join("、", tips));
            foreach (var u in unknown)
            {
                var sug = FindSuggestion(u, schemaNames);
                hints.Add(new ToolErrorHint(paramsValue.Name, hintArgs,
                    sug is null ? $"未知参数 '{u}' 不在预期参数中。" : $"未知参数 '{u}'，是否想传 '{sug}'？"));
            }
        }

        parts.Add("预期参数：" + FormatSchema(schema));
        parts.Add("已收到参数：" + (receivedKeys.Count == 0 ? "（无）" : string.Join("、", receivedKeys)));

        var details = $"调用工具 '{paramsValue.Name}' 失败：参数无效。{string.Join("；", parts)}";
        return ErrorResult(paramsValue.Name, details, hints, stopwatch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// 异常侧转换：把 SDK 参数绑定异常（缺失必填参数 / 类型错误）转为结构化错误；
    /// 无法识别的异常返回 null，由调用方决定是否重抛。
    /// </summary>
    public static CallToolResult? BuildErrorFromException(RequestContext<CallToolRequestParams> request, Exception ex)
    {
        var paramsValue = request.Params;
        if (paramsValue?.Name is null)
            return null;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var receivedKeys = paramsValue.Arguments is null
            ? (IReadOnlyCollection<string>)Array.Empty<string>()
            : (IReadOnlyCollection<string>)paramsValue.Arguments.Keys;
        var hintArgs = (object?)paramsValue.Arguments ?? new Dictionary<string, JsonElement?>();
        var expected = FormatSchema(GetSchemas(request.Server?.Services).TryGetValue(paramsValue.Name, out var schema) ? schema : null);

        // SDK 绑定错误：必填参数缺失。
        if (ex is ArgumentException && ex.Message.Contains("required parameter", StringComparison.OrdinalIgnoreCase))
        {
            var paramName = ExtractRequiredParamName(ex.Message);
            var details = $"调用工具 '{paramsValue.Name}' 失败：缺少必填参数 '{paramName}'。" +
                          $"预期参数：{expected}；已收到参数：{(receivedKeys.Count > 0 ? string.Join("、", receivedKeys) : "（无）")}。";
            return ErrorResult(paramsValue.Name, details,
                [new ToolErrorHint(paramsValue.Name, hintArgs, $"缺少必填参数 '{paramName}'。")],
                stopwatch.Elapsed.TotalMilliseconds);
        }

        // SDK 绑定错误：参数类型无法转换。
        if (ex is JsonException)
        {
            var details = $"调用工具 '{paramsValue.Name}' 失败：参数类型错误。" +
                          $"预期参数：{expected}；已收到参数：{(receivedKeys.Count > 0 ? string.Join("、", receivedKeys) : "（无）")}。";
            return ErrorResult(paramsValue.Name, details,
                [new ToolErrorHint(paramsValue.Name, hintArgs, "参数类型与预期不符，请检查参数值类型。")],
                stopwatch.Elapsed.TotalMilliseconds);
        }

        return null;
    }

    internal static string FormatSchema(IReadOnlyList<ToolParamInfo>? schema)
    {
        if (schema is null)
            return "（未知工具）";
        if (schema.Count == 0)
            return "（本工具无参数）";
        return string.Join("、", schema.Select(s => $"{s.Name}({s.TypeDisplay}, {(s.Required ? "必填" : "可选")})"));
    }

    private static string ExtractRequiredParamName(string message)
    {
        // SDK 消息形如：The arguments dictionary is missing a value for the required parameter 'mod'.
        var quote = message.IndexOf('\'');
        if (quote >= 0)
        {
            var end = message.IndexOf('\'', quote + 1);
            if (end > quote + 1)
                return message.Substring(quote + 1, end - quote - 1);
        }
        return "?";
    }

    internal static string? FindSuggestion(string unknown, IReadOnlyCollection<string> candidates)
    {
        var ci = candidates.FirstOrDefault(c => string.Equals(c, unknown, StringComparison.OrdinalIgnoreCase));
        if (ci is not null)
            return ci;
        var best = candidates
            .Select(c => (Name: c, Distance: Levenshtein(unknown, c)))
            .Where(x => x.Distance <= 2)
            .OrderBy(x => x.Distance)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        return best.Name;
    }

    internal static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }

    private static CallToolResult ErrorResult(string toolName, string details, IEnumerable<ToolErrorHint> hints, double durationMs)
    {
        var json = ResponseFormatter.Error("invalid_argument", "Invalid argument", details, hints, durationMs);
        return new CallToolResult
        {
            IsError = true,
            Content = new ContentBlock[] { new TextContentBlock { Text = json } },
        };
    }
}
