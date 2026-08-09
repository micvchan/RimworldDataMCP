using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class ListModsTool
{
    [McpServerTool, Description("列出 Rimworld 的 mod 及游戏本体内容包（原版 Core 与官方 DLC，source=Game）。默认只显示已激活条目的包名（packageId）；verbose=true 时返回完整数据（name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir）；includeInactive=true 时额外包含未激活的条目。")]
    public static CallToolResult ListMods(
        [Description("是否额外包含未激活的 mod。默认 false：仅列出已激活的 mod。")] bool includeInactive = false,
        [Description("是否返回完整数据（packageId、name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir 等）。默认 false：仅返回包名列表。")] bool verbose = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var catalogService = ServiceLocator.Catalog;
            var catalog = catalogService.GetCatalog();
            // ModsConfig.xml 缺失时激活状态未知，默认退化为列出全部。
            var activeModsKnown = catalog.ModsConfigPath != null;
            // mod 与游戏本体内容包（原版 Core / 官方 DLC）统一列出，形式相同（source=Game）。
            var all = catalog.Mods.Concat(catalogService.GetGameContentPackRecords()).ToList();
            var mods = includeInactive || !activeModsKnown
                ? all
                : all.Where(catalogService.IsActive).ToList();

            if (!verbose)
            {
                return new
                {
                    mods = mods.Select(m => m.PackageId).ToList(),
                    count = mods.Count,
                    activeOnly = !includeInactive && activeModsKnown,
                    activeModsKnown
                };
            }

            return new
            {
                mods = mods.Select(m => new
                {
                    m.PackageId,
                    m.Name,
                    m.DirectoryName,
                    source = m.Source,
                    path = m.ModPath,
                    m.WorkshopId,
                    isActive = catalogService.IsActive(m)
                }),
                count = mods.Count,
                activeOnly = !includeInactive && activeModsKnown,
                activeModsKnown,
                duplicates = catalog.Duplicates.Select(d => new
                {
                    key = d.Key,
                    mods = d.Mods.Select(m => new
                    {
                        m.PackageId,
                        m.Name,
                        m.DirectoryName,
                        source = m.Source,
                        path = m.ModPath
                    })
                }),
                modsConfigPath = catalog.ModsConfigPath,
                gameDir = catalog.Install?.GameDir,
                workshopDir = catalog.Install?.WorkshopDir
            };
        });
    }
}
