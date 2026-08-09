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
        - get_def_data：参数 defName（必填），返回已继承（按 ParentName 合并父节点后）的完整 Def XML，含 parentName/parentChain/inheritanceDepth、来源 mod 与 file/filePath、label、isAbstract、patchCount/typeLevelPatchCount、definingSources；injectTranslation=true 时 xml 为注入翻译后的结果（language 指定语言，默认激活语言，缺翻译回退默认语言 English，响应附 translationLanguage）。查询模板请用 get_def_template。
        - get_def_template：参数 name 与 defName 二选一。name 模式：按模板 Name 返回全部同名模板的未继承（继承前）原始 XML；defName 模式：按 defName 返回全部同名 Def 的继承前原始 XML（继承前数据不完整，与模板等价）。响应统一为 templates 数组（每项含 name/defName/type/isAbstract/来源 mod/file/filePath/xml）与 count，可加 type 过滤（与类型不匹配时视为未找到）。
        - search_def_templates：参数 query（必填），按 defName/模板 Name/ParentName 搜索原始节点（模板与继承前 Def，regex=true 按正则匹配 defName/Name/ParentName），可加 type/mod 过滤，按匹配程度排序（defName/Name/ParentName 精确 100/前缀 80/包含 60），默认返回前 10 个。不匹配 label（模板不一定有 label，且翻译注入发生在继承之后）。可选参数 xpath=true：把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（游戏式 SelectNodes，大小写敏感，可基于任意 XML 元素/谓词命中单个或多个，如 query="Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]"、query="Defs/ThingDef[defName=\"Knife\"]"、query="Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]"），xpath=true 时忽略 regex/type、mod 仍生效（对命中结果后置过滤来源），响应附 matchedNodeCount。
        - get_def_patches：参数 defName，返回可能影响该 Def 的补丁 XML（limit 1–50 默认 5；includeTypeLevel=true 额外返回类型级补丁）；补丁相关性用游戏同款 XPath 求值（在统一 Defs 文档上 SelectNodes，支持命中单个或多个 Def），每条含 operation、xpath、matchLevel、来源与完整操作 XML。
        - search_defs：参数 query（必填），按 defName 或翻译后 label/description 搜索有效 Def（regex=true 按正则），可加 type/mod/language 过滤（language 为 friendlyNameEnglish，默认激活语言），按匹配程度排序（defName 100/80/60，label 50/40/30，description 25/20/15），默认返回前 10 个；非正则候选走 SQLite 索引与 FTS5 加速。可选参数 xpath=true：把 query 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def（游戏式 SelectNodes，大小写敏感，可命中单个或多个 Def，如 query="Defs/ThingDef[defName=\"A\" or defName=\"B\"]"），xpath=true 时忽略 regex/type/language、mod 仍生效（对命中结果后置过滤来源）。
        - list_defs_by_type：参数 type（Def 类型，忽略大小写），按类型列出全部有效 defName，可加 mod 过滤来源，支持 limit（0=全部）与 offset 分页。
        - list_languages：列出目前所有可用语言：返回全部已加载语言的 friendlyNameEnglish（按 folderName 排序）与当前激活语言（friendlyNameEnglish，读用户数据目录 Config/Prefs.xml 的 langFolderName，缺失/无效回退默认语言 English）。
        - find_keyed_translation：参数 query（必填）、language（默认激活语言）、limit；在指定语言的 Keyed 键值对翻译中按 key（精确100/前缀80/包含60）或 value（包含40）匹配，返回每条所在文件 file/filePath、行号 line、来源 mod 与 matchScore。
        说明：游戏/创意工坊目录可自动定位（Steam 注册表 + libraryfolders.vdf），也可通过启动参数 --game-dir / --workshop-dir 显式指定（显式路径优先）。激活 mod 列表读取用户数据目录的 Config/ModsConfig.xml。同一包名同时存在于本地 Mods 与创意工坊时，本地优先；若包名仍有重复，请改用目录名。
        Def 数据库：默认按当前版本构建并持久化到 SQLite（--def-db-cache-dir 可指定缓存目录，默认 %LOCALAPPDATA%\RimworldDataServer\DefDbCache）。增量更新语义：XML 文件变化（mtime/长度或增减）仅重新解析受影响文件并部分更新，forceRefresh=true 才全量重建。搜索加速：非正则 defName/label 走 SQLite 索引与 FTS5（trigram）全文索引，正则回退内存扫描。继承机制：复刻游戏 Verse.XmlInheritance——全局按 ModsConfig 顺序分配的 loadOrder 选择父节点，Inherit="False" 整体替换、标量覆盖、li 追加、同名递归合并；补丁相关性用游戏同款 XPath 求值判断：在统一 Defs 文档（全部原始 def/模板节点合并，复刻 CombineIntoUnifiedXML）上 SelectNodes 求值，支持命中单个或多个 Def（不执行补丁）。
        本地化数据：与 Def 数据库一同构建（语言目录按游戏优先顺序扫描：内容包加载顺序 × 加载目录优先级，同 mod 同语言目录名去重；同一语言可对应多种目录名——目录名或其去括号名与既有语言的任一名称双向一致即并入，list_languages 按 friendlyNameEnglish 去重）。Keyed/DefInjected 按遍历顺序合并，后加载 mod 覆盖（复刻 SetOrAdd）。语言对外标识统一使用 friendlyNameEnglish（LanguageInfo.xml 缺失时由 folderName 派生）；激活语言读取 Config/Prefs.xml 的 langFolderName，翻译缺省回退默认语言 English 再回退原始值。find_keyed_translation 返回的 file/filePath 为该键值对翻译所在文件；get_def_data 注入与 search_defs 翻译搜索均只支持 DefInjected 标量字段（label/description 等），全列表与索引注入不应用。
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
