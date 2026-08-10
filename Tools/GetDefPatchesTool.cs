using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefPatchesTool
{
    [McpServerTool(Name = "get_def_patches"), Description("按 defName 返回会影响该 Def 的 XML 补丁：defName 级（xPath 命中该 Def，优先级最高）在前，类型级（xPath 命中其祖先模板/类型且实际作用到该 Def）在后；已滤掉仅命中其他模板/内容的无关补丁。每个补丁条目包含操作类名、全部 xPath、matchLevel（defName/type）、来源 mod、文件与完整操作 XML。limit 默认 5（1–50 可调）。")]
    public static CallToolResult GetDefPatches(
        [Description("要查询的 Def 的 defName（大小写不敏感）。")] string defName,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）：不同类型 Def 可重名，跨类型同名的 defName 需要它精确指定要查询的类型。")] string? type = null,
        [Description("返回的最大补丁数量（范围1–50）。默认 5。")] int limit = 5,
        [Description("分页偏移：跳过前 offset 个匹配结果后再返回。默认 0。")] int offset = 0,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(defName))
                throw new ArgumentException("参数 defName 不能为空。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var typeFilter = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
            var def = catalog.GetDefByDefName(defName.Trim(), version, includeInactive, typeFilter);
            var clampedLimit = Math.Clamp(limit, 1, 50);
            var clampedOffset = Math.Max(0, offset);
            var result = catalog.GetPatchesForDef(def.DefName, clampedLimit, version, clampedOffset, includeInactive, def.Type);

            return new
            {
                defName = def.DefName,
                type = def.Type,
                total = result.Total,
                defNameLevelCount = result.DefNameLevelCount,
                typeLevelCount = result.TypeLevelCount,
                remaining = Math.Max(0, result.Total - clampedOffset - result.Patches.Count),
                patches = result.Patches.Select(p => new
                {
                    operation = p.Operation,
                    xpaths = p.XPaths,
                    matchLevel = p.MatchedDefNames.Contains(def.DefName) ? "defName" : "type",
                    mod = $"{p.Pack.PackageId} ({p.Pack.Kind})",
                    filePath = p.FilePath,
                    xml = p.RawXml
                }),
                // xPath 传递 C# 代码的补丁（含 {…} 占位符，如 {DEF}/tools/...，游戏运行时由代码替换）：
                // 静态无法解析其作用 Def，不会出现在上方 patches 中，仅提示存在。
                cSharpResolvedPatchCount = result.CodeResolvedPatchCount,
                cSharpResolvedPatches = result.CodeResolvedSamples?.Select(p => new
                {
                    operation = p.Operation,
                    xpaths = p.XPaths,
                    mod = $"{p.Pack.PackageId} ({p.Pack.Kind})",
                    filePath = p.FilePath
                }),
                note = result.CodeResolvedPatchCount > 0
                    ? $"库中存在 {result.CodeResolvedPatchCount} 个 xPath 传递 C# 代码的补丁（含 {{…}} 占位符，由游戏运行时解析），工具无法搜索到它们对 Def 的影响，故未计入上方 patches。如需排查可查看 cSharpResolvedPatches 样例或直接检索对应 mod 的补丁文件。"
                    : null
            };
        });
    }
}
