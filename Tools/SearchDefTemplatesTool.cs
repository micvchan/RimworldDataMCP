using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class SearchDefTemplatesTool
{
    [McpServerTool(Name = "search_def_templates"), Description("在 Def 数据库中按 defName、模板 Name 或 ParentName 搜索原始节点（模板 与 继承前的具体 Def，两者继承前数据均不完整），regex=true 时按正则匹配 defName/Name/ParentName，可按 type（Def 类型）与 mod（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。不匹配 label（模板不一定有 label，且翻译注入发生在继承之后）。xpath=true 时改为把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（可基于任意 XML 元素/谓词命中单个或多个），忽略 regex/type，mod 过滤器仍生效，响应附 matchedDefCount（xpath 命中的有效 Def 标识符数；原始节点在 results 返回，含命中 Def 的继承前 XML）。")]
    public static CallToolResult SearchDefTemplates(
        [Description("搜索词：defName、模板 Name 或 ParentName 的子串/前缀/精确（大小写不敏感）；regex=true 时为正则表达式；xpath=true 时作为 XPath 1.0 表达式（大小写敏感，可命中单个或多个原始节点，如 Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]、Defs/ThingDef[defName=\"Knife\"]、Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]）。必填。")] string query,
        [Description("是否将 query 作为正则表达式匹配。默认 false；xpath=true 时忽略。")] bool regex = false,
        [Description("是否把 query 作为 XPath 1.0 表达式直接在统一 Defs 文档上检索原始节点。默认 false；true 时忽略 regex/type，mod 过滤器仍生效。")] bool xpath = false,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）；xpath=true 时忽略。")] string? type = null,
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"；xpath=true 时仍生效（后置过滤）。")] string? mod = null,
        [Description("返回的最大结果数（默认 10，0=返回全部匹配，范围 0-10000）。")] int limit = 10,
        [Description("分页偏移：跳过前 offset 个匹配结果后再返回。默认 0。")] int offset = 0,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空：xpath=true 时作为 XPath 表达式，否则作为搜索词。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var clampedLimit = Math.Clamp(limit, 0, 10000);
            var clampedOffset = Math.Max(0, offset);

            // xpath 模式：把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（mod 后置过滤），忽略 regex/type。
            if (xpath)
            {
                var result = catalog.QueryTemplatesByXPath(query.Trim(), clampedLimit, version, mod, clampedOffset, includeInactive);
                return new
                {
                    matchedDefCount = result.MatchedDefCount,
                    count = result.Nodes.Count,
                    totalMatches = result.Total,
                    remaining = Math.Max(0, result.Total - clampedOffset - result.Nodes.Count),
                    results = result.Nodes.Select(n => new
                    {
                        defName = n.DefName,
                        name = n.Name,
                        parentName = n.ParentName,
                        type = n.Type,
                        label = n.Label,
                        packageId = n.Pack.PackageId
                    })
                };
            }

            var searchResult = catalog.SearchTemplates(query.Trim(), regex, type, mod, clampedLimit, version, clampedOffset, includeInactive);

            return new
            {
                count = searchResult.Items.Count,
                totalMatches = searchResult.Total,
                remaining = Math.Max(0, searchResult.Total - clampedOffset - searchResult.Items.Count),
                results = searchResult.Items.Select(m => new
                {
                    defName = m.Node.DefName,
                    name = m.Node.Name,
                    parentName = m.Node.ParentName,
                    type = m.Node.Type,
                    label = m.Node.Label,
                    packageId = m.Node.Pack.PackageId,
                    matchScore = m.Score
                })
            };
        });
    }
}
