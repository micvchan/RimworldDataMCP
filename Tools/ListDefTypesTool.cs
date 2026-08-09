using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class ListDefTypesTool
{
    [McpServerTool(Name = "list_def_types"), Description("列出数据库中全部已知 Def 类型（根元素名，忽略大小写去重并排序），可按 mod（包名/目录名）过滤来源，支持 limit（0=全部，默认 0，最大 10000）与 offset 分页。mod 无效返回 mod_not_found。")]
    public static CallToolResult ListDefTypes(
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"。")] string? mod = null,
        [Description("返回的最大条数（0=全部，默认 0，最大 10000）。")] int limit = 0,
        [Description("跳过前 N 条（分页偏移）。默认 0。")] int offset = 0,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (offset < 0)
                throw new ArgumentException("参数 offset 不能为负数。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var clampedLimit = Math.Clamp(limit, 0, 10000);
            var result = catalog.ListDefTypes(mod, clampedLimit, offset, version, includeInactive);

            return new
            {
                count = result.Types.Count,
                total = result.Total,
                remaining = Math.Max(0, result.Total - offset - result.Types.Count),
                types = result.Types
            };
        });
    }
}
