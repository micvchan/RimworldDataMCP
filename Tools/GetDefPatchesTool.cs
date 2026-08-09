using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefPatchesTool
{
    [McpServerTool(Name = "get_def_patches"), Description("按 defName 返回可能影响该 Def 的 XML 补丁（不执行补丁，仅由补丁 xPath 判断相关性）：defName 级（xPath 含 defName=\"...\" 谓词，优先级最高）在前，类型级（xPath 指向该 Def 类型且无 defName 谓词，如 Defs/ThingDef）在后。每个补丁条目包含操作类名、全部 xPath、matchLevel（defName/type）、来源 mod、文件与完整操作 XML。limit 默认 5（1–50 可调）。")]
    public static CallToolResult GetDefPatches(
        [Description("要查询的 Def 的 defName（大小写不敏感）。")] string defName,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）：不同类型 Def 可重名，跨类型同名的 defName 需要它精确指定要查询的类型。")] string? type = null,
        [Description("返回的最大补丁数量（0=返回全部匹配，范围0–10000）。默认 5。")] int limit = 5,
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
            var clampedLimit = Math.Clamp(limit, 0, 10000);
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
                })
            };
        });
    }
}
