using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>一条已注册的继承节点（惰性解析 XML）。</summary>
public sealed class RegisteredInheritanceNode
{
    private readonly object _sync = new();
    private readonly XElement? _providedNode;
    private XElement? _node;
    private bool _parsed;

    /// <summary>Name 属性值。</summary>
    public required string Name { get; init; }

    /// <summary>ParentName 属性值（可为 null）。</summary>
    public string? ParentName { get; init; }

    /// <summary>所属内容包的统一加载顺序。</summary>
    public required int LoadOrder { get; init; }

    /// <summary>内容包标识（同包内 Name 重复保留先注册者；可为 null 表示不做包级去重）。</summary>
    public string? PackKey { get; init; }

    /// <summary>来源文件标识（供增量更新按文件注销）。</summary>
    public required string SourceKey { get; init; }

    /// <summary>节点原始 XML 字符串。</summary>
    public required string RawXml { get; init; }

    internal RegisteredInheritanceNode(XElement? providedNode)
    {
        _providedNode = providedNode;
    }

    /// <summary>
    /// 惰性解析 + 记忆化的 XElement：首次访问时若注册时提供了已解析节点则深拷贝之，否则解析 RawXml；
    /// 解析失败（损坏/空 XML）返回 null 且不抛异常。
    /// </summary>
    public XElement? Node
    {
        get
        {
            if (_parsed) return _node;
            lock (_sync)
            {
                if (_parsed) return _node;
                try
                {
                    _node = _providedNode != null ? new XElement(_providedNode) : XElement.Parse(RawXml, LoadOptions.None);
                }
                catch (XmlException)
                {
                    _node = null;
                }
                _parsed = true;
                return _node;
            }
        }
    }
}

/// <summary>
/// 继承节点解析器：精确移植游戏 Verse.XmlInheritance 的继承算法（全局注册、按 loadOrder 选父、
/// RecursiveNodeCopyOverwriteElements 合并语义）。构建期注册/注销，查询期按需惰性解析与合并。
/// </summary>
public sealed class XmlInheritanceResolver
{
    /// <summary>对应游戏 [XmlInheritanceAllowDuplicateNodes] 的 1.6 固定字段集合（忽略大小写）。</summary>
    private static readonly HashSet<string> AllowDuplicateNodeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "descriptionHyperlinks",
        "forcedTraits",
        "disallowedTraitsWithDegree",
        "agreeableTraits",
        "disagreeableTraits",
        "nullifyingTraitDegrees"
    };

    private readonly Dictionary<string, List<RegisteredInheritanceNode>> _nodesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<RegisteredInheritanceNode>> _nodesBySource = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 注册一个继承节点（带 Name 或 ParentName 的节点）。node 可为 null（缓存加载场景仅给 RawXml）。
    /// MayRequire 判定由调用方完成（不满足则不调用本方法）；调用方保证 Name/ParentName 至少其一非空。
    /// 同 packKey 内 Name 重复时保留先注册者（跳过后续注册）；packKey 为 null 不做包级去重。
    /// </summary>
    public void Register(string name, string? parentName, int loadOrder, string? packKey, string sourceKey, XElement? node, string rawXml)
    {
        var hasName = !string.IsNullOrEmpty(name);
        if (hasName && packKey != null && _nodesByName.TryGetValue(name, out var existing))
        {
            if (existing.Any(n => string.Equals(n.PackKey, packKey, StringComparison.OrdinalIgnoreCase)))
                return; // 同包内 Name 重复：保留先注册者，跳过本次注册
        }

        var registered = new RegisteredInheritanceNode(node)
        {
            Name = name,
            ParentName = parentName,
            LoadOrder = loadOrder,
            PackKey = packKey,
            SourceKey = sourceKey,
            RawXml = rawXml
        };

        if (!_nodesBySource.TryGetValue(sourceKey, out var bySource))
        {
            bySource = new List<RegisteredInheritanceNode>();
            _nodesBySource[sourceKey] = bySource;
        }
        bySource.Add(registered);

        if (hasName)
        {
            if (!_nodesByName.TryGetValue(name, out var list))
            {
                list = new List<RegisteredInheritanceNode>();
                _nodesByName[name] = list;
            }
            list.Add(registered);
        }
    }

    /// <summary>按来源文件注销全部注册（增量更新用）。</summary>
    public void UnregisterSource(string sourceKey)
    {
        if (!_nodesBySource.TryGetValue(sourceKey, out var nodes)) return;
        foreach (var node in nodes)
        {
            if (string.IsNullOrEmpty(node.Name)) continue;
            if (_nodesByName.TryGetValue(node.Name, out var list))
            {
                list.Remove(node);
                if (list.Count == 0) _nodesByName.Remove(node.Name);
            }
        }
        _nodesBySource.Remove(sourceKey);
    }

    /// <summary>清除全部注册（重建时用）。</summary>
    public void Clear()
    {
        _nodesByName.Clear();
        _nodesBySource.Clear();
    }

    /// <summary>获取指定 Name 的全部已注册节点（按注册顺序）。</summary>
    public IReadOnlyList<RegisteredInheritanceNode> GetNodesByName(string name)
        => _nodesByName.TryGetValue(name, out var list) ? list.ToList() : Array.Empty<RegisteredInheritanceNode>();

    /// <summary>是否已注册任意同名节点。</summary>
    public bool AnyNamed(string name) => _nodesByName.ContainsKey(name);

    /// <summary>
    /// 获取父节点选择结果（游戏 GetBestParentFor）：在所有同名注册节点中，
    /// loadOrder &lt;= childLoadOrder 且 loadOrder 最大者；loadOrder 相同取先注册者；无候选返回 null。
    /// 注意：只返回 RegisteredInheritanceNode（不解析 XML），供调用方做父链/深度等轻量计算。
    /// </summary>
    public RegisteredInheritanceNode? GetBestParentFor(string parentName, int childLoadOrder)
    {
        if (!_nodesByName.TryGetValue(parentName, out var candidates)) return null;
        RegisteredInheritanceNode? best = null;
        foreach (var candidate in candidates)
        {
            if (candidate.LoadOrder <= childLoadOrder && (best == null || candidate.LoadOrder > best.LoadOrder))
                best = candidate;
        }
        return best;
    }

    /// <summary>
    /// 解析合并后的完整 XML（游戏 ResolveXmlNodeFor）：深拷贝 node，取 ParentName 指向的父节点
    /// （GetBestParentFor），递归合并（RecursiveNodeCopyOverwriteElements），返回合并结果。
    /// 环检测：父链上出现环（同一节点重复）时停止向上并跳过错误，返回已合并的部分结果。
    /// 合并是「原地修改父副本」：本方法不修改任何注册节点的原始 XML。
    /// </summary>
    public XElement? Resolve(XElement node, int loadOrder, string? packKey)
    {
        var copy = new XElement(node);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ResolveCore(copy, loadOrder, visited);
    }

    private XElement ResolveCore(XElement node, int loadOrder, HashSet<string> visited)
    {
        var parentName = node.Attribute("ParentName")?.Value;
        if (string.IsNullOrEmpty(parentName)) return node;

        // 环检测：以节点名称（Name 属性值，缺省回退元素名）追踪父链，重复出现即视为环。
        var visitedKey = node.Attribute("Name")?.Value ?? node.Name.LocalName;
        if (!visited.Add(visitedKey)) return node; // 环：停止向上，返回已合并的部分结果

        var parent = GetBestParentFor(parentName, loadOrder);
        if (parent?.Node == null) return node;

        // 父节点先递归解析得到自身合并结果（深拷贝，不改动注册节点），再将其作为「父」参与合并。
        var parentResolved = ResolveCore(new XElement(parent.Node), parent.LoadOrder, visited);
        MergeChildIntoParent(parentResolved, node);
        return parentResolved;
    }

    /// <summary>
    /// 移植游戏 RecursiveNodeCopyOverwriteElements：把 child（子侧元素）的内容原地合并进 parent（父侧副本）。
    /// </summary>
    private static void MergeChildIntoParent(XElement parent, XElement child)
    {
        var inheritAttribute = child.Attribute("Inherit");
        if (inheritAttribute != null && string.Equals(inheritAttribute.Value.Trim(), "False", StringComparison.OrdinalIgnoreCase))
        {
            // Inherit="False"：清空 parent 全部子节点，复制 child 全部子节点追加，复制 child 属性（除 Inherit 本身）。
            parent.RemoveNodes();
            foreach (var childNode in child.Nodes())
            {
                if (childNode is XElement childElement)
                    parent.Add(new XElement(childElement));
                else if (childNode is XText childText && !string.IsNullOrWhiteSpace(childText.Value))
                    parent.Add(new XText(childText.Value));
                // 注释与纯空白文本不复制（与游戏 XmlReaderSettings.IgnoreComments/IgnoreWhitespace 一致）。
            }
            foreach (var attribute in child.Attributes())
            {
                if (string.Equals(attribute.Name.LocalName, "Inherit", StringComparison.OrdinalIgnoreCase)) continue;
                parent.SetAttributeValue(attribute.Name, attribute.Value);
            }
            return;
        }

        // 其余情况：清空 parent 属性并复制 child 全部属性（含 Inherit 原值，与游戏一致）。
        parent.RemoveAttributes();
        foreach (var attribute in child.Attributes())
            parent.SetAttributeValue(attribute.Name, attribute.Value);

        // 直接文本（仅统计非纯空白文本；游戏加载时已忽略纯空白）：清空 parent 内容并写入该文本（标量覆盖）。
        var lastText = child.Nodes().OfType<XText>().LastOrDefault(t => !string.IsNullOrWhiteSpace(t.Value));
        var hasElementChildren = child.Elements().Any();
        if (lastText != null)
        {
            parent.RemoveNodes();
            parent.Add(new XText(lastText.Value));
            return;
        }

        // 空元素（无元素子节点且无直接文本）：parent 含元素子节点则不变，否则清空 parent 内容。
        if (!hasElementChildren)
        {
            if (parent.Elements().Any()) return;
            parent.RemoveNodes();
            return;
        }

        // child 含元素子节点：逐个合并。
        foreach (var childElement in child.Elements())
        {
            var elementName = childElement.Name.LocalName;
            // 列表元素：<li>，或父容器名 ∈ [XmlInheritanceAllowDuplicateNodes] 字段集合 → 直接追加（不合并）。
            if (string.Equals(elementName, "li", StringComparison.OrdinalIgnoreCase)
                || AllowDuplicateNodeNames.Contains(child.Name.LocalName))
            {
                parent.Add(new XElement(childElement));
                continue;
            }

            var existing = parent.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, elementName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                MergeChildIntoParent(existing, childElement);
                continue;
            }
            parent.Add(new XElement(childElement));
        }
    }
}
