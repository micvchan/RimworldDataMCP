using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SearchModsTool
{
    [McpServerTool, Description("根据名称（包名 packageId 或目录名 directoryName）或正则表达式查询匹配的 mod 及游戏本体内容包（原版 Core 与官方 DLC，source=Game），按匹配程度排序（精确 > 前缀 > 包含），默认返回 5 条。regex=true 时将 query 当作正则表达式匹配。响应含 mods（每条含 packageId、name、directoryName、source、path、workshopId、isActive、matchScore）、count 与 totalMatches。")]
    public static CallToolResult SearchMods([Description("要搜索的 mod 名称，可为包名（packageId）或目录名（directoryName）；regex=true 时为正则表达式。不能为空。")] string query, [Description("是否把 query 当作正则表达式进行匹配。默认 false：按精确 > 前缀 > 包含的顺序匹配。")] bool regex = false, [Description("返回结果的最大数量。默认 5。")] int limit = 5)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空，请传入要搜索的包名、目录名或正则表达式。");

            var catalog = ServiceLocator.Catalog;
            var (items, total) = catalog.SearchMods(query.Trim(), regex, limit);

            return new
            {
                mods = items.Select(r => new
                {
                    r.Mod.PackageId,
                    r.Mod.Name,
                    r.Mod.DirectoryName,
                    source = r.Mod.Source,
                    path = r.Mod.ModPath,
                    r.Mod.WorkshopId,
                    isActive = r.IsActive,
                    matchScore = r.Score
                }),
                count = items.Count,
                totalMatches = total,
                remaining = Math.Max(0, total - items.Count)
            };
        });
    }
}
