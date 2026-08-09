using System.Collections.Concurrent;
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

    private readonly XmlDocument _document = new();
    private readonly Dictionary<XmlNode, (string? DefName, string? Name, string Type)> _nodeInfo =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, HashSet<string>> _defNamesByType = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, XPathExpression> _compiled = new();
    private readonly ConcurrentDictionary<string, XpathMatchResult> _matchCache = new(StringComparer.Ordinal);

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

        // 快速路径：Defs/<Type>[defName="X"]（含谓词后子路径）→ 哈希定位，免全文档 XPath 扫描。
        // 覆盖真实补丁 ~85%+ 的 xpath；其余回退 XPath 引擎（TryFast* 返回 null 时）。
        var fast = TryFastDefNamePath(xpath, hasPredicate) ?? TryFastNamePath(xpath, hasPredicate);
        if (fast != null) return fast;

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
            return NewInvalid(hasPredicate);
        }

        int count = 0;
        try
        {
            var navigator = _document.CreateNavigator();
            if (navigator == null) return NewInvalid(hasPredicate);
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
            return NewInvalid(hasPredicate);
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
        // 多 defName / or / not 谓词（如 [defName="A" or defName="B"]）无法用单标识符定位 → 回退引擎。
        if (pred.IndexOf(" or ", StringComparison.OrdinalIgnoreCase) >= 0
            || pred.IndexOf(" not ", StringComparison.OrdinalIgnoreCase) >= 0
            || DefNamePredicateRegex.Matches(pred).Count > 1)
            return null;
        var value = dm.Groups["value"].Value;
        // 病态谓词（位置/兄弟轴/绝对路径在 self::* 上下文语义不同）→ 回退引擎。
        if (pred.Contains("position(", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("last()", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("preceding", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("following", StringComparison.OrdinalIgnoreCase)
            || pred.Contains("//", StringComparison.Ordinal))
            return null;

        var isAttrForm = dm.Index > 0 && pred[dm.Index - 1] == '@';
        var nodes = (isAttrForm ? _attrDefNameNodes : _elemDefNameNodes).TryGetValue((type, value), out var l) ? l : null;
        // 标识符在文档中不存在（常见于依赖缺失的补丁）→ 合法零命中，直接返回。
        if (nodes == null || nodes.Count == 0)
            return NewEmptyMatch(hasPredicate);

        var rest = xpath[m.Length..];
        string? suffix = null;
        if (rest.Length > 0)
        {
            // 仅支持 "..."（子路径）；"//..." 是绝对路径语义（相对节点求值会不一致）→ 回退引擎。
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

        var rest = xpath[m.Length..];
        string? suffix = null;
        if (rest.Length > 0)
        {
            // 仅支持 "..."（子路径）；"//..." 是绝对路径语义（相对节点求值会不一致）→ 回退引擎。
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
