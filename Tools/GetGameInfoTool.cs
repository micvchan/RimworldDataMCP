using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetGameInfoTool
{
    [McpServerTool, Description("获取 Rimworld 游戏所在目录、assemblyFile 与当前游戏版本。")]
    public static string GetGameInfo()
    {
        return ResponseFormatter.TryExecute(() =>
        {
            var install = ServiceLocator.Locator.Locate();

            return new
            {
                gameDir = install.GameDir,
                assemblyFile = install.AssemblyFile,
                managedDir = install.ManagedDir,
                workshopDir = install.WorkshopDir,
                detectionSource = install.DetectionSource,
                gameVersion = install.Version
            };
        });
    }
}
