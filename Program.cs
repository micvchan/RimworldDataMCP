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
        - initialize_def_database：按版本构建 Def 数据库并缓存到 SQLite（默认游戏当前版本，version 可指定其他版本如 "1.5"；includeInactive=true 包含未激活 mod；forceRefresh=true 忽略缓存全量重建），返回版本、内容包数（game/local/workshop）、Def/模板/补丁数、updateMode（cache-hit/incremental/full）与 cachePath；查询工具未显式初始化时会自动构建（懒加载）。
        - get_def_data：参数 defName 与 name 二选一。defName 模式返回已继承（按 ParentName 合并父节点后）的完整 Def XML，含 parentName/parentChain/inheritanceDepth、来源 mod 与 file/filePath、label、isAbstract、patchCount/typeLevelPatchCount、definingSources；name 模式按模板 Name 返回未继承的原始 XML（templates 数组）。
        - get_def_patches：参数 defName，返回可能影响该 Def 的补丁 XML（limit 1–50 默认 5；includeTypeLevel=true 额外返回类型级补丁），每条含 operation、xpath、matchLevel、来源与完整操作 XML。
        - search_defs：参数 query，按 defName/label 搜索有效 Def（regex=true 按正则），可加 type/mod 过滤，按匹配程度排序，默认返回前 5 个；非正则候选走 SQLite 索引与 FTS5 加速。
        - list_defs_by_type：参数 type（Def 类型，忽略大小写），按类型列出全部有效 defName，可加 mod 过滤来源，支持 limit（0=全部）与 offset 分页。
        说明：游戏/创意工坊目录可自动定位（Steam 注册表 + libraryfolders.vdf），也可通过启动参数 --game-dir / --workshop-dir 显式指定（显式路径优先）。激活 mod 列表读取用户数据目录的 Config/ModsConfig.xml。同一包名同时存在于本地 Mods 与创意工坊时，本地优先；若包名仍有重复，请改用目录名。
        Def 数据库：默认按当前版本构建并持久化到 SQLite（--def-db-cache-dir 可指定缓存目录，默认 %LOCALAPPDATA%\RimworldDataServer\DefDbCache）。增量更新语义：XML 文件变化（mtime/长度或增减）仅重新解析受影响文件并部分更新，forceRefresh=true 才全量重建。搜索加速：非正则 defName/label 走 SQLite 索引与 FTS5（trigram）全文索引，正则回退内存扫描。继承机制：复刻游戏 Verse.XmlInheritance——全局按 ModsConfig 顺序分配的 loadOrder 选择父节点，Inherit="False" 整体替换、标量覆盖、li 追加、同名递归合并；补丁相关性仅通过 xpath 的 defName 谓词与类型根判断（不执行补丁）。
        """;

    internal static void ConfigureMcpServerOptions(McpServerOptions options)
    {
        options.ServerInstructions = ServerInstructions;
    }

    /// <summary>
    /// 解析 Def 数据库缓存目录（--def-db-cache-dir，别名 --defDbCacheDir，支持 --def-db-cache-dir=path 形式）。
    /// 默认 %LOCALAPPDATA%\RimworldDataServer\DefDbCache（非 Windows 平台用对应 LocalApplicationData；
    /// 该目录不可用为空时回退 %TEMP%\RimworldDataServer\DefDbCache）。
    /// </summary>
    private static string ResolveDefDbCacheDir(string[] args)
    {
        string? explicitDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value = null;
            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                value = arg[(eq + 1)..];
                arg = arg[..eq];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
            {
                value = args[++i];
            }

            switch (arg)
            {
                case "--def-db-cache-dir":
                case "--defDbCacheDir":
                    explicitDir = value;
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitDir))
            return explicitDir;

        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "RimworldDataServer", "DefDbCache");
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

        // Register Def database: SQLite-backed cache store + catalog service (dependencies resolved by DI)
        var cacheDir = ResolveDefDbCacheDir(args);
        builder.Services.AddSingleton(new DefCacheStore(cacheDir));
        builder.Services.AddSingleton<DefCatalogService>();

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
