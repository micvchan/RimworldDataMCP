using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

public partial class Program
{
    internal const string ServerInstructions = """
        RimworldDataServer 提供三类能力：

        1. 游戏与 mod 定位：自动定位 Rimworld 主目录与 Steam 创意工坊目录，扫描本地 Mods 与创意工坊中的所有 mod（解析 About.xml 包名、激活状态、重复包名），并给出 mod 在指定游戏版本下实际会加载的程序集路径，供 DecompilerServer 的 load_assembly 使用。
        2. Def 数据数据库：覆盖「游戏数据 + 本地 mod + 创意工坊 mod」的全部 Def（XML），按游戏 Verse.XmlInheritance 语义处理 XML 继承，以游戏同款 XPath 求值判断补丁相关性（不执行补丁），构建后持久化为单个 SQLite 缓存文件（defdb.db），支持以 XML 文件为单位的增量更新。搜索统一走内存路径（初始化优先，不建 SQLite/FTS 索引）。
        3. 本地化数据：覆盖全部加载内容包的 Languages 目录——DefInjected（按 defName 注入的 Def 字段翻译）与 Keyed（键值对翻译），随 defdb.db 一起持久化与增量更新。

        核心概念（决定用哪组工具）：
        - Def 是 Rimworld 游戏数据的 XML 定义节点（如 ThingDef、RecipeDef），以 defName 唯一标识。游戏用 XML 继承（Verse.XmlInheritance）组织 Def：带 Name 属性的节点称为「模板」，具体 Def 通过 ParentName 引用模板，按全局 loadOrder 选择父节点并继承其内容（Inherit=False 整体替换、标量覆盖、li 追加、同名递归合并）。
        - 同一 Def 有两种形态：「有效 Def」（继承合并后，数据完整）与「原始定义/模板」（继承前，未合并，数据不完整），两者用不同工具查询：get_def_data / search_defs / list_defs_by_type / get_def_patches 面向有效 Def；get_def_template / search_def_templates 面向原始定义/模板。若查到的 Def 数据不完整、与模板等价，说明拿到的是原始定义形态，应改用有效 Def 工具。
        - get_def_patches 返回可能影响目标 Def 的补丁

        典型工作流：
        - 反编译 mod 代码：get_game_info 确认安装与版本 → list_mods（已激活概览）或 search_mods（按名称/正则定位）找到目标 mod → get_mod_assemblies 取该 mod 在指定版本下实际加载的 *.dll 路径 → 交给 DecompilerServer 的 load_assembly(assemblyPath) 反编译分析。
        - 查询 Def 数据：search_defs 按 defName/label/description（或 XPath 表达式）搜索有效 Def → get_def_data 查看继承合并后的完整 XML（injectTranslation=true 注入翻译）→ get_def_patches 查看可能影响它的补丁 → 需要未继承的原始定义时用 get_def_template / search_def_templates → 按类型枚举用 list_defs_by_type。
        - 查询翻译：list_languages 查看可用/激活语言 → find_translation 按字符串定位翻译所在文件（Keyed 键值对或 DefInjected 注入翻译），或直接在 get_def_data(injectTranslation=true) / search_defs 中获得翻译文本。

        约定与注意：
        - 所有工具响应均为 { status, data, durationMs }；错误响应 status="error" 并携带 errorCode（如 def_not_found / invalid_version / mod_not_found / invalid_xpath 等）与 hints，可据此修正参数或改用相关工具。
        - 多数查询工具带 version 参数（默认 "current"，即游戏当前版本 major.minor，如 "1.6"），数据库按版本隔离。未显式初始化时查询工具会懒加载自动构建（首次较慢）；需要可控的构建时机或全量重建时先用 initialize_def_database。
        - search_defs / search_def_templates 的 xpath 模式把 query 当作 XPath 1.0 表达式，忽略 regex/type（search_defs 还忽略 language），mod 过滤仍生效。
        - get_def_template 的 name 与 defName 必须且只能传一个；同名模板跨 mod 可重复返回全部。
        """;

    internal static void ConfigureMcpServerOptions(McpServerOptions options)
    {
        options.ServerInstructions = ServerInstructions;
        options.ServerInfo = new Implementation
        {
            Name = "RimworldDataServer",
            Version = "1.0.0",
            Title = "Rimworld 数据服务器",
            Description = "面向《Rimworld》的 MCP 服务器：游戏与 mod 定位、Def 数据库（XML 继承合并与补丁相关性）、本地化数据",
        };
    }

    /// <summary>
    /// 解析 Def 数据库缓存目录（--def-db-cache-dir，别名 --defDbCacheDir，支持 --def-db-cache-dir=path 形式）。
    /// 默认与服务器同目录（程序集基目录 AppContext.BaseDirectory），defdb.db 直接位于服务器可执行文件旁。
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

        return AppContext.BaseDirectory;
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
