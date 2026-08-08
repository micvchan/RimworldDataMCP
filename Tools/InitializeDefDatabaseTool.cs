using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class InitializeDefDatabaseTool
{
    [McpServerTool(Name = "initialize_def_database"), Description("初始化（或加载）指定游戏版本的 Def 数据库：扫描游戏数据（Data/Core 与 DLC）与已激活的本地/创意工坊 mod 的全部 Defs 与 Patches XML，构建含 XML 继承合并能力的数据库并持久化到 SQLite 缓存。首次调用全量构建（updateMode=full）；再次调用且文件无变化时直接加载缓存（updateMode=cache-hit）；XML 文件或内容包顺序变化时增量更新（updateMode=incremental，报告 changed/added/removedFiles）。forceRefresh=true 丢弃缓存强制全量重建；includeInactive=true 额外纳入未激活的 mod。")]
    public static string InitializeDefDatabase(
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本（Version.txt）。")] string? version = null,
        [Description("是否额外纳入未激活的 mod（追加到加载顺序队尾）。默认 false：仅加载已激活的内容包。")] bool includeInactive = false,
        [Description("是否丢弃该版本缓存（内存与 SQLite 文件）并强制全量重建。默认 false。")] bool forceRefresh = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var state = catalog.Initialize(version, includeInactive, forceRefresh);

            return new
            {
                version = state.Version,
                updateMode = state.UpdateMode,
                contentPackCounts = new
                {
                    game = state.GamePackCount,
                    local = state.LocalPackCount,
                    workshop = state.WorkshopPackCount
                },
                defCount = state.DefCount,
                templateCount = state.TemplateCount,
                patchOperationCount = state.PatchOperationCount,
                patchFileCount = state.PatchFileCount,
                typeCount = state.TypeCount,
                languageCount = state.LanguageCount,
                keyedCount = state.KeyedCount,
                defInjectedCount = state.DefInjectedCount,
                buildDurationMs = state.BuildDurationMs,
                changedFiles = state.ChangedFiles,
                addedFiles = state.AddedFiles,
                removedFiles = state.RemovedFiles,
                cachePath = state.CachePath,
                activeModsKnown = state.ActiveModsKnown
            };
        });
    }
}
