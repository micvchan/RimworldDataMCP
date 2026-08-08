using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SearchDefsTool
{
    [McpServerTool(Name = "search_defs"), Description("在 Def 数据库中按 defName 或翻译后 label/description 搜索有效 Def（regex=true 时按正则匹配 defName/label/description），可按 type（Def 类型）与 mod（包名/目录名）过滤，按匹配程度排序：defName 精确 100 > 前缀 80 > 包含 60 > label 精确 50 > 前缀 40 > 包含 30 > description 精确 25 > 前缀 20 > 包含 15，默认返回前 5 个（limit 1–50）。label/description 使用翻译文本（language 参数指定，默认激活语言；缺翻译回退默认语言 English 再回退原始值）。非正则模式搜索走 SQLite 索引/FTS5 加速。xpath=true 时改为把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def（游戏式 SelectNodes，大小写敏感，可命中单个或多个 Def），忽略 regex/type/language，mod 仍生效（在 xpath 命中结果上后置过滤来源），响应附 matchedNodeCount（xpath 原始匹配节点数）。")]
    public static string SearchDefs(
        [Description("搜索词：defName、翻译后 label 或 description 的子串/前缀/精确（大小写不敏感）；regex=true 时为正则表达式；xpath=true 时作为 XPath 1.0 表达式（游戏式 SelectNodes，大小写敏感，可命中单个或多个 Def，如 Defs/ThingDef[defName=\"X\" or defName=\"Y\"]、Defs/ThingDef[statBases/MoveSpeed > 5]）。必填。")] string query,
        [Description("是否将 query 作为正则表达式匹配（忽略大小写）。默认 false；xpath=true 时忽略。")] bool regex = false,
        [Description("是否把 query 作为 XPath 1.0 表达式直接在统一 Defs 文档上检索 Def（与游戏 SelectNodes 一致，大小写敏感，可命中单个或多个 Def）。默认 false；true 时忽略 regex/type/language，mod 仍生效（在命中结果上后置过滤来源）。")] bool xpath = false,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）；xpath=true 时忽略。")] string? type = null,
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"；xpath=true 时仍生效（后置过滤）。")] string? mod = null,
        [Description("返回的最大结果数（1–100，超出自动收敛）。默认 10。")] int limit = 10,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("搜索所用语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言；xpath=true 时忽略。")] string? language = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空：xpath=true 时作为 XPath 表达式，否则作为搜索词。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var clampedLimit = Math.Clamp(limit, 1, 100);

            // xpath 模式：把 query 作为 XPath 1.0 表达式求值（mod 后置过滤），忽略 regex/type/language。
            if (xpath)
            {
                var result = catalog.QueryDefsByXPath(query.Trim(), clampedLimit, version, mod);
                return new
                {
                    matchedNodeCount = result.MatchedNodeCount,
                    count = result.Defs.Count,
                    totalMatches = result.Total,
                    results = result.Defs.Select(d =>
                    {
                        var (label, description) = catalog.GetTranslatedLabelAndDescription(d, version, language);
                        return new
                        {
                            defName = d.DefName,
                            type = d.Type,
                            label,
                            description,
                            packageId = d.Pack.PackageId
                        };
                    })
                };
            }

            var lang = catalog.ResolveLanguage(version, language);
            var searchResult = catalog.SearchDefs(query.Trim(), regex, type, mod, clampedLimit, version, language);

            return new
            {
                count = searchResult.Items.Count,
                totalMatches = searchResult.Total,
                results = searchResult.Items.Select(m =>
                {
                    var (label, description) = catalog.GetTranslatedLabelAndDescription(m.Def, version, language);
                    return new
                    {
                        defName = m.Def.DefName,
                        type = m.Def.Type,
                        label,
                        description,
                        packageId = m.Def.Pack.PackageId,
                        matchScore = m.Score
                    };
                })
            };
        });
    }
}
