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

    /// <summary>xpath 分析出的 defName 集合（忽略大小写）。</summary>
    public required HashSet<string> MatchedDefNames { get; init; }

    /// <summary>类型集合（忽略大小写）。</summary>
    public required HashSet<string> MatchedTypes { get; init; }

    /// <summary>操作元素完整 XML。</summary>
    public required string RawXml { get; init; }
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

    public required bool IsPatch { get; init; }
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

    /// <summary>忽略大小写 → 该 defName 最后一个（loadOrder 最大者）。</summary>
    public required Dictionary<string, DefRecord> EffectiveDefs { get; init; }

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
    public required long BuildDurationMs { get; init; }

    /// <summary>增量时报告（相对路径）。</summary>
    public List<string>? ChangedFiles { get; init; }

    public List<string>? AddedFiles { get; init; }
    public List<string>? RemovedFiles { get; init; }
    public required string CachePath { get; init; }
    public required bool ActiveModsKnown { get; init; }
}

/// <summary>get_def_patches 结果。</summary>
public sealed record PatchQueryResult
{
    public required List<PatchRecord> Patches { get; init; }
    public required int Total { get; init; }
    public required int DefNameLevelCount { get; init; }
    public required int TypeLevelCount { get; init; }
}

/// <summary>search_defs 结果。</summary>
public sealed record SearchResult
{
    public required List<DefSearchMatch> Items { get; init; }
    public required int Total { get; init; }
}

public sealed record DefSearchMatch(DefRecord Def, int Score);

/// <summary>list_defs_by_type 结果。</summary>
public sealed record ListByTypeResult
{
    public required List<string> DefNames { get; init; }
    public required int Total { get; init; }
}
