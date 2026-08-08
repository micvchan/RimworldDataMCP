using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class FindKeyedTranslationTool
{
    [McpServerTool(Name = "find_keyed_translation"), Description("按字符串查询键值对翻译（Keyed）所在文件：在指定语言（默认激活语言）中匹配 key（精确 100 / 前缀 80 / 包含 60）或 value（包含 40），按分数降序返回前 limit 条；每条含 key、value、language（friendlyNameEnglish）、isPlaceholder、行号 line、所在文件 file/filePath 与来源 mod。")]
    public static string FindKeyedTranslation(
        [Description("搜索词：key 或 value 的子串/前缀/精确（大小写不敏感）。")] string query,
        [Description("目标语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言。")] string? language = null,
        [Description("返回的最大结果数（1–50，超出自动收敛）。默认 5。")] int limit = 5,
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

            var clampedLimit = Math.Clamp(limit, 1, 50);
            var result = catalog.SearchKeyed(query.Trim(), version, lang, clampedLimit);

            return new
            {
                query = query.Trim(),
                language = string.IsNullOrWhiteSpace(language) ? "active" : language.Trim(),
                resolvedLanguage = lang.FriendlyNameEnglish,
                count = result.Items.Count,
                totalMatches = result.Total,
                matches = result.Items.Select(m => new
                {
                    key = m.Entry.Key,
                    value = m.Entry.Value,
                    language = lang.FriendlyNameEnglish,
                    isPlaceholder = m.Entry.IsPlaceholder,
                    line = m.Entry.Line,
                    file = m.Entry.File,
                    filePath = m.Entry.FilePath,
                    mod = new
                    {
                        packageId = m.Entry.Pack.PackageId,
                        name = m.Entry.Pack.Name,
                        directoryName = m.Entry.Pack.DirectoryName,
                        source = m.Entry.Pack.Kind,
                        path = m.Entry.Pack.RootPath
                    },
                    matchScore = m.Score
                })
            };
        });
    }
}
