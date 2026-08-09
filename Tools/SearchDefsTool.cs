using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SearchDefsTool
{
    [McpServerTool(Name = "search_defs"), Description("在 Def 数据库中按 defName 或翻译后 label/description 搜索有效 Def（regex=true 时按正则匹配 defName/label/description），可按 type（Def 类型）与 mod（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。label/description 使用翻译文本（language 参数指定）。xpath=true 时改为把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def，忽略 regex/type/language，mod过滤器仍生效，响应附 matchedTemplateCount（xpath 命中的模板标识符数；有效 Def 在 results 返回，仅命中模板时 results 为空，可据此确认）。")]
    public static CallToolResult SearchDefs(
        [Description("搜索词：defName、翻译后 label 或 description 的子串/前缀/精确（大小写不敏感）；regex=true 时为正则表达式；xpath=true 时作为 XPath 1.0 表达式（大小写敏感，可命中单个或多个 Def，如 Defs/ThingDef[defName=\"X\" or defName=\"Y\"]、Defs/ThingDef[statBases/MoveSpeed > 5]）。必填。")] string query,
        [Description("是否将 query 作为正则表达式匹配。默认 false；xpath=true 时忽略。")] bool regex = false,
        [Description("是否把 query 作为 XPath 1.0 表达式直接在统一 Defs 文档上检索 Def（大小写敏感，可命中单个或多个 Def）。默认 false；true 时忽略 regex/type/language，mod 过滤器仍生效。")] bool xpath = false,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）；xpath=true 时忽略。")] string? type = null,
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"；xpath=true 时仍生效（后置过滤）。")] string? mod = null,
        [Description("返回的最大结果数（默认 10，0=返回全部匹配，范围 0-10000）。")] int limit = 10,
        [Description("分页偏移：跳过前 offset 个匹配结果后再返回。默认 0。")] int offset = 0,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("搜索label、description所用语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言；xpath=true 时忽略。")] string? language = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空：xpath=true 时作为 XPath 表达式，否则作为搜索词。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var clampedLimit = Math.Clamp(limit, 0, 10000);
            var clampedOffset = Math.Max(0, offset);

            // xpath 模式：把 query 作为 XPath 1.0 表达式求值（mod 后置过滤），忽略 regex/type/language。
            if (xpath)
            {
                var result = catalog.QueryDefsByXPath(query.Trim(), clampedLimit, version, mod, clampedOffset, includeInactive);
                return new
                {
                    matchedTemplateCount = result.MatchedTemplateCount,
                    count = result.Defs.Count,
                    totalMatches = result.Total,
                    remaining = Math.Max(0, result.Total - clampedOffset - result.Defs.Count),
                    results = result.Defs.Select(d =>
                    {
                        var (label, _) = catalog.GetTranslatedLabelAndDescription(d, version, language, includeInactive);
                        return new
                        {
                            defName = d.DefName,
                            type = d.Type,
                            label,
                            packageId = d.Pack.PackageId
                        };
                    })
                };
            }

            var lang = catalog.ResolveLanguage(version, language, includeInactive);
            var searchResult = catalog.SearchDefs(query.Trim(), regex, type, mod, clampedLimit, version, language, clampedOffset, includeInactive);

            return new
            {
                count = searchResult.Items.Count,
                totalMatches = searchResult.Total,
                remaining = Math.Max(0, searchResult.Total - clampedOffset - searchResult.Items.Count),
                results = searchResult.Items.Select(m =>
                {
                    var (label, _) = catalog.GetTranslatedLabelAndDescription(m.Def, version, language, includeInactive);
                    return new
                    {
                        defName = m.Def.DefName,
                        type = m.Def.Type,
                        label,
                        packageId = m.Def.Pack.PackageId,
                        matchScore = m.Score
                    };
                })
            };
        });
    }
}
