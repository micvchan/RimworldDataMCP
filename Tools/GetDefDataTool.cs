using System.ComponentModel;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefDataTool
{
    [McpServerTool(Name = "get_def_data"), Description("按 defName 或模板 Name 查询 Def 数据（二选一）。defName 模式：返回该 Def 继承合并后的完整 XML（含父模板的标量覆盖与列表追加语义）及 parentName、parentChain（最根祖先在前）、inheritanceDepth、label、isAbstract、来源 mod（packageId/name/directoryName/source/path）、文件（file/filePath）、相关补丁数（patchCount 为 defName 精确命中的补丁操作数，typeLevelPatchCount 为类型级命中数），同一 defName 有多个来源时列出 definingSources；injectTranslation=true 时 xml 为注入翻译后的结果（按 language 指定语言，默认激活语言，缺翻译回退默认语言 English；响应附 translationLanguage）。name 模式：按模板 Name 返回全部同名模板（跨 mod 可重复）的未继承原始 XML 与来源信息，附 count。")]
    public static string GetDefData(
        [Description("要查询的 Def 的 defName（与 name 二选一）。")] string? defName = null,
        [Description("要查询的模板 Name（与 defName 二选一）。")] string? name = null,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）：与命中的 Def/模板类型不匹配时视为未找到。")] string? type = null,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否返回注入翻译后的 XML（按 DefInjected 标量字段覆盖，缺失元素补齐）。默认 false：返回未注入的继承合并 XML。仅 defName 模式生效。")] bool injectTranslation = false,
        [Description("注入所用语言（friendlyNameEnglish，如 \"ChineseSimplified\"）。省略或 \"active\" 时使用激活语言。")] string? language = null)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var hasDefName = !string.IsNullOrWhiteSpace(defName);
            var hasName = !string.IsNullOrWhiteSpace(name);
            if (hasDefName == hasName)
                throw new ArgumentException("参数 defName 与 name 必须二选一：要查询 Def（按 defName）传入 defName，要查询模板（按 Name）传入 name，不能同时传入或都不传入。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var typeFilter = string.IsNullOrWhiteSpace(type) ? null : type.Trim();

            if (hasDefName)
            {
                var def = catalog.GetDefByDefName(defName!.Trim(), version);
                if (typeFilter != null
                    && !string.Equals(def.Type, typeFilter, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolErrorException(
                        "def_not_found",
                        $"未找到 Def: '{defName}'（存在但类型为 {def.Type}，与指定类型 '{typeFilter}' 不匹配）。可先用 search_defs 搜索。",
                        hints: new[] { new ToolErrorHint("search_defs", new { query = defName.Trim() }, "按名称搜索 Def") });
                }

                var db = catalog.GetDatabase(version);
                var patches = catalog.GetPatchesForDef(def.DefName, limit: 1, includeTypeLevel: true, version);

                var allSources = db.DefsByDefName.TryGetValue(def.DefName, out var sources)
                    ? sources
                    : new List<DefRecord>();

                string? xml;
                string? translationLanguage = null;
                if (injectTranslation)
                {
                    (xml, translationLanguage) = catalog.InjectTranslations(def, version, language);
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
                    mod = new
                    {
                        packageId = def.Pack.PackageId,
                        name = def.Pack.Name,
                        directoryName = def.Pack.DirectoryName,
                        source = def.Pack.Kind,
                        path = def.Pack.RootPath
                    },
                    file = def.File,
                    filePath = def.FilePath,
                    patchCount = patches.DefNameLevelCount,
                    typeLevelPatchCount = patches.TypeLevelCount,
                    definingSources = allSources.Count > 1
                        ? allSources.Select(s => new
                        {
                            packageId = s.Pack.PackageId,
                            name = s.Pack.Name,
                            directoryName = s.Pack.DirectoryName,
                            source = s.Pack.Kind,
                            path = s.Pack.RootPath,
                            file = s.File,
                            filePath = s.FilePath,
                            loadOrder = s.Pack.LoadOrder
                        })
                        : null,
                    translationLanguage = translationLanguage,
                    xml = xml
                };
            }

            // name 模式：模板原始（未继承）XML。
            var templates = catalog.GetTemplatesByName(name!.Trim(), version);
            var filtered = typeFilter == null
                ? templates
                : templates.Where(t => string.Equals(t.Type, typeFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (filtered.Count == 0)
            {
                throw new ToolErrorException(
                    "name_not_found",
                    $"未找到模板: '{name}'" + (typeFilter != null ? $"（类型为 {typeFilter}）" : string.Empty) + "。可先用 search_defs 搜索。",
                    hints: new[] { new ToolErrorHint("search_defs", new { query = name.Trim() }, "按名称搜索 Def 与模板") });
            }

            return new
            {
                name = name.Trim(),
                count = filtered.Count,
                templates = filtered.Select(t => new
                {
                    name = t.Name,
                    type = t.Type,
                    isAbstract = t.IsAbstract,
                    mod = new
                    {
                        packageId = t.Pack.PackageId,
                        name = t.Pack.Name,
                        directoryName = t.Pack.DirectoryName,
                        source = t.Pack.Kind,
                        path = t.Pack.RootPath
                    },
                    file = t.File,
                    filePath = t.FilePath,
                    xml = t.RawXml
                })
            };
        });
    }
}
