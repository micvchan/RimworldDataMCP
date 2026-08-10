using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RimworldDataServer.Services;

namespace RimworldDataServer;

[McpServerToolType]
public static class GetDefTemplateTool
{
    [McpServerTool(Name = "get_def_template"), Description("按模板 Name 或 Def 的 defName 查询继承前（未继承）的原始 XML（二选一，必须且只能传一个）。name 模式（传 name）：按模板 Name 返回全部同名模板的未继承原始 XML；defName 模式（传 defName）：按 defName 返回全部同名 Def 的继承前原始 XML（继承前数据不完整，与模板等价）。两种模式均可按 type（Def 类型）过滤，响应统一为 count + templates 数组（每项含 name/defName/type/isAbstract/来源 mod/file/filePath/xml）。")]
    public static CallToolResult GetDefTemplate(
        [Description("要查询的模板 Name（与 defName 二选一）。")] string? name = null,
        [Description("要查询的 Def 的 defName（与 name 二选一；返回继承前原始 XML）。")] string? defName = null,
        [Description("可选的 Def 类型过滤（如 \"ThingDef\"，忽略大小写）：与模板/Def 类型不匹配时视为未找到。")] string? type = null,
        [Description("目标游戏版本（\"major.minor\"，如 \"1.6\"、\"1.5\"）。省略或 \"current\" 时使用游戏当前版本。")] string? version = null,
        [Description("是否额外纳入未激活的 mod。默认 false：仅查询已激活内容。")] bool includeInactive = false)
    {
        return ResponseFormatter.TryExecute<object>(() =>
        {
            var hasName = !string.IsNullOrWhiteSpace(name);
            var hasDefName = !string.IsNullOrWhiteSpace(defName);
            if (hasName == hasDefName)
                throw new ArgumentException("参数 name 与 defName 必须二选一：要查询模板（按 Name）传入 name，要查询继承前 Def（按 defName）传入 defName，不能同时传入或都不传入。");

            var catalog = ServiceLocator.GetRequiredService<DefCatalogService>();
            var typeFilter = string.IsNullOrWhiteSpace(type) ? null : type.Trim();

            if (hasDefName)
            {
                var defs = catalog.GetDefsByDefName(defName!.Trim(), version, includeInactive);
                var filtered = typeFilter == null
                    ? defs
                    : defs.Where(d => string.Equals(d.Type, typeFilter, StringComparison.OrdinalIgnoreCase)).ToList();
                if (filtered.Count == 0)
                {
                    var baseMessage = $"未找到 Def: '{defName}'（存在但类型为 {filtered.FirstOrDefault()?.Type ?? defs[0].Type}，与指定类型 '{typeFilter}' 不匹配）。可先用 search_defs 搜索。";
                    var hints = new List<ToolErrorHint> { new("search_defs", new { query = defName.Trim() }, "按名称搜索 Def") };
                    if (!includeInactive)
                    {
                        baseMessage += "若目标 Def 来自未激活 mod，可尝试 includeInactive=true 重新查询。";
                        hints.Add(new ToolErrorHint("search_defs", new { query = defName.Trim(), includeInactive = true }, "尝试未激活：带 includeInactive=true 重新搜索"));
                    }
                    throw new ToolErrorException(
                        "def_not_found",
                        baseMessage,
                        hints: hints);
                }

                return new
                {
                    count = filtered.Count,
                    templates = filtered.Select(ToItem)
                };
            }

            var templates = catalog.GetTemplatesByName(name!.Trim(), version, includeInactive);
            var filteredTemplates = typeFilter == null
                ? templates
                : templates.Where(t => string.Equals(t.Type, typeFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (filteredTemplates.Count == 0)
            {
                throw new ToolErrorException(
                    "name_not_found",
                    $"未找到模板: '{name}'" + (typeFilter != null ? $"（类型为 {typeFilter}）" : string.Empty) + "。可先用 search_def_templates 搜索。",
                    hints: new[] { new ToolErrorHint("search_def_templates", new { query = name.Trim() }, "按名称搜索模板") });
            }

            return new
            {
                count = filteredTemplates.Count,
                templates = filteredTemplates.Select(t => new
                {
                    name = t.Name,
                    defName = t.DefName,
                    type = t.Type,
                    isAbstract = t.IsAbstract,
                    mod = $"{t.Pack.PackageId} ({t.Pack.Kind})",
                    filePath = t.FilePath,
                    xml = t.RawXml
                })
            };
        });
    }

    private static object ToItem(DefRecord d) => new
    {
        name = d.Name,
        defName = d.DefName,
        type = d.Type,
        isAbstract = d.IsAbstract,
        mod = $"{d.Pack.PackageId} ({d.Pack.Kind})",
        filePath = d.FilePath,
        xml = d.RawXml
    };
}
