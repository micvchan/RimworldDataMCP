using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetModInfoTool
{
    [McpServerTool, Description("根据 mod 的包名（packageId）或目录名，获取该 mod 在当前游戏版本下实际会加载的程序集（*.dll）绝对路径列表，供 DecompilerServer 的 load_assembly(assemblyPath) 使用。当解析到游戏本体内容包（原版 Core / 官方 DLC，source=Game）时直接返回特殊响应：kind=game_content_pack，含 managedDir、assemblyFile（主程序集 Assembly-CSharp.dll）与 Managed 目录下的程序集列表（游戏本体代码所在）。其余 mod 的响应含完整的 mod 信息、gameVersion、resolvedVersion、assemblies 与 count；groupByVersion=true 时额外返回按加载目录分组的 groups（folder、path、assemblies、count）。")]
    public static CallToolResult GetModInfo(
        [Description("mod 的包名（packageId）或目录名（directoryName），例如 \"ludeon.rimworld\" 或 \"brrainz.harmony\"。")] string mod,
        [Description("要解析的游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本（Version.txt）。")] string? version = null,
        [Description("是否按加载目录分组返回（groups：版本目录 / Common / 根目录，每组的 folder、path、assemblies）。默认 false：仅返回合并去重后的有效程序集列表。")] bool groupByVersion = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(mod))
                throw new ArgumentException("参数 mod 不能为空，请传入 mod 的包名或目录名。");

            var catalog = ServiceLocator.Catalog;
            var record = catalog.ResolveMod(mod.Trim());

            // 游戏本体内容包（原版 Core / 官方 DLC）：不走 mod 加载目录解析，直接返回特殊响应。
            if (record.Source == ModSource.Game)
            {
                var install = catalog.GetCatalog().Install;
                var managedDir = install?.ManagedDir;
                var assemblies = string.IsNullOrEmpty(managedDir) || !Directory.Exists(managedDir)
                    ? new List<string>()
                    : Directory.EnumerateFiles(managedDir, "*.dll", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                return new
                {
                    kind = "game_content_pack",
                    mod = new
                    {
                        record.PackageId,
                        record.Name,
                        record.DirectoryName,
                        source = record.Source,
                        path = record.ModPath
                    },
                    gameVersion = install?.Version,
                    note = "游戏本体内容包不通过 mod 加载目录加载程序集；游戏本体代码位于 managedDir，其中 assemblyFile（Assembly-CSharp.dll）为主程序集，可直接用于 load_assembly。",
                    managedDir,
                    assemblyFile = install?.AssemblyFile,
                    assemblies,
                    count = assemblies.Count
                };
            }

            var resolution = catalog.GetAssembliesForVersion(record, version);

            return new
            {
                mod = new
                {
                    record.PackageId,
                    record.Name,
                    record.DirectoryName,
                    source = record.Source,
                    path = record.ModPath
                },
                gameVersion = resolution.GameVersion,
                resolvedVersion = resolution.ResolvedVersion,
                assemblies = resolution.EffectiveAssemblies,
                count = resolution.EffectiveAssemblies.Count,
                groups = groupByVersion
                    ? resolution.Groups.Select(g => new
                    {
                        folder = g.Folder,
                        path = g.Path,
                        assemblies = g.Assemblies,
                        count = g.Assemblies.Count
                    })
                    : null
            };
        });
    }
}
