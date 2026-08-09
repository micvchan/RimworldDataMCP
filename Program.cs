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
        RimworldDataServer 是一个面向《Rimworld》的 MCP 服务器，提供三类能力：

        1. 游戏与 mod 定位：自动定位 Rimworld 主目录与 Steam 创意工坊目录，扫描本地 Mods 与创意工坊中的所有 mod（解析 About.xml 包名、激活状态、重复包名），并给出 mod 在指定游戏版本下实际会加载的程序集路径，供 DecompilerServer 的 load_assembly 使用。
        2. Def 数据数据库：覆盖「游戏数据 + 本地 mod + 创意工坊 mod」的全部 Def（XML），按游戏 Verse.XmlInheritance 语义处理 XML 继承，以游戏同款 XPath 求值判断补丁相关性（不执行补丁），构建后持久化为单个 SQLite 缓存文件（defdb.db），支持以 XML 文件为单位的增量更新。搜索统一走内存路径（初始化优先，不建 SQLite/FTS 索引）。
        3. 本地化数据：覆盖全部加载内容包的 Languages 目录——DefInjected（按 defName 注入的 Def 字段翻译）与 Keyed（键值对翻译），随 defdb.db 一起持久化与增量更新。

        Def 与模板（template）：
        - Def 是 Rimworld 游戏数据的 XML 定义节点（如 ThingDef、RecipeDef），以 defName 唯一标识。游戏用 XML 继承（Verse.XmlInheritance）组织 Def：带 Name 属性的节点称为「模板」，具体 Def 通过 ParentName 引用模板，按全局 loadOrder 选择父节点并继承其内容（Inherit=False 整体替换、标量覆盖、li 追加、同名递归合并）。
        - 因此同一 Def 有两种形态：「原始定义」（继承前，未合并父节点，数据不完整，与模板等价）与「有效 Def」（继承合并后，完整数据）。get_def_data / search_defs / list_defs_by_type / get_def_patches 面向有效 Def；get_def_template / search_def_templates 面向原始定义/模板。

        典型工作流：
        - 反编译 mod 代码：先用 get_game_info 确认游戏安装与当前版本 → 用 list_mods（已激活概览）或 search_mods（按名称/正则定位）找到目标 mod → 用 get_mod_assemblies 取该 mod 在当前游戏版本下实际加载的程序集（*.dll）路径 → 交给 DecompilerServer 的 load_assembly(assemblyPath) 反编译分析。
        - 查询 Def 数据：先用 initialize_def_database 构建目标版本数据库（首次 updateMode=full，之后 cache-hit/incremental；未显式初始化时查询工具也会懒加载自动构建）→ 用 search_defs 按 defName/翻译后 label/description（或 xpath 表达式）搜索有效 Def → 用 get_def_data 查看某个 Def 继承合并后的完整 XML（injectTranslation=true 可注入翻译）→ 用 get_def_patches 查看可能影响它的补丁（XPath 相关性判断，不执行）→ 需要未继承的原始定义时用 get_def_template（按模板 Name 或 defName）或 search_def_templates（按 defName/Name/ParentName 搜索）→ 想按类型枚举时用 list_defs_by_type。
        - 查询翻译：先用 list_languages 查看可用语言与当前激活语言 → 用 find_translation 按字符串定位翻译所在文件（Keyed 键值对或 DefInjected 注入翻译），或直接在 get_def_data(injectTranslation=true) / search_defs 中获得翻译文本。

        所有工具响应均为 { status, data, durationMs } 结构；错误响应 status="error" 并携带 errorCode（如 def_not_found / invalid_version / mod_not_found / invalid_xpath 等）与 hints。多数查询工具带 version 参数（默认 "current"，使用游戏当前版本 major.minor，如 "1.6"）。

        工具速览（按典型工作流排列）：

        游戏与 mod 定位：
        - get_game_info：返回游戏目录、托管目录、创意工坊目录、主程序集 assemblyFile、当前游戏版本（解析自 Version.txt）与用户数据目录信息 userData（含激活 mod 列表所在 Config/ModsConfig.xml）。
        - list_mods：列出 mod，默认仅已激活的包名（packageId）；includeInactive=true 额外包含未激活，verbose=true 返回完整信息（name/directoryName/source/path/workshopId/isActive/duplicates 等）。
        - search_mods：按名称（包名/目录名）或正则表达式搜索 mod，按匹配程度（精确/前缀/包含）排序，默认返回前 5 个。
        - get_mod_assemblies：按包名（packageId）或目录名解析 mod，返回该 mod 在指定游戏版本下实际会加载的程序集（*.dll）绝对路径，可直接传给 DecompilerServer 的 load_assembly(assemblyPath)。version 可指定其他版本，groupByVersion=true 按加载目录分组。

        Def 数据库：
        - initialize_def_database：按目标版本构建 Def 数据库并缓存到 SQLite，返回数据库状态（version、updateMode=cache-hit/incremental/full、defCount、contentPackCounts 等）。forceRefresh=true 强制全量重建；includeInactive=true 额外纳入未激活 mod；verbose=true 输出完整详情。
        - search_defs：按 defName、翻译后 label 或 description 搜索有效 Def（继承合并后），可按 type/mod 过滤，默认返回前 10 个；regex=true 时按正则，xpath=true 时把 query 作为 XPath 1.0 表达式检索 Def（如 Defs/ThingDef[statBases/MoveSpeed > 5]）。
        - get_def_data：按 defName 查询单个有效 Def 继承合并后的完整 XML，及 parentName/parentChain/inheritanceDepth、来源 mod、补丁统计（patchCount/typeLevelPatchCount）；injectTranslation=true 返回注入翻译后的 XML（language 指定语言，默认激活语言）。
        - get_def_patches：按 defName 返回可能影响该 Def 的补丁 XML，默认前 5 个。用游戏同款 XPath 求值判断相关性（不执行补丁）：defName 级（matchLevel="defName"，优先级最高）在前，类型级（includeTypeLevel=true 时返回）。
        - list_defs_by_type：按 Def 类型（根元素名，忽略大小写，如 ThingDef）列出全部有效 defName，可按 mod 过滤，支持 limit/offset 分页。
        - get_def_template：按模板 Name 或 Def 的 defName 查询继承前（未继承）的原始 XML（二选一，必须且只能传一个），同名模板跨 mod 可重复返回全部。
        - search_def_templates：按 defName/模板 Name/ParentName 搜索原始节点（模板 + 继承前 Def），可按 type/mod 过滤；regex=true 时按正则，xpath=true 时把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（可命中单个或多个）。不匹配 label。

        本地化：
        - list_languages：列出目前所有可用语言（friendlyNameEnglish，按 folderName 排序）与当前激活语言（读取 Config/Prefs.xml 的 langFolderName，缺失回退 English）。
        - find_translation：按字符串查询翻译所在文件：defInjected=false 搜索 Keyed 键值对翻译（匹配 key/value），defInjected=true 搜索 DefInjected 注入翻译（匹配 defName/field/value）；支持正则，每条含所在文件 file/filePath、行号 line、来源 mod 与 matchScore。

        注意：search_defs / search_def_templates 的 xpath 模式忽略 regex/type（search_defs 还忽略 language），mod 过滤仍生效。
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
