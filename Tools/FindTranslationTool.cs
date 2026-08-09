using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class FindTranslationTool
{
    [McpServerTool(Name = "find_translation"), Description("按字符串查询翻译所在文件：在指定语言（默认激活语言）中搜索 Keyed 键值对翻译（defInjected=false，默认）或 DefInjected 注入翻译（defInjected=true），支持正则（regex=true）。Keyed 匹配 key/value，DefInjected 匹配 defName/field/value，按匹配度降序返回前 limit 条；每条含所在文件 file/filePath、行号 line、来源 mod 与 matchScore。")]
    public static string FindTranslation(
        [Description("搜索词：Keyed 时匹配 key 或 value，DefInjected（defInjected=true）时匹配 defName/field/value（子串/前缀/精确，大小写不敏感）；regex=true 时为正则表达式。必填。")] string query,
        [Description("是否搜索 DefInjected 注入翻译：true 时匹配 defName/field/value；false（默认）搜索 Keyed 键值对翻译（key/value）。")] bool defInjected = false,
        [Description("是否将 query 作为正则表达式匹配。默认 false。")] bool regex = false,
        [Description("目标语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言。")] string? language = null,
        [Description("返回的最大结果数（0=返回全部匹配，范围1–10000）。默认 5。")] int limit = 5,
        [Description("分页偏移：跳过前 offset 个匹配结果后再返回（配合 limit 分页）。默认 0。")] int offset = 0,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("参数 query 不能为空。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var lang = catalog.ResolveLanguage(version, language);
            if (lang == null)
            {
                throw new ToolErrorException(
                    "language_not_found",
                    "当前没有任何已加载的语言（内容包缺少 Languages 目录）。",
                    hints: new[] { new ToolErrorHint("list_languages", new { }, "列出所有已加载语言") });
            }

            var clampedLimit = Math.Clamp(limit, 0, 10000);
            var clampedOffset = Math.Max(0, offset);
            var langName = lang.FriendlyNameEnglish;

            if (defInjected)
            {
                var result = catalog.SearchDefInjected(query.Trim(), regex, version, lang, clampedLimit, clampedOffset);
                return new
                {
                    resolvedLanguage = langName,
                    kind = "defInjected",
                    count = result.Items.Count,
                    totalMatches = result.Total,
                    matches = result.Items.Select(m => new
                    {
                        kind = "defInjected",
                        defName = m.Entry.DefName,
                        defType = m.Entry.DefType,
                        field = m.Entry.Field,
                        value = m.Entry.Value,
                        language = langName,
                        isPlaceholder = m.Entry.IsPlaceholder,
                        line = m.Entry.Line,
                        file = m.Entry.File,
                        filePath = m.Entry.FilePath,
                        mod = ToMod(m.Entry.Pack),
                        matchScore = m.Score
                    })
                };
            }

            var keyed = catalog.SearchKeyed(query.Trim(), version, lang, clampedLimit, clampedOffset, regex);
            return new
            {
                resolvedLanguage = langName,
                kind = "keyed",
                count = keyed.Items.Count,
                totalMatches = keyed.Total,
                matches = keyed.Items.Select(m => new
                {
                    kind = "keyed",
                    key = m.Entry.Key,
                    value = m.Entry.Value,
                    language = langName,
                    isPlaceholder = m.Entry.IsPlaceholder,
                    line = m.Entry.Line,
                    file = m.Entry.File,
                    filePath = m.Entry.FilePath,
                    mod = ToMod(m.Entry.Pack),
                    matchScore = m.Score
                })
            };
        });
    }

    private static object ToMod(ContentPack pack) => new
    {
        packageId = pack.PackageId,
        name = pack.Name,
        directoryName = pack.DirectoryName,
        source = pack.Kind,
        path = pack.RootPath
    };
}
