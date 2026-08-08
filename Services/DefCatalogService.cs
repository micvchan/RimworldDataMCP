using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace RimworldDataServer.Services;

/// <summary>
/// Def 数据库构建管线 + 查询 API：按游戏版本构建并缓存 Def 数据库
/// （统一内容包系统：游戏包 + 本地 mod + 创意工坊 mod；统一加载顺序由 ModsConfig 决定），
/// 提供 Def/模板/补丁查询、搜索、按类型列出与继承合并解析。
/// 构建管线 = Discover（内容包/文件发现，仅 stat）→ ParseFiles（并行解析 XML → 记录）
/// → BuildDefDatabase（记录 → 继承注册 + 索引，幂等）；Initialize 接入 SQLite 缓存
/// （cache-hit / 文件级增量 / 索引级增量 / forceRefresh 全量）。
/// </summary>
public sealed class DefCatalogService
{
    /// <summary>官方游戏包目录名的展示/兜底顺序。</summary>
    private static readonly string[] OfficialGameOrder = { "Core", "Royalty", "Ideology", "Biotech", "Anomaly", "Odyssey" };

    private readonly RimworldLocator _locator;
    private readonly ModCatalogService _catalog;
    private readonly DefCacheStore? _cacheStore;
    private readonly object _gate = new();
    private readonly Dictionary<string, DefDatabase> _databases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<DefRecord, DefDatabase> _defOwners = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<string>? _lastParsedFiles;

    public DefCatalogService(RimworldLocator locator, ModCatalogService catalog, DefCacheStore? cacheStore = null)
    {
        _locator = locator;
        _catalog = catalog;
        _cacheStore = cacheStore;
    }

    /// <summary>内存缓存键 = 版本 + includeInactive（查询固定走「仅激活」键，避免复用含未激活内容的构建结果）。</summary>
    private static string DbCacheKey(string versionKey, bool includeInactive)
        => includeInactive ? versionKey + "#inactive" : versionKey;

    /// <summary>本次 Initialize 实际解析的文件相对路径（cache-hit / 索引级更新为 null；全量为全部文件键）。</summary>
    internal IReadOnlyList<string>? LastParsedFiles => _lastParsedFiles;

    /// <summary>最近一次 SearchDefs 走的路径（"sqlite" 或 "memory"；测试断言加速是否生效用）。</summary>
    internal string? LastSearchMode { get; private set; }

    /// <summary>
    /// 初始化指定版本的 Def 数据库：缓存命中直接加载（cache-hit），文件级变化增量更新（incremental），
    /// 未命中/损坏/forceRefresh 全量构建并写入缓存（full）。
    /// </summary>
    public DefDatabaseState Initialize(string? version = null, bool includeInactive = false, bool forceRefresh = false)
    {
        lock (_gate)
        {
            var discovery = Discover(version, includeInactive);
            var versionKey = discovery.VersionKey;
            _lastParsedFiles = null;
            var sw = Stopwatch.StartNew();

            DefDatabase db;
            string updateMode;
            List<string>? changedFiles = null, addedFiles = null, removedFiles = null;
            var activeModsKnown = discovery.ActiveModsKnown;

            if (forceRefresh)
            {
                // 丢弃内存缓存 → 全量构建 → 重写缓存文件。
                _databases.Remove(DbCacheKey(versionKey, includeInactive));
                (db, _) = BuildFromDiscovery(discovery);
                _cacheStore?.WriteFull(versionKey, db, activeModsKnown);
                updateMode = "full";
                _lastParsedFiles = AllFileKeys(discovery);
            }
            else if (_cacheStore != null && _cacheStore.Has(versionKey))
            {
                try
                {
                    var storedFp = _cacheStore.TryReadStoredFingerprint(versionKey);
                    if (storedFp == null)
                    {
                        // 缓存存在但指纹不可读（损坏/schema 不兼容）→ 全量重建。
                        (db, _) = BuildFromDiscovery(discovery);
                        _cacheStore.WriteFull(versionKey, db, activeModsKnown);
                        updateMode = "full";
                        _lastParsedFiles = AllFileKeys(discovery);
                    }
                    else
                    {
                        var diff = DiffFingerprints(storedFp, discovery.Fingerprint);
                        var packOrderChanged = !SequenceEqualsIgnoreCase(storedFp.ContentPackOrder, discovery.Fingerprint.ContentPackOrder);
                        var activeOrderChanged = !SequenceEqualsIgnoreCase(storedFp.ActiveOrder, discovery.Fingerprint.ActiveOrder);
                        var filesChanged = diff.Changed.Count > 0 || diff.Added.Count > 0 || diff.Removed.Count > 0;

                        if (!filesChanged && !packOrderChanged && !activeOrderChanged)
                        {
                            // cache-hit：指纹完全一致，不解析任何文件，直接从行重建。
                            var rows = _cacheStore.ReadAllRows(versionKey);
                            db = BuildDefDatabase(versionKey, discovery.Packs, rows.Defs.ToArray(), rows.Templates.ToArray(),
                                rows.Patches.ToArray(), discovery.Fingerprint, discovery.InstalledOrActive);
                            updateMode = "cache-hit";
                            _lastParsedFiles = null;
                        }
                        else if (!filesChanged)
                        {
                            // 索引级更新：仅内容包集合/顺序或 activeOrder 变化，不解析 XML。
                            var rows = _cacheStore.ReadAllRows(versionKey);
                            db = BuildDefDatabase(versionKey, discovery.Packs, rows.Defs.ToArray(), rows.Templates.ToArray(),
                                rows.Patches.ToArray(), discovery.Fingerprint, discovery.InstalledOrActive);
                            _cacheStore.UpdateContentPacksAndMeta(versionKey, db, activeModsKnown, "incremental");
                            updateMode = "incremental";
                            _lastParsedFiles = null;
                        }
                        else
                        {
                            // 文件级增量：仅重新解析 changed/added 文件，删 removed 记录，重算索引与 FTS。
                            var changes = BuildFileChanges(discovery, diff);
                            _cacheStore.ApplyFileChanges(versionKey, changes);
                            var rows = _cacheStore.ReadAllRows(versionKey);
                            db = BuildDefDatabase(versionKey, discovery.Packs, rows.Defs.ToArray(), rows.Templates.ToArray(),
                                rows.Patches.ToArray(), discovery.Fingerprint, discovery.InstalledOrActive);
                            _cacheStore.RebuildFts(versionKey, db.EffectiveDefs);
                            if (packOrderChanged || activeOrderChanged)
                                _cacheStore.UpdateContentPacksAndMeta(versionKey, db, activeModsKnown, "incremental");
                            updateMode = "incremental";
                            changedFiles = diff.Changed.Select(f => f.Key).ToList();
                            addedFiles = diff.Added.Select(f => f.Key).ToList();
                            removedFiles = diff.Removed.Select(f => f.Key).ToList();
                            _lastParsedFiles = diff.Changed.Concat(diff.Added).Select(f => f.Key).ToList();
                        }
                    }
                }
                catch (SqliteException)
                {
                    // 缓存操作失败（损坏）→ 全量构建兜底。
                    (db, _) = BuildFromDiscovery(discovery);
                    _cacheStore.WriteFull(versionKey, db, activeModsKnown);
                    updateMode = "full";
                    _lastParsedFiles = AllFileKeys(discovery);
                }
                catch (IOException)
                {
                    (db, _) = BuildFromDiscovery(discovery);
                    _cacheStore.WriteFull(versionKey, db, activeModsKnown);
                    updateMode = "full";
                    _lastParsedFiles = AllFileKeys(discovery);
                }
            }
            else
            {
                // 无缓存存储 / 该版本无缓存 → 全量构建；有存储则写入。
                (db, _) = BuildFromDiscovery(discovery);
                _cacheStore?.WriteFull(versionKey, db, activeModsKnown);
                updateMode = "full";
                _lastParsedFiles = AllFileKeys(discovery);
            }

            sw.Stop();
            _databases[DbCacheKey(versionKey, includeInactive)] = db;
            foreach (var def in db.Defs) _defOwners.TryAdd(def, db);

            return new DefDatabaseState
            {
                Version = db.Version,
                UpdateMode = updateMode,
                GamePackCount = db.Stats.GamePackCount,
                LocalPackCount = db.Stats.LocalPackCount,
                WorkshopPackCount = db.Stats.WorkshopPackCount,
                DefCount = db.Stats.DefCount,
                TemplateCount = db.Stats.TemplateCount,
                PatchOperationCount = db.Stats.PatchOperationCount,
                PatchFileCount = db.Stats.PatchFileCount,
                TypeCount = db.Stats.TypeCount,
                BuildDurationMs = sw.ElapsedMilliseconds,
                ChangedFiles = changedFiles,
                AddedFiles = addedFiles,
                RemovedFiles = removedFiles,
                CachePath = _cacheStore?.CachePath ?? DefaultCachePath(),
                ActiveModsKnown = activeModsKnown
            };
        }
    }

    /// <summary>
    /// 按版本获取数据库（懒初始化；缓存优先——未初始化时走与 Initialize 相同的缓存感知流程：cache-hit / 增量 / 全量）。
    /// 查询固定使用「仅激活内容」（includeInactive=false），不复用含未激活内容的构建结果。
    /// </summary>
    public DefDatabase GetDatabase(string? version = null) => GetDatabase(version, includeInactive: false);

    /// <summary>内部重载：可按 includeInactive 取库（测试用；查询 API 一律走公开的「仅激活」重载）。</summary>
    internal DefDatabase GetDatabase(string? version, bool includeInactive)
    {
        var key = DbCacheKey(ResolveVersionKey(version), includeInactive);
        lock (_gate)
        {
            if (!_databases.TryGetValue(key, out var db))
            {
                if (_cacheStore != null)
                {
                    // 缓存优先：复用 Initialize 的缓存感知流程（有缓存直接加载，无缓存全量构建并写入）。
                    // 注意：C# Monitor 锁可重入，此处嵌套 lock(_gate) 安全。
                    Initialize(version ?? "current", includeInactive);
                    db = _databases[key];
                }
                else
                {
                    // 无缓存存储（测试/纯内存场景）→ 全量构建。
                    db = BuildCore(version ?? "current", includeInactive).Db;
                    _databases[key] = db;
                    // 全量构建解析了全部生效文件，记录以便测试断言（与 Initialize 的 full 路径一致）。
                    _lastParsedFiles = db.Fingerprint.Files.Select(f => f.Key).ToList();
                }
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
    /// 搜索有效 Def。非正则模式在满足加速条件时候选获取走 SQLite（defName LIKE + label FTS5，
    /// type/mod 过滤下推 SQL），候选在内存按既有评分规则排序截断，与内存路径结果完全一致；
    /// 正则模式与不满足加速条件时回退内存线性扫描。API 与错误语义保持不变。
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

        // SQLite 加速路径：候选集（defName LIKE + label FTS，type/mod 下推）是内存全匹配的超集，
        // 候选记录在内存复用同一套评分/过滤/排序，保证两路径结果一致；SQL 异常返回 null 时回退内存。
        if (!useRegex && CanUseSqliteSearch(db.Version, query))
        {
            var candidates = _cacheStore!.SearchDefNames(db.Version, query, type, mod);
            if (candidates != null)
            {
                var candidateDefs = new List<DefRecord>(candidates.Count);
                foreach (var defName in candidates)
                {
                    if (db.EffectiveDefs.TryGetValue(defName, out var def))
                        candidateDefs.Add(def);
                }
                LastSearchMode = "sqlite";
                return ScoreAndRank(candidateDefs, query, useRegex: false, type, modPack, clampedLimit);
            }
        }

        LastSearchMode = "memory";
        return ScoreAndRank(db.EffectiveDefs.Values, query, useRegex, type, modPack, clampedLimit);
    }

    /// <summary>
    /// 对给定 Def 集合评分 + type/mod 过滤 + 排序 + 截断（内存与 SQLite 路径共用，保证同一份评分逻辑）。
    /// </summary>
    private static SearchResult ScoreAndRank(
        IEnumerable<DefRecord> defs, string query, bool useRegex, string? type, ContentPack? modPack, int limit)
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
                if (def.Label != null && regex.IsMatch(def.Label)) score = Math.Max(score, 50);
                if (score > 0) results.Add(new DefSearchMatch(def, score));
            }
        }
        else
        {
            foreach (var def in defs)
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
            Items = results.Take(limit).ToList(),
            Total = results.Count
        };
    }

    /// <summary>
    /// SQLite 加速是否可安全启用：该版本已持久化到缓存 + FTS trigram 可用 + 查询长度 ≥ 3
    /// + 查询为 FTS 安全字符。满足时 defName LIKE + label FTS 候选集是内存全匹配的超集；
    /// 不满足（如 label 查询过短、含 FTS 语法字符）时回退内存，保证结果一致。
    /// </summary>
    private bool CanUseSqliteSearch(string version, string query)
    {
        if (_cacheStore == null) return false;
        if (!_cacheStore.Has(version)) return false;
        if (!_cacheStore.FtsTrigram) return false;
        if (query.Length < 3) return false;
        if (!IsFtsSafeQuery(query)) return false;
        return true;
    }

    /// <summary>查询仅含字母/数字/空格/下划线时，FTS5 MATCH（phrase）等价于字面子串匹配；含其他字符（如 " ( ) * -）时回退内存。</summary>
    private static bool IsFtsSafeQuery(string query)
    {
        foreach (var c in query)
        {
            if (!char.IsLetterOrDigit(c) && c != ' ' && c != '_') return false;
        }
        return true;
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
    // 构建管线：Discover → ParseFiles → BuildDefDatabase
    // ------------------------------------------------------------------

    /// <summary>内容包发现 + 统一排序 + 加载目录 + 生效文件收集（仅 stat，不解析 XML）。</summary>
    internal BuildDiscoveryResult Discover(string? version, bool includeInactive)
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

        // 2. 加载目录与文件收集（仅 stat）。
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

        return new BuildDiscoveryResult
        {
            VersionKey = key,
            Packs = packEntries.Select(e => e.Pack).ToList(),
            Fingerprint = fingerprint,
            ActiveModsKnown = activeModsKnown,
            InstalledOrActive = installedOrActive
        };
    }

    /// <summary>并行解析指定生效文件 → 记录（MayRequire 仅记录；继承注册/索引由 BuildDefDatabase 完成）。</summary>
    internal (List<DefRecord> Defs, List<TemplateRecord> Templates, List<PatchRecord> Patches) ParseFiles(
        BuildDiscoveryResult discovery, IReadOnlyList<FileFingerprint> files)
    {
        var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discovery.Packs) packById[p.PackageId] = p;

        // 并行解析（受 CPU 数约束）；注册在主线程按稳定顺序进行。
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
            .OrderBy(f => packById.TryGetValue(f.PackId, out var p) ? p.LoadOrder : int.MaxValue)
            .ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var defs = new List<DefRecord>();
        var templates = new List<TemplateRecord>();
        var patches = new List<PatchRecord>();

        foreach (var f in orderedFiles)
        {
            if (!parsed.TryGetValue(f.Path, out var doc)) continue;
            var root = doc.Root;
            if (root == null) continue;
            if (!packById.TryGetValue(f.PackId, out var pack)) continue;

            if (f.IsPatch)
            {
                // 补丁解析。
                foreach (var op in root.Elements())
                {
                    if (op.Attribute("Class") == null) continue;
                    var analysis = PatchXpathAnalyzer.Analyze(op);
                    var patch = new PatchRecord
                    {
                        Operation = PatchXpathAnalyzer.ExtractOperationClass(op),
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        XPaths = analysis.XPaths,
                        MatchedDefNames = analysis.DefNames,
                        MatchedTypes = analysis.Types,
                        RawXml = op.ToString()
                    };
                    patches.Add(patch);
                }
                continue;
            }

            // Defs 解析 + 模板解析（seq = 包内文件内节点序号，def/模板共用同一序号以还原文档顺序）。
            var seq = 0;
            foreach (var node in root.Elements())
            {
                // defName：1.5 及以前为属性形式（defName="X"）；1.6 起游戏数据改为直接子元素
                // （<defName>X</defName>）。两种形式都支持，保证真实 1.6 数据（defCount）与旧格式兼容。
                var defName = node.Attribute("defName")?.Value;
                if (string.IsNullOrWhiteSpace(defName))
                {
                    defName = node.Elements()
                        .FirstOrDefault(e => string.Equals(e.Name.LocalName, "defName", StringComparison.OrdinalIgnoreCase))
                        ?.Value?.Trim();
                }
                var name = node.Attribute("Name")?.Value;
                var hasDefName = !string.IsNullOrEmpty(defName);
                var hasName = !string.IsNullOrEmpty(name);
                if (!hasDefName && !hasName) continue;

                var nodeSeq = seq++;
                var ownLabel = node.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "label", StringComparison.OrdinalIgnoreCase))?.Value;
                var parentName = node.Attribute("ParentName")?.Value;
                // 抽象标记属性名：游戏为 Abstract="True"（isAbstract 为历史别名，兼容读取）。
                var abstractAttr = node.Attributes().FirstOrDefault(
                    a => string.Equals(a.Name.LocalName, "Abstract", StringComparison.OrdinalIgnoreCase))
                    ?? node.Attributes().FirstOrDefault(
                        a => string.Equals(a.Name.LocalName, "isAbstract", StringComparison.OrdinalIgnoreCase));
                var isAbstract = string.Equals(abstractAttr?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                var mayRequire = node.Attribute("MayRequire")?.Value;
                var rawXml = node.ToString();

                if (hasDefName)
                {
                    var def = new DefRecord
                    {
                        DefName = defName!,
                        Name = hasName ? name : null,
                        Type = node.Name.LocalName,
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        MayRequire = mayRequire,
                        RawXml = rawXml,
                        Seq = nodeSeq
                    };
                    def.Node = new XElement(node);
                    defs.Add(def);
                }

                if (hasName)
                {
                    var template = new TemplateRecord
                    {
                        Name = name!,
                        DefName = hasDefName ? defName : null,
                        Type = node.Name.LocalName,
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        MayRequire = mayRequire,
                        RawXml = rawXml,
                        Seq = nodeSeq
                    };
                    template.Node = new XElement(node);
                    templates.Add(template);
                }
            }
        }

        return (defs, templates, patches);
    }

    /// <summary>
    /// 纯记录 → 索引（幂等）：继承注册（按 pack loadOrder → file → seq 顺序；sourceKey = packageId + "|" + file；
    /// 同包 Name 重复保留先注册者；MayRequire 未满足不注册）、父链/深度/有效 label、
    /// DefsByDefName/EffectiveDefs/TemplatesByName/DefNamesByType/PatchesByDefName/PatchesByType/Stats。
    /// 加载顺序一律以 packs 参数为准（增量更新时内容包顺序可能已变化）。
    /// </summary>
    internal DefDatabase BuildDefDatabase(
        string version,
        List<ContentPack> packs,
        DefRecord[] defs,
        TemplateRecord[] templates,
        PatchRecord[] patches,
        DefFingerprint fingerprint,
        HashSet<string> installedOrActive)
    {
        var packsByPackageId = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs) packsByPackageId[pack.PackageId] = pack;

        // 1. 继承注册：def 与模板统一按 (pack loadOrder, file, seq) 排序；同节点（def+模板）共享 seq，def 在前。
        var events = new List<(ContentPack Pack, string File, int Seq, DefRecord? Def, TemplateRecord? Template)>();
        foreach (var def in defs)
            events.Add((LoadOrderedPack(def.Pack, packsByPackageId), def.File, def.Seq, def, null));
        foreach (var template in templates)
            events.Add((LoadOrderedPack(template.Pack, packsByPackageId), template.File, template.Seq, null, template));
        events.Sort(static (a, b) =>
        {
            var byLoad = a.Pack.LoadOrder.CompareTo(b.Pack.LoadOrder);
            if (byLoad != 0) return byLoad;
            var byFile = string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
            if (byFile != 0) return byFile;
            var bySeq = a.Seq.CompareTo(b.Seq);
            if (bySeq != 0) return bySeq;
            return a.Def != null ? 0 : 1; // 同节点 def 在前
        });

        var resolver = new XmlInheritanceResolver();
        var inheritLookup = new Dictionary<(string Name, string SourceKey), List<object>>(CaseInsensitivePairComparer.Instance);

        for (int i = 0; i < events.Count;)
        {
            var head = events[i];
            var sourceKey = head.Pack.PackageId + "|" + head.File;
            var nodeKey = sourceKey + "\u0000" + head.Seq;

            DefRecord? def = head.Def;
            TemplateRecord? template = head.Template;
            int j = i + 1;
            while (j < events.Count)
            {
                var next = events[j];
                if (!(next.Pack.PackageId + "|" + next.File + "\u0000" + next.Seq).Equals(nodeKey, StringComparison.Ordinal)) break;
                if (next.Def != null) def = next.Def;
                if (next.Template != null) template = next.Template;
                j++;
            }

            // 继承注册：MayRequire 未满足不注册；有 Name 或 ParentName 才注册（与全量解析一致）。
            var hasName = def?.Name != null || template != null;
            var parentName = def?.ParentName ?? template?.ParentName;
            var mayRequire = def?.MayRequire ?? template?.MayRequire;
            if (MayRequireMet(mayRequire, installedOrActive) && (hasName || !string.IsNullOrEmpty(parentName)))
            {
                var name = def?.Name ?? template?.Name ?? string.Empty;
                resolver.Register(name, parentName, head.Pack.LoadOrder, head.Pack.PackageId, sourceKey, node: null,
                    def?.RawXml ?? template!.RawXml);
                if (hasName)
                {
                    var lookupKey = (name, sourceKey);
                    if (!inheritLookup.TryGetValue(lookupKey, out var recs))
                    {
                        recs = new List<object>();
                        inheritLookup[lookupKey] = recs;
                    }
                    if (def != null) recs.Add(def);
                    if (template != null) recs.Add(template);
                }
            }
            i = j;
        }

        // 2. 父链/深度/有效 label（轻量，不解析 XML；父节点选择与 Resolver 合并一致）。
        var labelMemo = new Dictionary<(string Name, string SourceKey), string?>(CaseInsensitivePairComparer.Instance);
        var visiting = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        foreach (var def in defs)
        {
            def.ParentChain = ComputeParentChain(def, resolver, inheritLookup, packsByPackageId);
            def.InheritanceDepth = def.ParentChain.Count;
            def.Label = ComputeLabel(def, resolver, inheritLookup, labelMemo, visiting, packsByPackageId);
        }
        foreach (var template in templates)
        {
            template.Label = ComputeLabel(template, resolver, inheritLookup, labelMemo, visiting, packsByPackageId);
        }

        // 3. 索引构建。
        var defsByDefName = new Dictionary<string, List<DefRecord>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < defs.Length; i++)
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
                .OrderBy(x => LoadOrderOf(x.d.Pack, packsByPackageId))
                .ThenBy(x => x.d.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.idx)
                .Select(x => x.d)
                .ToList();
        }

        var effectiveDefs = new Dictionary<string, DefRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var (defName, list) in defsByDefName)
            effectiveDefs[defName] = list[list.Count - 1];

        var templatesByName = new Dictionary<string, List<TemplateRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in templates)
        {
            if (!templatesByName.TryGetValue(template.Name, out var list))
            {
                list = new List<TemplateRecord>();
                templatesByName[template.Name] = list;
            }
            list.Add(template);
        }
        foreach (var (name, list) in templatesByName)
            templatesByName[name] = list.OrderBy(t => LoadOrderOf(t.Pack, packsByPackageId)).ToList();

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

        var patchesByDefName = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);
        var patchesByType = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in patches)
        {
            foreach (var defName in patch.MatchedDefNames)
            {
                if (!patchesByDefName.TryGetValue(defName, out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByDefName[defName] = list;
                }
                list.Add(patch);
            }
            foreach (var t in patch.MatchedTypes)
            {
                if (!patchesByType.TryGetValue(t, out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByType[t] = list;
                }
                list.Add(patch);
            }
        }

        var stats = new DefDatabaseStats
        {
            GamePackCount = packs.Count(p => p.Kind == DefSourceKind.Game),
            LocalPackCount = packs.Count(p => p.Kind == DefSourceKind.Local),
            WorkshopPackCount = packs.Count(p => p.Kind == DefSourceKind.Workshop),
            DefCount = effectiveDefs.Count,
            TemplateCount = templates.Length,
            PatchOperationCount = patches.Length,
            PatchFileCount = fingerprint.Files.Count(f => f.IsPatch),
            TypeCount = defNamesByType.Count
        };

        return new DefDatabase
        {
            Version = version,
            ContentPacks = packs,
            Defs = defs.ToList(),
            Templates = templates.ToList(),
            Patches = patches.ToList(),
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
    }

    /// <summary>BuildCore = Discover + ParseFiles + BuildDefDatabase（供 GetDatabase 懒加载复用）。</summary>
    internal (DefDatabase Db, bool ActiveModsKnown) BuildCore(string? version, bool includeInactive)
    {
        var discovery = Discover(version, includeInactive);
        return BuildFromDiscovery(discovery);
    }

    private (DefDatabase Db, bool ActiveModsKnown) BuildFromDiscovery(BuildDiscoveryResult discovery)
    {
        var (defs, templates, patches) = ParseFiles(discovery, discovery.Fingerprint.Files);
        var db = BuildDefDatabase(discovery.VersionKey, discovery.Packs, defs.ToArray(), templates.ToArray(), patches.ToArray(),
            discovery.Fingerprint, discovery.InstalledOrActive);
        foreach (var def in db.Defs) _defOwners.TryAdd(def, db);
        return (db, discovery.ActiveModsKnown);
    }

    // ------------------------------------------------------------------
    // 增量 diff
    // ------------------------------------------------------------------

    private static FileDiff DiffFingerprints(StoredFingerprint stored, DefFingerprint current)
    {
        var storedFiles = new Dictionary<(string PackId, string File), FileFingerprint>(PackFileComparer.Instance);
        foreach (var f in stored.Files) storedFiles[(f.PackId, f.Key)] = f;
        var currentFiles = new Dictionary<(string PackId, string File), FileFingerprint>(PackFileComparer.Instance);
        foreach (var f in current.Files) currentFiles[(f.PackId, f.Key)] = f;

        var changed = new List<FileFingerprint>();
        var added = new List<FileFingerprint>();
        foreach (var f in current.Files)
        {
            // 按 (packId, 相对路径) 对比；length/mtime 任一不同 = changed；当前有旧无 = added。
            if (!storedFiles.TryGetValue((f.PackId, f.Key), out var old)) added.Add(f);
            else if (old.Length != f.Length || old.MtimeUtcTicks != f.MtimeUtcTicks) changed.Add(f);
        }
        var removed = new List<FileFingerprint>();
        foreach (var f in stored.Files)
        {
            if (!currentFiles.ContainsKey((f.PackId, f.Key))) removed.Add(f);
        }
        return new FileDiff(changed, added, removed);
    }

    private List<FileChange> BuildFileChanges(BuildDiscoveryResult discovery, FileDiff diff)
    {
        var filesToParse = new List<FileFingerprint>();
        filesToParse.AddRange(diff.Changed);
        filesToParse.AddRange(diff.Added);

        var changes = new List<FileChange>();
        if (filesToParse.Count > 0)
        {
            var (defs, templates, patches) = ParseFiles(discovery, filesToParse);

            var defsByFile = new Dictionary<(string PackId, string File), List<DefRecord>>(PackFileComparer.Instance);
            foreach (var d in defs)
            {
                if (!defsByFile.TryGetValue((d.Pack.PackageId, d.File), out var list))
                {
                    list = new List<DefRecord>();
                    defsByFile[(d.Pack.PackageId, d.File)] = list;
                }
                list.Add(d);
            }
            var templatesByFile = new Dictionary<(string PackId, string File), List<TemplateRecord>>(PackFileComparer.Instance);
            foreach (var t in templates)
            {
                if (!templatesByFile.TryGetValue((t.Pack.PackageId, t.File), out var list))
                {
                    list = new List<TemplateRecord>();
                    templatesByFile[(t.Pack.PackageId, t.File)] = list;
                }
                list.Add(t);
            }
            var patchesByFile = new Dictionary<(string PackId, string File), List<PatchRecord>>(PackFileComparer.Instance);
            foreach (var p in patches)
            {
                if (!patchesByFile.TryGetValue((p.Pack.PackageId, p.File), out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByFile[(p.Pack.PackageId, p.File)] = list;
                }
                list.Add(p);
            }

            var addedKeys = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
            foreach (var f in diff.Added) addedKeys.Add((f.PackId, f.Key));

            foreach (var f in filesToParse)
            {
                changes.Add(new FileChange
                {
                    PackId = f.PackId,
                    File = f.Key,
                    Kind = addedKeys.Contains((f.PackId, f.Key)) ? ChangeKind.Added : ChangeKind.Changed,
                    Fingerprint = f,
                    Defs = defsByFile.GetValueOrDefault((f.PackId, f.Key)) ?? new List<DefRecord>(),
                    Templates = templatesByFile.GetValueOrDefault((f.PackId, f.Key)) ?? new List<TemplateRecord>(),
                    Patches = patchesByFile.GetValueOrDefault((f.PackId, f.Key)) ?? new List<PatchRecord>()
                });
            }
        }

        foreach (var f in diff.Removed)
        {
            changes.Add(new FileChange { PackId = f.PackId, File = f.Key, Kind = ChangeKind.Removed });
        }
        return changes;
    }

    private static bool SequenceEqualsIgnoreCase(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static List<string> AllFileKeys(BuildDiscoveryResult discovery)
        => discovery.Fingerprint.Files.Select(f => f.Key).ToList();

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

            // 同名相对路径（相对加载目录根）高优先级目录优先：保留第一个出现的；统一用 "/" 分隔（规范约定）。
            var key = Path.GetRelativePath(folderPath, absPath).Replace('\\', '/');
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

    private static ContentPack LoadOrderedPack(ContentPack pack, Dictionary<string, ContentPack> packsByPackageId)
        => packsByPackageId.TryGetValue(pack.PackageId, out var resolved) ? resolved : pack;

    private static int LoadOrderOf(ContentPack pack, Dictionary<string, ContentPack> packsByPackageId)
        => LoadOrderedPack(pack, packsByPackageId).LoadOrder;

    private static int GetLoadOrder(object record, Dictionary<string, ContentPack> packsByPackageId) => record switch
    {
        DefRecord d => LoadOrderOf(d.Pack, packsByPackageId),
        TemplateRecord t => LoadOrderOf(t.Pack, packsByPackageId),
        _ => 0
    };

    private static List<string> ComputeParentChain(
        object record, XmlInheritanceResolver resolver,
        Dictionary<(string Name, string SourceKey), List<object>> lookup,
        Dictionary<string, ContentPack> packsByPackageId)
    {
        var chain = new List<string>();
        if (GetParentName(record) is not { } parentName) return chain;

        var visited = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        object current = record;
        while (GetParentName(current) is { } currentParentName)
        {
            var best = resolver.GetBestParentFor(currentParentName, GetLoadOrder(current, packsByPackageId));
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
        HashSet<(string Name, string SourceKey)> visiting,
        Dictionary<string, ContentPack> packsByPackageId)
    {
        if (GetOwnLabel(record) is { } own) return own;
        if (GetParentName(record) is not { } parentName) return null;

        var best = resolver.GetBestParentFor(parentName, GetLoadOrder(record, packsByPackageId));
        if (best == null || string.IsNullOrEmpty(best.Name)) return null;
        var parent = FindParentRecord(best.Name, best.SourceKey, lookup);
        if (parent == null) return null;

        var key = (best.Name, best.SourceKey);
        if (memo.TryGetValue(key, out var cached)) return cached;
        if (!visiting.Add(key)) return null; // 环：停止向上
        var label = ComputeLabel(parent, resolver, lookup, memo, visiting, packsByPackageId);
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

    /// <summary>Discover 的结果：内容包 + 指纹 + MayRequire 判定集合。</summary>
    internal sealed record BuildDiscoveryResult
    {
        /// <summary>"major.minor"。</summary>
        public required string VersionKey { get; init; }

        public required List<ContentPack> Packs { get; init; }

        public required DefFingerprint Fingerprint { get; init; }

        public required bool ActiveModsKnown { get; init; }

        /// <summary>「已安装或激活」packageId 集合（MayRequire 判定用）。</summary>
        public required HashSet<string> InstalledOrActive { get; init; }
    }

    private sealed record FileDiff(List<FileFingerprint> Changed, List<FileFingerprint> Added, List<FileFingerprint> Removed);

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

    private sealed class PackFileComparer : IEqualityComparer<(string PackId, string File)>
    {
        public static readonly PackFileComparer Instance = new();

        public bool Equals((string PackId, string File) x, (string PackId, string File) y)
            => string.Equals(x.PackId, y.PackId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string PackId, string File) obj)
            => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PackId) * 397
               ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.File);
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
