using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefPatchesTool
{
    [McpServerTool(Name = "get_def_patches"), Description("按 defName 返回可能影响该 Def 的 XML 补丁（不执行补丁，仅由补丁 xPath 判断相关性）：defName 级（xPath 含 defName=\"...\" 谓词，优先级最高）在前，类型级（xPath 指向该 Def 类型且无 defName 谓词，如 Defs/ThingDef）仅在 includeTypeLevel=true 时返回。每个补丁条目包含操作类名、全部 xPath、matchLevel（defName/type）、来源 mod、文件与完整操作 XML。limit 默认 5（1–50 可调）。")]
    public static string GetDefPatches(
        [Description("要查询的 Def 的 defName（大小写不敏感）。")] string defName,
        [Description("返回的最大补丁数量（0=返回全部匹配，范围0–10000）。默认 5。")] int limit = 5,
        [Description("分页偏移：跳过前 offset 个匹配结果后再返回。默认 0。")] int offset = 0,
        [Description("是否额外返回类型级补丁（xPath 指向该 Def 类型、无 defName 谓词）。默认 false。")] bool includeTypeLevel = false,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(defName))
                throw new ArgumentException("参数 defName 不能为空。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var def = catalog.GetDefByDefName(defName.Trim(), version);
            var clampedLimit = Math.Clamp(limit, 0, 10000);
            var clampedOffset = Math.Max(0, offset);
            var result = catalog.GetPatchesForDef(def.DefName, clampedLimit, includeTypeLevel, version, clampedOffset);

            return new
            {
                defName = def.DefName,
                type = def.Type,
                total = result.Total,
                defNameLevelCount = result.DefNameLevelCount,
                typeLevelCount = result.TypeLevelCount,
                patches = result.Patches.Select(p => new
                {
                    operation = p.Operation,
                    xpaths = p.XPaths,
                    matchLevel = p.MatchedDefNames.Contains(def.DefName) ? "defName" : "type",
                    mod = new
                    {
                        packageId = p.Pack.PackageId,
                        name = p.Pack.Name,
                        directoryName = p.Pack.DirectoryName,
                        source = p.Pack.Kind,
                        path = p.Pack.RootPath
                    },
                    file = p.File,
                    filePath = p.FilePath,
                    xml = p.RawXml
                })
            };
        });
    }
}
