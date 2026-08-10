using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// Def 查询 API 分部：按 defName/模板/补丁查询、XPath 检索、搜索与按类型列出。
/// </summary>
public sealed partial class DefCatalogService
{
    /// <summary>按 defName（忽略大小写）取有效 Def；未找到抛 def_not_found。
    /// 不同类型 Def 可重名（defName 仅在同一类型内唯一），type 非空时按 (type, defName) 精确解析；
    /// type 为空且同名 Def 横跨多个类型时抛 def_ambiguous 提示指定 type。</summary>
    public DefRecord GetDefByDefName(string defName, string? version = null, bool includeInactive = false, string? type = null)
    {
        if (string.IsNullOrWhiteSpace(defName))
            throw new ArgumentException("defName 不能为空。", nameof(defName));

        var db = GetDatabase(version, includeInactive);
        var trimmed = defName.Trim();

        if (!string.IsNullOrWhiteSpace(type))
        {
            var key = new DefTypeNameKey(type.Trim(), trimmed);
            if (db.EffectiveDefs.TryGetValue(key, out var def)) return def;
            var otherTypes = db.EffectiveDefs
                .Where(kv => string.Equals(kv.Key.DefName, trimmed, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Value.Type)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (otherTypes.Count > 0)
            {
                throw new ToolErrorException(
                    "def_not_found",
                    DefNotFoundMessage($"未找到 Def: '{trimmed}'（存在但类型为 {string.Join("、", otherTypes)}，与指定类型 '{type.Trim()}' 不匹配）。可先用 search_defs 搜索。", includeInactive),
                    hints: DefNotFoundHints(trimmed, includeInactive));
            }
            throw new ToolErrorException(
                "def_not_found",
                DefNotFoundMessage($"未找到 Def: '{trimmed}'（类型 '{type.Trim()}'）。可先用 search_defs 搜索。", includeInactive),
                hints: DefNotFoundHints(trimmed, includeInactive));
        }

        var matches = db.EffectiveDefs
            .Where(kv => string.Equals(kv.Key.DefName, trimmed, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value)
            .ToList();
        if (matches.Count == 0)
        {
            throw new ToolErrorException(
                "def_not_found",
                DefNotFoundMessage($"未找到 Def: '{trimmed}'。可先用 search_defs 搜索。", includeInactive),
                hints: DefNotFoundHints(trimmed, includeInactive));
        }
        if (matches.Count == 1) return matches[0];

        var types = matches.Select(d => d.Type).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase);
        throw new ToolErrorException(
            "def_ambiguous",
            $"defName '{trimmed}' 在多个 Def 类型中均存在（{string.Join("、", types)}）：RimWorld 中不同类型 Def 可重名，请传入 type 参数精确指定要查询的类型。",
            hints: new[] { new ToolErrorHint("search_defs", new { query = trimmed }, "按名称搜索以确认各类型的 Def") });
    }

    /// <summary>按模板 Name（忽略大小写）返回全部同名模板；未找到抛 name_not_found。</summary>
    public IReadOnlyList<TemplateRecord> GetTemplatesByName(string name, string? version = null, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("name 不能为空。", nameof(name));

        var db = GetDatabase(version, includeInactive);
        if (db.TemplatesByName.TryGetValue(name, out var list)) return list;

        throw new ToolErrorException(
            "name_not_found",
            $"未找到模板: '{name}'。可先用 search_defs 搜索。",
            hints: new[] { new ToolErrorHint("search_def_templates", new { query = name }, "按名称搜索模板") });
    }

    /// <summary>按 defName（忽略大小写）返回全部同名 Def 的原始（继承前）记录（含全来源）；未找到抛 def_not_found。</summary>
    public IReadOnlyList<DefRecord> GetDefsByDefName(string defName, string? version = null, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(defName))
            throw new ArgumentException("defName 不能为空。", nameof(defName));

        var db = GetDatabase(version, includeInactive);
        if (db.DefsByDefName.TryGetValue(defName, out var list)) return list;

        throw new ToolErrorException(
            "def_not_found",
            DefNotFoundMessage($"未找到 Def: '{defName}'。可先用 search_defs 搜索。", includeInactive),
            hints: DefNotFoundHints(defName, includeInactive));
    }

    /// <summary>xpath 是否含 C# 占位符（{DEF}/{root}/{0} 等，游戏运行时由代码替换后再求值）；
    /// 静态无法解析其作用 Def，工具须提示用户不可搜索到这类补丁。</summary>
    public static bool HasCodeResolvedXpath(string xpath) => xpath.IndexOf('{') >= 0;

    /// <summary>全库含 C# 占位符 xpath 的补丁（含数量与样例，供 get_def_patches 提示）。</summary>
    public static (int Count, List<PatchRecord> Samples) CollectCodeResolvedPatches(IEnumerable<PatchRecord> patches, int maxSamples = 2)
    {
        var samples = new List<PatchRecord>();
        int count = 0;
        foreach (var p in patches)
        {
            if (!p.XPaths.Any(HasCodeResolvedXpath)) continue;
            count++;
            if (samples.Count < maxSamples) samples.Add(p);
        }
        return (count, samples);
    }

    /// <summary>
    /// 按 defName 返回实际影响该 Def 的补丁：defName 级（xpath 命中该 Def）在前，
    /// type 级（xpath 命中其祖先模板/类型且实际作用到该 Def）在后。
    /// 类型级候选（构建期仅按类型关联）会在统一 Defs 文档上重求值，滤掉命中其他模板/内容的无关补丁。
    /// type 可选：跨类型同名的 defName 需要它精确解析目标 Def（决定 type 级补丁范围）。
    /// </summary>
    public PatchQueryResult GetPatchesForDef(string defName, int limit = 5, string? version = null, int offset = 0, bool includeInactive = false, string? type = null)
    {
        if (string.IsNullOrWhiteSpace(defName))
            throw new ArgumentException("defName 不能为空。", nameof(defName));

        var def = GetDefByDefName(defName, version, includeInactive, type);
        var db = GetDatabase(version, includeInactive);

        var defNameLevel = db.PatchesByDefName.TryGetValue(defName, out var dn)
            ? (IReadOnlyList<PatchRecord>)dn
            : Array.Empty<PatchRecord>();
        var typeLevel = Array.Empty<PatchRecord>();
        if (db.PatchesByType.TryGetValue(def.Type, out var tl))
        {
            // 类型级 = xpath 指向该类型且无 defName 谓词、且未在 defName 级出现的操作（spec：类型级为「无 defName 谓词」）。
            var inDefName = new HashSet<PatchRecord>(defNameLevel);
            var candidates = tl.Where(p => p.MatchedDefNames.Count == 0 && !inDefName.Contains(p)).ToArray();
            if (candidates.Length > 0)
                typeLevel = FilterActuallyAffectingPatches(def, candidates, GetOrCreateAnalyzer(db));
        }

        var (codeResolvedCount, codeResolvedSamples) = CollectCodeResolvedPatches(db.Patches);

        var total = defNameLevel.Count + typeLevel.Length;
        var clampedLimit = Math.Clamp(limit, 0, 50);
        var clampedOffset = Math.Max(0, offset);
        var all = defNameLevel.Concat(typeLevel);
        return new PatchQueryResult
        {
            Patches = clampedLimit == 0
                ? all.Skip(clampedOffset).ToList()
                : all.Skip(clampedOffset).Take(clampedLimit).ToList(),
            Total = total,
            DefNameLevelCount = defNameLevel.Count,
            TypeLevelCount = typeLevel.Length,
            CodeResolvedPatchCount = codeResolvedCount,
            CodeResolvedSamples = codeResolvedSamples
        };
    }

    /// <summary>
    /// 从类型级候选补丁中筛出实际影响目标 Def 的补丁：在统一 Defs 文档上重求值其全部 xpath，
    /// 任一 xpath 命中该 Def（DefNames 含之，即命中该 Def 自身或其下任意节点）或命中其祖先模板
    /// （TemplateNames ∩ ParentChain 非空，即补丁打在目标 Def 继承链上的模板上）即为实际影响。
    /// 与游戏语义一致：补丁在统一文档上 SelectNodes，模板节点命中会经继承链传导到其全部子 Def。
    /// </summary>
    private static PatchRecord[] FilterActuallyAffectingPatches(DefRecord def, IReadOnlyList<PatchRecord> candidates, XpathAnalyzer analyzer)
    {
        var parentChain = new HashSet<string>(def.ParentChain, StringComparer.OrdinalIgnoreCase);
        var matched = new List<PatchRecord>();
        foreach (var patch in candidates)
        {
            foreach (var xpath in patch.XPaths)
            {
                var r = analyzer.Match(xpath);
                if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                if (r.DefNames.Contains(def.DefName)) { matched.Add(patch); break; }
                if (r.Types.Contains(def.Type) && r.TemplateNames.Any(parentChain.Contains))
                {
                    matched.Add(patch);
                    break;
                }
            }
        }
        return matched.ToArray();
    }

    /// <summary>
    /// 直接用 XPath 1.0 在统一 Defs 文档（游戏式 SelectNodes）上检索 Def，可命中单个或多个 Def。
    /// mod 非空时对命中结果后置过滤来源内容包（与 SearchDefs 的 mod 语义一致）。
    /// 无效 xpath 抛 invalid_xpath；未命中任何 Def 时返回空结果（Total=0）。
    /// 命中中的纯模板节点不计入 Defs，仅通过 MatchedTemplateCount 提示（模板用 QueryTemplatesByXPath 查询）。
    /// </summary>
    public XpathQueryResult QueryDefsByXPath(string xpath, int limit = 20, string? version = null, string? mod = null, int offset = 0, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(xpath))
            throw new ArgumentException("xpath 不能为空。", nameof(xpath));

        var db = GetDatabase(version, includeInactive);
        var analyzer = GetOrCreateAnalyzer(db);
        var result = analyzer.Match(xpath.Trim());
        if (!result.IsValid)
        {
            throw new ToolErrorException(
                "invalid_xpath",
                $"XPath 无效: {xpath}。",
                hints: new[]
                {
                    new ToolErrorHint("search_defs", new { query = "Defs/ThingDef[defName=\"MeleeWeapon_Knife\"]", xpath = true }, "示例 xpath"),
                    new ToolErrorHint("search_defs", new { query = "Defs/ThingDef[statBases/MoveSpeed > 5]", xpath = true }, "条件 xpath 示例")
                });
        }

        ContentPack? modPack = null;
        if (!string.IsNullOrWhiteSpace(mod))
        {
            modPack = MatchContentPack(db.ContentPacks, mod);
            if (modPack == null)
            {
                throw new ToolErrorException(
                    "mod_not_found",
                    $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                    hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
            }
        }

        var defs = new List<DefRecord>();
        foreach (var (defType, defName) in result.MatchedDefs)
        {
            // 按 (类型, defName) 精确解析有效 Def：跨类型同名 Def 各归其类型，不再漂移。
            if (!db.EffectiveDefs.TryGetValue(new DefTypeNameKey(defType, defName), out var def)) continue;
            if (modPack != null && !IsSamePack(def.Pack, modPack)) continue;
            defs.Add(def);
        }
        defs.Sort((a, b) => string.Compare(a.DefName, b.DefName, StringComparison.OrdinalIgnoreCase));

        var clampedLimit = Math.Clamp(limit, 0, 50);
        var clampedOffset = Math.Max(0, offset);
        return new XpathQueryResult
        {
            Defs = clampedLimit == 0
                ? defs.Skip(clampedOffset).ToList()
                : defs.Skip(clampedOffset).Take(clampedLimit).ToList(),
            Total = defs.Count,
            MatchedTemplateCount = result.TemplateNames.Count
        };
    }

    /// <summary>
    /// 直接用 XPath 1.0 在统一 Defs 文档（游戏式 SelectNodes）上检索原始节点（模板或继承前 Def），
    /// 可命中单个或多个（含 @Name/defName 谓词与基于任意 XML 元素的谓词，如 Defs/ThingDef[@Name="BaseMeleeWeapon"]、
    /// Defs/ThingDef[defName="Knife"]）。命中按 defName/Name 解析到全部同标识符的原始记录（全来源）。
    /// mod 非空时对命中结果后置过滤来源。无效 xpath 抛 invalid_xpath；未命中任何节点时返回空结果（Total=0）。
    /// 命中中的有效 Def 同样进入 Nodes（继承前原始 XML），并通过 MatchedDefCount 提示其数量。
    /// </summary>
    public TemplateXpathQueryResult QueryTemplatesByXPath(string xpath, int limit = 20, string? version = null, string? mod = null, int offset = 0, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(xpath))
            throw new ArgumentException("xpath 不能为空。", nameof(xpath));

        var db = GetDatabase(version, includeInactive);
        var analyzer = GetOrCreateAnalyzer(db);
        var result = analyzer.Match(xpath.Trim());
        if (!result.IsValid)
        {
            throw new ToolErrorException(
                "invalid_xpath",
                $"XPath 无效: {xpath}。",
                hints: new[]
                {
                    new ToolErrorHint("search_def_templates", new { query = "Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]", xpath = true }, "示例 xpath"),
                    new ToolErrorHint("search_def_templates", new { query = "Defs/ThingDef[defName=\"Knife\"]", xpath = true }, "按 defName 的 xpath 示例")
                });
        }

        ContentPack? modPack = null;
        if (!string.IsNullOrWhiteSpace(mod))
        {
            modPack = MatchContentPack(db.ContentPacks, mod);
            if (modPack == null)
            {
                throw new ToolErrorException(
                    "mod_not_found",
                    $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                    hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
            }
        }

        var nodes = new List<RawDefNode>();
        // (类型, defName) 命中 → 该类型下全部同 defName 的原始 Def 记录（全来源）。
        foreach (var (defType, defName) in result.MatchedDefs)
        {
            if (!db.DefsByDefName.TryGetValue(defName, out var list)) continue;
            foreach (var def in list)
            {
                if (!string.Equals(def.Type, defType, StringComparison.OrdinalIgnoreCase)) continue;
                if (modPack != null && !IsSamePack(def.Pack, modPack)) continue;
                nodes.Add(ToRaw(def));
            }
        }
        // Name 命中 → 仅 Name-only 模板（兼作 Def 的节点已由 defName 分支覆盖，避免重复）。
        foreach (var name in result.TemplateNames)
        {
            if (!db.TemplatesByName.TryGetValue(name, out var list)) continue;
            foreach (var t in list)
            {
                if (t.DefName != null) continue;
                if (modPack != null && !IsSamePack(t.Pack, modPack)) continue;
                nodes.Add(ToRaw(t));
            }
        }

        nodes.Sort((a, b) =>
        {
            var byId = string.Compare(a.DefName ?? a.Name, b.DefName ?? b.Name, StringComparison.OrdinalIgnoreCase);
            if (byId != 0) return byId;
            return string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
        });

        var clampedLimit = Math.Clamp(limit, 0, 50);
        var clampedOffset = Math.Max(0, offset);
        return new TemplateXpathQueryResult
        {
            Nodes = clampedLimit == 0
                ? nodes.Skip(clampedOffset).ToList()
                : nodes.Skip(clampedOffset).Take(clampedLimit).ToList(),
            Total = nodes.Count,
            MatchedDefCount = result.DefNames.Count
        };
    }

    /// <summary>取数据库的游戏式 XPath 分析器（统一 Defs 文档），惰性构建并缓存到 db。</summary>
    private static XpathAnalyzer GetOrCreateAnalyzer(DefDatabase db)
    {
        if (db.XpathAnalyzer != null) return db.XpathAnalyzer;
        lock (db)
        {
            if (db.XpathAnalyzer == null)
            {
                db.XpathAnalyzer = new XpathAnalyzer(ToAnalyzerNodes(db.Defs, db.Templates));
            }
            return db.XpathAnalyzer;
        }
    }

    /// <summary>把 def/模板记录转成 XpathAnalyzer 的统一文档节点（模板仅取 Name-only，避免同节点既 def 又模板重复）。</summary>
    private static XpathDefNode[] ToAnalyzerNodes(IEnumerable<DefRecord> defs, IEnumerable<TemplateRecord> templates)
    {
        var nodes = new List<XpathDefNode>();
        foreach (var def in defs)
        {
            nodes.Add(new XpathDefNode
            {
                DefName = def.DefName,
                Name = def.Name,
                Type = def.Type,
                RawXml = def.RawXml,
                LoadOrder = def.Pack.LoadOrder,
                File = def.File,
                Seq = def.Seq
            });
        }
        foreach (var template in templates)
        {
            if (template.DefName != null) continue;
            nodes.Add(new XpathDefNode
            {
                DefName = null,
                Name = template.Name,
                Type = template.Type,
                RawXml = template.RawXml,
                LoadOrder = template.Pack.LoadOrder,
                File = template.File,
                Seq = template.Seq
            });
        }
        return nodes.ToArray();
    }

    /// <summary>
    /// 搜索有效 Def。统一内存线性扫描（初始化优先：SQLite/FTS 搜索加速已移除，搜索频率低）。
    /// label/description 匹配使用翻译文本（language 参数指定，默认激活语言；缺翻译回退默认语言 English 再回退原始值）。
    /// 匹配度：defName 精确 100 &gt; 前缀 80 &gt; 包含 60 &gt; label 精确 50 &gt; 前缀 40 &gt; 包含 30 &gt; description 精确 25 &gt; 前缀 20 &gt; 包含 15。
    /// </summary>
    public SearchResult SearchDefs(string query, bool useRegex = false, string? type = null, string? mod = null, int limit = 5, string? version = null, string? language = null, int offset = 0, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query 不能为空。", nameof(query));

        lock (_gate)
        {
            var db = GetDatabase(version, includeInactive);
            var lang = ResolveLanguage(version, language, includeInactive);
            // 惰性加载：目标语言可能未随构建入内存（仅默认+激活预载）。
            if (lang != null) EnsureLanguageLoaded(db, lang);

            ContentPack? modPack = null;
            if (!string.IsNullOrWhiteSpace(mod))
            {
                modPack = MatchContentPack(db.ContentPacks, mod);
                if (modPack == null)
                {
                    throw new ToolErrorException(
                        "mod_not_found",
                        $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                        hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
                }
            }

            var clampedLimit = Math.Clamp(limit, 0, 50);
            var clampedOffset = Math.Max(0, offset);

            return ScoreAndRank(db.EffectiveDefs.Values, query, useRegex, type, modPack, clampedLimit, lang, db.Localization, clampedOffset);
        }
    }

    /// <summary>
    /// 搜索原始节点（模板 + 继承前 Def）：按 defName/Name/ParentName 标识符（精确 100 / 前缀 80 / 包含 60，三者取高）评分，
    /// type/mod 过滤，按分数降序（同分按标识符字典序，再按 label）。regex=true 时按正则匹配 defName/Name/ParentName（各 50 分）。
    /// 不匹配 label（模板不一定有 label，且翻译注入发生在模板继承之后，故不搜索 label、不涉及语言）。
    /// 内存实现（原始节点规模远小于 Def，无需 SQLite 加速）。
    /// </summary>
    public TemplateSearchResult SearchTemplates(string query, bool useRegex = false, string? type = null, string? mod = null, int limit = 5, string? version = null, int offset = 0, bool includeInactive = false)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query 不能为空。", nameof(query));

        var db = GetDatabase(version, includeInactive);

        ContentPack? modPack = null;
        if (!string.IsNullOrWhiteSpace(mod))
        {
            modPack = MatchContentPack(db.ContentPacks, mod);
            if (modPack == null)
            {
                throw new ToolErrorException(
                    "mod_not_found",
                    $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                    hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
            }
        }

        var clampedLimit = Math.Clamp(limit, 0, 50);
        var clampedOffset = Math.Max(0, offset);
        var results = new List<TemplateSearchMatch>();

        if (useRegex)
        {
            Regex regex;
            try
            {
                regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException ex)
            {
                throw new ToolErrorException(
                    "invalid_regex",
                    $"正则表达式无效: {query}",
                    ex.Message,
                    hints: new[] { new ToolErrorHint("search_def_templates", new { regex = false, query }, "关闭 regex 按普通文本匹配") });
            }

            foreach (var node in EnumerateRawNodes(db))
            {
                if (!MatchesTypeAndMod(node, type, modPack)) continue;
                var score = 0;
                if (node.DefName != null && regex.IsMatch(node.DefName)) score = Math.Max(score, 50);
                if (node.Name != null && regex.IsMatch(node.Name)) score = Math.Max(score, 50);
                if (node.ParentName != null && regex.IsMatch(node.ParentName)) score = Math.Max(score, 50);
                if (score > 0) results.Add(new TemplateSearchMatch(node, score));
            }
        }
        else
        {
            foreach (var node in EnumerateRawNodes(db))
            {
                if (!MatchesTypeAndMod(node, type, modPack)) continue;
                var score = Math.Max(ScoreIdentifier(node.DefName, query),
                    Math.Max(ScoreIdentifier(node.Name, query), ScoreIdentifier(node.ParentName, query)));
                if (score > 0) results.Add(new TemplateSearchMatch(node, score));
            }
        }

        results.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            if (byScore != 0) return byScore;
            var byId = string.Compare(a.Node.DefName ?? a.Node.Name, b.Node.DefName ?? b.Node.Name, StringComparison.OrdinalIgnoreCase);
            if (byId != 0) return byId;
            return string.Compare(a.Node.Label ?? string.Empty, b.Node.Label ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });

        return new TemplateSearchResult
        {
            Items = clampedLimit == 0
                ? results.Skip(clampedOffset).ToList()
                : results.Skip(clampedOffset).Take(clampedLimit).ToList(),
            Total = results.Count
        };
    }

    /// <summary>原始节点全集：全部 Def（含全来源） + Name-only 模板（兼作 Def 的节点以 Def 记录计，避免重复）。</summary>
    private static IEnumerable<RawDefNode> EnumerateRawNodes(DefDatabase db)
    {
        foreach (var def in db.Defs) yield return ToRaw(def);
        foreach (var t in db.Templates)
        {
            if (t.DefName != null) continue;
            yield return ToRaw(t);
        }
    }

    private static RawDefNode ToRaw(DefRecord def) => new()
    {
        Name = def.Name,
        DefName = def.DefName,
        ParentName = def.ParentName,
        Type = def.Type,
        Label = def.Label,
        Pack = def.Pack,
        File = def.File,
        FilePath = def.FilePath,
        IsAbstract = def.IsAbstract,
        RawXml = def.RawXml
    };

    private static RawDefNode ToRaw(TemplateRecord t) => new()
    {
        Name = t.Name,
        DefName = t.DefName,
        ParentName = t.ParentName,
        Type = t.Type,
        Label = t.Label,
        Pack = t.Pack,
        File = t.File,
        FilePath = t.FilePath,
        IsAbstract = t.IsAbstract,
        RawXml = t.RawXml
    };

    /// <summary>标识符评分：精确 100 / 前缀 80 / 包含 60；空返回 0。</summary>
    private static int ScoreIdentifier(string? id, string query)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        if (id.Equals(query, StringComparison.OrdinalIgnoreCase)) return 100;
        if (id.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 80;
        if (id.Contains(query, StringComparison.OrdinalIgnoreCase)) return 60;
        return 0;
    }

    private static bool MatchesTypeAndMod(RawDefNode node, string? type, ContentPack? modPack)
        => (string.IsNullOrWhiteSpace(type) || string.Equals(node.Type, type, StringComparison.OrdinalIgnoreCase))
           && (modPack == null || IsSamePack(node.Pack, modPack));

    /// <summary>
    /// 对给定 Def 集合评分 + type/mod 过滤 + 排序 + 截断（统一内存路径）。
    /// label/description 使用翻译文本（lang 为 null 时即原始值）。
    /// </summary>
    private static SearchResult ScoreAndRank(
        IEnumerable<DefRecord> defs, string query, bool useRegex, string? type, ContentPack? modPack, int limit,
        LanguageRecord? lang, LocalizationIndex loc, int offset = 0)
    {
        var results = new List<DefSearchMatch>();

        if (useRegex)
        {
            Regex regex;
            try
            {
                regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException ex)
            {
                throw new ToolErrorException(
                    "invalid_regex",
                    $"正则表达式无效: {query}",
                    ex.Message,
                    hints: new[] { new ToolErrorHint("search_defs", new { regex = false, query }, "关闭 regex 按普通文本匹配") });
            }

            foreach (var def in defs)
            {
                if (!MatchesTypeAndMod(def, type, modPack)) continue;
                var score = 0;
                if (regex.IsMatch(def.DefName)) score = Math.Max(score, 50);
                var label = TranslatedLabel(def, lang, loc);
                if (label != null && regex.IsMatch(label)) score = Math.Max(score, 50);
                var desc = TranslatedDescription(def, lang, loc);
                if (desc != null && regex.IsMatch(desc)) score = Math.Max(score, 25);
                if (score > 0) results.Add(new DefSearchMatch(def, score));
            }
        }
        else
        {
            foreach (var def in defs)
            {
                if (!MatchesTypeAndMod(def, type, modPack)) continue;
                var score = ScoreDefTranslated(def, query, lang, loc);
                if (score > 0) results.Add(new DefSearchMatch(def, score));
            }
        }

        results.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            if (byScore != 0) return byScore;
            var byName = string.Compare(a.Def.DefName, b.Def.DefName, StringComparison.OrdinalIgnoreCase);
            if (byName != 0) return byName;
            return string.Compare(a.Def.Label ?? string.Empty, b.Def.Label ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });

        return new SearchResult
        {
            Items = limit == 0
                ? results.Skip(Math.Max(0, offset)).ToList()
                : results.Skip(Math.Max(0, offset)).Take(limit).ToList(),
            Total = results.Count
        };
    }

    /// <summary>非正则评分：defName 100/80/60，label 50/40/30，description 25/20/15（重要性低于 label）。</summary>
    private static int ScoreDefTranslated(DefRecord def, string query, LanguageRecord? lang, LocalizationIndex loc)
    {
        var best = 0;
        if (def.DefName.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 100);
        else if (def.DefName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 80);
        else if (def.DefName.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 60);

        var label = TranslatedLabel(def, lang, loc);
        if (label != null)
        {
            if (label.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 50);
            else if (label.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 40);
            else if (label.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 30);
        }

        var desc = TranslatedDescription(def, lang, loc);
        if (desc != null)
        {
            if (desc.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 25);
            else if (desc.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 20);
            else if (desc.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 15);
        }
        return best;
    }

    /// <summary>翻译后 label = 注入(目标 → 默认) ?? 有效原始 label。</summary>
    private static string? TranslatedLabel(DefRecord def, LanguageRecord? lang, LocalizationIndex loc)
        => GetInjectedField(def, "label", lang, loc) ?? def.Label;

    /// <summary>翻译后 description = 注入(目标 → 默认) ?? 自身原始 description（v1 不做继承描述，README 记录）。</summary>
    private static string? TranslatedDescription(DefRecord def, LanguageRecord? lang, LocalizationIndex loc)
        => GetInjectedField(def, "description", lang, loc) ?? def.OwnDescription;

    /// <summary>回退链取注入字段：目标语言注入 → 默认语言注入 → null（占位视为缺失）。</summary>
    private static string? GetInjectedField(DefRecord def, string field, LanguageRecord? lang, LocalizationIndex loc)
        => GetInjectedField(def.Type, def.DefName, field, lang, loc);

    private static string? GetInjectedField(string type, string defName, string field, LanguageRecord? lang, LocalizationIndex loc)
    {
        if (lang == null) return null;
        var key = (type, defName, field);
        if (loc.DefInjectedByLang.TryGetValue(lang.FolderName.ToLowerInvariant(), out var target)
            && target.TryGetValue(key, out var e) && !e.IsPlaceholder)
            return e.Value;
        var defLang = loc.DefaultLanguage;
        if (defLang != null && !string.Equals(defLang.FolderName, lang.FolderName, StringComparison.OrdinalIgnoreCase)
            && loc.DefInjectedByLang.TryGetValue(defLang.FolderName.ToLowerInvariant(), out var eng)
            && eng.TryGetValue(key, out var e2) && !e2.IsPlaceholder)
            return e2.Value;
        return null;
    }

    /// <summary>按 Def 类型（忽略大小写）列出有效 defName；mod 过滤 + limit/offset 分页（limit=0 全量）。</summary>
    public ListByTypeResult ListDefsByType(string type, string? mod = null, int limit = 0, int offset = 0, string? version = null, bool includeInactive = false)
    {
        var db = GetDatabase(version, includeInactive);
        if (string.IsNullOrWhiteSpace(type) || !db.DefNamesByType.TryGetValue(type, out var defNames))
        {
            throw new ToolErrorException(
                "type_not_found",
                $"数据库中不存在类型 '{type}' 的任何 Def。",
                hints: new[] { new ToolErrorHint("search_defs", new { }, "按名称搜索 Def 以确认类型写法") });
        }

        IEnumerable<string> filtered = defNames;
        if (!string.IsNullOrWhiteSpace(mod))
        {
            var pack = MatchContentPack(db.ContentPacks, mod);
            if (pack == null)
            {
                throw new ToolErrorException(
                    "mod_not_found",
                    $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                    hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
            }
            filtered = defNames.Where(n => db.EffectiveDefs.TryGetValue(new DefTypeNameKey(type, n), out var d) && IsSamePack(d.Pack, pack));
        }

        var list = filtered.ToList();
        var total = list.Count;
        var skip = Math.Max(0, offset);
        var paged = limit > 0 ? list.Skip(skip).Take(limit).ToList() : list.Skip(skip).ToList();
        return new ListByTypeResult { DefNames = paged, Total = total };
    }

    /// <summary>列出数据库中全部已知 Def 类型（根元素名，忽略大小写去重并排序）；mod 过滤 + limit/offset 分页（limit=0 全量）。</summary>
    public ListDefTypesResult ListDefTypes(string? mod = null, int limit = 0, int offset = 0, string? version = null, bool includeInactive = false)
    {
        var db = GetDatabase(version, includeInactive);
        IEnumerable<string> types = db.DefNamesByType.Keys;

        if (!string.IsNullOrWhiteSpace(mod))
        {
            var pack = MatchContentPack(db.ContentPacks, mod);
            if (pack == null)
            {
                throw new ToolErrorException(
                    "mod_not_found",
                    $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                    hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
            }
            // 仅保留存在该来源有效 Def 的类型。
            types = types.Where(t => db.DefNamesByType[t].Any(n =>
                db.EffectiveDefs.TryGetValue(new DefTypeNameKey(t, n), out var d) && IsSamePack(d.Pack, pack)));
        }

        var list = types.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        var total = list.Count;
        var skip = Math.Max(0, offset);
        var paged = limit > 0 ? list.Skip(skip).Take(limit).ToList() : list.Skip(skip).ToList();
        return new ListDefTypesResult { Types = paged, Total = total };
    }

    /// <summary>解析指定 Def 的继承合并 XML（结果记忆化到 def.Resolved）。</summary>
    public XElement? GetResolvedXml(DefRecord def)
    {
        if (def.Resolved != null) return def.Resolved;
        var db = _defOwners.TryGetValue(def, out var owner) ? owner : GetDatabase();
        lock (def)
        {
            if (def.Resolved != null) return def.Resolved;
            var node = def.Node;
            if (node == null) return null;
            def.Resolved = db.Resolver.Resolve(node, def.Pack.LoadOrder, def.Pack.PackageId);
            return def.Resolved;
        }
    }

    // ------------------------------------------------------------------
    // 共享辅助：内容包匹配 / 来源判定（查询与本地化查询共用）
    // ------------------------------------------------------------------

    private static ContentPack? MatchContentPack(IEnumerable<ContentPack> packs, string mod)
    {
        foreach (var p in packs)
        {
            if (string.Equals(p.PackageId, mod, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.DirectoryName, mod, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    private static bool IsSamePack(ContentPack a, ContentPack b)
        => ReferenceEquals(a, b)
           || (string.Equals(a.PackageId, b.PackageId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(a.DirectoryName, b.DirectoryName, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesTypeAndMod(DefRecord def, string? type, ContentPack? modPack)
    {
        if (!string.IsNullOrWhiteSpace(type) && !string.Equals(def.Type, type, StringComparison.OrdinalIgnoreCase))
            return false;
        if (modPack != null && !IsSamePack(def.Pack, modPack))
            return false;
        return true;
    }

    /// <summary>def_not_found 的 message：仅查询激活内容时附上「尝试未激活」的补救提示。</summary>
    private static string DefNotFoundMessage(string baseMessage, bool includeInactive)
        => includeInactive ? baseMessage : $"{baseMessage}若目标 Def 来自未激活 mod，可尝试 includeInactive=true 重新查询。";

    /// <summary>def_not_found 的 hints：基础 search_defs 提示；仅查询激活内容时追加「尝试未激活」的带参提示。</summary>
    private static IEnumerable<ToolErrorHint> DefNotFoundHints(string query, bool includeInactive)
    {
        yield return new ToolErrorHint("search_defs", new { query }, "按名称搜索 Def");
        if (!includeInactive)
            yield return new ToolErrorHint("search_defs", new { query, includeInactive = true }, "尝试未激活：带 includeInactive=true 重新搜索");
    }
}
