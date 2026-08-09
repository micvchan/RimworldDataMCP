using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetUserDataDirTool
{
    [McpServerTool, Description("获取 Rimworld 用户数据目录（如 C:\\Users\\<user>\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios，含存档/配置/日志）与配置目录 configDir，以及其中 Config/ModsConfig.xml 的路径 modsConfigPath（激活 mod 列表所在）。响应含 userDataExists 与 modsConfigExists 布尔值。")]
    public static string GetUserDataDir()
    {
        return ResponseFormatter.TryExecute(() =>
        {
            var userDataDir = ServiceLocator.Locator.GetUserDataDir();
            if (userDataDir == null)
                throw new ToolErrorException("user_data_dir_unsupported", "当前平台不支持自动定位 Rimworld 用户数据目录。");

            var configDir = Path.Combine(userDataDir, "Config");
            var modsConfigPath = Path.Combine(configDir, "ModsConfig.xml");

            return new
            {
                userDataDir,
                configDir,
                modsConfigPath,
                userDataExists = Directory.Exists(userDataDir),
                modsConfigExists = File.Exists(modsConfigPath)
            };
        });
    }
}
