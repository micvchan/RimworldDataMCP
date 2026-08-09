using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

public partial class Program
{
    /* 中文原版（ServerInstructions，保留供对照）：
    RimworldDataServer 提供三类能力：

    1. 游戏与 mod 定位：自动定位 Rimworld 主目录与 Steam 创意工坊目录，扫描本地 Mods 与创意工坊中的所有 mod（解析 About.xml 包名、激活状态、重复包名），并给出 mod 在指定游戏版本下实际会加载的程序集路径，供 DecompilerServer 的 load_assembly 使用。
    2. Def 数据数据库：覆盖「游戏数据 + 本地 mod + 创意工坊 mod」的全部 Def（XML），按游戏 Verse.XmlInheritance 语义处理 XML 继承，以游戏同款 XPath 求值判断补丁相关性（不执行补丁），构建后持久化为单个 SQLite 缓存文件（defdb.db），支持以 XML 文件为单位的增量更新。搜索统一走内存路径（初始化优先，不建 SQLite/FTS 索引）。
    3. 本地化数据：覆盖全部加载内容包的 Languages 目录——DefInjected（按 defName 注入的 Def 字段翻译）与 Keyed（键值对翻译），随 defdb.db 一起持久化与增量更新。

    核心概念（决定用哪组工具）：
    - Def 是 Rimworld 游戏数据的 XML 定义节点（如 ThingDef、RecipeDef），以 defName 标识；defName 仅在同一 Def 类型内唯一，不同类型可重名（如 BiomeDef 与 FeatureDef 同为 TemperateForest），跨类型同名时 get_def_data / get_def_patches 需传 type 精确指定。游戏用 XML 继承（Verse.XmlInheritance）组织 Def：带 Name 属性的节点称为「模板」，具体 Def 通过 ParentName 引用模板，按全局 loadOrder 选择父节点并继承其内容（Inherit=False 整体替换、标量覆盖、li 追加、同名递归合并）。
    - 同一 Def 有两种形态：「有效 Def」（继承合并后，数据完整）与「原始定义/模板」（继承前，未合并，数据不完整），两者用不同工具查询：get_def_data / search_defs / list_defs_by_type / list_def_types / get_def_patches 面向有效 Def；get_def_template / search_def_templates 面向原始定义/模板。若查到的 Def 数据不完整、与模板等价，说明拿到的是原始定义形态，应改用有效 Def 工具。
    - get_def_patches 返回可能影响目标 Def 的补丁

    典型工作流：
    - 反编译 mod 代码：get_game_info 确认安装与版本 → list_mods（已激活概览）或 search_mods（按名称/正则定位）找到目标 mod → get_mod_info 取该 mod 在指定版本下实际加载的 *.dll 路径 → 交给 DecompilerServer 的 load_assembly(assemblyPath) 反编译分析。
    - 查询 Def 数据：search_defs 按 defName/label/description（或 XPath 表达式）搜索有效 Def → get_def_data 查看继承合并后的完整 XML（injectTranslation=true 注入翻译）→ get_def_patches 查看可能影响它的补丁 → 需要未继承的原始定义时用 get_def_template / search_def_templates → 按类型枚举用 list_defs_by_type → 列出全部已知 Def 类型用 list_def_types。
    - 查询翻译：list_languages 查看可用/激活语言 → find_translation 按字符串定位翻译所在文件（Keyed 键值对或 DefInjected 注入翻译），或直接在 get_def_data(injectTranslation=true) / search_defs 中获得翻译文本。

    约定与注意：
    - 所有工具响应均为 { status, data, durationMs }；错误响应 status="error" 并携带 errorCode（如 def_not_found / invalid_version / mod_not_found / invalid_xpath 等）与 hints，可据此修正参数或改用相关工具。
    - 多数查询工具带 version 参数（默认 "current"，即游戏当前版本 major.minor，如 "1.6"），数据库按版本隔离。未显式初始化时查询工具会懒加载自动构建（首次较慢）；需要可控的构建时机或全量重建时先用 initialize_def_database。
    - search_defs / search_def_templates 的 xpath 模式把 query 当作 XPath 1.0 表达式，忽略 regex/type（search_defs 还忽略 language），mod 过滤仍生效。注意：统一 Defs 文档由继承前（原始）XML 构成，从模板继承的字段（如 category 继承自 BuildingBase）在原始 XML 中不存在、无法匹配，应查询原始字段（@ParentName、@Name、defName、label、statBases 等）。
    - get_def_template 的 name 与 defName 必须且只能传一个；同名模板跨 mod 可重复返回全部。
    */
    internal const string ServerInstructions = """
        RimworldDataServer provides three categories of capabilities:

        1. Game and mod discovery: Automatically locates the RimWorld main directory and the Steam Workshop directory, scans all mods in the local Mods directory and the Workshop (parsing the About.xml package ID, activation state, duplicate package IDs), and returns the assembly paths a mod would actually load for a given game version, for use with DecompilerServer's load_assembly.
        2. Def data database: Covers all Defs (XML) from "game data + local mods + Workshop mods", processes XML inheritance following the game's Verse.XmlInheritance semantics, evaluates patch relevance with the same XPath evaluation the game uses (without applying patches), and persists the build to a single SQLite cache file (defdb.db), supporting incremental updates at the granularity of individual XML files. Search always uses the in-memory path (initialization-first; no SQLite/FTS index is built).
        3. Localization data: Covers the Languages directories of all loaded content packs — DefInjected (per-defName injected Def field translations) and Keyed (key-value translations), persisted and incrementally updated together with defdb.db.

        Core concepts (determine which set of tools to use):
        - A Def is an XML definition node of RimWorld game data (e.g. ThingDef, RecipeDef), identified by defName; a defName is unique only within its Def type — different types may share the same defName (e.g. BiomeDef and FeatureDef both named TemperateForest), and for such cross-type same-name defs get_def_data / get_def_patches require `type` to pin down the target. The game organizes Defs with XML inheritance (Verse.XmlInheritance): nodes with a Name attribute are called "templates"; concrete Defs reference templates via ParentName; the parent is chosen by the global loadOrder and its content is inherited (Inherit=False replaces wholesale, scalars override, li items append, same-named nodes merge recursively).
        - The same Def has two forms: the "valid Def" (post-inheritance merge, complete data) and the "raw definition/template" (pre-inheritance, unmerged, incomplete data). Different tools query each form: get_def_data / search_defs / list_defs_by_type / list_def_types / get_def_patches target valid Defs; get_def_template / search_def_templates target raw definitions/templates. If the Def data you retrieved is incomplete and equivalent to a template, you got the raw-definition form and should switch to the valid-Def tools.
        - get_def_patches returns patches that could affect the target Def.

        Typical workflows:
        - Decompile mod code: get_game_info to confirm the install and version → list_mods (active overview) or search_mods (locate by name/regex) to find the target mod → get_mod_info to get the *.dll paths the mod actually loads for the given version → hand them to DecompilerServer's load_assembly(assemblyPath) for decompilation analysis.
        - Query Def data: search_defs to search valid Defs by defName/label/description (or an XPath expression) → get_def_data to view the complete post-inheritance-merge XML (injectTranslation=true injects translations) → get_def_patches to see patches that could affect it → when you need the uninherited raw definition use get_def_template / search_def_templates → enumerate by type with list_defs_by_type → list all known Def types with list_def_types.
        - Query translations: list_languages to see available/active languages → find_translation to locate the file containing a translation by string (Keyed key-value or DefInjected injected translations), or get translated text directly via get_def_data(injectTranslation=true) / search_defs.

        Conventions and notes:
        - All tool responses use { status, data, durationMs }; error responses have status="error" and carry errorCode (e.g. def_not_found / invalid_version / mod_not_found / invalid_xpath etc.) and hints, which can be used to correct arguments or switch to a related tool.
        - Most query tools take a version argument (default "current", i.e. the game's current version major.minor, e.g. "1.6"); the database is isolated per version. When not explicitly initialized, query tools build it automatically via lazy loading (slower on first use); use initialize_def_database first when you need a controlled build timing or a full rebuild.
        - In search_defs / search_def_templates, the xpath mode treats query as an XPath 1.0 expression and ignores regex/type (search_defs also ignores language); the mod filter still applies. Note: the unified Defs document is built from raw (pre-inheritance) XML, so fields inherited from templates (e.g. category inherited from BuildingBase) do not exist in the raw XML and cannot be matched; query raw fields such as @ParentName, @Name, defName, label, or statBases instead.
        - For get_def_template, exactly one of name and defName must be passed; same-named templates can repeat across mods and all of them are returned.
        """;

    internal static void ConfigureMcpServerOptions(McpServerOptions options)
    {
        options.ServerInstructions = ServerInstructions;
        options.ServerInfo = new Implementation
        {
            Name = "RimworldDataServer",
            Version = "1.0.0",
            // 中文原版：Title = "Rimworld 数据服务器"
            Title = "Rimworld Data Server",
            // 中文原版：Description = "面向《Rimworld》的 MCP 服务器：游戏与 mod 定位、Def 数据库（XML 继承合并与补丁相关性）、本地化数据"
            Description = "An MCP server for RimWorld: game and mod discovery, Def database (XML inheritance merging and patch relevance), and localization data",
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

        // CallTool 参数错误守卫：拦截 SDK 参数绑定失败（缺失必填参数 / 未知参数名 / 类型错误），
        // 返回结构化错误响应（含预期参数清单与相似参数名建议），替代 SDK 的笼统
        // "An error occurred invoking 'X'." 消息。
        builder.Services.Configure<ModelContextProtocol.Server.McpServerOptions>(options =>
        {
            options.Filters.Request.CallToolFilters.Add(next => async (request, cancellationToken) =>
            {
                // 请求侧预校验：参数名/必填性错误直接返回，不进入工具调用。
                var rejected = CallToolErrorGuard.BuildErrorResult(request);
                if (rejected is not null)
                    return rejected;

                try
                {
                    return await next(request, cancellationToken);
                }
                catch (Exception ex)
                {
                    // SDK 参数绑定异常 → 结构化错误；其余异常保持原行为（由 SDK 处理）。
                    var converted = CallToolErrorGuard.BuildErrorFromException(request, ex);
                    if (converted is not null)
                        return converted;
                    throw;
                }
            });
        });

        var app = builder.Build();

        // Initialize service locator
        ServiceLocator.SetServiceProvider(app.Services);

        await app.RunAsync();
    }
}
