using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

public partial class Program
{
    internal const string ServerInstructions = """
        RimworldDataServer 提供 Rimworld 游戏与 mod 数据定位服务，供 DecompilerServer 的 load_assembly 使用。
        工具：
        - get_game_info：获取游戏目录 gameDir 与 assemblyFile（Assembly-CSharp.dll）及 managedDir、workshopDir、当前游戏版本 gameVersion（解析自 Version.txt），可直接传给 load_assembly(gameDir, assemblyFile)。
        - get_user_data_dir：获取 Rimworld 用户数据目录（存档/配置/日志）及其中 Config/ModsConfig.xml 路径。
        - list_mods：默认只显示已激活 mod 的包名（packageId）；加 verbose=true 显示完整数据，加 includeInactive=true 包含未激活 mod。
        - search_mods：参数 query，按名称（包名/目录名）或正则（regex=true）搜索 mod，按匹配程度排序，默认返回前 5 个。
        - get_mod_assemblies：参数 mod（packageId 或目录名），返回该 mod 在当前游戏版本下实际会加载的程序集（Assemblies\\*.dll）绝对路径，可直接传给 load_assembly(assemblyPath)。加载目录解析复刻游戏：mod 根目录 LoadFolders.xml（loadFolders 配置，含 IfModActive 等条件）优先，否则按当前版本自动选择（优先级：版本目录 > Common > 根目录）；可选 version 指定其他版本（如 "1.5"），可选 groupByVersion=true 按加载目录分组返回。
        说明：游戏/创意工坊目录可自动定位（Steam 注册表 + libraryfolders.vdf），也可通过启动参数 --game-dir / --workshop-dir 显式指定（显式路径优先）。激活 mod 列表读取用户数据目录的 Config/ModsConfig.xml。同一包名同时存在于本地 Mods 与创意工坊时，本地优先；若包名仍有重复，请改用目录名。
        """;

    internal static void ConfigureMcpServerOptions(McpServerOptions options)
    {
        options.ServerInstructions = ServerInstructions;
    }

    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new StderrLoggerProvider());
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        var options = RimworldLocatorOptions.FromCommandLine(args);
        builder.Services.AddSingleton(options);

        // Register RimworldDataServer services as singletons for state persistence
        builder.Services.AddSingleton<RimworldLocator>();
        builder.Services.AddSingleton<ModCatalogService>();

        builder.Services
            .AddMcpServer(ConfigureMcpServerOptions) // core MCP server services
            .WithStdioServerTransport() // stdio transport for MCP clients
            .WithToolsFromAssembly();   // auto-discover [McpServerTool]s in this assembly

        var app = builder.Build();

        // Initialize service locator
        ServiceLocator.SetServiceProvider(app.Services);

        await app.RunAsync();
    }
}
