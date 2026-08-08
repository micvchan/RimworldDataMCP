using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// Def 数据库构建管线 + 查询 API：按游戏版本构建并缓存 Def 数据库
/// （统一内容包系统：游戏包 + 本地 mod + 创意工坊 mod；统一加载顺序由 ModsConfig 决定），
/// 提供 Def/模板/补丁查询、搜索、按类型列出与继承合并解析。
/// </summary>
public sealed class DefCatalogService
{
    /// <summary>官方游戏包目录名的展示/兜底顺序。</summary>
    private static readonly string[] OfficialGameOrder = { "Core", "Royalty", "Ideology", "Biotech", "Anomaly", "Odyssey" };

    private readonly RimworldLocator _locator;
    private readonly ModCatalogService _catalog;
    private readonly object _gate = new();
    private readonly Dictionary<string, DefDatabase> _databases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<DefRecord, DefDatabase> _defOwners = new(ReferenceEqualityComparer.Instance);

    public DefCatalogService(RimworldLocator locator, ModCatalogService catalog, object? cacheStore = null)
    {
        _locator = locator;
        _catalog = catalog;
        _ = cacheStore; // Task 4 预留：SQLite 持久化存储；本期忽略。
    }

    /// <summary>
    /// 初始化指定版本的 Def 数据库。
    /// 本期实现：全量构建（updateMode="full"）；缓存感知逻辑由 Task 4 替换。
    /// </summary>
    public DefDatabaseState Initialize(string? version = null, bool includeInactive = false, bool forceRefresh = false)
    {
        var key = ResolveVersionKey(version);
        lock (_gate)
        {
            if (forceRefresh) _databases.Remove(key);
            var sw = Stopwatch.StartNew();
            var (db, activeModsKnown) = BuildCore(version ?? "current", includeInactive);
            sw.Stop();
            _databases[key] = db;
            return new DefDatabaseState
            {
                Version = db.Version,
                UpdateMode = "full",
                GamePackCount = db.Stats.GamePackCount,
                LocalPackCount = db.Stats.LocalPackCount,
                WorkshopPackCount = db.Stats.WorkshopPackCount,
                DefCount = db.Stats.DefCount,
                TemplateCount = db.Stats.TemplateCount,
                PatchOperationCount = db.Stats.PatchOperationCount,
                PatchFileCount = db.Stats.PatchFileCount,
                TypeCount = db.Stats.TypeCount,
                BuildDurationMs = sw.ElapsedMilliseconds,
                CachePath = DefaultCachePath(),
                ActiveModsKnown = activeModsKnown
            };
        }
    }

    /// <summary>按版本获取数据库（懒初始化；未初始化时按请求版本构建）。</summary>
    public DefDatabase GetDatabase(string? version = null)
    {
        var key = ResolveVersionKey(version);
        lock (_gate)
        {
            if (!_databases.TryGetValue(key, out var db))
            {
                db = BuildCore(version ?? "current", includeInactive: false).Db;
                _databases[key] = db;
            }
            return db;
        }
    }

    /// <summary>按 defName（忽略大小写）取有效 Def；未找到抛 def_not_found。</summary>
    public DefRecord GetDefByDefName(string defName, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(defName))
            throw new ArgumentException("defName 不能为空。", nameof(defName));

        var db = GetDatabase(version);
        if (db.EffectiveDefs.TryGetValue(defName, out var def)) return def;

        throw new ToolErrorException(
            "def_not_found",
            $"未找到 Def: '{defName}'。可先用 search_defs 搜索。",
            hints: new[] { new ToolErrorHint("search_defs", new { query = defName }, "按名称搜索 Def") });
    }

    /// <summary>按模板 Name（忽略大小写）返回全部同名模板；未找到抛 name_not_found。</summary>
    public IReadOnlyList<TemplateRecord> GetTemplatesByName(string name, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("name 不能为空。", nameof(name));

        var db = GetDatabase(version);
        if (db.TemplatesByName.TryGetValue(name, out var list)) return list;

        throw new ToolErrorException(
            "name_not_found",
            $"未找到模板: '{name}'。可先用 search_defs 搜索。",
            hints: new[] { new ToolErrorHint("search_defs", new { query = name }, "按名称搜索 Def 与模板") });
    }

    /// <summary>
    /// 按 defName 返回可能影响该 Def 的补丁：defName 级（xpath defName 谓词）在前，
    /// type 级（xpath 指向 Def 类型）仅在 includeTypeLevel=true 时返回。
    /// </summary>
    public PatchQueryResult GetPatchesForDef(string defName, int limit = 5, bool includeTypeLevel = false, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(defName))
            throw new ArgumentException("defName 不能为空。", nameof(defName));

        var db = GetDatabase(version);
        if (!db.EffectiveDefs.TryGetValue(defName, out var def))
        {
            throw new ToolErrorException(
                "def_not_found",
                $"未找到 Def: '{defName}'。可先用 search_defs 搜索。",
                hints: new[] { new ToolErrorHint("search_defs", new { query = defName }, "按名称搜索 Def") });
        }

        var defNameLevel = db.PatchesByDefName.TryGetValue(defName, out var dn)
            ? (IReadOnlyList<PatchRecord>)dn
            : Array.Empty<PatchRecord>();
        var typeLevel = Array.Empty<PatchRecord>();
        if (includeTypeLevel && db.PatchesByType.TryGetValue(def.Type, out var tl))
        {
            // 类型级 = xpath 指向该类型且无 defName 谓词、且未在 defName 级出现的操作（spec：类型级为「无 defName 谓词」）。
            var inDefName = new HashSet<PatchRecord>(defNameLevel);
            typeLevel = tl.Where(p => p.MatchedDefNames.Count == 0 && !inDefName.Contains(p)).ToArray();
        }

        var total = defNameLevel.Count + typeLevel.Length;
        var clampedLimit = Math.Clamp(limit, 1, 50);
        return new PatchQueryResult
        {
            Patches = defNameLevel.Concat(typeLevel).Take(clampedLimit).ToList(),
            Total = total,
            DefNameLevelCount = defNameLevel.Count,
            TypeLevelCount = typeLevel.Length
        };
    }

    /// <summary>
    /// 搜索有效 Def（内存实现，Task 5 会加 SQLite 加速路径，API 不变）。
    /// 匹配度：defName 精确 100 &gt; 前缀 80 &gt; 包含 60 &gt; label 精确 50 &gt; 前缀 40 &gt; 包含 30。
    /// </summary>
    public SearchResult SearchDefs(string query, bool useRegex = false, string? type = null, string? mod = null, int limit = 5, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query 不能为空。", nameof(query));

        var db = GetDatabase(version);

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

        var clampedLimit = Math.Clamp(limit, 1, 50);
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

            foreach (var def in db.EffectiveDefs.Values)
            {
                if (!MatchesTypeAndMod(def, type, modPack)) continue;
                var score = 0;
                if (regex.IsMatch(def.DefName)) score = Math.Max(score, 50);
                if (def.Label != null && regex.IsMatch(def.Label)) score = Math.Max(score, 50);
                if (score > 0) results.Add(new DefSearchMatch(def, score));
            }
        }
        else
        {
            foreach (var def in db.EffectiveDefs.Values)
            {
                if (!MatchesTypeAndMod(def, type, modPack)) continue;
                var score = ScoreDef(def, query);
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
            Items = results.Take(clampedLimit).ToList(),
            Total = results.Count
        };
    }

    /// <summary>按 Def 类型（忽略大小写）列出有效 defName；mod 过滤 + limit/offset 分页（limit=0 全量）。</summary>
    public ListByTypeResult ListDefsByType(string type, string? mod = null, int limit = 0, int offset = 0, string? version = null)
    {
        var db = GetDatabase(version);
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
            filtered = defNames.Where(n => db.EffectiveDefs.TryGetValue(n, out var d) && IsSamePack(d.Pack, pack));
        }

        var list = filtered.ToList();
        var total = list.Count;
        var skip = Math.Max(0, offset);
        var paged = limit > 0 ? list.Skip(skip).Take(limit).ToList() : list.Skip(skip).ToList();
        return new ListByTypeResult { DefNames = paged, Total = total };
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

    /// <summary>规范化版本键："current"/null/"" → 游戏版本 major.minor（无版本抛 game_version_unknown）；否则校验格式并返回 major.minor。</summary>
    public string ResolveVersionKey(string? version)
        => ResolveVersion(version).Key;

    // ------------------------------------------------------------------
    // 构建管线
    // ------------------------------------------------------------------

    private (DefDatabase Db, bool ActiveModsKnown) BuildCore(string? version, bool includeInactive)
    {
        var (key, target, versionString) = ResolveVersion(version);
        var catalog = _catalog.GetCatalog();

        // 1. 内容包发现与统一排序。
        var (packEntries, activeOrder, activeModsKnown) = BuildContentPacks(includeInactive);

        // MayRequire 判定集合：「已安装或激活」= activePackageIds ∪ 全部内容包 packageId ∪ 全部 mod packageId。
        var installedOrActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (catalog.ActivePackageIds is { } activeIds) installedOrActive.UnionWith(activeIds);
        foreach (var entry in packEntries) installedOrActive.Add(entry.Pack.PackageId);
        foreach (var m in catalog.Mods) installedOrActive.Add(string.IsNullOrEmpty(m.PackageId) ? m.DirectoryName : m.PackageId);

        // ModsConfig.xml 无法读取（激活状态未知）时，loadFolders 的激活条件按「全部可加载」处理（与 ModCatalogService 一致）。
        var activePackageIds = catalog.ModsConfigPath != null ? catalog.ActivePackageIds : null;

        // 2. 加载目录与文件收集。
        var files = new List<PendingFile>();
        var seenFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in packEntries)
        {
            var resolution = ModContentResolver.ResolveLoadFolders(
                entry.Pack.RootPath, target, versionString, entry.Mod?.LoadFolders, activePackageIds);
            foreach (var folder in resolution.Folders)
            {
                CollectFolderFiles(entry.Pack, folder.Path, "Defs", isPatch: false, files, seenFileKeys);
                CollectFolderFiles(entry.Pack, folder.Path, "Patches", isPatch: true, files, seenFileKeys);
            }
        }

        // 3. 并行解析（受 CPU 数约束）；注册在主线程按稳定顺序进行。
        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(files, f =>
        {
            try
            {
                parsed[f.Path] = XDocument.Load(f.Path, LoadOptions.None);
            }
            catch (XmlException) { /* 损坏文件跳过 */ }
            catch (IOException) { /* 读取失败跳过 */ }
            catch (UnauthorizedAccessException) { /* 权限问题跳过 */ }
        });

        var orderedFiles = files
            .OrderBy(f => f.Pack.LoadOrder)
            .ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var resolver = new XmlInheritanceResolver();
        var defs = new List<DefRecord>();
        var templates = new List<TemplateRecord>();
        var templatesByName = new Dictionary<string, List<TemplateRecord>>(StringComparer.OrdinalIgnoreCase);
        var patches = new List<PatchRecord>();
        var patchesByDefName = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);
        var patchesByType = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);

        // 继承注册索引：(Name, sourceKey) → 记录（供父链/有效 label 解析用）。
        var inheritLookup = new Dictionary<(string Name, string SourceKey), List<object>>(CaseInsensitivePairComparer.Instance);

        // 4/5. Defs 解析 + 模板解析 + 继承注册。
        foreach (var f in orderedFiles)
        {
            if (!parsed.TryGetValue(f.Path, out var doc)) continue;
            var root = doc.Root;
            if (root == null) continue;

            if (f.IsPatch)
            {
                // 8. 补丁解析。
                foreach (var op in root.Elements())
                {
                    if (op.Attribute("Class") == null) continue;
                    var analysis = PatchXpathAnalyzer.Analyze(op);
                    var patch = new PatchRecord
                    {
                        Operation = PatchXpathAnalyzer.ExtractOperationClass(op),
                        Pack = f.Pack,
                        File = f.Key,
                        FilePath = f.Path,
                        XPaths = analysis.XPaths,
                        MatchedDefNames = analysis.DefNames,
                        MatchedTypes = analysis.Types,
                        RawXml = op.ToString()
                    };
                    patches.Add(patch);
                    foreach (var defName in analysis.DefNames)
                    {
                        if (!patchesByDefName.TryGetValue(defName, out var list))
                        {
                            list = new List<PatchRecord>();
                            patchesByDefName[defName] = list;
                        }
                        list.Add(patch);
                    }
                    foreach (var t in analysis.Types)
                    {
                        if (!patchesByType.TryGetValue(t, out var list))
                        {
                            list = new List<PatchRecord>();
                            patchesByType[t] = list;
                        }
                        list.Add(patch);
                    }
                }
                continue;
            }

            foreach (var node in root.Elements())
            {
                var defName = node.Attribute("defName")?.Value;
                var name = node.Attribute("Name")?.Value;
                var hasDefName = !string.IsNullOrEmpty(defName);
                var hasName = !string.IsNullOrEmpty(name);
                if (!hasDefName && !hasName) continue;

                var ownLabel = node.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "label", StringComparison.OrdinalIgnoreCase))?.Value;
                var parentName = node.Attribute("ParentName")?.Value;
                var isAbstract = string.Equals(node.Attribute("isAbstract")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                var mayRequire = node.Attribute("MayRequire")?.Value;
                var rawXml = node.ToString();

                DefRecord? def = null;
                TemplateRecord? template = null;

                if (hasDefName)
                {
                    def = new DefRecord
                    {
                        DefName = defName!,
                        Name = hasName ? name : null,
                        Type = node.Name.LocalName,
                        Pack = f.Pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        MayRequire = mayRequire,
                        RawXml = rawXml
                    };
                    def.Node = new XElement(node);
                    defs.Add(def);
                }

                if (hasName)
                {
                    template = new TemplateRecord
                    {
                        Name = name!,
                        DefName = hasDefName ? defName : null,
                        Type = node.Name.LocalName,
                        Pack = f.Pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        RawXml = rawXml
                    };
                    template.Node = new XElement(node);
                    templates.Add(template);
                    if (!templatesByName.TryGetValue(template.Name, out var tlist))
                    {
                        tlist = new List<TemplateRecord>();
                        templatesByName[template.Name] = tlist;
                    }
                    tlist.Add(template);
                }

                // 继承注册：MayRequire 未满足不注册；有 Name 或 ParentName 才注册。
                if (MayRequireMet(mayRequire, installedOrActive) && (hasName || !string.IsNullOrEmpty(parentName)))
                {
                    var sourceKey = f.Pack.PackageId + "|" + f.Key;
                    resolver.Register(name ?? string.Empty, parentName, f.Pack.LoadOrder, f.Pack.PackageId, sourceKey, node, rawXml);
                    if (hasName)
                    {
                        var lookupKey = (name!, sourceKey);
                        if (!inheritLookup.TryGetValue(lookupKey, out var recs))
                        {
                            recs = new List<object>();
                            inheritLookup[lookupKey] = recs;
                        }
                        if (def != null) recs.Add(def);
                        if (template != null) recs.Add(template);
                    }
                }
            }
        }

        // 7. 父链/深度/有效 label（轻量，不解析 XML；父节点选择与 Resolver 合并一致）。
        var labelMemo = new Dictionary<(string Name, string SourceKey), string?>(CaseInsensitivePairComparer.Instance);
        var visiting = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        foreach (var def in defs)
        {
            def.ParentChain = ComputeParentChain(def, resolver, inheritLookup);
            def.InheritanceDepth = def.ParentChain.Count;
            def.Label = ComputeLabel(def, resolver, inheritLookup, labelMemo, visiting);
        }
        foreach (var template in templates)
        {
            template.Label = ComputeLabel(template, resolver, inheritLookup, labelMemo, visiting);
        }

        // 9. 索引构建。
        var defsByDefName = new Dictionary<string, List<DefRecord>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < defs.Count; i++)
        {
            var def = defs[i];
            if (!defsByDefName.TryGetValue(def.DefName, out var list))
            {
                list = new List<DefRecord>();
                defsByDefName[def.DefName] = list;
            }
            list.Add(def);
        }
        foreach (var (defName, list) in defsByDefName)
        {
            defsByDefName[defName] = list
                .Select((d, idx) => (d, idx))
                .OrderBy(x => x.d.Pack.LoadOrder)
                .ThenBy(x => x.d.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.idx)
                .Select(x => x.d)
                .ToList();
        }

        var effectiveDefs = new Dictionary<string, DefRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var (defName, list) in defsByDefName)
            effectiveDefs[defName] = list[list.Count - 1];

        foreach (var (name, list) in templatesByName)
            templatesByName[name] = list.OrderBy(t => t.Pack.LoadOrder).ToList();

        var defNamesByType = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in effectiveDefs.Values)
        {
            if (!defNamesByType.TryGetValue(def.Type, out var list))
            {
                list = new List<string>();
                defNamesByType[def.Type] = list;
            }
            list.Add(def.DefName);
        }
        foreach (var list in defNamesByType.Values)
            list.Sort(StringComparer.OrdinalIgnoreCase);

        var fingerprint = new DefFingerprint
        {
            Version = key,
            ContentPackOrder = packEntries.Select(e => e.Pack.PackageId).ToList(),
            ActiveOrder = activeOrder ?? new List<string>(),
            Files = files.Select(f => new FileFingerprint
            {
                PackId = f.Pack.PackageId,
                Key = f.Key,
                Path = f.Path,
                Length = f.Length,
                MtimeUtcTicks = f.MtimeUtcTicks,
                IsPatch = f.IsPatch
            }).ToList()
        };

        var stats = new DefDatabaseStats
        {
            GamePackCount = packEntries.Count(e => e.Pack.Kind == DefSourceKind.Game),
            LocalPackCount = packEntries.Count(e => e.Pack.Kind == DefSourceKind.Local),
            WorkshopPackCount = packEntries.Count(e => e.Pack.Kind == DefSourceKind.Workshop),
            DefCount = effectiveDefs.Count,
            TemplateCount = templates.Count,
            PatchOperationCount = patches.Count,
            PatchFileCount = files.Count(f => f.IsPatch),
            TypeCount = defNamesByType.Count
        };

        var db = new DefDatabase
        {
            Version = key,
            ContentPacks = packEntries.Select(e => e.Pack).ToList(),
            Defs = defs,
            Templates = templates,
            Patches = patches,
            DefsByDefName = defsByDefName,
            EffectiveDefs = effectiveDefs,
            TemplatesByName = templatesByName,
            DefNamesByType = defNamesByType,
            PatchesByDefName = patchesByDefName,
            PatchesByType = patchesByType,
            Resolver = resolver,
            Fingerprint = fingerprint,
            Stats = stats
        };

        foreach (var def in defs)
            _defOwners.TryAdd(def, db);

        return (db, activeModsKnown);
    }

    // ------------------------------------------------------------------
    // 内容包排序
    // ------------------------------------------------------------------

    private (List<PackEntry> Packs, List<string>? ActiveOrder, bool ActiveModsKnown) BuildContentPacks(bool includeInactive)
    {
        var catalog = _catalog.GetCatalog();
        var activeOrder = _catalog.GetActiveModOrder();
        var activeModsKnown = activeOrder != null;
        var activeSet = activeOrder != null ? new HashSet<string>(activeOrder, StringComparer.OrdinalIgnoreCase) : null;

        var gamePacks = _catalog.GetGameContentPacks()
            .Select(p => new ContentPack
            {
                Kind = DefSourceKind.Game,
                PackageId = p.PackageId,
                Name = p.Name,
                DirectoryName = p.DirectoryName,
                RootPath = p.RootPath,
                LoadOrder = 0, // 占位，排序后重分配
                IsActive = true
            })
            .ToList();

        // 无 packageId 的 mod：PackageId=DirectoryName 兜底，且视为激活（ModsConfig 无法引用无包名 mod，游戏视为加载）。
        var modPacks = new List<PackEntry>();
        foreach (var m in catalog.Mods)
        {
            var packageId = string.IsNullOrEmpty(m.PackageId) ? m.DirectoryName : m.PackageId;
            var isActive = string.IsNullOrEmpty(m.PackageId) || activeSet == null || activeSet.Contains(packageId);
            modPacks.Add(new PackEntry(
                new ContentPack
                {
                    Kind = m.Source == ModSource.Local ? DefSourceKind.Local : DefSourceKind.Workshop,
                    PackageId = packageId,
                    Name = m.Name,
                    DirectoryName = m.DirectoryName,
                    RootPath = m.ModPath,
                    LoadOrder = 0,
                    IsActive = isActive
                },
                m));
        }

        var assigned = new List<PackEntry>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (activeOrder != null)
        {
            // 按 PackageId（忽略大小写）匹配；游戏包优先于 mod（一个 packageId 只配一个包）。
            var lookup = new Dictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in gamePacks) lookup.TryAdd(g.PackageId, new PackEntry(g, null));
            foreach (var e in modPacks) lookup.TryAdd(e.Pack.PackageId, e);

            foreach (var id in activeOrder)
            {
                if (!lookup.TryGetValue(id, out var entry)) continue; // 列表中的 id 无对应内容包（未安装）
                if (!usedIds.Add(entry.Pack.PackageId)) continue;
                assigned.Add(entry);
            }

            // 未列入的游戏包追加队尾（官方顺序）——游戏包始终纳入。
            foreach (var g in gamePacks
                         .OrderBy(GameOrderKey)
                         .ThenBy(p => p.DirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                if (usedIds.Add(g.PackageId))
                    assigned.Add(new PackEntry(g, null));
            }

            // 未列入的 mod：激活（无 packageId 或已在 activeOrder 之外视为激活）或 includeInactive=true 时纳入，按目录名排序。
            foreach (var e in modPacks.OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                if (usedIds.Contains(e.Pack.PackageId)) continue;
                if (e.Pack.IsActive || includeInactive)
                {
                    usedIds.Add(e.Pack.PackageId);
                    assigned.Add(e);
                }
            }
        }
        else
        {
            // ModsConfig 缺失兜底：游戏包（官方顺序）→ 本地 mod（目录名）→ 创意工坊 mod（目录名）。
            foreach (var g in gamePacks
                         .OrderBy(GameOrderKey)
                         .ThenBy(p => p.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(new PackEntry(g, null));
            foreach (var e in modPacks
                         .Where(x => x.Pack.Kind == DefSourceKind.Local)
                         .OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(e);
            foreach (var e in modPacks
                         .Where(x => x.Pack.Kind == DefSourceKind.Workshop)
                         .OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(e);
        }

        var result = new List<PackEntry>(assigned.Count);
        for (int i = 0; i < assigned.Count; i++)
        {
            var pack = assigned[i].Pack with { LoadOrder = i };
            result.Add(new PackEntry(pack, assigned[i].Mod));
        }
        return (result, activeOrder, activeModsKnown);
    }

    private static int GameOrderKey(ContentPack pack)
    {
        for (int i = 0; i < OfficialGameOrder.Length; i++)
        {
            if (string.Equals(OfficialGameOrder[i], pack.DirectoryName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return int.MaxValue;
    }

    // ------------------------------------------------------------------
    // 文件收集 / 版本解析 / 辅助
    // ------------------------------------------------------------------

    private static void CollectFolderFiles(
        ContentPack pack, string folderPath, string contentPath, bool isPatch,
        List<PendingFile> files, HashSet<string> seenKeys)
    {
        foreach (var absPath in ModContentResolver.CollectContentFiles(folderPath, contentPath, "*.xml"))
        {
            // 跳过以 "._" 或 "." 开头的文件（如 ".DS_Store"），与游戏 XmlAssetsInModFolder 一致。
            var fileName = Path.GetFileName(absPath);
            if (fileName.StartsWith("._", StringComparison.Ordinal) || fileName.StartsWith(".", StringComparison.Ordinal))
                continue;

            // 同名相对路径（相对加载目录根）高优先级目录优先：保留第一个出现的。
            var key = Path.GetRelativePath(folderPath, absPath);
            if (!seenKeys.Add(pack.PackageId + "|" + key)) continue;

            files.Add(new PendingFile
            {
                Pack = pack,
                Path = absPath,
                Key = key,
                IsPatch = isPatch,
                Length = new FileInfo(absPath).Length,
                MtimeUtcTicks = File.GetLastWriteTimeUtc(absPath).Ticks
            });
        }
    }

    private (string Key, Version Target, string? VersionString) ResolveVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            var gameVersion = _catalog.GetCatalog().Install?.Version;
            if (gameVersion == null)
            {
                throw new ToolErrorException(
                    "game_version_unknown",
                    "无法确定当前游戏版本（游戏目录缺少可解析的 Version.txt）。请显式传入 version 参数。",
                    hints: new[] { new ToolErrorHint("get_game_info", new { }, "查看游戏目录与版本信息") });
            }
            return ($"{gameVersion.Major}.{gameVersion.Minor}", new Version(gameVersion.Major, gameVersion.Minor), gameVersion.VersionString);
        }

        if (TryParseStrictVersion(version, out var target))
            return ($"{target.Major}.{target.Minor}", target, version);

        throw new ToolErrorException(
            "invalid_version",
            $"无法解析版本 '{version}'，应为 \"major.minor\" 格式（如 \"1.6\"），或省略该参数以使用当前游戏版本。",
            hints: new[] { new ToolErrorHint("get_game_info", new { }, "查看游戏版本信息后显式传入 version") });
    }

    private static bool TryParseStrictVersion(string str, out Version version)
    {
        version = null!;
        var parts = str.Split('.');
        if (parts.Length is < 2 or > 3) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)) return false;
        if (major < 0 || minor < 0) return false;
        if (parts.Length == 3 && !int.TryParse(parts[2], out _)) return false;
        version = new Version(major, minor);
        return true;
    }

    private static bool MayRequireMet(string? mayRequire, HashSet<string> installedOrActive)
    {
        if (string.IsNullOrWhiteSpace(mayRequire)) return true;
        foreach (var id in mayRequire.Split(','))
        {
            var trimmed = id.Trim();
            if (trimmed.Length == 0) continue;
            if (!installedOrActive.Contains(trimmed)) return false;
        }
        return true;
    }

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

    private static int ScoreDef(DefRecord def, string query)
    {
        var best = 0;
        if (def.DefName.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 100);
        else if (def.DefName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 80);
        else if (def.DefName.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 60);

        if (def.Label != null)
        {
            if (def.Label.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 50);
            else if (def.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 40);
            else if (def.Label.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 30);
        }
        return best;
    }

    // ------------------------------------------------------------------
    // 父链 / 有效 label
    // ------------------------------------------------------------------

    private static List<string> ComputeParentChain(
        object record, XmlInheritanceResolver resolver,
        Dictionary<(string Name, string SourceKey), List<object>> lookup)
    {
        var chain = new List<string>();
        if (GetParentName(record) is not { } parentName) return chain;

        var visited = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        object current = record;
        while (GetParentName(current) is { } currentParentName)
        {
            var best = resolver.GetBestParentFor(currentParentName, GetLoadOrder(current));
            if (best == null || string.IsNullOrEmpty(best.Name)) break;
            var parent = FindParentRecord(best.Name, best.SourceKey, lookup);
            if (parent == null) break;
            var traceKey = (best.Name, best.SourceKey);
            if (!visited.Add(traceKey)) break; // 环检测
            chain.Add(GetRecordId(parent));
            current = parent;
        }
        chain.Reverse(); // 最根祖先在前
        return chain;
    }

    private static string? ComputeLabel(
        object record, XmlInheritanceResolver resolver,
        Dictionary<(string Name, string SourceKey), List<object>> lookup,
        Dictionary<(string Name, string SourceKey), string?> memo,
        HashSet<(string Name, string SourceKey)> visiting)
    {
        if (GetOwnLabel(record) is { } own) return own;
        if (GetParentName(record) is not { } parentName) return null;

        var best = resolver.GetBestParentFor(parentName, GetLoadOrder(record));
        if (best == null || string.IsNullOrEmpty(best.Name)) return null;
        var parent = FindParentRecord(best.Name, best.SourceKey, lookup);
        if (parent == null) return null;

        var key = (best.Name, best.SourceKey);
        if (memo.TryGetValue(key, out var cached)) return cached;
        if (!visiting.Add(key)) return null; // 环：停止向上
        var label = ComputeLabel(parent, resolver, lookup, memo, visiting);
        visiting.Remove(key);
        memo[key] = label;
        return label;
    }

    private static object? FindParentRecord(
        string name, string sourceKey,
        Dictionary<(string Name, string SourceKey), List<object>> lookup)
    {
        if (lookup.TryGetValue((name, sourceKey), out var recs) && recs.Count > 0)
            return recs[0];
        return null;
    }

    private static string GetRecordId(object record) => record switch
    {
        DefRecord d => d.Name ?? d.DefName,
        TemplateRecord t => t.Name,
        _ => string.Empty
    };

    private static string? GetParentName(object record) => record switch
    {
        DefRecord d => d.ParentName,
        TemplateRecord t => t.ParentName,
        _ => null
    };

    private static int GetLoadOrder(object record) => record switch
    {
        DefRecord d => d.Pack.LoadOrder,
        TemplateRecord t => t.Pack.LoadOrder,
        _ => 0
    };

    private static string? GetOwnLabel(object record) => record switch
    {
        DefRecord d => d.OwnLabel,
        TemplateRecord t => t.OwnLabel,
        _ => null
    };

    /// <summary>默认缓存目录（Task 4 接入真实 SQLite 存储）。</summary>
    private static string DefaultCachePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "RimworldDataServer", "DefDbCache", "defdb.db");
    }

    // ------------------------------------------------------------------
    // 内部类型
    // ------------------------------------------------------------------

    private sealed record PackEntry(ContentPack Pack, ModRecord? Mod);

    private sealed record PendingFile
    {
        public required ContentPack Pack { get; init; }
        public required string Path { get; init; }
        public required string Key { get; init; }
        public required bool IsPatch { get; init; }
        public required long Length { get; init; }
        public required long MtimeUtcTicks { get; init; }
    }

    private sealed class CaseInsensitivePairComparer : IEqualityComparer<(string Name, string SourceKey)>
    {
        public static readonly CaseInsensitivePairComparer Instance = new();

        public bool Equals((string Name, string SourceKey) x, (string Name, string SourceKey) y)
            => string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.SourceKey, y.SourceKey, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string SourceKey) obj)
            => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name) * 397
               ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SourceKey);
    }
}
