using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace RimworldDataServer;

/// <summary>
/// 与其他 RimWorld MCP / 工具的互操作：当机器上已经装了一个在这些能力上更齐全的 MCP 时，
/// 把本服务里重复的那些工具**从 tools/list 里摘掉**（不是运行时报错，是根本不列出来），
/// 免得 agent 在同一件事上看到两套口径。
///
/// 配置：&lt;root&gt;\_State\mcp-interop.json
/// { "shadows": [ { "tool": "sort_plan", "by": "ToumanLin/RimArcho", "reason": "…" } ] }
///
/// 只影响工具可见性，不改任何行为；删掉记录（或调 set_interop）就恢复。
/// </summary>
public static class McpInterop
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed class ShadowEntry
    {
        public string Tool { get; set; } = "";
        public string By { get; set; } = "";
        public string Reason { get; set; } = "";
    }

    public static string Root =>
        Environment.GetEnvironmentVariable("RIMWORLD_ROOT") is { Length: > 0 } r ? r : @"E:\RimWorld";

    public static string ConfigPath => Path.Combine(Root, "_State", "mcp-interop.json");

    private static List<ShadowEntry>? _cache;
    private static DateTime _cacheStamp;

    /// <summary>读配置；文件时间戳变了就重读（改完不用重启服务）。</summary>
    public static List<ShadowEntry> Shadows()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return _cache = new List<ShadowEntry>();
            var stamp = File.GetLastWriteTimeUtc(ConfigPath);
            if (_cache != null && stamp == _cacheStamp) return _cache;
            var node = JsonNode.Parse(File.ReadAllText(ConfigPath));
            var list = new List<ShadowEntry>();
            if (node?["shadows"] is JsonArray arr)
                foreach (var item in arr)
                {
                    if (item is null) continue;
                    list.Add(new ShadowEntry
                    {
                        Tool = (string?)item["tool"] ?? "",
                        By = (string?)item["by"] ?? "",
                        Reason = (string?)item["reason"] ?? ""
                    });
                }
            _cacheStamp = stamp;
            return _cache = list;
        }
        catch
        {
            return _cache ??= new List<ShadowEntry>();
        }
    }

    public static ShadowEntry? Find(string tool) =>
        Shadows().FirstOrDefault(s => string.Equals(s.Tool, tool, StringComparison.OrdinalIgnoreCase));

    public static bool IsShadowed(string tool) => Find(tool) != null;

    /// <summary>把带 [McpServerToolType] 的类里没被屏蔽的工具注册出去。</summary>
    public static IEnumerable<McpServerTool> VisibleTools(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null) continue;
                var name = string.IsNullOrWhiteSpace(attr.Name) ? method.Name : attr.Name!;
                var shadow = Find(name);
                if (shadow != null)
                {
                    Console.Error.WriteLine($"[interop] 屏蔽 {name}（{shadow.By} 更齐全：{shadow.Reason}）");
                    continue;
                }
                yield return McpServerTool.Create(method);
            }
        }
    }

    public static void Write(IEnumerable<ShadowEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        var obj = new JsonObject
        {
            ["shadows"] = new JsonArray(entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Tool))
                .Select(e => (JsonNode)new JsonObject
                {
                    ["tool"] = e.Tool,
                    ["by"] = e.By,
                    ["reason"] = e.Reason
                }).ToArray())
        };
        File.WriteAllText(ConfigPath, obj.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        _cache = null;
    }
}

