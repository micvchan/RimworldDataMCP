using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>Def 来源类型。</summary>
public enum DefSourceKind
{
    Game,
    Local,
    Workshop
}

/// <summary>内容文件类别（指纹与增量更新的路由依据）。</summary>
public enum FileKind
{
    Defs,
    Patches,
    Languages
}

/// <summary>统一内容包（游戏包与 mod 同一系统）。</summary>
public sealed record ContentPack
{
    public required DefSourceKind Kind { get; init; }

    /// <summary>包标识；无 packageId 的 mod 用 DirectoryName 兜底。</summary>
    public required string PackageId { get; init; }

    public string? Name { get; init; }

    public required string DirectoryName { get; init; }

    public required string RootPath { get; init; }

    /// <summary>统一加载顺序（ModsConfig 顺序确定的 0..n）。</summary>
    public required int LoadOrder { get; init; }

    public required bool IsActive { get; init; }
}

/// <summary>一个 Def（带 defName 属性的节点）。</summary>
public sealed record DefRecord
{
    private readonly object _nodeLock = new();
    private XElement? _node;
    private bool _nodeParsed;

    public required string DefName { get; init; }

    /// <summary>节点若同时有 Name 属性（既是 Def 又是模板）。</summary>
    public string? Name { get; init; }

    /// <summary>根元素名，如 ThingDef。</summary>
    public required string Type { get; init; }

    public required ContentPack Pack { get; init; }

    /// <summary>内容包内相对路径（相对加载目录），如 "Defs/ThingDefs_Items.xml"。</summary>
    public required string File { get; init; }

    /// <summary>绝对路径。</summary>
    public required string FilePath { get; init; }

    /// <summary>节点自身直接定义的 &lt;label&gt; 文本（无则 null）。</summary>
    public string? OwnLabel { get; init; }

    /// <summary>节点自身直接定义的 &lt;description&gt; 文本（无则 null；搜索翻译后 description 的原始回退值）。</summary>
    public string? OwnDescription { get; init; }

    /// <summary>有效 label（最近祖先优先，构建时计算）。</summary>
    public string? Label { get; set; }

    /// <summary>ParentName 属性值。</summary>
    public string? ParentName { get; init; }

    /// <summary>最根祖先在前，如 [root, ..., directParent]。</summary>
    public List<string> ParentChain { get; set; } = new();

    /// <summary>ParentName 跳数。</summary>
    public int InheritanceDepth { get; set; }

    public bool IsAbstract { get; init; }

    /// <summary>MayRequire 属性原文（仅记录）。</summary>
    public string? MayRequire { get; init; }

    /// <summary>节点原始 XML 字符串（持久化/惰性解析用）。</summary>
    public required string RawXml { get; init; }

    /// <summary>包内文件内节点序号（解析/持久化用，与模板共用同一序号以还原文档顺序）。</summary>
    internal int Seq { get; set; }

    /// <summary>惰性解析的节点 XML：首次访问时从 RawXml 解析（线程安全）；构建期可直接赋值。</summary>
    public XElement? Node
    {
        get
        {
            if (_nodeParsed) return _node;
            lock (_nodeLock)
            {
                if (_nodeParsed) return _node;
                try
                {
                    _node = XElement.Parse(RawXml, LoadOptions.None);
                }
                catch (XmlException)
                {
                    _node = null;
                }
                _nodeParsed = true;
                return _node;
            }
        }
        set
        {
            _node = value;
            _nodeParsed = true;
        }
    }

    /// <summary>记忆化的合并结果缓存（查询时填充）。</summary>
    public XElement? Resolved { get; set; }
}

/// <summary>一个模板（带 Name 属性的节点）。</summary>
public sealed record TemplateRecord
{
    private readonly object _nodeLock = new();
    private XElement? _node;
    private bool _nodeParsed;

    public required string Name { get; init; }

    public string? DefName { get; init; }

    public required string Type { get; init; }

    public required ContentPack Pack { get; init; }

    public required string File { get; init; }

    public required string FilePath { get; init; }

    public string? OwnLabel { get; init; }

    /// <summary>有效 label（最近祖先优先，构建时计算）。</summary>
    public string? Label { get; set; }

    public string? ParentName { get; init; }

    public bool IsAbstract { get; init; }

    /// <summary>MayRequire 属性原文（仅记录；继承注册判定用）。</summary>
    public string? MayRequire { get; init; }

    public required string RawXml { get; init; }

    /// <summary>包内文件内节点序号（解析/持久化用，与 Def 共用同一序号以还原文档顺序）。</summary>
    internal int Seq { get; set; }

    /// <summary>惰性解析的节点 XML：首次访问时从 RawXml 解析（线程安全）；构建期可直接赋值。</summary>
    public XElement? Node
    {
        get
        {
            if (_nodeParsed) return _node;
            lock (_nodeLock)
            {
                if (_nodeParsed) return _node;
                try
                {
                    _node = XElement.Parse(RawXml, LoadOptions.None);
                }
                catch (XmlException)
                {
                    _node = null;
                }
                _nodeParsed = true;
                return _node;
            }
        }
        set
        {
            _node = value;
            _nodeParsed = true;
        }
    }
}

/// <summary>一个补丁操作（Patches/ 下 &lt;Patch&gt;&lt;Operation Class="..."&gt; 元素）。</summary>
public sealed record PatchRecord
{
    /// <summary>ExtractOperationClass 结果，如 PatchOperationAdd。</summary>
    public required string Operation { get; init; }

    public required ContentPack Pack { get; init; }

    public required string File { get; init; }

    public required string FilePath { get; init; }

    /// <summary>xpath 分析出的全部 xPath（含 Sequence/Conditional 嵌套）。</summary>
    public required List<string> XPaths { get; init; }

    /// <summary>xpath 求值命中的 defName 集合（忽略大小写；构建期由 XpathAnalyzer 计算，默认空）。</summary>
    public HashSet<string> MatchedDefNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>xpath 求值命中的类型集合（忽略大小写；构建期由 XpathAnalyzer 计算，默认空）。</summary>
    public HashSet<string> MatchedTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>操作元素完整 XML。</summary>
    public required string RawXml { get; init; }

    /// <summary>SQLite 缓存中的 patch_id（1..N；写入时分配、读取时还原，定向更新补丁索引用）。</summary>
    internal int PatchId { get; set; }
}

/// <summary>文件级指纹（缓存校验/增量更新的最小单位）。</summary>
public sealed record FileFingerprint
{
    public required string PackId { get; init; }

    /// <summary>加载目录内相对路径（去重键），如 "Defs/ThingDefs_Items.xml"。</summary>
    public required string Key { get; init; }

    /// <summary>绝对路径。</summary>
    public required string Path { get; init; }

    public required long Length { get; init; }

    /// <summary>File.GetLastWriteTimeUtc(path).Ticks。</summary>
    public required long MtimeUtcTicks { get; init; }

    /// <summary>内容文件类别（Defs/Patches/Languages）。</summary>
    public FileKind Kind { get; init; } = FileKind.Defs;

    /// <summary>是否为补丁文件（Kind == Patches）。</summary>
    public bool IsPatch { get; init; }
}

/// <summary>数据库指纹（Task 4 用它做缓存 diff）。</summary>
public sealed record DefFingerprint
{
    /// <summary>"major.minor"。</summary>
    public required string Version { get; init; }

    /// <summary>loadOrder 升序的 packageId 列表。</summary>
    public required List<string> ContentPackOrder { get; init; }

    /// <summary>ModsConfig activeMods 顺序（未知时空列表）。</summary>
    public required List<string> ActiveOrder { get; init; }

    public required List<FileFingerprint> Files { get; init; }
}

/// <summary>(Def 类型, defName) 复合键：RimWorld 中 defName 仅在同一 Def 类型内唯一，
/// 不同类型 Def 可重名（如 BiomeDef 与 FeatureDef 同为 TemperateForest），
/// 故「有效 Def」（同类型内最后加载者）必须按复合键区分。</summary>
public readonly record struct DefTypeNameKey(string Type, string DefName);

/// <summary>DefTypeNameKey 的大小写不敏感比较器（类型与 defName 均忽略大小写）。</summary>
public sealed class DefTypeNameKeyComparer : IEqualityComparer<DefTypeNameKey>
{
    public static readonly DefTypeNameKeyComparer Instance = new();

    public bool Equals(DefTypeNameKey x, DefTypeNameKey y)
        => string.Equals(x.Type, y.Type, StringComparison.OrdinalIgnoreCase)
           && string.Equals(x.DefName, y.DefName, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(DefTypeNameKey obj)
        => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Type),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DefName));
}

/// <summary>完整数据库（内存模型 + 索引）。</summary>
public sealed class DefDatabase
{
    public required string Version { get; init; }

    /// <summary>loadOrder 升序。</summary>
    public required List<ContentPack> ContentPacks { get; init; }

    /// <summary>全来源 Def（注册顺序）。</summary>
    public required List<DefRecord> Defs { get; init; }

    public required List<TemplateRecord> Templates { get; init; }

    public required List<PatchRecord> Patches { get; init; }

    /// <summary>忽略大小写，按 (loadOrder, File, 注册序) 升序。</summary>
    public required Dictionary<string, List<DefRecord>> DefsByDefName { get; init; }

    /// <summary>(类型, defName)（均忽略大小写）→ 同类型内最后一个（loadOrder 最大者）。
    /// 跨类型同名 Def 各自独立生效。</summary>
    public required Dictionary<DefTypeNameKey, DefRecord> EffectiveDefs { get; init; }

    /// <summary>忽略大小写，按 loadOrder 升序。</summary>
    public required Dictionary<string, List<TemplateRecord>> TemplatesByName { get; init; }

    /// <summary>类型（忽略大小写）→ 有效 defName 排序列表。</summary>
    public required Dictionary<string, List<string>> DefNamesByType { get; init; }

    /// <summary>忽略大小写。</summary>
    public required Dictionary<string, List<PatchRecord>> PatchesByDefName { get; init; }

    /// <summary>忽略大小写。</summary>
    public required Dictionary<string, List<PatchRecord>> PatchesByType { get; init; }

    public required XmlInheritanceResolver Resolver { get; init; }

    public required DefFingerprint Fingerprint { get; init; }

    public required DefDatabaseStats Stats { get; init; }

    /// <summary>本地化索引（语言 / Keyed / DefInjected）。</summary>
    public required LocalizationIndex Localization { get; init; }

    /// <summary>游戏式 XPath 分析器（统一 Defs 文档；内存查询用，不持久化；惰性构建）。</summary>
    internal XpathAnalyzer? XpathAnalyzer { get; set; }
}

public sealed record DefDatabaseStats
{
    public int GamePackCount { get; init; }
    public int LocalPackCount { get; init; }
    public int WorkshopPackCount { get; init; }

    /// <summary>有效 Def 数（EffectiveDefs.Count）。</summary>
    public int DefCount { get; init; }

    public int TemplateCount { get; init; }
    public int PatchOperationCount { get; init; }

    /// <summary>去重补丁文件数。</summary>
    public int PatchFileCount { get; init; }

    public int TypeCount { get; init; }

    /// <summary>已加载语言数。</summary>
    public int LanguageCount { get; init; }

    /// <summary>全部语言生效 Keyed 条目总数。</summary>
    public int KeyedCount { get; init; }

    /// <summary>全部语言生效 DefInjected 标量条目总数。</summary>
    public int DefInjectedCount { get; init; }
}

/// <summary>Initialize 返回的状态。</summary>
public sealed record DefDatabaseState
{
    public required string Version { get; init; }

    /// <summary>"cache-hit" | "incremental" | "full"（本期恒为 "full"）。</summary>
    public required string UpdateMode { get; init; }

    public required int GamePackCount { get; init; }
    public required int LocalPackCount { get; init; }
    public required int WorkshopPackCount { get; init; }
    public required int DefCount { get; init; }
    public required int TemplateCount { get; init; }
    public required int PatchOperationCount { get; init; }
    public required int PatchFileCount { get; init; }
    public required int TypeCount { get; init; }
    public required int LanguageCount { get; init; }
    public required int KeyedCount { get; init; }
    public required int DefInjectedCount { get; init; }
    public required long BuildDurationMs { get; init; }

    /// <summary>初始化各阶段耗时（毫秒）：discover/parse/index/cacheRead/cacheWrite/diff。</summary>
    public required BuildTimings Timings { get; init; }

    /// <summary>增量时报告（相对路径）。</summary>
    public List<string>? ChangedFiles { get; init; }

    public List<string>? AddedFiles { get; init; }
    public List<string>? RemovedFiles { get; init; }
    public required string CachePath { get; init; }

    /// <summary>SQLite 缓存数据库文件大小（字节）；文件缺失时为 0。</summary>
    public required long DatabaseSizeBytes { get; init; }
    public required bool ActiveModsKnown { get; init; }
}

/// <summary>Initialize 各阶段耗时（毫秒）的累加器；Measure 在调用前起表、返回后累加到对应阶段。</summary>
public sealed class BuildTimings
{
    /// <summary>内容包发现 + 生效文件收集（仅 stat，不解析 XML）。</summary>
    public long DiscoverMs;

    /// <summary>XML 并行解析（Defs/Patches/Languages → 记录）。</summary>
    public long ParseMs;

    /// <summary>BuildDefDatabase：继承注册 + 父链/label + 索引构建。</summary>
    public long IndexMs;

    /// <summary>SQLite 缓存读取（指纹 / 行）。</summary>
    public long CacheReadMs;

    /// <summary>SQLite 缓存写入（全量 / 增量 / 重建补丁索引）。</summary>
    public long CacheWriteMs;

    /// <summary>缓存指纹 diff（changed/added/removed 文件判定）。</summary>
    public long DiffMs;

    internal T Measure<T>(ref long field, Func<T> action)
    {
        var sw = Stopwatch.StartNew();
        var result = action();
        field += sw.ElapsedMilliseconds;
        return result;
    }

    internal void Measure(ref long field, Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        field += sw.ElapsedMilliseconds;
    }
}

/// <summary>get_def_patches 结果。</summary>
public sealed record PatchQueryResult
{
    public required List<PatchRecord> Patches { get; init; }
    public required int Total { get; init; }
    public required int DefNameLevelCount { get; init; }
    public required int TypeLevelCount { get; init; }

    /// <summary>库中含 C# 占位符 xpath（如 {DEF}/tools/…，游戏运行时由代码替换）的补丁总数。
    /// 这类补丁静态无法解析其作用 Def，不计入 Patches；&gt;0 时工具应提示用户。</summary>
    public int CodeResolvedPatchCount { get; init; }

    /// <summary>占位符补丁样例（前若干条，供提示展示）。</summary>
    public List<PatchRecord>? CodeResolvedSamples { get; init; }
}

/// <summary>search_defs 的 xpath 模式结果（游戏式 SelectNodes 命中 Def）。</summary>
public sealed record XpathQueryResult
{
    /// <summary>命中且通过 mod 后置过滤后的 Def（按 defName 忽略大小写排序，已按 limit 截断）。</summary>
    public required List<DefRecord> Defs { get; init; }

    /// <summary>过滤后总数（未截断）。</summary>
    public required int Total { get; init; }

    /// <summary>xpath 命中的模板标识符数（去重，忽略大小写；纯模板节点仅计入此数，不进 Defs）。</summary>
    public required int MatchedTemplateCount { get; init; }
}

/// <summary>search_defs 结果。</summary>
public sealed record SearchResult
{
    public required List<DefSearchMatch> Items { get; init; }
    public required int Total { get; init; }
}

public sealed record DefSearchMatch(DefRecord Def, int Score);

/// <summary>
/// 继承前的原始节点（未合并父节点）：带 Name 属性的模板 或 带 defName 的具体 Def。
/// search_def_templates / get_def_template 统一以此作为「模板」数据集（继承前数据均不完整）。
/// </summary>
public sealed record RawDefNode
{
    /// <summary>模板 Name 属性（纯 Def 节点为 null）。</summary>
    public string? Name { get; init; }

    /// <summary>defName（Name-only 模板为 null）。</summary>
    public string? DefName { get; init; }

    /// <summary>ParentName 属性（无则 null）。</summary>
    public string? ParentName { get; init; }

    public required string Type { get; init; }

    /// <summary>有效 label（最近祖先优先，构建时计算）。</summary>
    public string? Label { get; init; }

    public required ContentPack Pack { get; init; }

    public required string File { get; init; }

    public required string FilePath { get; init; }

    public required bool IsAbstract { get; init; }

    /// <summary>节点原始（未继承）XML。</summary>
    public required string RawXml { get; init; }
}

/// <summary>search_def_templates 结果。</summary>
public sealed record TemplateSearchResult
{
    public required List<TemplateSearchMatch> Items { get; init; }
    public required int Total { get; init; }
}

public sealed record TemplateSearchMatch(RawDefNode Node, int Score);

/// <summary>search_def_templates 的 xpath 模式结果（游戏式 SelectNodes 命中原始节点）。</summary>
public sealed record TemplateXpathQueryResult
{
    /// <summary>命中且通过 mod 后置过滤后的原始节点（模板或继承前 Def；按标识符忽略大小写排序，已按 limit 截断）。</summary>
    public required List<RawDefNode> Nodes { get; init; }

    /// <summary>过滤后总数（未截断）。</summary>
    public required int Total { get; init; }

    /// <summary>xpath 命中的有效 Def 标识符数（去重，忽略大小写；有效 Def 节点计入此数并进入 Nodes）。</summary>
    public required int MatchedDefCount { get; init; }
}

/// <summary>find_translation 的 Keyed（键值对）结果项。</summary>
public sealed record KeyedSearchMatch(KeyedEntry Entry, int Score);

/// <summary>find_translation 的 DefInjected（Def 注入）结果项。</summary>
public sealed record DefInjectedSearchMatch(DefInjectedEntry Entry, int Score);

/// <summary>list_defs_by_type 结果。</summary>
public sealed record ListByTypeResult
{
    public required List<string> DefNames { get; init; }
    public required int Total { get; init; }
}

/// <summary>list_def_types 结果。</summary>
public sealed record ListDefTypesResult
{
    public required List<string> Types { get; init; }
    public required int Total { get; init; }
}

// ------------------------------------------------------------------
// 本地化数据模型（）
// ------------------------------------------------------------------

/// <summary>一个已加载语言。内部以 folderName 标识（合并/去重键），对外用 friendlyNameEnglish。</summary>
public sealed record LanguageRecord
{
    /// <summary>首次发现的语言目录名（内部标识）。</summary>
    public required string FolderName { get; init; }

    /// <summary>去括号后缀的兼容名（游戏 LoadedLanguage.LegacyFolderName；目录匹配用）。</summary>
    public string? LegacyFolderName { get; init; }

    /// <summary>对外标识（LanguageInfo.xml 缺失时由 folderName 派生）。</summary>
    public required string FriendlyNameEnglish { get; init; }

    public required bool IsDefault { get; init; }

    /// <summary>提供目录（按遍历顺序）。</summary>
    public List<LanguageDir> Dirs { get; init; } = new();
}

/// <summary>语言的一个提供目录（加载目录 + 语言文件夹）。</summary>
public sealed record LanguageDir
{
    public required ContentPack Pack { get; init; }

    /// <summary>加载目录标识（"1.6"/"Common"/"root"/配置目录名）。</summary>
    public required string LoadFolder { get; init; }

    /// <summary>语言目录绝对路径（&lt;加载目录&gt;/Languages/&lt;folderName&gt;；tar 语言包时为 tar 文件绝对路径）。</summary>
    public required string Path { get; init; }

    /// <summary>tar 语言包（&lt;语言名&gt;.tar）的绝对路径；真实目录为 null（此时 Path 为语言目录路径）。</summary>
    public string? TarPath { get; init; }

    /// <summary>加载目录内优先级序号（0 = 最高；用于合并顺序与增量重算）。</summary>
    public required int FolderIdx { get; init; }

    /// <summary>遍历序号（全构建期递增，复刻游戏 AllDirectories 顺序）。</summary>
    public required long DirSeq { get; init; }
}

/// <summary>Keyed 键值对生效条目（合并后，来源为最后生效的贡献）。</summary>
public sealed record KeyedEntry
{
    public required LanguageRecord Language { get; init; }
    public required string Key { get; init; }
    public required string Value { get; init; }
    public required bool IsPlaceholder { get; init; }
    public int? Line { get; init; }
    public required string File { get; init; }
    public required string FilePath { get; init; }
    public required ContentPack Pack { get; init; }
    public required string LoadFolder { get; init; }
}

/// <summary>DefInjected 标量注入生效条目（defName.field，合并后）。</summary>
public sealed record DefInjectedEntry
{
    public required LanguageRecord Language { get; init; }
    public required string DefType { get; init; }
    public required string DefName { get; init; }
    public required string Field { get; init; }
    public required string Value { get; init; }
    public required bool IsPlaceholder { get; init; }
    public int? Line { get; init; }
    public required string File { get; init; }
    public required string FilePath { get; init; }
    public required ContentPack Pack { get; init; }
    public required string LoadFolder { get; init; }
}

/// <summary>Keyed 贡献（合并前的原始条目；仅构建期内存存在，生效条目由 BuildLocalizationIndex 合并后直写 keyed 表）。</summary>
public sealed record KeyedContribution
{
    public required LanguageRecord Language { get; init; }
    public required ContentPack Pack { get; init; }
    public required string LoadFolder { get; init; }
    /// <summary>加载目录内优先级序号（0 = 最高）。</summary>
    public required int FolderIdx { get; init; }
    public required string File { get; init; }
    public required string FilePath { get; init; }
    public required string Key { get; init; }
    public required string Value { get; init; }
    public required bool IsPlaceholder { get; init; }
    public int? Line { get; init; }
}

/// <summary>DefInjected 贡献（合并前的原始条目；仅构建期内存存在，生效条目合并后直写 def_injected 表）。</summary>
public sealed record DefInjectedContribution
{
    public required LanguageRecord Language { get; init; }
    public required ContentPack Pack { get; init; }
    public required string LoadFolder { get; init; }
    /// <summary>加载目录内优先级序号（0 = 最高）。</summary>
    public required int FolderIdx { get; init; }
    public required string File { get; init; }
    public required string FilePath { get; init; }
    public required string DefType { get; init; }
    public required string DefName { get; init; }
    public required string Field { get; init; }
    public required string Value { get; init; }
    public required bool IsPlaceholder { get; init; }
    public int? Line { get; init; }
}

/// <summary>本地化构建数据：语言身份 + 贡献（全量构建时）或生效条目（缓存加载时）。</summary>
public sealed class LocalizationBuildData
{
    /// <summary>全部语言（含 Dirs），按 folderName 排序。</summary>
    public List<LanguageRecord> Languages { get; init; } = new();

    /// <summary>缓存加载时提供：已生效的 Keyed 条目（无需合并）。</summary>
    public List<KeyedEntry>? EffectiveKeyed { get; init; }

    /// <summary>缓存加载时提供：已生效的 DefInjected 条目（无需合并）。</summary>
    public List<DefInjectedEntry>? EffectiveDefInjected { get; init; }

    /// <summary>全量构建时提供：Keyed 贡献（按遍历顺序合并）。</summary>
    public List<KeyedContribution>? KeyedContributions { get; init; }

    /// <summary>全量构建时提供：DefInjected 贡献（按遍历顺序合并）。</summary>
    public List<DefInjectedContribution>? DefInjectedContributions { get; init; }
}

/// <summary>本地化索引（挂在 DefDatabase 上）。</summary>
public sealed class LocalizationIndex
{
    /// <summary>按 folderName 排序（复刻游戏 SortBy）。</summary>
    public required List<LanguageRecord> Languages { get; init; }

    /// <summary>folderName（忽略大小写）→ 语言。</summary>
    public required Dictionary<string, LanguageRecord> ByFolderName { get; init; }

    /// <summary>langId（folderName 小写）→ (key → 生效条目)。</summary>
    public required Dictionary<string, Dictionary<string, KeyedEntry>> KeyedByLang { get; init; }

    /// <summary>langId → ((defType, defName, field) → 生效条目)，键忽略大小写。</summary>
    public required Dictionary<string, Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>> DefInjectedByLang { get; init; }

    /// <summary>默认语言（folderName == "English"；无则首个；无语言时 null）。</summary>
    public required LanguageRecord? DefaultLanguage { get; init; }
}

/// <summary>DefInjected 索引键比较器（三项均忽略大小写，复刻游戏 defName 忽略大小写查找）。</summary>
public sealed class DefInjKeyComparer : IEqualityComparer<(string DefType, string DefName, string Field)>
{
    public static readonly DefInjKeyComparer Instance = new();

    public bool Equals((string DefType, string DefName, string Field) x, (string DefType, string DefName, string Field) y)
        => string.Equals(x.DefType, y.DefType, StringComparison.OrdinalIgnoreCase)
           && string.Equals(x.DefName, y.DefName, StringComparison.OrdinalIgnoreCase)
           && string.Equals(x.Field, y.Field, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string DefType, string DefName, string Field) obj)
        => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DefType) * 397
           ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DefName) * 31
           ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Field);
}
