using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetModAssembliesTool
{
    [McpServerTool, Description("根据 mod 的包名（packageId）或目录名，获取该 mod 在当前游戏版本下实际会加载的程序集（*.dll）绝对路径列表，供 DecompilerServer 的 load_assembly(assemblyPath) 使用。响应含 mod 信息、gameVersion、resolvedVersion、assemblies 与 count；groupByVersion=true 时额外返回按加载目录分组的 groups（folder、path、assemblies、count）。")]
    public static string GetModAssemblies(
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
