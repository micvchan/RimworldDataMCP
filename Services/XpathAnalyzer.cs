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

    private readonly XmlDocument _document = new();
    private readonly Dictionary<XmlNode, (string? DefName, string? Name, string Type)> _nodeInfo =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, HashSet<string>> _defNamesByType = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, XPathExpression> _compiled = new();
    private readonly ConcurrentDictionary<string, XpathMatchResult> _matchCache = new(StringComparer.Ordinal);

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

    /// <summary>登记文档子节点 → (defName/Name/Type) 身份映射 + 类型 defName 集合。</summary>
    private void RegisterNode(XmlElement el, XpathDefNode node)
    {
        _nodeInfo[el] = (node.DefName, node.Name, node.Type);
        if (node.DefName == null) return;
        if (!_defNamesByType.TryGetValue(node.Type, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _defNamesByType[node.Type] = set;
        }
        set.Add(node.DefName);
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
        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var templateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasPredicate = DefNamePredicateRegex.IsMatch(xpath);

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
                if (info.Value.DefName != null) defNames.Add(info.Value.DefName);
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
            TemplateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Types = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasDefNamePredicate = hasPredicate
        };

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
