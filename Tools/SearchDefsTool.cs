using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SearchDefsTool
{
    [McpServerTool(Name = "search_defs"), Description("在 Def 数据库中按 defName 或 label 搜索有效 Def（regex=true 时按正则匹配 defName/label），可按 type（Def 类型）与 mod（包名/目录名）过滤，按匹配程度排序：defName 精确 100 > defName 前缀 80 > defName 包含 60 > label 精确 50 > label 前缀 40 > label 包含 30，默认返回前 5 个（limit 1–50）。非正则模式搜索走 SQLite 索引/FTS5 加速。")]
    public static string SearchDefs(
        [Description("搜索词：defName 或 label 的子串/前缀/精确（大小写不敏感）；regex=true 时为正则表达式。")] string query,
        [Description("是否将 query 作为正则表达式匹配（忽略大小写）。默认 false。")] bool regex = false,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）。")] string? type = null,
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"。")] string? mod = null,
        [Description("返回的最大结果数（1–50，超出自动收敛）。默认 5。")] int limit = 5,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var clampedLimit = Math.Clamp(limit, 1, 50);
            var result = catalog.SearchDefs(query.Trim(), regex, type, mod, clampedLimit, version);

            return new
            {
                query = query.Trim(),
                regex,
                type = string.IsNullOrWhiteSpace(type) ? null : type.Trim(),
                mod = string.IsNullOrWhiteSpace(mod) ? null : mod.Trim(),
                count = result.Items.Count,
                totalMatches = result.Total,
                results = result.Items.Select(m => new
                {
                    defName = m.Def.DefName,
                    type = m.Def.Type,
                    label = m.Def.Label,
                    packageId = m.Def.Pack.PackageId,
                    matchScore = m.Score
                })
            };
        });
    }
}
