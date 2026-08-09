using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefDataTool
{
    [McpServerTool(Name = "get_def_data"), Description("按 defName 查询 Def 数据：返回该 Def 继承合并后的完整 XML，及 parentName、parentChain（最根祖先在前）、inheritanceDepth、label、isAbstract、来源 mod；补丁统计：patchCount=defName 精确命中的补丁操作数，typeLevelPatchCount=类型级命中数；同一 defName 有多个来源时，另返回 definingSources；injectTranslation=true 时 xml 为注入翻译后的结果：语言按 language 指定（默认激活语言，缺翻译回退默认语言 English），响应附 translationLanguage 指明实际所用语言。查询模板请用 get_def_template。")]
    public static CallToolResult GetDefData(
        [Description("要查询的 Def 的 defName（必填）。")] string? defName = null,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）：与命中的 Def 类型不匹配时视为未找到。")] string? type = null,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否返回注入翻译后的 XML（按 DefInjected 标量字段覆盖，缺失元素补齐）。默认 false：返回未注入的继承合并 XML。")] bool injectTranslation = false,
        [Description("注入所用语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言。")] string? language = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            if (string.IsNullOrWhiteSpace(defName))
                throw new ArgumentException("参数 defName 不能为空：查询完整 Def 请传入 defName；查询模板请使用 get_def_template。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var typeFilter = string.IsNullOrWhiteSpace(type) ? null : type.Trim();

            // 类型感知解析：跨类型同名 defName 必须经 type 精确指定；未指定且歧义时抛 def_ambiguous。
            var def = catalog.GetDefByDefName(defName.Trim(), version, includeInactive, typeFilter);

            var db = catalog.GetDatabase(version, includeInactive);
            var patches = catalog.GetPatchesForDef(def.DefName, limit: 1, version, includeInactive: includeInactive, type: def.Type);

            var allSources = db.DefsByDefName.TryGetValue(def.DefName, out var sources)
                ? sources
                : new List<DefRecord>();

            string? xml;
            string? translationLanguage = null;
            if (injectTranslation)
            {
                (xml, translationLanguage) = catalog.InjectTranslations(def, version, language, includeInactive);
            }
            else
            {
                xml = catalog.GetResolvedXml(def)?.ToString();
            }

            return new
            {
                defName = def.DefName,
                type = def.Type,
                label = def.Label,
                isAbstract = def.IsAbstract,
                parentName = def.ParentName,
                parentChain = def.ParentChain,
                inheritanceDepth = def.InheritanceDepth,
                mod = $"{def.Pack.PackageId} ({def.Pack.Kind})",
                filePath = def.FilePath,
                patchCount = patches.DefNameLevelCount,
                typeLevelPatchCount = patches.TypeLevelCount,
                definingSources = allSources.Count > 1
                    ? allSources.Select(s => new
                    {
                        mod = $"{s.Pack.PackageId} ({s.Pack.Kind})",
                        filePath = s.FilePath,
                        loadOrder = s.Pack.LoadOrder
                    })
                    : null,
                translationLanguage = translationLanguage,
                xml = xml
            };
        });
    }
}
