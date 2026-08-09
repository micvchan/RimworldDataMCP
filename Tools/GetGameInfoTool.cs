using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetGameInfoTool
{
    [McpServerTool, Description("获取 Rimworld 游戏安装信息：游戏目录 gameDir、托管目录 managedDir、创意工坊目录 workshopDir、检测来源 detectionSource、主程序集 assemblyFile、当前游戏版本 gameVersion，以及用户数据目录信息 userData（userDataDir/configDir/modsConfigPath/userDataExists/modsConfigExists，其中 modsConfigPath 为激活 mod 列表所在 Config/ModsConfig.xml；平台不支持自动定位且未通过 --user-data-dir 指定时整个 userData 省略）。")]
    public static CallToolResult GetGameInfo()
    {
        return ResponseFormatter.TryExecute(() =>
        {
            var install = ServiceLocator.Locator.Locate();

            var userDataDir = ServiceLocator.Locator.GetUserDataDir();
            object? userData = null;
            if (userDataDir != null)
            {
                var configDir = Path.Combine(userDataDir, "Config");
                var modsConfigPath = Path.Combine(configDir, "ModsConfig.xml");
                userData = new
                {
                    userDataDir,
                    configDir,
                    modsConfigPath,
                    userDataExists = Directory.Exists(userDataDir),
                    modsConfigExists = File.Exists(modsConfigPath)
                };
            }

            return new
            {
                gameDir = install.GameDir,
                assemblyFile = install.AssemblyFile,
                managedDir = install.ManagedDir,
                workshopDir = install.WorkshopDir,
                detectionSource = install.DetectionSource,
                gameVersion = install.Version,
                userData
            };
        });
    }
}
