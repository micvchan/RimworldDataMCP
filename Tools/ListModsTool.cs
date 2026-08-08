using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class ListModsTool
{
    [McpServerTool, Description("列出 Rimworld 的 mod。默认只显示已激活 mod 的包名（packageId），ModsConfig.xml 缺失时无法判断激活状态则列出全部；设置 verbose=true 显示完整数据（name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir），设置 includeInactive=true 额外包含未激活的 mod。")]
    public static string ListMods([Description("是否额外包含未激活的 mod。默认 false：仅列出已激活的 mod（ModsConfig.xml 缺失时无法判断激活状态，此时会列出全部）。")] bool includeInactive = false, [Description("是否返回完整数据（packageId、name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir 等）。默认 false：仅返回包名列表。")] bool verbose = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var catalogService = ServiceLocator.Catalog;
            var catalog = catalogService.GetCatalog();
            // ModsConfig.xml 缺失时激活状态未知，默认退化为列出全部 mod。
            var activeModsKnown = catalog.ModsConfigPath != null;
            var mods = includeInactive || !activeModsKnown
                ? catalog.Mods
                : catalog.Mods.Where(catalogService.IsActive).ToList();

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
