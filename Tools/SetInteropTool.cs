using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SetInteropTool
{
    [McpServerTool(Name = "set_interop"), Description("维护本服务与邻居 MCP 的互操作配置 <root>\\_State\\mcp-interop.json：当某个能力在别的 MCP（如 RimArcho）上更齐全时，把本服务重复的那个工具从 tools/list 里摘掉，避免 agent 看到两套口径。只改可见性，不改任何执行逻辑；删除记录即恢复。"
        + "action=list 查看现状；action=add 需要 tool 与 by，按工具名增量写入（覆盖同名，不动其他条目）；action=remove 需要 tool，按工具名删除，删除别人写的条目需要 force=true；action=clear 需要 force=true。"
        + "写入在下次启动服务后生效（本进程的 tools/list 已固定），返回里 restartRequired 会标明。")]
    public static CallToolResult SetInterop(
        [Description("操作类型：list（列出）、add（新增或覆盖一条）、remove（删除一条）、clear（清空全部）。")] string action,
        [Description("要屏蔽的本服务工具名，例如 \"search_defs\"。add / remove 必填；list / clear 可省略。")] string? tool = null,
        [Description("谁接管了这个能力，例如 \"ToumanLin/RimArcho\"。add 必填，会原样写进配置并在启动日志里打印。")] string? by = null,
        [Description("为什么把这件事让出去，例如 \"排序规则更全，含 1.7 图鉴\"。add 可选。")] string? reason = null,
        [Description("remove 时允许删除 by 与本次 by 不一致的条目；clear 时必须为 true。默认 false。")] bool force = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(action))
                throw new ArgumentException("参数 action 不能为空，可选 list / add / remove / clear。");

            switch (action.Trim().ToLowerInvariant())
            {
                case "list":
                    return new
                    {
                        action = "list",
                        configPath = McpInterop.ConfigPath,
                        count = McpInterop.Shadows().Count,
                        shadows = McpInterop.Shadows()
                    };

                case "add":
                {
                    if (string.IsNullOrWhiteSpace(tool))
                        throw new ArgumentException("参数 tool 不能为空：add 需要指定要屏蔽的工具名。");
                    if (string.IsNullOrWhiteSpace(by))
                        throw new ArgumentException("参数 by 不能为空：add 需要写清是谁接管了这个能力，否则以后没人敢删这条记录。");

                    var known = McpInterop.AllToolNames();
                    var match = known.FirstOrDefault(k => string.Equals(k, tool.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        throw new ArgumentException($"本服务没有名为 \"{tool.Trim()}\" 的工具，写进去也屏蔽不到任何东西。现有工具：{string.Join(", ", known)}。");

                    var (changed, before) = McpInterop.Upsert(match, by.Trim(), (reason ?? "").Trim());
                    return new
                    {
                        action = "add",
                        tool = match,
                        changed,
                        previous = before,
                        shadows = McpInterop.Shadows(),
                        restartRequired = true,
                        message = changed
                            ? $"已屏蔽 {match}（{by.Trim()}）。重启服务后 tools/list 才会少这一项。"
                            : $"{match} 的记录与本次写入完全一致，未改动。"
                    };
                }

                case "remove":
                {
                    if (string.IsNullOrWhiteSpace(tool))
                        throw new ArgumentException("参数 tool 不能为空：remove 需要指定要恢复的工具名。");

                    var existing = McpInterop.Find(tool.Trim());
                    if (existing is null)
                        return new
                        {
                            action = "remove",
                            tool = tool.Trim(),
                            changed = false,
                            shadowed = false,
                            shadows = McpInterop.Shadows(),
                            restartRequired = false,
                            message = $"没有 {tool.Trim()} 的屏蔽记录，本来就没被藏起来，无需恢复。"
                        };

                    if (!force
                        && !string.IsNullOrWhiteSpace(existing.By)
                        && !string.Equals(existing.By, by?.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"{existing.Tool} 这条记录是 {existing.By} 写的，不是 {by ?? "(未提供 by)"}。确认要删请传 force=true。");
                    }

                    var (changed, removed) = McpInterop.Remove(existing.Tool);
                    return new
                    {
                        action = "remove",
                        tool = existing.Tool,
                        changed,
                        removed,
                        shadows = McpInterop.Shadows(),
                        restartRequired = true,
                        message = changed
                            ? $"已恢复 {existing.Tool}。重启服务后它会重新出现在 tools/list 里。"
                            : $"{existing.Tool} 没有变化。"
                    };
                }

                case "clear":
                {
                    if (!force)
                        throw new ArgumentException("clear 会清空所有屏蔽记录（包括别人写的），需要 force=true 确认。");

                    var n = McpInterop.Clear();
                    return new
                    {
                        action = "clear",
                        removed = n,
                        shadows = McpInterop.Shadows(),
                        restartRequired = n > 0,
                        message = $"已清空 {n} 条屏蔽记录。重启服务后全部工具恢复可见。"
                    };
                }

                default:
                    throw new ArgumentException($"action 只能是 list / add / remove / clear，收到 \"{action}\"。");
            }
        });
    }
}
