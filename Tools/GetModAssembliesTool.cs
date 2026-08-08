using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetModAssembliesTool
{
    [McpServerTool, Description("根据 mod 的包名（packageId）或目录名，获取该 mod 内所有程序集（Assemblies 目录下的 *.dll）的绝对路径列表，供 DecompilerServer 的 load_assembly(assemblyPath) 使用。")]
    public static string GetModAssemblies([Description("mod 的包名（packageId）或目录名（directoryName），例如 \"ludeon.rimworld\" 或 \"brrainz.harmony\"。")] string mod)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            if (string.IsNullOrWhiteSpace(mod))
                throw new ArgumentException("参数 mod 不能为空，请传入 mod 的包名或目录名。");

            var catalog = ServiceLocator.Catalog;
            var record = catalog.ResolveMod(mod.Trim());
            var assemblies = catalog.GetAssemblies(record);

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
                assemblies,
                count = assemblies.Count
            };
        });
    }
}
