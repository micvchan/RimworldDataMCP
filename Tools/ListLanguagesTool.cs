using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class ListLanguagesTool
{
    [McpServerTool(Name = "list_languages"), Description("列出目前所有可用语言（来自加载中的内容包）：返回全部已加载语言的 friendlyNameEnglish（按 folderName 排序）与当前激活语言（friendlyNameEnglish；读取用户数据目录 Config/Prefs.xml 的 langFolderName，缺失/无效或未命中时回退默认语言 English）。可选 mod（包名/目录名）过滤来源：仅保留含该来源语言目录的语言；mod 无效返回 mod_not_found。")]
    public static CallToolResult ListLanguages(
        [Description("可选的来源过滤：内容包的包名（packageId）或目录名（directoryName），如 \"ludeon.rimworld\"。")] string? mod = null,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            // 同名友好名去重：同一语言可对应多种目录名（如 "ChineseSimplified" 与 "ChineseSimplified (简体中文)"），
            // 已在发现阶段双向并入；此处按 friendlyNameEnglish 去重兜底保证不出现同名条目。
            var languages = catalog.GetLanguages(version, mod, includeInactive)
                .Select(l => l.FriendlyNameEnglish)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var (active, _) = catalog.GetActiveLanguage(version, includeInactive);
            return new
            {
                languages,
                count = languages.Count,
                activeLanguage = active?.FriendlyNameEnglish
            };
        });
    }
}
