using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetGameInfoTool
{
    [McpServerTool, Description("获取 Rimworld 游戏安装信息：游戏目录 gameDir、托管目录 managedDir、创意工坊目录 workshopDir、检测来源 detectionSource、主程序集 assemblyFile 与当前游戏版本 gameVersion。")]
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
