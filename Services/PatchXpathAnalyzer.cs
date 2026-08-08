using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>补丁 xpath 分析结果。</summary>
public sealed record PatchXpathResult
{
    /// <summary>该操作元素下全部 &lt;xPath&gt; 值（含 Sequence/Conditional 嵌套递归收集）。</summary>
    public required List<string> XPaths { get; init; }

    /// <summary>从 xpath defName 谓词提取的目标 defName 集合（忽略大小写）。</summary>
    public required HashSet<string> DefNames { get; init; }

    /// <summary>从 "Defs/&lt;类型&gt;" 提取的类型集合（如 ThingDef）。</summary>
    public required HashSet<string> Types { get; init; }

    /// <summary>任一 xpath 含 defName 谓词。</summary>
    public required bool HasDefNamePredicate { get; init; }

    /// <summary>仅根路径级（如 "/Defs"），不含任何类型与 defName。</summary>
    public required bool IsGeneric { get; init; }
}

/// <summary>
/// 补丁 xpath 分析器：仅通过解析补丁 &lt;xPath&gt; 判断补丁是否可能影响某 Def
/// （提取 defName 谓词与类型根路径，不执行补丁）。
/// </summary>
public static class PatchXpathAnalyzer
{
    /// <summary>匹配 defName 谓词：支持 defName="X"、defName='X'、@defName="X"、@defName='X'，等号两侧可有空白。</summary>
    private static readonly Regex DefNamePredicateRegex = new(
        @"@?defName\s*=\s*[""'](?<value>[^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>分析一个补丁操作元素（&lt;Operation Class="..."&gt;），递归收集全部 &lt;xPath&gt; 子元素值。</summary>
    public static PatchXpathResult Analyze(XElement operationElement)
    {
        var xpaths = new List<string>();
        var defNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasDefNamePredicate = false;

        foreach (var xPathElement in operationElement.Descendants()
                     .Where(e => string.Equals(e.Name.LocalName, "xPath", StringComparison.OrdinalIgnoreCase)))
        {
            var xpath = xPathElement.Value.Trim();
            xpaths.Add(xpath);

            foreach (Match match in DefNamePredicateRegex.Matches(xpath))
            {
                defNames.Add(match.Groups["value"].Value);
                hasDefNamePredicate = true;
            }

            var type = ExtractTypeFromXPath(xpath);
            if (type != null) types.Add(type);
        }

        var isGeneric = xpaths.Count > 0
                        && defNames.Count == 0
                        && types.Count == 0
                        && xpaths.All(IsRootOnlyPath);

        return new PatchXpathResult
        {
            XPaths = xpaths,
            DefNames = defNames,
            Types = types,
            HasDefNamePredicate = hasDefNamePredicate,
            IsGeneric = isGeneric
        };
    }

    /// <summary>从 Operation 的 Class 属性提取操作类名（去掉命名空间前缀，如 "Verse.PatchOperationAdd" → "PatchOperationAdd"）。</summary>
    public static string ExtractOperationClass(XElement operationElement)
    {
        var className = operationElement.Attribute("Class")?.Value ?? string.Empty;
        var lastDot = className.LastIndexOf('.');
        return lastDot >= 0 ? className[(lastDot + 1)..] : className;
    }

    /// <summary>取 "Defs/" 之后的第一个路径段（按 '/' 分割），剥除 '[…]' 谓词部分与 '@' 属性形态。</summary>
    private static string? ExtractTypeFromXPath(string xpath)
    {
        var index = xpath.IndexOf("Defs/", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var segment = xpath[(index + 5)..].Split('/')[0];
        var bracket = segment.IndexOf('[');
        if (bracket >= 0) segment = segment[..bracket];
        segment = segment.Trim().TrimStart('@');
        return segment.Length > 0 ? segment : null;
    }

    /// <summary>xpath 规范化后是否为纯根路径（"/Defs" 或 "Defs"）。</summary>
    private static bool IsRootOnlyPath(string xpath)
    {
        var normalized = xpath.Trim().TrimEnd('/');
        return string.Equals(normalized, "/Defs", StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, "Defs", StringComparison.OrdinalIgnoreCase);
    }
}
