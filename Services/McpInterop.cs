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

    /// <summary>读配置（不走缓存）。path 为空时读 ConfigPath。</summary>
    public static List<ShadowEntry> Load(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? ConfigPath : path!;
        var list = new List<ShadowEntry>();
        try
        {
            if (!File.Exists(file)) return list;
            var node = JsonNode.Parse(File.ReadAllText(file));
            if (node?["shadows"] is not JsonArray arr) return list;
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
            return list;
        }
        catch (Exception ex)
        {
            // 配置坏了按"没有屏蔽"处理：宁可多列出工具，也不能让服务起不来；但必须留痕。
            Console.Error.WriteLine($"[interop] 读取 {file} 失败，按无屏蔽处理：{ex.GetType().Name}: {ex.Message}");
            return list;
        }
    }

    /// <summary>读配置；文件时间戳变了就重读（改完不用重启服务）。</summary>
    public static List<ShadowEntry> Shadows()
    {
        if (!File.Exists(ConfigPath)) return _cache = new List<ShadowEntry>();
        var stamp = File.GetLastWriteTimeUtc(ConfigPath);
        if (_cache != null && stamp == _cacheStamp) return _cache;
        _cacheStamp = stamp;
        return _cache = Load(ConfigPath);
    }

    public static ShadowEntry? Find(string tool) =>
        Shadows().FirstOrDefault(s => string.Equals(s.Tool, tool, StringComparison.OrdinalIgnoreCase));

    public static bool IsShadowed(string tool) => Find(tool) != null;

    /// <summary>本程序集里注册过的全部工具名（含已被屏蔽的），供 set_interop 校验写入。</summary>
    public static IReadOnlyList<string> AllToolNames()
    {
        var names = new List<string>();
        foreach (var type in typeof(McpInterop).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null) continue;
                names.Add(string.IsNullOrWhiteSpace(attr.Name) ? method.Name : attr.Name!);
            }
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>按工具名增量写入一条屏蔽记录（有则覆盖，无则追加），不碰其他条目。</summary>
    public static (bool Changed, ShadowEntry? Before) Upsert(string tool, string by, string reason, string? path = null)
    {
        var list = path is null ? Shadows().ToList() : Load(path);
        var i = list.FindIndex(s => string.Equals(s.Tool, tool, StringComparison.OrdinalIgnoreCase));
        var before = i >= 0 ? list[i] : null;
        var entry = new ShadowEntry { Tool = tool, By = by, Reason = reason };
        if (i >= 0) list[i] = entry;
        else list.Add(entry);
        Write(list, path);
        return (before is null || before.By != by || before.Reason != reason, before);
    }

    /// <summary>按工具名移除一条记录；没有就原样返回 false，不算失败。</summary>
    public static (bool Changed, ShadowEntry? Removed) Remove(string tool, string? path = null)
    {
        var list = path is null ? Shadows().ToList() : Load(path);
        var i = list.FindIndex(s => string.Equals(s.Tool, tool, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return (false, null);
        var removed = list[i];
        list.RemoveAt(i);
        Write(list, path);
        return (true, removed);
    }

    /// <summary>清空所有屏蔽记录，返回清掉的条数。</summary>
    public static int Clear(string? path = null)
    {
        var n = path is null ? Shadows().Count : Load(path).Count;
        Write(Array.Empty<ShadowEntry>(), path);
        return n;
    }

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

    public static void Write(IEnumerable<ShadowEntry> entries, string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? ConfigPath : path!;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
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
        File.WriteAllText(file, obj.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        if (string.Equals(file, ConfigPath, StringComparison.OrdinalIgnoreCase)) _cache = null;
    }
}

