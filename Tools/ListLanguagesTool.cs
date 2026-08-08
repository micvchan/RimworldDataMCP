using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class ListLanguagesTool
{
    [McpServerTool(Name = "list_languages"), Description("列出目前所有可用语言（来自加载中的内容包）：返回全部已加载语言的 friendlyNameEnglish（按 folderName 排序）与当前激活语言（friendlyNameEnglish；读取用户数据目录 Config/Prefs.xml 的 langFolderName，缺失/无效或未命中时回退默认语言 English）。")]
    public static string ListLanguages(
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var languages = catalog.GetLanguages(version).Select(l => l.FriendlyNameEnglish).ToList();
            var (active, _) = catalog.GetActiveLanguage(version);
            return new
            {
                languages,
                count = languages.Count,
                activeLanguage = active?.FriendlyNameEnglish
            };
        });
    }
}
