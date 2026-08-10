using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;

namespace RimworldDataServer.Services;

/// <summary>XpathAnalyzer 的统一文档节点输入（来自 DefRecord / 仅 Name 模板）。</summary>
public sealed record XpathDefNode
{
    /// <summary>defName（模板节点为 null）。</summary>
    public string? DefName { get; init; }

    /// <summary>模板 Name（纯 Def 节点为 null）。</summary>
    public string? Name { get; init; }

    /// <summary>根元素名（Def 类型，如 ThingDef）。</summary>
    public required string Type { get; init; }

    /// <summary>节点原始 XML。</summary>
    public required string RawXml { get; init; }

    /// <summary>内容包加载顺序（文档排序用）。</summary>
    public int LoadOrder { get; init; }

    /// <summary>内容包内文件相对路径（文档排序用）。</summary>
    public string? File { get; init; }

    /// <summary>文件内节点序号（文档排序用）。</summary>
    public int Seq { get; init; }
}

/// <summary>单条 xpath 求值结果（游戏式 SelectNodes）。</summary>
public sealed record XpathMatchResult
{
    /// <summary>XPath 编译/求值成功。</summary>
    public required bool IsValid { get; init; }

    /// <summary>匹配节点总数（含非 def 节点）。</summary>
    public required int MatchedNodeCount { get; init; }

    /// <summary>命中 defName 集合（忽略大小写去重）。</summary>
    public required HashSet<string> DefNames { get; init; }

    /// <summary>命中 (类型, defName) 配对集合（忽略大小写去重）。
    /// 跨类型同名 Def 各自成对，供按类型精确解析有效 Def。</summary>
    public required HashSet<DefTypeNameKey> MatchedDefs { get; init; }

    /// <summary>命中模板 Name 集合（忽略大小写去重）。</summary>
    public required HashSet<string> TemplateNames { get; init; }

    /// <summary>命中类型集合（忽略大小写去重）。</summary>
    public required HashSet<string> Types { get; init; }

    /// <summary>xpath 字面含 defName= 谓词。</summary>
    public required bool HasDefNamePredicate { get; init; }
}

/// <summary>
/// xpath 求值插桩统计：快速路径 / 引擎路径的条数与耗时、引擎路径回退原因分类、无效 xpath 数。
/// 线程安全（Interlocked / ConcurrentDictionary 累加），可随 recompute 并发累加后统一输出，
/// 用于定位 xpath 求值耗时去向（哪些形态值得扩展快速路径）。
/// </summary>
public sealed class XpathQueryStats
{
    private long _fastCount, _fastTicks, _engineCount, _engineTicks, _engineMatchedNodes, _invalidCount;
    private readonly ConcurrentDictionary<string, long> _fallbackReasons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _reasonSamples = new(StringComparer.Ordinal);
    private const int MaxSamplesPerReason = 2;

    public long FastCount => Interlocked.Read(ref _fastCount);

    public long FastMs => Interlocked.Read(ref _fastTicks) / TimeSpan.TicksPerMillisecond;

    public long EngineCount => Interlocked.Read(ref _engineCount);

    public long EngineMs => Interlocked.Read(ref _engineTicks) / TimeSpan.TicksPerMillisecond;

    public long EngineMatchedNodes => Interlocked.Read(ref _engineMatchedNodes);

    public long InvalidCount => Interlocked.Read(ref _invalidCount);

    /// <summary>引擎回退原因 → 条数（按条数降序；诊断读取，无需锁）。</summary>
    public IReadOnlyList<(string Reason, long Count)> FallbackReasons
        => _fallbackReasons
            .OrderByDescending(kv => kv.Value)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

    public void RecordFast(TimeSpan elapsed)
    {
        Interlocked.Increment(ref _fastCount);
        Interlocked.Add(ref _fastTicks, elapsed.Ticks);
    }

    public void RecordEngine(TimeSpan elapsed, int matchedNodes)
    {
        Interlocked.Increment(ref _engineCount);
        Interlocked.Add(ref _engineTicks, elapsed.Ticks);
        Interlocked.Add(ref _engineMatchedNodes, matchedNodes);
    }

    public void RecordInvalid() => Interlocked.Increment(ref _invalidCount);

    public void RecordFallback(string reason, string xpath)
    {
        _fallbackReasons.AddOrUpdate(reason, 1, (_, v) => v + 1);
        var samples = _reasonSamples.GetOrAdd(reason, _ => new ConcurrentQueue<string>());
        if (samples.Count < MaxSamplesPerReason)
            samples.Enqueue(xpath.Length > 120 ? xpath[..120] : xpath);
    }

    /// <summary>单行摘要（供 [perf]/诊断日志输出）。</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append($"[xpath] fast={FastCount} {FastMs}ms engine={EngineCount} {EngineMs}ms");
        if (EngineCount > 0)
            sb.Append($"（{EngineMs / (double)Math.Max(1, EngineCount):F1}ms/条，命中节点 {EngineMatchedNodes}）");
        sb.Append($" invalid={InvalidCount} 回退原因:");
        foreach (var (reason, count) in FallbackReasons.Take(8))
        {
            sb.Append($" {reason}={count}");
            if (_reasonSamples.TryGetValue(reason, out var q) && q.TryPeek(out var s))
                sb.Append($"({s})");
        }
        return sb.ToString();
    }
}

/// <summary>
/// XPath 分析器（游戏同款求值）：把全部 Def/模板原始节点合并成统一 &lt;Defs&gt; 文档
/// （复刻 Verse.LoadedModManager.CombineIntoUnifiedXML），按 SelectNodes 语义求值
/// （复刻 Verse.PatchOperation.ApplyWorker），支持命中单个或多个 Def。
/// </summary>
public sealed class XpathAnalyzer
{
    /// <summary>匹配 defName 谓词：支持 defName="X"、defName='X'、@defName="X"、@defName='X'，等号两侧可有空白。</summary>
    private static readonly Regex DefNamePredicateRegex = new(
        @"@?defName\s*=\s*[""'](?<value>[^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>快速路径锚定：^/?Defs/&lt;Type&gt;[&lt;谓词&gt;]（谓词须含 defName 赋值，谓词后可选子路径）。
    /// 谓词在定位节点上用 self::*[谓词] 求值，支持 defName 与额外条件组合（如 [defName="X" and statBases/MoveSpeed&gt;5]）。</summary>
    private static readonly Regex FastPredPathRegex = new(
        @"^/?Defs/(?<type>[^/\[\]]+)\[(?<pred>[^\]]+)\]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>快速路径锚定：^/?Defs/&lt;Type&gt;[@Name="X"]（模板名谓词，属性形式），谓词后可选子路径。</summary>
    private static readonly Regex FastNamePathRegex = new(
        @"^/?Defs/(?<type>[^/\[\]]+)\[\s*@Name\s*=\s*[""'](?<value>[^""']+)[""']\s*\]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>or 连接符（词边界匹配，兼容无空格 "A"or defName="B" 与多行 or\n 谓词；
    /// 词边界避免误拆字符串值内的 "or" 子串，如 "orange"/"floor" 不匹配）。</summary>
    private static readonly Regex OrSeparatorRegex = new(
        @"\bor\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>类型根锚定：^/?Defs/&lt;Type&gt;（无谓词或恒真谓词 [.]/[true()]），后可接子路径。</summary>
    private static readonly Regex TypeRootRegex = new(
        @"^/?Defs/(?<type>[^/\[\]]+)(?:\s*\[\s*(?<pred>.*?)\s*\]\s*)?(?<rest>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly XmlDocument _document = new();
    private readonly Dictionary<XmlNode, (string? DefName, string? Name, string Type)> _nodeInfo =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, HashSet<string>> _defNamesByType = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>类型 → 全部顶层节点（含 Name-only 模板；类型根快速路径用）。
    /// 区分大小写：XPath 元素名大小写敏感（与 _attrDefNameNodes 一致，[Defs/thingdef] 不命中 ThingDef）。</summary>
    private readonly Dictionary<string, List<XmlElement>> _nodesByType = new();
    private readonly ConcurrentDictionary<string, XPathExpression> _compiled = new();
    private readonly ConcurrentDictionary<string, XpathMatchResult> _matchCache = new(StringComparer.Ordinal);

    /// <summary>xpath 求值插桩统计（实际求值才计数；命中 Match 缓存的不计）。</summary>
    public XpathQueryStats Stats { get; } = new();

    /// <summary>快速路径表：(精确类型, 精确 defName) → 文档节点。defName 为属性形式（1.5 及以前，匹配 [@defName=X]）。</summary>
    private readonly Dictionary<(string Type, string DefName), List<XmlElement>> _attrDefNameNodes = new();

    /// <summary>快速路径表：(精确类型, 精确 defName) → 文档节点。defName 为子元素形式（1.6，匹配 [defName=X]）。</summary>
    private readonly Dictionary<(string Type, string DefName), List<XmlElement>> _elemDefNameNodes = new();

    /// <summary>快速路径表：(精确类型, 精确 Name) → 文档节点（[@Name=X] 模板名谓词，属性形式）。</summary>
    private readonly Dictionary<(string Type, string Name), List<XmlElement>> _nameNodes = new();

    /// <summary>按 (loadOrder, file, seq) 排序后合并全部节点到统一 &lt;Defs&gt; 文档。</summary>
    public XpathAnalyzer(IEnumerable<XpathDefNode> nodes)
    {
        var sorted = nodes
            .OrderBy(n => n.LoadOrder)
            .ThenBy(n => n.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Seq)
            .ToList();

        if (sorted.Count == 0)
        {
            _document.AppendChild(_document.CreateElement("Defs"));
            return;
        }

        // 快路径：把全部原始 XML 片段拼接为 <Defs>…</Defs> 一次 LoadXml。
        // 旧实现对每个节点 new XmlDocument + LoadXml + ImportNode(deep) 深拷贝，在数万节点
        // 规模下（全量构建 index 阶段 / 首次 xpath 查询）占数百 ms；拼接整体解析只需一次 LoadXml。
        // 片段均来自 XElement.ToString()/测试用例，保证单根良构；整体解析失败或子节点数与输入
        // 不一致（异常数据）时回退逐节点导入（跳过损坏片段，保持旧行为）。
        var sb = new StringBuilder();
        foreach (var node in sorted) sb.Append(node.RawXml);
        try
        {
            _document.LoadXml("<Defs>" + sb + "</Defs>");
            var children = _document.DocumentElement?.ChildNodes;
            if (children != null && children.Count == sorted.Count)
            {
                // 注意：XmlNodeList 的索引器 [i] 是 O(i) 顺序遍历，不能用于数万节点；
                // 用 foreach 迭代器（O(1) 步进）逐个子节点配对输入节点。
                int idx = 0;
                foreach (XmlNode child in children)
                {
                    if (child is not XmlElement el) continue;
                    RegisterNode(el, sorted[idx]);
                    idx++;
                }
                return;
            }
        }
        catch (XmlException) { /* 拼接解析失败 → 回退逐节点导入 */ }

        // 回退路径：与旧实现一致（每节点独立解析，损坏节点跳过）。
        _document.RemoveAll();
        _document.AppendChild(_document.CreateElement("Defs"));
        foreach (var node in sorted)
        {
            XmlElement imported;
            try
            {
                var tmp = new XmlDocument();
                tmp.LoadXml(node.RawXml);
                if (tmp.DocumentElement == null) continue;
                imported = (XmlElement)_document.ImportNode(tmp.DocumentElement, deep: true);
            }
            catch (XmlException)
            {
                continue; // 损坏节点跳过
            }
            _document.DocumentElement!.AppendChild(imported);
            RegisterNode(imported, node);
        }
    }

    /// <summary>登记文档子节点 → (defName/Name/Type) 身份映射 + 类型 defName 集合 + 快速路径表。</summary>
    private void RegisterNode(XmlElement el, XpathDefNode node)
    {
        _nodeInfo[el] = (node.DefName, node.Name, node.Type);

        // 类型根快速路径表：类型 → 全部节点（含 Name-only 模板与兼作 Def 的节点）。
        if (!_nodesByType.TryGetValue(node.Type, out var typeList))
        {
            typeList = new List<XmlElement>();
            _nodesByType[node.Type] = typeList;
        }
        typeList.Add(el);

        // 模板名快速路径表（[@Name=X]）：Name-only 模板（DefName 为 null）与兼作 Def 的节点都纳入，
        // 故须在 defName==null 提前返回之前注册。
        if (node.Name != null && el.Attributes.GetNamedItem("Name") != null)
        {
            if (!_nameNodes.TryGetValue((node.Type, node.Name), out var nameList))
            {
                nameList = new List<XmlElement>();
                _nameNodes[(node.Type, node.Name)] = nameList;
            }
            nameList.Add(el);
        }

        if (node.DefName == null) return;
        if (!_defNamesByType.TryGetValue(node.Type, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _defNamesByType[node.Type] = set;
        }
        set.Add(node.DefName);

        // 快速路径表：defName 为属性形式（1.5 及以前，XPath [@defName=X]）或子元素形式（1.6，XPath [defName=X]）。
        // 与 XPath 引擎一致按精确名称区分，保证 [defName=X] 与 [@defName=X] 语义不等价。
        var table = el.Attributes.GetNamedItem("defName") != null ? _attrDefNameNodes : _elemDefNameNodes;
        if (!table.TryGetValue((node.Type, node.DefName), out var list))
        {
            list = new List<XmlElement>();
            table[(node.Type, node.DefName)] = list;
        }
        list.Add(el);
    }

    /// <summary>统一 &lt;Defs&gt; 文档。</summary>
    public XmlDocument Document => _document;

    /// <summary>已求值并记忆化的唯一 xpath 数（recompute 阶段观测去重效果）。</summary>
    public int MatchCount => _matchCache.Count;

    /// <summary>类型（忽略大小写）→ 该类型全部 defName（文档内 def 根节点）。</summary>
    public IReadOnlyDictionary<string, HashSet<string>> DefNamesByType => _defNamesByType;

    /// <summary>
    /// 在统一 Defs 文档上求值 xpath（XPath 1.0；元素名/字符串比较大小写敏感，与游戏 SelectNodes 一致）。
    /// 每个匹配节点向上解析到 &lt;Defs&gt; 直接子节点，取其 defName/类型；无效 xpath 返回 IsValid=false。
    /// 结果按 xpath 字符串记忆化（文档构造后不可变）：同一 xpath 只求值一次；线程安全，可并发调用。
    /// </summary>
    public XpathMatchResult Match(string xpath)
    {
        if (_matchCache.TryGetValue(xpath, out var cached)) return cached;
        var result = MatchCore(xpath);
        _matchCache.TryAdd(xpath, result);
        return result;
    }

    private XpathMatchResult MatchCore(string xpath)
    {
        var hasPredicate = DefNamePredicateRegex.IsMatch(xpath);

        // 占位符 xpath（{DEF}/tools/...，游戏应用时替换为具体 Def 路径）在统一文档上恒无效：
        // 根不是合法节点名，编译必失败；直接判无效，免编译/求值（真实补丁常见，数量可观）。
        if (xpath.TrimStart('/').StartsWith("{"))
        {
            Stats.RecordFallback("占位符{}", xpath);
            return NewInvalid(hasPredicate);
        }

        // 快速路径：Defs/<Type>[defName="X"]（含谓词后子路径）→ 哈希定位，免全文档 XPath 扫描。
        // 覆盖真实补丁 ~85%+ 的 xpath；其余回退 XPath 引擎（TryFast* 返回 null 时）。
        var start = Stopwatch.GetTimestamp();
        var fast = TryFastDefNamePath(xpath, hasPredicate)
                   ?? TryFastNamePath(xpath, hasPredicate)
                   ?? TryFastTypeRootPath(xpath, hasPredicate);
        if (fast != null)
        {
            Stats.RecordFast(Stopwatch.GetElapsedTime(start));
            return fast;
        }
        Stats.RecordFallback(ClassifyFallback(xpath), xpath);

        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance);
        var templateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        XPathExpression expr;
        try
        {
            expr = _compiled.GetOrAdd(xpath, static x => XPathExpression.Compile(x));
        }
        catch (XPathException)
        {
            Stats.RecordInvalid();
            return NewInvalid(hasPredicate);
        }

        int count = 0;
        try
        {
            var navigator = _document.CreateNavigator();
            if (navigator == null)
            {
                Stats.RecordInvalid();
                return NewInvalid(hasPredicate);
            }
            var iterator = navigator.Select(expr);
            while (iterator.MoveNext())
            {
                count++;
                if (iterator.Current?.UnderlyingObject is not XmlNode node) continue;
                var info = ResolveTopLevelInfo(node);
                if (info == null) continue;
                if (info.Value.DefName != null)
                {
                    defNames.Add(info.Value.DefName);
                    matchedDefs.Add(new DefTypeNameKey(info.Value.Type, info.Value.DefName));
                }
                if (info.Value.Name != null) templateNames.Add(info.Value.Name);
                types.Add(info.Value.Type);
            }
        }
        catch (XPathException)
        {
            Stats.RecordInvalid();
            return NewInvalid(hasPredicate);
        }

        Stats.RecordEngine(Stopwatch.GetElapsedTime(start), count);
        return new XpathMatchResult
        {
            IsValid = true,
            MatchedNodeCount = count,
            DefNames = defNames,
            MatchedDefs = matchedDefs,
            TemplateNames = templateNames,
            Types = types,
            HasDefNamePredicate = hasPredicate
        };
    }

    /// <summary>引擎回退原因分类：与 TryFastDefNamePath 的判定顺序一致，取首个命中原因
    /// （到引擎即两者都失败，据此定位哪些 xpath 形态最值得扩展快速路径）。</summary>
    private static string ClassifyFallback(string xpath)
    {
        var m = FastPredPathRegex.Match(xpath);
        if (!m.Success)
        {
            var trimmed = xpath.TrimStart('/');
            if (trimmed.StartsWith("Defs/", StringComparison.OrdinalIgnoreCase))
                return xpath.Contains("//", StringComparison.Ordinal) ? "Defs下//路径" : "Defs下非[Type[谓词]]形态";
            return "非Defs根路径";
        }
        var type = m.Groups["type"].Value;
        if (type.Length == 0 || type == "*") return "通配类型*";
        var pred = m.Groups["pred"].Value;
        if (!DefNamePredicateRegex.IsMatch(pred)) return "谓词无defName赋值";
        if (OrSeparatorRegex.IsMatch(pred)) return "or谓词";
        if (pred.IndexOf(" not ", StringComparison.OrdinalIgnoreCase) >= 0) return "not谓词";
        if (DefNamePredicateRegex.Matches(pred).Count > 1) return "多defName赋值";
        if (pred.Contains("position(", StringComparison.OrdinalIgnoreCase)) return "position()";
        if (pred.Contains("last()", StringComparison.OrdinalIgnoreCase)) return "last()";
        if (pred.Contains("preceding", StringComparison.OrdinalIgnoreCase)) return "preceding轴";
        if (pred.Contains("following", StringComparison.OrdinalIgnoreCase)) return "following轴";
        if (pred.Contains("//", StringComparison.Ordinal)) return "绝对//路径";
        var rest = xpath[m.Length..].TrimStart();
        if (rest.Length > 0 && (rest[0] != '/' || rest.Length == 1 || rest[1] == '/')) return "子路径//或异常";
        return "其他";
    }

    private static XpathMatchResult NewInvalid(bool hasPredicate)
        => new()
        {
            IsValid = false,
            MatchedNodeCount = 0,
            DefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            MatchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance),
            TemplateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Types = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasDefNamePredicate = hasPredicate
        };

    /// <summary>合法但零命中的结果（defName 在文档中不存在时，与 XPath 引擎语义一致）。</summary>
    private static XpathMatchResult NewEmptyMatch(bool hasPredicate)
        => new()
        {
            IsValid = true,
            MatchedNodeCount = 0,
            DefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            MatchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance),
            TemplateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Types = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasDefNamePredicate = hasPredicate
        };

    /// <summary>
    /// 快速路径：处理 "Defs/&lt;Type&gt;[defName="X"...]" 的 xpath（谓词须含 defName 赋值，可带额外条件，
    /// 谓词后可选子路径，如 "Defs/ThingDef[defName="Knife"]/statBases"）。defName 谓词把范围缩小到单个
    /// （或少数同名）节点，用哈希表 O(1) 定位后在目标节点上用 self::*[谓词] 求值，避免 XPath 引擎对
    /// 8 万节点文档的全量谓词扫描（实测单查询 ~10ms，占全量 recompute 的 ~90% 求值量）。
    /// 位置/兄弟轴等谓词在 self::* 上下文语义与文档上下文不同 → 回退引擎。不匹配/需回退引擎返回 null。
    /// 语义与 XPath 引擎严格一致：谓词后命中节点仍经 ResolveTopLevelInfo 解析到顶层 Def 身份。
    /// </summary>
    private XpathMatchResult? TryFastDefNamePath(string xpath, bool hasPredicate)
    {
        var m = FastPredPathRegex.Match(xpath);
        if (!m.Success) return null;
        var type = m.Groups["type"].Value;
        var pred = m.Groups["pred"].Value;
        if (type.Length == 0 || type == "*") return null;

        // 谓词必须含 defName 赋值（否则如 [@Name=..] 交 Name 快速路径或引擎）。
        var dm = DefNamePredicateRegex.Match(pred);
        if (!dm.Success) return null;
        // not 谓词（取反语义复杂，无法用标识符定位）→ 回退引擎。
        if (pred.IndexOf(" not ", StringComparison.OrdinalIgnoreCase) >= 0)
            return null;
        // 病态谓词（位置/兄弟轴/绝对路径在 self::* 上下文语义不同）→ 回退引擎。
        if (pred.Contains("position(", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("last()", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("preceding", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("following", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("//", StringComparison.Ordinal))
            return null;

        // 定位候选节点：单 defName 赋值（可带 and 额外条件，如 [defName="A" and x>1]）按单标识符查表；
        // or 连接的多个「纯 defName 赋值」段（如 [defName="A" or defName="B"]，各段无其他条件）
        // 按标识符并集定位，语义等价（或条件仅在候选节点上成立；非纯赋值段回退引擎）。
        var matches = DefNamePredicateRegex.Matches(pred);
        var nodes = new List<XmlElement>();
        if (matches.Count == 1 && !OrSeparatorRegex.IsMatch(pred))
        {
            var value = matches[0].Groups["value"].Value;
            var isAttrForm = matches[0].Index > 0 && pred[matches[0].Index - 1] == '@';
            if ((isAttrForm ? _attrDefNameNodes : _elemDefNameNodes).TryGetValue((type, value), out var l))
                nodes.AddRange(l);
        }
        else
        {
            // or 连接的多个「纯 defName 赋值」段（如 [defName="A" or defName="B"]，可跨行）按标识符
            // 并集定位，语义等价（或条件仅在候选节点上成立）；非纯赋值段（and/其他条件）回退引擎。
            var parts = OrSeparatorRegex.Split(pred);
            if (parts.Length < 2) return null; // and 连接多 defName（[defName="A" and defName="B"]）→ 引擎
            foreach (var part in parts)
            {
                var seg = part.Trim();
                if (seg.Length == 0) return null;
                var sm = DefNamePredicateRegex.Match(seg);
                // 整段必须是纯 defName 赋值（含 @ 前缀/空白/引号变体），无 or/and 等其余条件。
                if (!sm.Success || sm.Index != 0 || sm.Length != seg.Length
                    || DefNamePredicateRegex.Matches(seg).Count != 1)
                    return null;
                var isAttr = sm.Index > 0 && seg[sm.Index - 1] == '@';
                var table = isAttr ? _attrDefNameNodes : _elemDefNameNodes;
                if (table.TryGetValue((type, sm.Groups["value"].Value), out var l)) nodes.AddRange(l);
            }
            // 或值重复（[defName="A" or defName="A"]）→ 按引用去重，避免同一节点重复计数
            // （XmlElement 未重写 Equals，默认即引用相等）。
            if (nodes.Count > 1) nodes = nodes.Distinct().ToList();
        }
        // 标识符在文档中不存在（常见于依赖缺失的补丁）→ 合法零命中，直接返回。
        if (nodes.Count == 0)
            return NewEmptyMatch(hasPredicate);

        var rest = xpath[m.Length..].TrimStart();
        string? suffix = null;
        if (rest.Length > 0)
        {
            // 仅支持 "..."（子路径）；"//..." 是绝对路径语义（相对节点求值会不一致）→ 回退引擎。
            // 谓词后允许空白（补丁多行格式 "…"]\n/root/…"）。
            if (rest[0] != '/' || rest.Length == 1 || rest[1] == '/') return null;
            suffix = rest[1..];
        }

        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance);
        var templateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        try
        {
            var predExpr = "self::*[" + pred + "]";
            foreach (var node in nodes)
            {
                var nav = node.CreateNavigator();
                if (nav == null) continue;
                var it = nav.Select(predExpr);
                if (!it.MoveNext()) continue; // 谓词在节点上不成立 → 不命中

                if (suffix == null)
                {
                    // 谓词本身命中：节点即顶层 Def/模板。
                    count++;
                    if (_nodeInfo.TryGetValue(node, out var info))
                    {
                        if (info.DefName != null)
                        {
                            defNames.Add(info.DefName);
                            matchedDefs.Add(new DefTypeNameKey(info.Type, info.DefName));
                        }
                        if (info.Name != null) templateNames.Add(info.Name);
                        types.Add(info.Type);
                    }
                }
                else
                {
                    // 在目标节点上下文求值子路径；命中节点向上解析到顶层 Def（与引擎一致）。
                    var sit = nav.Select(suffix);
                    while (sit.MoveNext())
                    {
                        count++;
                        if (sit.Current?.UnderlyingObject is not XmlNode n) continue;
                        var sinfo = ResolveTopLevelInfo(n);
                        if (sinfo == null) continue;
                        if (sinfo.Value.DefName != null)
                        {
                            defNames.Add(sinfo.Value.DefName);
                            matchedDefs.Add(new DefTypeNameKey(sinfo.Value.Type, sinfo.Value.DefName));
                        }
                        if (sinfo.Value.Name != null) templateNames.Add(sinfo.Value.Name);
                        types.Add(sinfo.Value.Type);
                    }
                }
            }
        }
        catch (XPathException)
        {
            // 谓词/子路径无效 → 回退引擎（引擎对完整 xpath 编译失败时按 invalid 处理）。
            return null;
        }

        return new XpathMatchResult
        {
            IsValid = true,
            MatchedNodeCount = count,
            DefNames = defNames,
            MatchedDefs = matchedDefs,
            TemplateNames = templateNames,
            Types = types,
            HasDefNamePredicate = hasPredicate
        };
    }

    /// <summary>快速路径（[@Name="X"] 模板名谓词；Name 仅属性形式，无属性/子元素之分）。</summary>
    private XpathMatchResult? TryFastNamePath(string xpath, bool hasPredicate)
        => TryFastPath(xpath, hasPredicate, FastNamePathRegex,
            (type, value, _) => _nameNodes.TryGetValue((type, value), out var l) ? l : null);

    /// <summary>
    /// 类型根快速路径：Defs/&lt;Type&gt;（无谓词）或 Defs/&lt;Type&gt;[.]/[true()]（恒真谓词），
    /// 谓词后可选子路径。恒真谓词/无谓词 = 该类型全部节点 → 类型级命中，免全文档扫描；
    /// 子路径在类型节点上逐一求值（等价引擎对 Defs/&lt;Type&gt; 根定位后取子路径）。
    /// 谓词非恒真、通配类型、// 子路径 → 回退引擎。
    /// </summary>
    private XpathMatchResult? TryFastTypeRootPath(string xpath, bool hasPredicate)
    {
        var m = TypeRootRegex.Match(xpath);
        if (!m.Success) return null;
        var type = m.Groups["type"].Value;
        if (type.Length == 0 || type == "*") return null;

        var pred = m.Groups["pred"].Value.Trim();
        // 仅恒真谓词（[.]/[true()]）或缺失谓词可走类型级；其余（含 defName/条件谓词）交 DefName 快速路径或引擎。
        if (pred.Length > 0 && !string.Equals(pred, ".", StringComparison.Ordinal)
            && !string.Equals(pred, "true()", StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = m.Groups["rest"].Value.TrimStart();
        // 子路径类型根（Defs/<Type>/<sub>）逐节点求值对大型类型反而比引擎慢（数千次独立导航），
        // 且 [.]/无谓词等价于引擎的 Defs/<Type> 根定位 → 统一回退引擎。
        if (rest.Length > 0) return null;

        if (!_nodesByType.TryGetValue(type, out var nodes) || nodes.Count == 0)
            return NewEmptyMatch(hasPredicate);

        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance);
        var templateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (var node in nodes)
        {
            // 无子路径：节点即顶层 Def/模板（恒真谓词全部命中）。
            count++;
            if (_nodeInfo.TryGetValue(node, out var info))
            {
                if (info.DefName != null)
                {
                    defNames.Add(info.DefName);
                    matchedDefs.Add(new DefTypeNameKey(info.Type, info.DefName));
                }
                if (info.Name != null) templateNames.Add(info.Name);
                types.Add(info.Type);
            }
        }

        return new XpathMatchResult
        {
            IsValid = true,
            MatchedNodeCount = count,
            DefNames = defNames,
            MatchedDefs = matchedDefs,
            TemplateNames = templateNames,
            Types = types,
            HasDefNamePredicate = hasPredicate
        };
    }

    private XpathMatchResult? TryFastPath(
        string xpath, bool hasPredicate, Regex anchor,
        Func<string, string, bool, List<XmlElement>?> lookup)
    {
        var m = anchor.Match(xpath);
        if (!m.Success) return null;
        var type = m.Groups["type"].Value;
        var value = m.Groups["value"].Value;
        var isAttrForm = m.Groups["at"].Length > 0;
        var nodes = lookup(type, value, isAttrForm);

        // 标识符在文档中不存在（常见于依赖缺失的补丁）→ 合法零命中，直接返回。
        if (nodes == null || nodes.Count == 0)
            return NewEmptyMatch(hasPredicate);

        var rest = xpath[m.Length..].TrimStart();
        string? suffix = null;
        if (rest.Length > 0)
        {
            // 仅支持 "..."（子路径）；"//..." 是绝对路径语义（相对节点求值会不一致）→ 回退引擎。
            // 谓词后允许空白（补丁多行格式 "…"]\n/root/…"）。
            if (rest[0] != '/' || rest.Length == 1 || rest[1] == '/') return null;
            suffix = rest[1..];
        }

        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedDefs = new HashSet<DefTypeNameKey>(DefTypeNameKeyComparer.Instance);
        var templateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        try
        {
            foreach (var node in nodes)
            {
                if (suffix == null)
                {
                    // 谓词本身命中：节点即顶层 Def/模板。
                    count++;
                    if (_nodeInfo.TryGetValue(node, out var info))
                    {
                        if (info.DefName != null)
                        {
                            defNames.Add(info.DefName);
                            matchedDefs.Add(new DefTypeNameKey(info.Type, info.DefName));
                        }
                        if (info.Name != null) templateNames.Add(info.Name);
                        types.Add(info.Type);
                    }
                }
                else
                {
                    // 在目标节点上下文求值子路径；命中节点向上解析到顶层 Def（与引擎一致）。
                    var nav = node.CreateNavigator();
                    if (nav == null) continue;
                    var it = nav.Select(suffix);
                    while (it.MoveNext())
                    {
                        count++;
                        if (it.Current?.UnderlyingObject is not XmlNode n) continue;
                        var info = ResolveTopLevelInfo(n);
                        if (info == null) continue;
                        if (info.Value.DefName != null)
                        {
                            defNames.Add(info.Value.DefName);
                            matchedDefs.Add(new DefTypeNameKey(info.Value.Type, info.Value.DefName));
                        }
                        if (info.Value.Name != null) templateNames.Add(info.Value.Name);
                        types.Add(info.Value.Type);
                    }
                }
            }
        }
        catch (XPathException)
        {
            // 子路径无效 → 回退引擎（引擎对完整 xpath 编译失败时按 invalid 处理）。
            return null;
        }

        return new XpathMatchResult
        {
            IsValid = true,
            MatchedNodeCount = count,
            DefNames = defNames,
            MatchedDefs = matchedDefs,
            TemplateNames = templateNames,
            Types = types,
            HasDefNamePredicate = hasPredicate
        };
    }

    /// <summary>从匹配节点向上找到 &lt;Defs&gt; 直接子节点（或根自身），查身份表。</summary>
    private (string? DefName, string? Name, string Type)? ResolveTopLevelInfo(XmlNode node)
    {
        var cur = node;
        // 停在父节点为 <Defs>（其父为 XmlDocument）或父为文档的节点。
        while (cur.ParentNode is { NodeType: not XmlNodeType.Document } parent
               && parent.ParentNode is { NodeType: not XmlNodeType.Document })
        {
            cur = parent;
        }
        return _nodeInfo.TryGetValue(cur, out var info) ? info : null;
    }

    /// <summary>递归收集操作元素下全部 &lt;xPath&gt; 值（含 Sequence/Conditional 嵌套）。</summary>
    public static List<string> CollectXPaths(XElement operationElement)
    {
        var xpaths = new List<string>();
        foreach (var xPathElement in operationElement.Descendants()
                     .Where(e => string.Equals(e.Name.LocalName, "xPath", StringComparison.OrdinalIgnoreCase)))
        {
            xpaths.Add(xPathElement.Value.Trim());
        }
        return xpaths;
    }

    /// <summary>从 Operation 的 Class 属性提取操作类名（去掉命名空间前缀，如 "Verse.PatchOperationAdd" → "PatchOperationAdd"）。</summary>
    public static string ExtractOperationClass(XElement operationElement)
    {
        var className = operationElement.Attribute("Class")?.Value ?? string.Empty;
        var lastDot = className.LastIndexOf('.');
        return lastDot >= 0 ? className[(lastDot + 1)..] : className;
    }
}
