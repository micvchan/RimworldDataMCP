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

    /// <summary>recompute 阶段并行上限：扩展性测试表明 8~16 线程已达收益平台，32 线程因争用不升反降。</summary>
    private const int RecomputeMaxParallelism = 16;

    private readonly RimworldLocator _locator;
    private readonly ModCatalogService _catalog;
    private readonly DefCacheStore? _cacheStore;
    private readonly object _gate = new();
    private readonly Dictionary<string, DefDatabase> _databases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<DefRecord, DefDatabase> _defOwners = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<string>? _lastParsedFiles;
    /// <summary>最近一次 Discover 结果：惰性加载语言时按需重解析该语言文件（重启后贡献未保留时）。</summary>
    private BuildDiscoveryResult? _lastDiscovery;

    public DefCatalogService(RimworldLocator locator, ModCatalogService catalog, DefCacheStore? cacheStore = null)
    {
        _locator = locator;
        _catalog = catalog;
        _cacheStore = cacheStore;
        // 透传 DefCacheStore 分块写入计时，与 initialize 各阶段日志同源（[perf] 前缀）。
        if (cacheStore != null) cacheStore.PerfSink = Perf;
    }

    /// <summary>阶段级性能日志观察者（测试可注入以实时接收进度行；写 stderr 不干扰 MCP stdout
    /// JSON-RPC）。冒烟测试/真实环境性能测试挂起或超时时，可用 [perf] 行定位到具体阶段
    /// （discover/parse/index/recompute/cacheWrite/total）。</summary>
    public Action<string>? PerfSink { get; set; }

    private void Perf(string message)
    {
        // 始终写 stderr：stderr 在 dotnet test -v n 下实时透传，进度可见；测试也可经 PerfSink 额外订阅。
        var line = $"[perf] {DateTime.Now:HH:mm:ss.fff} {message}";
        Console.Error.WriteLine(line);
        PerfSink?.Invoke(line);
    }

    /// <summary>缓存键 = 版本 + includeInactive（内存库与 SQLite 行共用同一键：
    /// 「仅激活」与「含未激活」两种模式分开缓存，互不覆盖；查询固定走「仅激活」键，避免复用含未激活内容的构建结果）。</summary>
    private static string DbCacheKey(string versionKey, bool includeInactive)
        => includeInactive ? versionKey + "#inactive" : versionKey;

    /// <summary>本次 Initialize 实际解析的文件相对路径（cache-hit / 索引级更新为 null；全量为全部文件键）。</summary>
    internal IReadOnlyList<string>? LastParsedFiles => _lastParsedFiles;

    /// <summary>
    /// 初始化指定版本的 Def 数据库：缓存命中直接加载（cache-hit），文件级变化增量更新（incremental），
    /// 未命中/损坏/forceRefresh 全量构建并写入缓存（full）。
    /// </summary>
    public DefDatabaseState Initialize(string? version = null, bool includeInactive = false, bool forceRefresh = false)
    {
        lock (_gate)
        {
            var timings = new BuildTimings();
            Perf($"initialize start version={version ?? "current"} includeInactive={includeInactive} forceRefresh={forceRefresh}");
            var discovery = timings.Measure(ref timings.DiscoverMs, () => Discover(version, includeInactive));
            _lastDiscovery = discovery;
            var tarLangCount = discovery.LanguageDirs.Count(d => d.TarPath != null);
            Perf($"discover done {timings.DiscoverMs}ms files={discovery.Fingerprint.Files.Count} packs={discovery.Packs.Count} langDirs={discovery.LanguageDirs.Count} tarLangs={tarLangCount}");
            var versionKey = discovery.VersionKey;
            // SQLite 缓存键与内存键一致（版本 + 模式）：两种模式分开缓存，互不覆盖。
            var cacheKey = DbCacheKey(versionKey, includeInactive);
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
                (db, _) = BuildFromDiscovery(discovery, timings);
                Perf($"cacheWrite start（forceRefresh 全量）");
                timings.Measure(ref timings.CacheWriteMs, () => { _cacheStore?.WriteFull(cacheKey, db, activeModsKnown); });
                Perf($"cacheWrite done {timings.CacheWriteMs}ms");
                updateMode = "full";
                _lastParsedFiles = AllFileKeys(discovery);
            }
            else if (TryReuseInMemoryDatabase(versionKey, includeInactive, discovery, out db, out updateMode))
            {
                // 内存命中（P0-2）：指纹与上次构建完全一致 → 直接复用内存库，跳过 SQLite 读与索引重建。
            }
            else if (_cacheStore != null && _cacheStore.Has(cacheKey))
            {
                try
                {
                    var storedFp = timings.Measure(ref timings.CacheReadMs, () => _cacheStore.TryReadStoredFingerprint(cacheKey));
                    if (storedFp == null)
                    {
                        // 缓存存在但指纹不可读（损坏/schema 不兼容）→ 全量重建。
                        (db, _) = BuildFromDiscovery(discovery, timings);
                        timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.WriteFull(cacheKey, db, activeModsKnown));
                        updateMode = "full";
                        _lastParsedFiles = AllFileKeys(discovery);
                    }
                    else
                    {
                        var diff = timings.Measure(ref timings.DiffMs, () => DiffFingerprints(storedFp, discovery.Fingerprint));
                        var packOrderChanged = !SequenceEqualsIgnoreCase(storedFp.ContentPackOrder, discovery.Fingerprint.ContentPackOrder);
                        var activeOrderChanged = !SequenceEqualsIgnoreCase(storedFp.ActiveOrder, discovery.Fingerprint.ActiveOrder);
                        var filesChanged = diff.Changed.Count > 0 || diff.Added.Count > 0 || diff.Removed.Count > 0;

                        if (!filesChanged && !packOrderChanged && !activeOrderChanged)
                        {
                            // cache-hit：指纹完全一致，不解析任何文件，直接从行重建。
                            Perf("cacheRead start（cache-hit）");
                            var rows = timings.Measure(ref timings.CacheReadMs, () => _cacheStore.ReadAllRows(cacheKey));
                            db = timings.Measure(ref timings.IndexMs, () => BuildDefDatabase(versionKey, discovery.Packs, rows.Defs.ToArray(), rows.Templates.ToArray(),
                                rows.Patches.ToArray(), discovery.Fingerprint, discovery.InstalledOrActive, rows.Localization,
                                patchRecompute: null));
                            Perf($"index done {timings.IndexMs}ms defCount={db.Stats.DefCount}（cache-hit）");
                            updateMode = "cache-hit";
                            _lastParsedFiles = null;
                        }
                        else if (!filesChanged)
                        {
                            // 索引级更新：仅内容包集合/顺序或 activeOrder 变化，不解析 XML。
                            Perf("cacheRead start（索引级更新）");
                            var rows = timings.Measure(ref timings.CacheReadMs, () => _cacheStore.ReadAllRows(cacheKey));
                            db = timings.Measure(ref timings.IndexMs, () => BuildDefDatabase(versionKey, discovery.Packs, rows.Defs.ToArray(), rows.Templates.ToArray(),
                                rows.Patches.ToArray(), discovery.Fingerprint, discovery.InstalledOrActive, rows.Localization,
                                patchRecompute: null));
                            Perf($"index done {timings.IndexMs}ms defCount={db.Stats.DefCount}（索引级更新）");
                            timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.UpdateContentPacksAndMeta(cacheKey, db, activeModsKnown, "incremental"));
                            updateMode = "incremental";
                            _lastParsedFiles = null;
                        }
                        else
                        {
                            // 文件级增量：仅重新解析 changed/added 文件，删 removed 记录，重算索引。
                            var (changes, _) = BuildFileChanges(discovery, diff, timings);
                            Perf($"parse done {timings.ParseMs}ms changes={changes.Count}（文件级增量）");
                            var languageChanged = changes.Any(c => c.FileKind == FileKind.Languages);
                            timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.ApplyFileChanges(cacheKey, changes));
                            var patchRecompute = BuildIncrementalPatchRecompute(changes);

                            // ①（P0-3）内存 record 集套用：语言文件未变且内存有上一构建时，以它为基删旧加新
                            // （跳过 ReadAllRows 全量行读取 ~1.9s）；语言文件变了 → 回退 ReadAllRows 取
                            // def/模板/补丁，本地化改由 ParseAllLanguages 重解析全部语言文件后内存合并
                            // （SQLite 不再存 raw 贡献行、不再 SQL 重算生效，WriteLocalization 落库内存结果）。
                            DefRecord[] defs;
                            TemplateRecord[] templates;
                            PatchRecord[] patches;
                            LocalizationBuildData localization;
                            var reusedPrevDb = _databases.TryGetValue(DbCacheKey(versionKey, includeInactive), out var prevDb)
                                               && !languageChanged;
                            if (reusedPrevDb)
                            {
                                Perf("cacheRead start（内存复用：跳过 ReadAllRows）");
                                (defs, templates, patches) = ApplyIncrementalChanges(prevDb!, changes);
                                localization = ReuseLocalizationBuildData(prevDb!);
                            }
                            else
                            {
                                var rows = timings.Measure(ref timings.CacheReadMs, () => _cacheStore.ReadAllRows(cacheKey));
                                defs = rows.Defs.ToArray();
                                templates = rows.Templates.ToArray();
                                patches = rows.Patches.ToArray();
                                localization = languageChanged ? ParseAllLanguages(discovery) : rows.Localization;
                            }

                            db = timings.Measure(ref timings.IndexMs, () => BuildDefDatabase(versionKey, discovery.Packs, defs, templates, patches,
                                discovery.Fingerprint, discovery.InstalledOrActive, localization, patchRecompute));
                            if (reusedPrevDb && changes.Any(c => c.Templates is { Count: > 0 }))
                            {
                                // 内存复用共享 DefRecord：模板（含父模板）变化会改变继承链，失效全部 Resolved 缓存。
                                foreach (var def in db.Defs) def.Resolved = null;
                            }
                            // ②（P0-4）定向补丁索引更新：只重写关联变化的补丁，替代 RebuildPatchIndex 全量重写
                            // （8k+ 补丁重写 ~0.9s）。patch_id 缺失（旧数据）时回退全量重写。
                            if (patchRecompute.AffectedPatchIds is { Count: > 0 } affectedIds)
                            {
                                var affected = db.Patches.Where(p => affectedIds.ContainsKey(p.PatchId)).ToList();
                                if (affected.All(p => p.PatchId > 0))
                                    timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.UpdatePatchAssociations(cacheKey, affected));
                                else
                                    timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.RebuildPatchIndex(cacheKey, db.Patches));
                            }
                            // ③ 本地化生效行落库：语言文件变化时以内存合并结果为准（SQLite 无 raw/重算路径）。
                            if (languageChanged)
                                timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.WriteLocalization(cacheKey, db.Localization));
                            Perf($"index done {timings.IndexMs}ms defCount={db.Stats.DefCount}（文件级增量，delta recompute）");
                            if (packOrderChanged || activeOrderChanged)
                                timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.UpdateContentPacksAndMeta(cacheKey, db, activeModsKnown, "incremental"));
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
                    (db, _) = BuildFromDiscovery(discovery, timings);
                    timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.WriteFull(cacheKey, db, activeModsKnown));
                    updateMode = "full";
                    _lastParsedFiles = AllFileKeys(discovery);
                }
                catch (IOException)
                {
                    (db, _) = BuildFromDiscovery(discovery, timings);
                    timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.WriteFull(cacheKey, db, activeModsKnown));
                    updateMode = "full";
                    _lastParsedFiles = AllFileKeys(discovery);
                }
            }
            else
            {
                // 无缓存存储 / 该版本无缓存 → 全量构建；有存储则写入。
                (db, _) = BuildFromDiscovery(discovery, timings);
                if (_cacheStore != null)
                    timings.Measure(ref timings.CacheWriteMs, () => _cacheStore.WriteFull(cacheKey, db, activeModsKnown));
                updateMode = "full";
                _lastParsedFiles = AllFileKeys(discovery);
            }

            sw.Stop();
            _databases[DbCacheKey(versionKey, includeInactive)] = db;
            // 索引器赋值（非 TryAdd）：内存增量复用共享 DefRecord 时须重映射到新库，避免继承解析走旧库。
            foreach (var def in db.Defs) _defOwners[def] = db;
            Perf($"initialize done updateMode={updateMode} totalMs={sw.ElapsedMilliseconds} defCount={db.Stats.DefCount} "
                 + $"timings[discover={timings.DiscoverMs} parse={timings.ParseMs} index={timings.IndexMs} "
                 + $"cacheRead={timings.CacheReadMs} cacheWrite={timings.CacheWriteMs} diff={timings.DiffMs}]");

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
                LanguageCount = db.Stats.LanguageCount,
                KeyedCount = db.Stats.KeyedCount,
                DefInjectedCount = db.Stats.DefInjectedCount,
                BuildDurationMs = sw.ElapsedMilliseconds,
                Timings = timings,
                ChangedFiles = changedFiles,
                AddedFiles = addedFiles,
                RemovedFiles = removedFiles,
                CachePath = _cacheStore?.CachePath ?? DefaultCachePath(),
                DatabaseSizeBytes = GetDatabaseSizeBytes(_cacheStore?.CachePath ?? DefaultCachePath()),
                ActiveModsKnown = activeModsKnown
            };
        }
    }

    /// <summary>
    /// 内存命中（P0-2）：`_databases` 中已有该键的库且指纹与本次 Discover 完全一致（文件 stat /
    /// 内容包顺序 / 激活顺序均未变）→ 直接复用，跳过 SQLite 读与索引重建。要求缓存健康（Has），
    /// 保留「缓存文件损坏/缺失 → 全量重建」的既有语义。返回 true 时 db/updateMode 已赋值。
    /// </summary>
    private bool TryReuseInMemoryDatabase(
        string versionKey, bool includeInactive, BuildDiscoveryResult discovery,
        out DefDatabase db, out string updateMode)
    {
        db = null!;
        updateMode = null!;
        if (_cacheStore == null || !_cacheStore.Has(DbCacheKey(versionKey, includeInactive))) return false;
        if (!_databases.TryGetValue(DbCacheKey(versionKey, includeInactive), out var memDb)) return false;
        if (FingerprintChanged(memDb.Fingerprint, discovery.Fingerprint)) return false;
        db = memDb;
        updateMode = "cache-hit";
        Perf("cache-hit（内存复用：指纹未变，跳过 SQLite 读与索引重建）");
        return true;
    }

    /// <summary>内存库指纹 vs 当前 Discover 指纹：文件 stat / 内容包顺序 / 激活顺序任一变化即返回 true。</summary>
    private static bool FingerprintChanged(DefFingerprint mem, DefFingerprint current)
    {
        if (!SequenceEqualsIgnoreCase(mem.ContentPackOrder, current.ContentPackOrder)) return true;
        if (!SequenceEqualsIgnoreCase(mem.ActiveOrder, current.ActiveOrder)) return true;
        var stored = new StoredFingerprint
        {
            ContentPackOrder = mem.ContentPackOrder,
            ActiveOrder = mem.ActiveOrder,
            Files = mem.Files
        };
        var diff = DiffFingerprints(stored, current);
        return diff.Changed.Count > 0 || diff.Added.Count > 0 || diff.Removed.Count > 0;
    }

    /// <summary>
    /// 按版本获取数据库（懒初始化；缓存优先——未初始化时走与 Initialize 相同的缓存感知流程：cache-hit / 增量 / 全量）。
    /// 查询默认使用「仅激活内容」（includeInactive=false）；查询方法均支持 includeInactive=true
    /// 显式读取含未激活内容的构建结果（对应 Initialize 的 includeInactive 模式缓存）。
    /// </summary>
    public DefDatabase GetDatabase(string? version = null) => GetDatabase(version, includeInactive: false);

    /// <summary>内部重载：可按 includeInactive 取库（查询方法按各自 includeInactive 参数透传）。</summary>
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
                    $"未找到 Def: '{trimmed}'（存在但类型为 {string.Join("、", otherTypes)}，与指定类型 '{type.Trim()}' 不匹配）。可先用 search_defs 搜索。",
                    hints: new[] { new ToolErrorHint("search_defs", new { query = trimmed }, "按名称搜索 Def") });
            }
            throw new ToolErrorException(
                "def_not_found",
                $"未找到 Def: '{trimmed}'（类型 '{type.Trim()}'）。可先用 search_defs 搜索。",
                hints: new[] { new ToolErrorHint("search_defs", new { query = trimmed }, "按名称搜索 Def") });
        }

        var matches = db.EffectiveDefs
            .Where(kv => string.Equals(kv.Key.DefName, trimmed, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value)
            .ToList();
        if (matches.Count == 0)
        {
            throw new ToolErrorException(
                "def_not_found",
                $"未找到 Def: '{trimmed}'。可先用 search_defs 搜索。",
                hints: new[] { new ToolErrorHint("search_defs", new { query = trimmed }, "按名称搜索 Def") });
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
            $"未找到 Def: '{defName}'。可先用 search_defs 搜索。",
            hints: new[] { new ToolErrorHint("search_defs", new { query = defName }, "按名称搜索 Def") });
    }

    /// <summary>
    /// 按 defName 返回可能影响该 Def 的补丁：defName 级（xpath defName 谓词）在前，
    /// type 级（xpath 指向 Def 类型）在后，始终返回。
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
            typeLevel = tl.Where(p => p.MatchedDefNames.Count == 0 && !inDefName.Contains(p)).ToArray();
        }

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
            TypeLevelCount = typeLevel.Length
        };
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
    // 本地化查询 API（阶段三）
    // ------------------------------------------------------------------

    /// <summary>全部已加载语言（按 folderName 排序）；mod 非空时仅保留含该来源语言目录的语言。</summary>
    public IReadOnlyList<LanguageRecord> GetLanguages(string? version, string? mod = null, bool includeInactive = false)
    {
        var db = GetDatabase(version, includeInactive);
        if (string.IsNullOrWhiteSpace(mod))
            return db.Localization.Languages;

        var pack = MatchContentPack(db.ContentPacks, mod);
        if (pack == null)
        {
            throw new ToolErrorException(
                "mod_not_found",
                $"未找到内容包: '{mod}'。可先用 list_mods 查看全部包名与目录名。",
                hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
        }
        return db.Localization.Languages
            .Where(l => l.Dirs.Any(d => IsSamePack(d.Pack, pack)))
            .ToList();
    }

    /// <summary>Def 的翻译后 label/description（回退链：目标语言注入 → 默认语言注入 → 原始值）。</summary>
    public (string? Label, string? Description) GetTranslatedLabelAndDescription(DefRecord def, string? version, string? language, bool includeInactive = false)
    {
        lock (_gate)
        {
            var db = GetDatabase(version, includeInactive);
            var lang = ResolveLanguage(version, language, includeInactive);
            if (lang != null) EnsureLanguageLoaded(db, lang);
            return (TranslatedLabel(def, lang, db.Localization), TranslatedDescription(def, lang, db.Localization));
        }
    }

    /// <summary>
    /// 解析语言：显式 language 参数（friendlyNameEnglish，忽略大小写）优先；否则激活语言
    /// （Prefs.xml 的 langFolderName，按 folderName 匹配）；均无效回退默认语言。无任何已加载语言时返回 null。
    /// </summary>
    public LanguageRecord? ResolveLanguage(string? version, string? language, bool includeInactive = false)
    {
        var db = GetDatabase(version, includeInactive);
        if (db.Localization.Languages.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(language))
            {
                throw new ToolErrorException(
                    "language_not_found",
                    $"未找到语言: '{language}'（当前没有任何已加载的语言，请先加载含 Languages 目录的内容包）。",
                    hints: new[] { new ToolErrorHint("list_languages", new { }, "列出所有已加载语言") });
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(language))
        {
            var lang = db.Localization.Languages.FirstOrDefault(l =>
                MatchesLanguageIdentifier(l, language.Trim()));
            if (lang == null)
            {
                throw new ToolErrorException(
                    "language_not_found",
                    $"未找到语言: '{language}'。",
                    hints: new[] { new ToolErrorHint("list_languages", new { }, "列出所有已加载语言") });
            }
            return lang;
        }

        var prefs = ReadPrefsLanguage();
        if (prefs != null && db.Localization.ByFolderName.TryGetValue(prefs, out var byFolder))
            return byFolder;
        return db.Localization.DefaultLanguage ?? db.Localization.Languages[0];
    }

    /// <summary>激活语言（Prefs 指定且已加载 → "prefs"；否则默认语言 → "default"；无语言 → ("none", null)）。</summary>
    public (LanguageRecord? Language, string Source) GetActiveLanguage(string? version, bool includeInactive = false)
    {
        var db = GetDatabase(version, includeInactive);
        if (db.Localization.Languages.Count == 0) return (null, "none");
        var prefs = ReadPrefsLanguage();
        if (prefs != null && db.Localization.ByFolderName.TryGetValue(prefs, out var byFolder))
            return (byFolder, "prefs");
        return (db.Localization.DefaultLanguage ?? db.Localization.Languages[0], "default");
    }

    /// <summary>语言标识匹配：friendlyNameEnglish / folderName / legacyFolderName 任一命中（忽略大小写）。
    /// tar 官方语言包友好名为 LanguageInfo.xml 值（如 "Simplified Chinese"），legacy 名兼容既有 "ChineseSimplified" 查询。</summary>
    private static bool MatchesLanguageIdentifier(LanguageRecord lang, string identifier)
    {
        if (string.Equals(lang.FriendlyNameEnglish, identifier, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(lang.FolderName, identifier, StringComparison.OrdinalIgnoreCase)) return true;
        return lang.LegacyFolderName != null
               && string.Equals(lang.LegacyFolderName, identifier, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按字符串搜索指定语言的 Keyed 生效条目：key 精确 100 / 前缀 80 / 包含 60 / value 包含 40；
    /// useRegex=true 时按正则匹配 key（50）/value（25），无效正则抛 invalid_regex。</summary>
    public (List<KeyedSearchMatch> Items, int Total) SearchKeyed(string query, string? version, LanguageRecord lang, int limit, int offset = 0, bool useRegex = false, bool includeInactive = false)
    {
        lock (_gate)
        {
            var db = GetDatabase(version, includeInactive);
            EnsureLanguageLoaded(db, lang);
            var langId = lang.FolderName.ToLowerInvariant();
            var results = new List<KeyedSearchMatch>();
            if (db.Localization.KeyedByLang.TryGetValue(langId, out var map))
            {
                if (useRegex)
                {
                    var regex = CompileRegex(query);
                    foreach (var (key, entry) in map)
                    {
                        var score = 0;
                        if (regex.IsMatch(key)) score = Math.Max(score, 50);
                        if (regex.IsMatch(entry.Value)) score = Math.Max(score, 25);
                        if (score > 0) results.Add(new KeyedSearchMatch(entry, score));
                    }
                }
                else
                {
                    foreach (var (key, entry) in map)
                    {
                        var score = 0;
                        if (key.Equals(query, StringComparison.OrdinalIgnoreCase)) score = 100;
                        else if (key.StartsWith(query, StringComparison.OrdinalIgnoreCase)) score = 80;
                        else if (key.Contains(query, StringComparison.OrdinalIgnoreCase)) score = 60;
                        else if (entry.Value.Contains(query, StringComparison.OrdinalIgnoreCase)) score = 40;
                        if (score > 0) results.Add(new KeyedSearchMatch(entry, score));
                    }
                }
            }

            results.Sort((a, b) =>
            {
                var byScore = b.Score.CompareTo(a.Score);
                if (byScore != 0) return byScore;
                return string.Compare(a.Entry.Key, b.Entry.Key, StringComparison.OrdinalIgnoreCase);
            });

            var total = results.Count;
            var clampedOffset = Math.Max(0, offset);
            return (limit == 0
                ? results.Skip(clampedOffset).ToList()
                : results.Skip(clampedOffset).Take(limit).ToList(), total);
        }
    }

    /// <summary>
    /// 按字符串搜索指定语言的 DefInjected 生效条目：defName 精确 100 / 前缀 80 / 包含 60，
    /// field 精确 50 / 前缀 40 / 包含 30，value 包含 25；
    /// useRegex=true 时按正则匹配 defName（50）/field（50）/value（25），无效正则抛 invalid_regex。
    /// </summary>
    public (List<DefInjectedSearchMatch> Items, int Total) SearchDefInjected(string query, bool useRegex, string? version, LanguageRecord lang, int limit, int offset = 0, bool includeInactive = false)
    {
        lock (_gate)
        {
            var db = GetDatabase(version, includeInactive);
            EnsureLanguageLoaded(db, lang);
            var langId = lang.FolderName.ToLowerInvariant();
            var results = new List<DefInjectedSearchMatch>();
            if (db.Localization.DefInjectedByLang.TryGetValue(langId, out var map))
            {
                if (useRegex)
                {
                    var regex = CompileRegex(query);
                    foreach (var (_, entry) in map)
                    {
                        var score = 0;
                        if (regex.IsMatch(entry.DefName)) score = Math.Max(score, 50);
                        if (regex.IsMatch(entry.Field)) score = Math.Max(score, 50);
                        if (regex.IsMatch(entry.Value)) score = Math.Max(score, 25);
                        if (score > 0) results.Add(new DefInjectedSearchMatch(entry, score));
                    }
                }
                else
                {
                    foreach (var (_, entry) in map)
                    {
                        var score = 0;
                        if (entry.DefName.Equals(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 100);
                        else if (entry.DefName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 80);
                        else if (entry.DefName.Contains(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 60);

                        if (entry.Field.Equals(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 50);
                        else if (entry.Field.StartsWith(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 40);
                        else if (entry.Field.Contains(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 30);

                        if (entry.Value.Contains(query, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 25);
                        if (score > 0) results.Add(new DefInjectedSearchMatch(entry, score));
                    }
                }
            }

            results.Sort((a, b) =>
            {
                var byScore = b.Score.CompareTo(a.Score);
                if (byScore != 0) return byScore;
                var byDefName = string.Compare(a.Entry.DefName, b.Entry.DefName, StringComparison.OrdinalIgnoreCase);
                if (byDefName != 0) return byDefName;
                return string.Compare(a.Entry.Field, b.Entry.Field, StringComparison.OrdinalIgnoreCase);
            });

            var total = results.Count;
            var clampedOffset = Math.Max(0, offset);
            return (limit == 0
                ? results.Skip(clampedOffset).ToList()
                : results.Skip(clampedOffset).Take(limit).ToList(), total);
        }
    }

    // ------------------------------------------------------------------
    // 惰性加载：仅默认语言 + 激活语言在构建时入内存索引，其余语言首次查询时按需合并
    // ------------------------------------------------------------------

    /// <summary>
    /// 惰性加载目标语言的生效条目（Keyed/DefInjected）到内存索引。
    /// 数据来源：构建期保留的贡献（同进程，零 I/O）或按需重解析该语言文件（重启后，
    /// 缓存仅落默认+激活两语言，其余语言文件仍在磁盘）。幂等；须在 _gate 锁内调用。
    /// </summary>
    private void EnsureLanguageLoaded(DefDatabase db, LanguageRecord lang)
    {
        var langId = lang.FolderName.ToLowerInvariant();
        lock (_gate)
        {
            if (db.Localization.KeyedByLang.ContainsKey(langId)) return;

            List<KeyedContribution> keyed;
            List<DefInjectedContribution> inj;
            if (db.Localization.KeyedContributions.Count > 0)
            {
                // 同进程构建：贡献已保留，直接按语言过滤合并（与全量构建合并规则一致）。
                keyed = new List<KeyedContribution>();
                foreach (var c in db.Localization.KeyedContributions)
                    if (SameLanguage(c.Language, lang)) keyed.Add(c);
                inj = new List<DefInjectedContribution>();
                foreach (var c in db.Localization.DefInjectedContributions)
                    if (SameLanguage(c.Language, lang)) inj.Add(c);
            }
            else
            {
                // 重启后（缓存加载路径）：贡献未保留，按需重解析该语言文件。
                (keyed, inj) = ReparseLanguage(db, lang);
            }

            var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in db.ContentPacks) packById[p.PackageId] = p;
            MergeKeyedContributions(db.Localization.KeyedByLang, keyed, packById);
            MergeDefInjectedContributions(db.Localization.DefInjectedByLang, inj, packById);
            // 标记已加载（即使无条目也占位，避免每次查询重复解析）。
            db.Localization.KeyedByLang.TryAdd(langId, new Dictionary<string, KeyedEntry>());
            if (!db.Localization.DefInjectedByLang.ContainsKey(langId))
                db.Localization.DefInjectedByLang[langId] =
                    new Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>(DefInjKeyComparer.Instance);
        }
    }

    private static bool SameLanguage(LanguageRecord a, LanguageRecord b)
        => string.Equals(a.FolderName, b.FolderName, StringComparison.OrdinalIgnoreCase);

    /// <summary>按需重解析单个语言的文件 → 贡献（重启后惰性加载；复用最近一次 Discover 结果）。</summary>
    private (List<KeyedContribution> Keyed, List<DefInjectedContribution> DefInjected) ReparseLanguage(DefDatabase db, LanguageRecord lang)
    {
        var discovery = _lastDiscovery;
        if (discovery == null)
        {
            discovery = Discover(db.Version, includeInactive: false);
            _lastDiscovery = discovery;
        }
        var dirs = new Dictionary<(string PackId, string DirPath), LanguageDir>();
        foreach (var dir in lang.Dirs) dirs[(dir.Pack.PackageId, dir.Path)] = dir;
        if (dirs.Count == 0) return (new(), new());

        var files = discovery.Fingerprint.Files
            .Where(f => f.Kind == FileKind.Languages && LanguageFileDirPath(f, dirs) != null)
            .ToList();
        if (files.Count == 0) return (new(), new());

        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        LoadDocuments(files, parsed);

        var keyed = new List<KeyedContribution>();
        var defInjected = new List<DefInjectedContribution>();
        foreach (var f in files)
        {
            var dirPath = LanguageFileDirPath(f, dirs)!;
            if (!dirs.TryGetValue((f.PackId, dirPath), out var dir)) continue;
            if (!parsed.TryGetValue(f.Path, out var doc) || doc.Root == null) continue;
            var pack = dir.Pack;
            if (f.Key.Contains("/Keyed/", StringComparison.OrdinalIgnoreCase))
                ParseKeyedFile(doc.Root, f, lang, pack, dir, keyed);
            else if (f.Key.Contains("/DefInjected/", StringComparison.OrdinalIgnoreCase))
                ParseDefInjectedFile(doc.Root, f, lang, pack, dir, defInjected);
        }
        return (keyed, defInjected);
    }

    /// <summary>语言文件所属目录路径（tar 条目 = tar 文件路径；真实文件 = 加载目录/Languages/&lt;dirName&gt;）；
    /// 不属任何已知语言目录时返回 null。复刻 ParseLocalization 的 dirPath 推导。</summary>
    private static string? LanguageFileDirPath(FileFingerprint f, Dictionary<(string PackId, string DirPath), LanguageDir> dirs)
    {
        var tarSep = f.Path.IndexOf(TarLanguageContent.EntrySeparator, StringComparison.Ordinal);
        if (tarSep >= 0)
        {
            var tarDirPath = f.Path[..tarSep];
            return dirs.ContainsKey((f.PackId, tarDirPath)) ? tarDirPath : null;
        }
        var key = f.Key;
        var segments = key.Split('/');
        if (segments.Length < 2 || !segments[0].Equals("Languages", StringComparison.OrdinalIgnoreCase)) return null;
        var loadFolderPath = f.Path.Substring(0, f.Path.Length - key.Length);
        var realDirPath = Path.GetFullPath(Path.Combine(loadFolderPath, "Languages", segments[1]));
        return dirs.ContainsKey((f.PackId, realDirPath)) ? realDirPath : null;
    }

    /// <summary>编译忽略大小写的正则；无效模式抛 invalid_regex（带关闭 regex 的提示）。</summary>
    private static Regex CompileRegex(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException ex)
        {
            throw new ToolErrorException(
                "invalid_regex",
                $"正则表达式无效: {pattern}",
                ex.Message,
                hints: new[] { new ToolErrorHint("find_translation", new { regex = false, query = pattern }, "关闭 regex 按普通文本匹配") });
        }
    }

    /// <summary>对 Def 的继承合并 XML 注入翻译（标量字段，缺失元素补齐）；返回注入后 XML 与生效语言 friendlyNameEnglish。</summary>
    public (string Xml, string? Language) InjectTranslations(DefRecord def, string? version, string? language, bool includeInactive = false)
    {
        lock (_gate)
        {
            var db = GetDatabase(version, includeInactive);
            var lang = ResolveLanguage(version, language, includeInactive);
            if (lang != null) EnsureLanguageLoaded(db, lang);
            var resolved = GetResolvedXml(def);
            if (resolved == null) return (def.RawXml, null);

            var node = new XElement(resolved);
            var appliedTarget = false;
            var appliedDefault = false;
            if (lang != null)
            {
                appliedTarget = ApplyInjections(node, def, lang.FolderName.ToLowerInvariant(), db.Localization);
                var defLang = db.Localization.DefaultLanguage;
                if (defLang != null && !string.Equals(defLang.FolderName, lang.FolderName, StringComparison.OrdinalIgnoreCase))
                {
                    appliedDefault = ApplyMissingInjections(node, def, lang.FolderName.ToLowerInvariant(),
                        defLang.FolderName.ToLowerInvariant(), db.Localization);
                }
            }

            var actualLang = appliedTarget
                ? lang?.FriendlyNameEnglish
                : appliedDefault ? db.Localization.DefaultLanguage?.FriendlyNameEnglish : lang?.FriendlyNameEnglish;
            return (node.ToString(), actualLang);
        }
    }

    /// <summary>应用目标语言全部注入（按 defName/type 过滤）；返回是否应用了任意字段。</summary>
    private static bool ApplyInjections(XElement node, DefRecord def, string langId, LocalizationIndex loc)
    {
        var applied = false;
        if (!loc.DefInjectedByLang.TryGetValue(langId, out var map)) return false;
        foreach (var (key, e) in map)
        {
            if (e.IsPlaceholder) continue;
            if (!string.Equals(e.DefName, def.DefName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(e.DefType, def.Type, StringComparison.OrdinalIgnoreCase))
                continue;
            ApplyField(node, e.Field, e.Value);
            applied = true;
        }
        return applied;
    }

    /// <summary>应用默认语言注入中「目标语言未注入」的字段；返回是否应用了任意字段。</summary>
    private static bool ApplyMissingInjections(XElement node, DefRecord def, string targetLangId, string defaultLangId, LocalizationIndex loc)
    {
        var applied = false;
        if (!loc.DefInjectedByLang.TryGetValue(defaultLangId, out var defMap)) return false;
        var targetMap = loc.DefInjectedByLang.TryGetValue(targetLangId, out var t) ? t : null;
        foreach (var (key, e) in defMap)
        {
            if (e.IsPlaceholder) continue;
            if (!string.Equals(e.DefName, def.DefName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(e.DefType, def.Type, StringComparison.OrdinalIgnoreCase))
                continue;
            if (targetMap != null && targetMap.TryGetValue((e.DefType, e.DefName, e.Field), out var te) && !te.IsPlaceholder)
                continue;
            ApplyField(node, e.Field, e.Value);
            applied = true;
        }
        return applied;
    }

    private static void ApplyField(XElement node, string field, string value)
    {
        var el = node.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, field, StringComparison.OrdinalIgnoreCase));
        if (el == null) node.Add(new XElement(field, value));
        else el.Value = value;
    }

    /// <summary>读取用户数据目录 Config/Prefs.xml 的 langFolderName；缺失/无效返回 null。</summary>
    private string? ReadPrefsLanguage()
    {
        var userDir = _locator.GetUserDataDir();
        if (string.IsNullOrEmpty(userDir)) return null;
        var prefsPath = Path.Combine(userDir, "Config", "Prefs.xml");
        if (!File.Exists(prefsPath)) return null;
        try
        {
            var doc = XDocument.Load(prefsPath, LoadOptions.None);
            return doc.Root?.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "langFolderName", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
        }
        catch (XmlException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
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

        // 2. 加载目录与文件收集（仅 stat；含 Defs/Patches/Languages 三类）。
        // 按内容包并行收集（目录枚举 + 文件 stat 是 IO 密集）；DirSeq 在合并阶段统一赋号，
        // 保证语言目录遍历顺序与旧实现（packEntries 顺序）一致。
        var packResults = new (List<PendingFile> Files, List<LanguageDir> LangDirs)[packEntries.Count];
        Parallel.For(0, packEntries.Count, i =>
        {
            var entry = packEntries[i];
            var resolution = ModContentResolver.ResolveLoadFolders(
                entry.Pack.RootPath, target, versionString, entry.Mod?.LoadFolders, activePackageIds);
            var localFiles = new List<PendingFile>();
            var seenFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var localLangs = new List<LanguageDir>();
            // 同 mod 内同语言目录名只处理一次（复刻 LanguageDatabase.InitAllMetadata 的 per-mod hashSet）。
            var seenLangDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int folderIdx = 0; folderIdx < resolution.Folders.Count; folderIdx++)
            {
                var folder = resolution.Folders[folderIdx];
                CollectFolderFiles(entry.Pack, folder.Path, localFiles, seenFileKeys);

                // 真实目录先于 tar 入表：同名 tar 被忽略（目录优先，与社区安装约定一致）。
                foreach (var langFolder in ModContentResolver.CollectLanguageFolders(folder.Path))
                {
                    if (!seenLangDirNames.Add(langFolder.Name)) continue;
                    if (langFolder.IsTar)
                        CollectTarLanguageFiles(entry.Pack, langFolder.Path, langFolder.Name, localFiles, seenFileKeys);
                    localLangs.Add(new LanguageDir
                    {
                        Pack = entry.Pack,
                        LoadFolder = folder.Folder,
                        Path = langFolder.Path,
                        TarPath = langFolder.IsTar ? langFolder.Path : null,
                        FolderIdx = folderIdx,
                        DirSeq = 0 // 合并阶段统一赋号
                    });
                }
            }
            packResults[i] = (localFiles, localLangs);
        });

        var files = new List<PendingFile>();
        var languageDirs = new List<LanguageDir>();
        long langSeq = 0;
        foreach (var (pf, pl) in packResults)
        {
            files.AddRange(pf);
            foreach (var ld in pl)
                languageDirs.Add(ld with { DirSeq = langSeq++ });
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
                Kind = f.Kind,
                IsPatch = f.Kind == FileKind.Patches
            }).ToList()
        };

        return new BuildDiscoveryResult
        {
            VersionKey = key,
            Packs = packEntries.Select(e => e.Pack).ToList(),
            Fingerprint = fingerprint,
            LanguageDirs = languageDirs,
            ActiveModsKnown = activeModsKnown,
            InstalledOrActive = installedOrActive
        };
    }

    /// <summary>并行解析指定生效文件 → 记录（MayRequire 仅记录；继承注册/索引由 BuildDefDatabase 完成）。同时解析语言文件（Keyed/DefInjected 贡献）与语言元数据。</summary>
    internal ParseResult ParseFiles(BuildDiscoveryResult discovery, IReadOnlyList<FileFingerprint> files)
    {
        var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discovery.Packs) packById[p.PackageId] = p;

        // 并行解析（受 CPU 数约束）；语言文件需要行号（LoadOptions.SetLineInfo），其余 LoadOptions.None。
        // tar 语言包条目按归档分组各打开一次逐条加载。
        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        LoadDocuments(files, parsed);

        var orderedFiles = files
            .OrderBy(f => packById.TryGetValue(f.PackId, out var p) ? p.LoadOrder : int.MaxValue)
            .ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var defs = new List<DefRecord>();
        var templates = new List<TemplateRecord>();
        var patches = new List<PatchRecord>();

        foreach (var f in orderedFiles)
        {
            if (f.Kind == FileKind.Languages) continue; // 语言文件在 ParseLocalization 单独处理
            if (!parsed.TryGetValue(f.Path, out var doc)) continue;
            var root = doc.Root;
            if (root == null) continue;
            if (!packById.TryGetValue(f.PackId, out var pack)) continue;

            if (f.IsPatch)
            {
                // 补丁解析：仅收集 xPath；defName/类型命中由 BuildDefDatabase 在统一 Defs 文档上游戏式求值。
                foreach (var op in root.Elements())
                {
                    if (op.Attribute("Class") == null) continue;
                    var patch = new PatchRecord
                    {
                        Operation = XpathAnalyzer.ExtractOperationClass(op),
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        XPaths = XpathAnalyzer.CollectXPaths(op),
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
                var ownDescription = node.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "description", StringComparison.OrdinalIgnoreCase))?.Value;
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
                        OwnDescription = ownDescription,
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

        var localization = ParseLocalization(discovery, files, parsed, packById);
        return new ParseResult(defs, templates, patches, localization);
    }

    // ------------------------------------------------------------------
    // 本地化解析（语言身份 / 元数据 / Keyed / DefInjected 贡献）
    // ------------------------------------------------------------------

    /// <summary>
    /// 并行加载文档：真实文件直接读盘（语言文件带行号），tar 语言包按归档分组各打开一次逐条读 XML。
    /// tar 解析单独计时（[perf] parse tar done），便于观察官方语言包（1.5+ 为 Languages/*.tar）的解析开销。
    /// </summary>
    private void LoadDocuments(IReadOnlyList<FileFingerprint> files, ConcurrentDictionary<string, XDocument> parsed)
    {
        var realFiles = files.Where(f => !TarLanguageContent.IsTarEntryPath(f.Path)).ToList();
        Parallel.ForEach(realFiles, f =>
        {
            try
            {
                parsed[f.Path] = XDocument.Load(f.Path, f.Kind == FileKind.Languages ? LoadOptions.SetLineInfo : LoadOptions.None);
            }
            catch (XmlException) { /* 损坏文件跳过 */ }
            catch (IOException) { /* 读取失败跳过 */ }
            catch (UnauthorizedAccessException) { /* 权限问题跳过 */ }
        });

        var tarFiles = files.Where(f => TarLanguageContent.IsTarEntryPath(f.Path)).ToList();
        if (tarFiles.Count == 0) return;

        var sw = Stopwatch.StartNew();
        // tar 语言条目按归档分组：每个 tar 打开一次，命中条目逐条加载（语言文件一律带行号）。
        var tarGroups = tarFiles
            .GroupBy(f => TarLanguageContent.TarPathOf(f.Path)!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Parallel.ForEach(tarGroups,
            g => TarLanguageContent.LoadXmlEntries(g.Key, g.Select(f => f.Path).ToList(), parsed, LoadOptions.SetLineInfo));
        sw.Stop();
        Perf($"parse tar done {sw.ElapsedMilliseconds}ms tars={tarGroups.Count} entries={tarFiles.Count}");
    }

    private LocalizationBuildData ParseLocalization(
        BuildDiscoveryResult discovery, IReadOnlyList<FileFingerprint> files,
        ConcurrentDictionary<string, XDocument> parsed, Dictionary<string, ContentPack> packById)
    {
        // 1. 语言身份（目录级）：遍历顺序 = DirSeq 升序（复刻 AllDirectories 的 mods×folders 顺序）。
        var builders = new List<LanguageBuilder>();
        var byName = new Dictionary<string, LanguageBuilder>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in discovery.LanguageDirs.OrderBy(d => d.DirSeq))
        {
            // tar 语言包的去名不含 ".tar" 后缀（与真实目录命名一致，避免 folderName 带扩展名）。
            var dirName = dir.TarPath != null
                ? Path.GetFileNameWithoutExtension(dir.Path)
                : Path.GetFileName(dir.Path);
            if (!byName.TryGetValue(dirName, out var builder))
            {
                // 同一语言可对应多种目录名（如 "ChineseSimplified" 与 "ChineseSimplified (简体中文)"）：
                // 目录名或其去括号名（legacyFolderName）与既有语言任一名称一致即并入（双向匹配）。
                var dirLegacy = ModContentResolver.DeriveLegacyFolderName(dirName);
                builder = builders.FirstOrDefault(b =>
                    string.Equals(b.FolderName, dirName, StringComparison.OrdinalIgnoreCase)
                    || (b.LegacyFolderName != null && string.Equals(b.LegacyFolderName, dirName, StringComparison.OrdinalIgnoreCase))
                    || (dirLegacy != null && string.Equals(b.FolderName, dirLegacy, StringComparison.OrdinalIgnoreCase))
                    || (dirLegacy != null && b.LegacyFolderName != null && string.Equals(b.LegacyFolderName, dirLegacy, StringComparison.OrdinalIgnoreCase)));
                if (builder == null)
                {
                    var legacy = ModContentResolver.DeriveLegacyFolderName(dirName);
                    builder = new LanguageBuilder
                    {
                        FolderName = dirName,
                        LegacyFolderName = legacy,
                        FriendlyNameEnglish = ModContentResolver.DeriveFriendlyName(dirName)
                    };
                    builders.Add(builder);
                    byName[builder.FolderName] = builder;
                    if (legacy != null && !string.Equals(legacy, dirName, StringComparison.OrdinalIgnoreCase))
                        byName.TryAdd(legacy, builder);
                }
                else
                {
                    byName[dirName] = builder;
                }
            }
            builder.Dirs.Add(dir);
        }

        // 2. 元数据：friendlyNameEnglish 取遍历顺序首个目录的 LanguageInfo.xml（复刻 LoadMetadata：只读首个命中目录）。
        foreach (var b in builders)
        {
            var firstDir = b.Dirs.FirstOrDefault();
            if (firstDir == null) continue;
            var info = TryReadLanguageInfo(firstDir);
            if (!string.IsNullOrWhiteSpace(info)) b.FriendlyNameEnglish = info;
        }

        var languages = builders
            .Select(b => new LanguageRecord
            {
                FolderName = b.FolderName,
                LegacyFolderName = b.LegacyFolderName,
                FriendlyNameEnglish = b.FriendlyNameEnglish ?? ModContentResolver.DeriveFriendlyName(b.FolderName),
                IsDefault = false,
                Dirs = b.Dirs
            })
            .OrderBy(l => l.FolderName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 3. 贡献：解析语言文件（Keyed / DefInjected）。
        var keyed = new List<KeyedContribution>();
        var defInjected = new List<DefInjectedContribution>();
        var dirLookup = new Dictionary<(string PackId, string DirPath), (LanguageDir Dir, LanguageRecord Lang)>();
        foreach (var lang in languages)
        {
            foreach (var dir in lang.Dirs)
                dirLookup[(dir.Pack.PackageId, dir.Path)] = (dir, lang);
        }

        foreach (var f in files)
        {
            if (f.Kind != FileKind.Languages) continue;
            var key = f.Key;
            if (key.EndsWith("/LanguageInfo.xml", StringComparison.OrdinalIgnoreCase)) continue;
            var segments = key.Split('/');
            if (segments.Length < 2 || !segments[0].Equals("Languages", StringComparison.OrdinalIgnoreCase)) continue;

            // 由文件路径反推语言目录：tar 条目（Path 含 "!/"）的目录即 tar 文件路径（= LanguageDir.Path）；
            // 真实文件为 <加载目录>/Languages/<dirName>。
            string dirPath;
            var tarSep = f.Path.IndexOf(TarLanguageContent.EntrySeparator, StringComparison.Ordinal);
            if (tarSep >= 0)
                dirPath = f.Path[..tarSep];
            else
            {
                var loadFolderPath = f.Path.Substring(0, f.Path.Length - key.Length);
                dirPath = Path.GetFullPath(Path.Combine(loadFolderPath, "Languages", segments[1]));
            }
            if (!dirLookup.TryGetValue((f.PackId, dirPath), out var found)) continue;
            if (!parsed.TryGetValue(f.Path, out var doc)) continue;
            var root = doc.Root;
            if (root == null) continue;
            var (dir, lang) = found;
            var pack = dir.Pack;

            if (key.Contains("/Keyed/", StringComparison.OrdinalIgnoreCase))
                ParseKeyedFile(root, f, lang, pack, dir, keyed);
            else if (key.Contains("/DefInjected/", StringComparison.OrdinalIgnoreCase))
                ParseDefInjectedFile(root, f, lang, pack, dir, defInjected);
            // 其余（Strings 等）不索引。
        }

        return new LocalizationBuildData
        {
            Languages = languages,
            KeyedContributions = keyed,
            DefInjectedContributions = defInjected
        };
    }

    /// <summary>语言文件变化时重解析全部语言文件 → 完整贡献（SQLite 不再存 raw 贡献行，
    /// 生效条目由 BuildLocalizationIndex 内存合并后经 WriteLocalization 落库）。</summary>
    private LocalizationBuildData ParseAllLanguages(BuildDiscoveryResult discovery)
    {
        var langFiles = discovery.Fingerprint.Files.Where(f => f.Kind == FileKind.Languages).ToList();
        var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discovery.Packs) packById[p.PackageId] = p;
        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        LoadDocuments(langFiles, parsed);
        return ParseLocalization(discovery, langFiles, parsed, packById);
    }

    private static void ParseKeyedFile(
        XElement root, FileFingerprint f, LanguageRecord lang, ContentPack pack, LanguageDir dir,
        List<KeyedContribution> keyed)
    {
        var seenKeys = new HashSet<string>(); // 同文件重复键首个生效（复刻游戏：重复键报错并跳过）
        foreach (var el in root.Elements())
        {
            var key = el.Name.LocalName;
            if (key.Length == 0 || !seenKeys.Add(key)) continue;
            var value = el.Value;
            var placeholder = value == "TODO";
            keyed.Add(new KeyedContribution
            {
                Language = lang,
                Pack = pack,
                LoadFolder = dir.LoadFolder,
                FolderIdx = dir.FolderIdx,
                File = f.Key,
                FilePath = f.Path,
                Key = key,
                Value = placeholder ? string.Empty : value,
                IsPlaceholder = placeholder,
                Line = GetLine(el)
            });
        }
    }

    private static void ParseDefInjectedFile(
        XElement root, FileFingerprint f, LanguageRecord lang, ContentPack pack, LanguageDir dir,
        List<DefInjectedContribution> defInjected)
    {
        // f.Key: "Languages/<lang>/DefInjected/<DefType>/.../*.xml"；DefType 为 DefInjected 下首个段。
        var segments = f.Key.Split('/');
        var defType = segments.Length > 3 ? segments[3] : null;
        if (string.IsNullOrEmpty(defType)) return;

        foreach (var el in root.Elements())
        {
            if (el.Name.LocalName == "rep")
            {
                // <rep><path>..</path><trans>..</trans></rep>（游戏旧版冗余语法）。
                var path = el.Elements().FirstOrDefault(e => e.Name.LocalName == "path")?.Value?.Trim();
                var trans = el.Elements().FirstOrDefault(e => e.Name.LocalName == "trans")?.Value;
                if (string.IsNullOrEmpty(path) || trans == null) continue;
                AddDefInjection(defInjected, lang, pack, dir, f, defType, path, trans, GetLine(el));
                continue;
            }
            if (el.HasElements) continue; // 全列表注入（<li>）v1 跳过
            AddDefInjection(defInjected, lang, pack, dir, f, defType, el.Name.LocalName, el.Value, GetLine(el));
        }
    }

    private static void AddDefInjection(
        List<DefInjectedContribution> defInjected, LanguageRecord lang, ContentPack pack, LanguageDir dir,
        FileFingerprint f, string defType, string rawPath, string rawValue, int? line)
    {
        // 路径处理复刻 DefInjectionPackage.ProcessedPath："[" → "."，去 "]"。
        var path = rawPath.Replace("]", string.Empty).Replace("[", ".");
        var parts = path.Split('.');
        if (parts.Length != 2) return; // 仅标量 defName.field；嵌套/索引路径跳过（v1 限制）
        var defName = parts[0];
        var field = parts[1];
        if (defName.Length == 0 || field.Length == 0) return;
        if (int.TryParse(field, out _)) return; // 纯数字段（列表索引）跳过

        var placeholder = rawValue == "TODO";
        defInjected.Add(new DefInjectedContribution
        {
            Language = lang,
            Pack = pack,
            LoadFolder = dir.LoadFolder,
            FolderIdx = dir.FolderIdx,
            File = f.Key,
            FilePath = f.Path,
            DefType = defType,
            DefName = defName,
            Field = field,
            Value = placeholder ? string.Empty : rawValue,
            IsPlaceholder = placeholder,
            Line = line
        });
    }

    private static int? GetLine(XElement el)
        => el is IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : null;

    /// <summary>读取语言目录 LanguageInfo.xml 的 friendlyNameEnglish（tar 语言包读归档内条目）；缺失/损坏返回 null。</summary>
    private static string? TryReadLanguageInfo(LanguageDir dir)
    {
        var text = dir.TarPath != null
            ? TarLanguageContent.TryReadEntryText(dir.TarPath, "LanguageInfo.xml")
            : TryReadFileText(Path.Combine(dir.Path, "LanguageInfo.xml"));
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var doc = XDocument.Parse(text, LoadOptions.None);
            return doc.Root?.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "friendlyNameEnglish", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
        }
        catch (XmlException) { return null; }
    }

    /// <summary>读取文件全文；文件缺失/读取失败/权限问题返回 null。</summary>
    private static string? TryReadFileText(string path)
    {
        if (!File.Exists(path)) return null;
        try { return File.ReadAllText(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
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
        HashSet<string> installedOrActive,
        LocalizationBuildData localization,
        PatchRecomputeOptions? patchRecompute = null)
    {
        var packsByPackageId = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs) packsByPackageId[pack.PackageId] = pack;

        // 0. 补丁相关性（游戏式）：在统一 Defs 文档（全部原始 def/模板节点）上 SelectNodes 求值每个 xPath。
        // defName 级：xpath 含 defName 谓词或命中子集；type 级：无 defName 谓词且命中该类型全部 Def（如 Defs/ThingDef）。
        XpathAnalyzer? analyzer = null;
        if (patchRecompute != null)
        {
            var recomputeSw = Stopwatch.StartNew();
            if (patchRecompute.RecomputeAll)
            {
                // 全量重算：并行求值全部补丁相关性（Match 按 xpath 记忆化，相同 xpath 只求值一次；
                // 文档构造后不可变，只读并发安全；各补丁仅写自己的关联集合，互不共享状态）。
                analyzer = new XpathAnalyzer(ToAnalyzerNodes(defs, templates));
                RecomputePatchMatches(patches, analyzer, recomputeSw);
            }
            else
            {
                // 文件级增量 delta：补丁关联已持久化（变更补丁文件的补丁除外，其关联为空），
                // 无需在完整文档上重跑全部补丁——只把「变更/新增 def 命中」增补进关联、剔除已删除
                // def，并对变更补丁文件的补丁在完整文档上重算（见 RecomputePatchMatchesDelta）。
                analyzer = RecomputePatchMatchesDelta(patches, defs, templates, patchRecompute, recomputeSw);
            }
            recomputeSw.Stop();
            Perf($"recompute done {recomputeSw.ElapsedMilliseconds}ms uniqueXpaths={analyzer?.MatchCount ?? 0} patches={patches.Length}");
        }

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

        // 有效 Def：同一 (类型, defName) 内 loadOrder 最大者生效；跨类型同名各自独立（RimWorld 语义）。
        var effectiveDefs = new Dictionary<DefTypeNameKey, DefRecord>(DefTypeNameKeyComparer.Instance);
        foreach (var list in defsByDefName.Values)
            foreach (var def in list)
                effectiveDefs[new DefTypeNameKey(def.Type, def.DefName)] = def;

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

        // 4. 本地化索引（语言 / Keyed / DefInjected 合并；惰性加载：仅默认 + 激活语言入内存）。
        var localizationIndex = BuildLocalizationIndex(packsByPackageId, localization, ReadPrefsLanguage());

        var stats = new DefDatabaseStats
        {
            GamePackCount = packs.Count(p => p.Kind == DefSourceKind.Game),
            LocalPackCount = packs.Count(p => p.Kind == DefSourceKind.Local),
            WorkshopPackCount = packs.Count(p => p.Kind == DefSourceKind.Workshop),
            DefCount = effectiveDefs.Count,
            TemplateCount = templates.Length,
            PatchOperationCount = patches.Length,
            PatchFileCount = fingerprint.Files.Count(f => f.IsPatch),
            TypeCount = defNamesByType.Count,
            LanguageCount = localizationIndex.Languages.Count,
            KeyedCount = localizationIndex.KeyedByLang.Values.Sum(d => d.Count),
            DefInjectedCount = localizationIndex.DefInjectedByLang.Values.Sum(d => d.Count)
        };

        var db = new DefDatabase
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
            Stats = stats,
            Localization = localizationIndex
        };
        if (analyzer != null) db.XpathAnalyzer = analyzer;
        return db;
    }

    /// <summary>并行重算全部补丁相关性（全量构建；ProgressStep 每 2000 个补丁输出一次进度，定位挂起阶段）。</summary>
    private void RecomputePatchMatches(PatchRecord[] patches, XpathAnalyzer analyzer, Stopwatch recomputeSw)
    {
        var patchCount = patches.Length;
        long completed = 0;
        const int ProgressStep = 2000;
        Perf($"recompute start patches={patchCount}");
        Parallel.ForEach(patches, new ParallelOptions { MaxDegreeOfParallelism = RecomputeMaxParallelism }, patch =>
        {
            ApplyPatchMatches(patch, analyzer);
            var done = Interlocked.Increment(ref completed);
            if (done == patchCount || done % ProgressStep == 0)
                Perf($"recompute progress {done}/{patchCount} elapsed={recomputeSw.ElapsedMilliseconds}ms cache={analyzer.MatchCount}");
        });
    }

    /// <summary>在统一文档上求值补丁全部 xpath → 重写关联（无效/零命中不产生关联，等价游戏补丁失败）。</summary>
    private static void ApplyPatchMatches(PatchRecord patch, XpathAnalyzer analyzer)
    {
        patch.MatchedDefNames.Clear();
        patch.MatchedTypes.Clear();
        foreach (var xpath in patch.XPaths)
        {
            var r = analyzer.Match(xpath);
            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
            var typeLevel = !r.HasDefNamePredicate && r.Types.Count > 0
                            && r.Types.All(t => analyzer.DefNamesByType.TryGetValue(t, out var all)
                                                && all.Count > 0 && all.IsSubsetOf(r.DefNames));
            if (!typeLevel) patch.MatchedDefNames.UnionWith(r.DefNames);
            patch.MatchedTypes.UnionWith(r.Types);
        }
    }

    /// <summary>
    /// 增量补丁关联（delta）：不做全量重跑。正确性依据——未变化 def 的匹配关系不变，故
    /// S_new = (S_old − 已删除 defName) ∪ {变更/新增 def 中命中者}。
    /// 变更补丁文件的补丁（ParseFiles 产出空关联）与含位置/兄弟轴 xpath 的病态补丁在完整文档上重算；
    /// 原 type 级补丁（关联 defName 为空、仅类型）保持 type 级语义，仅刷新类型集合。
    /// 已知近似：多 xpath 补丁中「原零命中、变更后部分命中的非 defName 谓词 xpath」会并入 type 级
    /// 而非 defName 级关联（RimWorld 补丁几乎不使用此类 xpath，且 type 级列表仍可命中该 def）。
    /// 返回完整文档分析器（构建过则返回，供 db.XpathAnalyzer 复用）；未构建返回 null。
    /// </summary>
    private XpathAnalyzer? RecomputePatchMatchesDelta(
        PatchRecord[] patches, DefRecord[] defs, TemplateRecord[] templates,
        PatchRecomputeOptions options, Stopwatch recomputeSw)
    {
        // 完整文档 defName 集合：剔除已删除文件 def 的关联用。
        var newDefNames = new HashSet<string>(defs.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var d in defs) newDefNames.Add(d.DefName);

        // 完整文档 类型 → 全部 defName（predicate-less xpath 的 type 级判定用）。
        var defsByType = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in defs)
        {
            if (!defsByType.TryGetValue(d.Type, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                defsByType[d.Type] = set;
            }
            set.Add(d.DefName);
        }

        // 评估预过滤集合：仅评估可能命中变更 def 的 xpath（defName 谓词引用变更 defName，
        // 或根元素类型 ∈ 变更 def/模板类型），避免 ~12k 个 xpath 全量在小文档上求值的固定开销。
        var changedDefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in options.ChangedDefs) changedDefNames.Add(d.DefName);
        var changedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in options.ChangedDefs) changedTypes.Add(d.Type);
        foreach (var t in options.ChangedTemplates) changedTypes.Add(t.Type);

        var fullRecomputeFiles = options.FullRecomputePatchFiles;
        // 病态 xpath 只在「目标类型有 def 变更」时才需完整文档重算（position()/兄弟轴受同类兄弟影响，
        // 其他类型 def 变更不影响其位置）；配合 XpathMayMatchChanged 避免无谓的完整文档分析器构建。
        var needFullAnalyzer = fullRecomputeFiles is { Count: > 0 }
                               || patches.Any(p => p.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)));
        var analyzer = needFullAnalyzer ? new XpathAnalyzer(ToAnalyzerNodes(defs, templates)) : null;

        // 变更 def/模板子集分析器（小文档，通常 1~5 节点）：判定变更 def 命中哪些 xpath。
        var changedNodes = new List<XpathDefNode>(options.ChangedDefs.Count + options.ChangedTemplates.Count);
        changedNodes.AddRange(ToAnalyzerNodes(options.ChangedDefs, options.ChangedTemplates));
        var smallAnalyzer = changedNodes.Count > 0 ? new XpathAnalyzer(changedNodes) : null;

        var patchCount = patches.Length;
        long completed = 0;
        const int ProgressStep = 2000;
        Perf($"recompute start patches={patchCount} mode=delta changedDefs={changedNodes.Count} " +
             $"fullRecomputeFiles={fullRecomputeFiles?.Count ?? 0} pathological={patches.Count(p => p.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)))}");
        var affectedIds = options.AffectedPatchIds ?? new ConcurrentDictionary<int, byte>();
        // 失去全部 defName 命中、type 级状态未知的补丁 → 阶段 2 在完整文档上复核（定向索引更新需精确关联）。
        var reverify = new List<PatchRecord>();
        var reverifyLock = new object();
        Parallel.ForEach(patches, new ParallelOptions { MaxDegreeOfParallelism = RecomputeMaxParallelism }, patch =>
        {
            if (fullRecomputeFiles?.Contains((patch.Pack.PackageId, patch.File)) == true)
            {
                // 变更补丁文件：ApplyFileChanges 已重插该文件补丁行（关联为空），须按新关联重写。
                ApplyPatchMatches(patch, analyzer!);
                affectedIds.TryAdd(patch.PatchId, 0);
            }
            else if (patch.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)))
            {
                // 病态 xpath（目标类型有变更）：完整文档重算；结果与存储一致则无需重写。
                var oldDefs = new HashSet<string>(patch.MatchedDefNames, StringComparer.OrdinalIgnoreCase);
                var oldTypes = new HashSet<string>(patch.MatchedTypes, StringComparer.OrdinalIgnoreCase);
                ApplyPatchMatches(patch, analyzer!);
                if (!oldDefs.SetEquals(patch.MatchedDefNames) || !oldTypes.SetEquals(patch.MatchedTypes))
                    affectedIds.TryAdd(patch.PatchId, 0);
            }
            else
            {
                var changed = false;
                var hadDefNames = patch.MatchedDefNames.Count > 0;
                // 剔除已删除文件的 defName / 已无任何 def 的类型（与全量重算一致）。
                if (patch.MatchedDefNames.Count > 0)
                    changed |= patch.MatchedDefNames.RemoveWhere(dn => !newDefNames.Contains(dn)) > 0;
                if (patch.MatchedTypes.Count > 0)
                    changed |= patch.MatchedTypes.RemoveWhere(t => !defsByType.ContainsKey(t)) > 0;

                if (smallAnalyzer != null)
                {
                    if (patch.MatchedTypes.Count > 0 && patch.MatchedDefNames.Count == 0)
                    {
                        // 原 type 级补丁：保持 defName 关联为空；defName 谓词 xpath（此前零命中、现命中）
                        // 增补 defName；predicate-less xpath 仅刷新类型。
                        foreach (var xpath in patch.XPaths)
                        {
                            if (!XpathMayMatchChanged(xpath, changedDefNames, changedTypes)) continue;
                            var r = smallAnalyzer.Match(xpath);
                            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                            var beforeDefs = patch.MatchedDefNames.Count;
                            var beforeTypes = patch.MatchedTypes.Count;
                            if (r.HasDefNamePredicate)
                            {
                                patch.MatchedDefNames.UnionWith(r.DefNames);
                                patch.MatchedTypes.UnionWith(r.Types);
                            }
                            else
                            {
                                patch.MatchedTypes.UnionWith(r.Types);
                            }
                            changed |= patch.MatchedDefNames.Count != beforeDefs || patch.MatchedTypes.Count != beforeTypes;
                        }
                    }
                    else
                    {
                        // 常规补丁：变更 def 命中者增补进关联；predicate-less xpath 按完整文档 def 集做 type 级判定。
                        var fullMatched = new HashSet<string>(patch.MatchedDefNames, StringComparer.OrdinalIgnoreCase);
                        foreach (var xpath in patch.XPaths)
                        {
                            if (!XpathMayMatchChanged(xpath, changedDefNames, changedTypes)) continue;
                            var r = smallAnalyzer.Match(xpath);
                            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                            var beforeDefs = patch.MatchedDefNames.Count;
                            var beforeTypes = patch.MatchedTypes.Count;
                            if (r.HasDefNamePredicate)
                            {
                                patch.MatchedDefNames.UnionWith(r.DefNames);
                                patch.MatchedTypes.UnionWith(r.Types);
                                fullMatched.UnionWith(r.DefNames);
                            }
                            else
                            {
                                var typeLevel = r.Types.Count > 0
                                                && r.Types.All(t => defsByType.TryGetValue(t, out var all)
                                                                    && all.Count > 0 && all.IsSubsetOf(fullMatched));
                                if (typeLevel)
                                {
                                    // 命中该类型全部 def → type 级：保持 defName 关联为空，仅记录类型。
                                    patch.MatchedTypes.UnionWith(r.Types);
                                }
                                else
                                {
                                    patch.MatchedDefNames.UnionWith(r.DefNames);
                                    patch.MatchedTypes.UnionWith(r.Types);
                                    fullMatched.UnionWith(r.DefNames);
                                }
                            }
                            changed |= patch.MatchedDefNames.Count != beforeDefs || patch.MatchedTypes.Count != beforeTypes;
                        }
                    }
                }

                // 非 type 级补丁失去全部 defName 命中：其 type 级状态未知（可能已零命中），
                // 须在完整文档上复核，避免查询将其实时误判为 type 级。
                if (hadDefNames && patch.MatchedDefNames.Count == 0)
                {
                    lock (reverifyLock) reverify.Add(patch);
                    changed = true;
                }
                if (changed) affectedIds.TryAdd(patch.PatchId, 0);
            }
            var done = Interlocked.Increment(ref completed);
            if (done == patchCount || done % ProgressStep == 0)
                Perf($"recompute progress {done}/{patchCount} elapsed={recomputeSw.ElapsedMilliseconds}ms cache={smallAnalyzer?.MatchCount ?? 0}");
        });

        // 阶段 2：复核失去全部 defName 命中的补丁（需完整文档分析器；仅此类补丁存在时才构建）。
        if (reverify.Count > 0)
        {
            analyzer ??= new XpathAnalyzer(ToAnalyzerNodes(defs, templates));
            foreach (var patch in reverify)
            {
                ApplyPatchMatches(patch, analyzer!);
                affectedIds.TryAdd(patch.PatchId, 0);
            }
        }
        return analyzer;
    }

    /// <summary>
    /// delta 评估预过滤：仅评估可能命中变更 def 的 xpath。
    /// defName 谓词 xpath 只能命中谓词值对应的 defName（子串判定保守偏多）；
    /// 无 defName 谓词的 xpath 根元素类型必须是变更 def/模板的类型（"Defs/&lt;类型&gt;[..]"，通配/无法解析保守评估）。
    /// 只可能多评估（安全），不会漏掉变更 def 的命中。
    /// </summary>
    private static bool XpathMayMatchChanged(string xpath, HashSet<string> changedDefNames, HashSet<string> changedTypes)
    {
        if (xpath.Contains("defName=", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var defName in changedDefNames)
                if (xpath.Contains(defName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        var type = ExtractRootType(xpath);
        return type == null || changedTypes.Contains(type);
    }

    /// <summary>提取 xpath 根元素类型候选："Defs/ThingDef[..]" / "Defs/ThingDef/.." → "ThingDef"；
    /// 通配/相对/无法解析返回 null（保守视为可匹配任何类型）。</summary>
    private static string? ExtractRootType(string xpath)
    {
        var trimmed = xpath.TrimStart('/');
        if (!trimmed.StartsWith("Defs/", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = trimmed["Defs/".Length..];
        var end = rest.IndexOfAny(new[] { '/', '[' });
        var type = end >= 0 ? rest[..end] : rest;
        return type.Length == 0 || type == "*" ? null : type;
    }

    /// <summary>
    /// 位置/兄弟轴敏感的 xpath：子集文档求值结果会与完整文档不一致（position()/last()/兄弟轴依赖
    /// 文档内全部同级节点），此类补丁必须回到完整文档上重算，保证 delta 合并精确。
    /// </summary>
    private static bool IsPathologicalXPath(string xpath)
        => xpath.Contains("position(", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("last()", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("preceding-sibling", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("following-sibling", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("preceding::", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("following::", StringComparison.OrdinalIgnoreCase);

    /// <summary>病态 xpath 是否需完整文档重算：仅当其目标类型有 def 变更（同类兄弟位置可能变化；
    /// 其他类型变更不影响）。通配/无法解析类型保守视为需重算。</summary>
    private static bool PathologicalXpathNeedsRecompute(string xpath, HashSet<string> changedTypes)
    {
        if (!IsPathologicalXPath(xpath)) return false;
        var type = ExtractRootType(xpath);
        return type == null || changedTypes.Contains(type);
    }

    /// <summary>
    /// 构建本地化索引：语言（folderName 排序 + 默认语言）+ effective Keyed/DefInjected。
    /// 贡献模式按（pack loadOrder, folderIdx, file, line）升序 SetOrAdd（后遍历者覆盖，复刻游戏加载顺序）；
    /// 生效条目模式（缓存加载）直接分组。
    /// </summary>
    private static LocalizationIndex BuildLocalizationIndex(
        Dictionary<string, ContentPack> packsByPackageId, LocalizationBuildData data, string? prefsLangFolderName)
    {
        var languages = data.Languages
            .OrderBy(l => l.FolderName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var byFolder = new Dictionary<string, LanguageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in languages)
        {
            byFolder[l.FolderName] = l;
            // 兼容名（去括号名）与全部实际目录名均可解析——同一语言可对应多种目录名
            // （如 folderName="ChineseSimplified" 时 prefs 存 "ChineseSimplified (简体中文)" 也应命中，反之亦然）。
            if (l.LegacyFolderName != null && !string.Equals(l.LegacyFolderName, l.FolderName, StringComparison.OrdinalIgnoreCase))
                byFolder.TryAdd(l.LegacyFolderName, l);
            foreach (var dir in l.Dirs)
            {
                var dirName = Path.GetFileName(dir.Path);
                if (string.Equals(dirName, l.FolderName, StringComparison.OrdinalIgnoreCase)) continue;
                if (l.LegacyFolderName != null && string.Equals(dirName, l.LegacyFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                byFolder.TryAdd(dirName, l);
            }
        }

        var defaultLanguage = languages.FirstOrDefault(l => string.Equals(l.FolderName, "English", StringComparison.OrdinalIgnoreCase))
                              ?? languages.FirstOrDefault();

        // 惰性加载：仅「默认语言 + 激活语言（Prefs）」（至多 2 个）在构建时合并入内存索引并落库，
        // 其余语言在首次查询时按需合并（LazyLoadLanguage）——SQLite 行写入量从全语言 55 万行降到 2 语言 ~3.8 万行。
        var eager = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (defaultLanguage != null) eager.Add(defaultLanguage.FolderName);
        if (prefsLangFolderName != null && byFolder.TryGetValue(prefsLangFolderName, out var activeLang))
            eager.Add(activeLang.FolderName);

        var keyedByLang = new Dictionary<string, Dictionary<string, KeyedEntry>>(StringComparer.OrdinalIgnoreCase);
        var injByLang = new Dictionary<string, Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>>(StringComparer.OrdinalIgnoreCase);

        if (data.EffectiveKeyed != null)
        {
            foreach (var e in data.EffectiveKeyed)
                if (eager.Contains(e.Language.FolderName)) AddKeyedEntry(keyedByLang, e);
        }
        else if (data.KeyedContributions != null)
        {
            MergeKeyedContributions(keyedByLang, data.KeyedContributions.Where(c => eager.Contains(c.Language.FolderName)), packsByPackageId);
        }

        if (data.EffectiveDefInjected != null)
        {
            foreach (var e in data.EffectiveDefInjected)
                if (eager.Contains(e.Language.FolderName)) AddDefInjectedEntry(injByLang, e);
        }
        else if (data.DefInjectedContributions != null)
        {
            MergeDefInjectedContributions(injByLang, data.DefInjectedContributions.Where(c => eager.Contains(c.Language.FolderName)), packsByPackageId);
        }

        return new LocalizationIndex
        {
            Languages = languages,
            ByFolderName = byFolder,
            KeyedByLang = keyedByLang,
            DefInjectedByLang = injByLang,
            DefaultLanguage = defaultLanguage,
            KeyedContributions = data.KeyedContributions ?? new List<KeyedContribution>(),
            DefInjectedContributions = data.DefInjectedContributions ?? new List<DefInjectedContribution>()
        };
    }

    /// <summary>按贡献合并 Keyed 生效条目：排序后 SetOrAdd（最后一个最大排序键生效）。构建期与惰性加载共用。</summary>
    private static void MergeKeyedContributions(
        Dictionary<string, Dictionary<string, KeyedEntry>> byLang,
        IEnumerable<KeyedContribution> contributions, Dictionary<string, ContentPack> packsByPackageId)
    {
        foreach (var c in contributions
                     .OrderBy(c => LoadOrderOf(c.Pack, packsByPackageId))
                     .ThenBy(c => c.FolderIdx)
                     .ThenBy(c => c.File, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(c => c.Line ?? 0))
        {
            AddKeyedEntry(byLang, new KeyedEntry
            {
                Language = c.Language,
                Key = c.Key,
                Value = c.Value,
                IsPlaceholder = c.IsPlaceholder,
                Line = c.Line,
                File = c.File,
                FilePath = c.FilePath,
                Pack = c.Pack,
                LoadFolder = c.LoadFolder
            });
        }
    }

    /// <summary>按贡献合并 DefInjected 生效条目：排序后 SetOrAdd（最后一个最大排序键生效）。构建期与惰性加载共用。</summary>
    private static void MergeDefInjectedContributions(
        Dictionary<string, Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>> byLang,
        IEnumerable<DefInjectedContribution> contributions, Dictionary<string, ContentPack> packsByPackageId)
    {
        foreach (var c in contributions
                     .OrderBy(c => LoadOrderOf(c.Pack, packsByPackageId))
                     .ThenBy(c => c.FolderIdx)
                     .ThenBy(c => c.File, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(c => c.Line ?? 0))
        {
            AddDefInjectedEntry(byLang, new DefInjectedEntry
            {
                Language = c.Language,
                DefType = c.DefType,
                DefName = c.DefName,
                Field = c.Field,
                Value = c.Value,
                IsPlaceholder = c.IsPlaceholder,
                Line = c.Line,
                File = c.File,
                FilePath = c.FilePath,
                Pack = c.Pack,
                LoadFolder = c.LoadFolder
            });
        }
    }

    private static void AddKeyedEntry(
        Dictionary<string, Dictionary<string, KeyedEntry>> byLang, KeyedEntry entry)
    {
        var langId = entry.Language.FolderName.ToLowerInvariant();
        if (!byLang.TryGetValue(langId, out var map))
        {
            map = new Dictionary<string, KeyedEntry>();
            byLang[langId] = map;
        }
        map[entry.Key] = entry;
    }

    private static void AddDefInjectedEntry(
        Dictionary<string, Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>> byLang,
        DefInjectedEntry entry)
    {
        var langId = entry.Language.FolderName.ToLowerInvariant();
        if (!byLang.TryGetValue(langId, out var map))
        {
            map = new Dictionary<(string DefType, string DefName, string Field), DefInjectedEntry>(DefInjKeyComparer.Instance);
            byLang[langId] = map;
        }
        map[(entry.DefType, entry.DefName, entry.Field)] = entry;
    }

    /// <summary>BuildCore = Discover + ParseFiles + BuildDefDatabase（供 GetDatabase 懒加载复用）。</summary>
    internal (DefDatabase Db, bool ActiveModsKnown) BuildCore(string? version, bool includeInactive)
    {
        var discovery = Discover(version, includeInactive);
        _lastDiscovery = discovery;
        return BuildFromDiscovery(discovery);
    }

    private (DefDatabase Db, bool ActiveModsKnown) BuildFromDiscovery(BuildDiscoveryResult discovery, BuildTimings? timings = null)
    {
        timings ??= new BuildTimings();
        var parsed = timings.Measure(ref timings.ParseMs, () => ParseFiles(discovery, discovery.Fingerprint.Files));
        Perf($"parse done {timings.ParseMs}ms defs={parsed.Defs.Count} templates={parsed.Templates.Count} patches={parsed.Patches.Count} languages={parsed.Localization.Languages.Count}");
        var db = timings.Measure(ref timings.IndexMs, () => BuildDefDatabase(discovery.VersionKey, discovery.Packs,
            parsed.Defs.ToArray(), parsed.Templates.ToArray(), parsed.Patches.ToArray(),
            discovery.Fingerprint, discovery.InstalledOrActive, parsed.Localization,
            PatchRecomputeOptions.Full));
        Perf($"index done {timings.IndexMs}ms defCount={db.Stats.DefCount}（全量，recompute）");
        foreach (var def in db.Defs) _defOwners[def] = db;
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

    private (List<FileChange> Changes, List<LanguageRecord> Languages) BuildFileChanges(BuildDiscoveryResult discovery, FileDiff diff, BuildTimings? timings = null)
    {
        var filesToParse = new List<FileFingerprint>();
        filesToParse.AddRange(diff.Changed);
        filesToParse.AddRange(diff.Added);

        var changes = new List<FileChange>();
        var languages = new List<LanguageRecord>();
        if (filesToParse.Count > 0)
        {
            timings ??= new BuildTimings();
            var parsed = timings.Measure(ref timings.ParseMs, () => ParseFiles(discovery, filesToParse));
            languages = parsed.Localization.Languages;

            var defsByFile = new Dictionary<(string PackId, string File), List<DefRecord>>(PackFileComparer.Instance);
            foreach (var d in parsed.Defs)
            {
                if (!defsByFile.TryGetValue((d.Pack.PackageId, d.File), out var list))
                {
                    list = new List<DefRecord>();
                    defsByFile[(d.Pack.PackageId, d.File)] = list;
                }
                list.Add(d);
            }
            var templatesByFile = new Dictionary<(string PackId, string File), List<TemplateRecord>>(PackFileComparer.Instance);
            foreach (var t in parsed.Templates)
            {
                if (!templatesByFile.TryGetValue((t.Pack.PackageId, t.File), out var list))
                {
                    list = new List<TemplateRecord>();
                    templatesByFile[(t.Pack.PackageId, t.File)] = list;
                }
                list.Add(t);
            }
            var patchesByFile = new Dictionary<(string PackId, string File), List<PatchRecord>>(PackFileComparer.Instance);
            foreach (var p in parsed.Patches)
            {
                if (!patchesByFile.TryGetValue((p.Pack.PackageId, p.File), out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByFile[(p.Pack.PackageId, p.File)] = list;
                }
                list.Add(p);
            }
            var keyedByFile = new Dictionary<(string PackId, string File), List<KeyedContribution>>(PackFileComparer.Instance);
            foreach (var c in parsed.Localization.KeyedContributions ?? new List<KeyedContribution>())
            {
                if (!keyedByFile.TryGetValue((c.Pack.PackageId, c.File), out var list))
                {
                    list = new List<KeyedContribution>();
                    keyedByFile[(c.Pack.PackageId, c.File)] = list;
                }
                list.Add(c);
            }
            var defInjectedByFile = new Dictionary<(string PackId, string File), List<DefInjectedContribution>>(PackFileComparer.Instance);
            foreach (var c in parsed.Localization.DefInjectedContributions ?? new List<DefInjectedContribution>())
            {
                if (!defInjectedByFile.TryGetValue((c.Pack.PackageId, c.File), out var list))
                {
                    list = new List<DefInjectedContribution>();
                    defInjectedByFile[(c.Pack.PackageId, c.File)] = list;
                }
                list.Add(c);
            }

            var addedKeys = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
            foreach (var f in diff.Added) addedKeys.Add((f.PackId, f.Key));

            foreach (var f in filesToParse)
            {
                var fileKey = (f.PackId, f.Key);
                changes.Add(new FileChange
                {
                    PackId = f.PackId,
                    File = f.Key,
                    Kind = addedKeys.Contains(fileKey) ? ChangeKind.Added : ChangeKind.Changed,
                    Fingerprint = f,
                    FileKind = f.Kind,
                    Defs = defsByFile.GetValueOrDefault(fileKey) ?? new List<DefRecord>(),
                    Templates = templatesByFile.GetValueOrDefault(fileKey) ?? new List<TemplateRecord>(),
                    Patches = patchesByFile.GetValueOrDefault(fileKey) ?? new List<PatchRecord>(),
                    Keyed = keyedByFile.GetValueOrDefault(fileKey),
                    DefInjected = defInjectedByFile.GetValueOrDefault(fileKey)
                });
            }
        }

        foreach (var f in diff.Removed)
        {
            changes.Add(new FileChange
            {
                PackId = f.PackId,
                File = f.Key,
                Kind = ChangeKind.Removed,
                FileKind = f.Kind
            });
        }
        return (changes, languages);
    }

    /// <summary>由文件级增量 changes 构造补丁关联增量合并参数（P0-1）：收集变更/新增 def、模板与变更补丁文件。</summary>
    private static PatchRecomputeOptions BuildIncrementalPatchRecompute(IReadOnlyList<FileChange> changes)
    {
        var changedDefs = new List<DefRecord>();
        var changedTemplates = new List<TemplateRecord>();
        var fullRecomputePatchFiles = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
        foreach (var change in changes)
        {
            if (change.Kind == ChangeKind.Removed) continue;
            if (change.Defs is { Count: > 0 }) changedDefs.AddRange(change.Defs);
            if (change.Templates is { Count: > 0 }) changedTemplates.AddRange(change.Templates);
            if (change.Patches is { Count: > 0 }) fullRecomputePatchFiles.Add((change.PackId, change.File));
        }
        return new PatchRecomputeOptions
        {
            ChangedDefs = changedDefs,
            ChangedTemplates = changedTemplates,
            FullRecomputePatchFiles = fullRecomputePatchFiles
        };
    }

    /// <summary>
    /// ①（P0-3）以内存中上一构建的 DefDatabase 为基，按 FileChange 删旧加新生成更新后的
    /// def/模板/补丁数组（跳过 ReadAllRows 全量行读取）。仅适用于无语言文件变更的场景。
    /// 数组无需整体重排：BuildDefDatabase 内部按 (loadOrder, file, seq) 排序，
    /// 同 (loadOrder, file) 组的有效 def 判定只依赖组内 seq 序（旧记录保持原序，新记录为解析序）。
    /// </summary>
    private static (DefRecord[] Defs, TemplateRecord[] Templates, PatchRecord[] Patches) ApplyIncrementalChanges(
        DefDatabase prevDb, IReadOnlyList<FileChange> changes)
    {
        var affectedFiles = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
        var newDefs = new List<DefRecord>();
        var newTemplates = new List<TemplateRecord>();
        var newPatches = new List<PatchRecord>();
        foreach (var change in changes)
        {
            affectedFiles.Add((change.PackId, change.File));
            if (change.Kind == ChangeKind.Removed) continue;
            if (change.Defs is { Count: > 0 }) newDefs.AddRange(change.Defs);
            if (change.Templates is { Count: > 0 }) newTemplates.AddRange(change.Templates);
            if (change.Patches is { Count: > 0 }) newPatches.AddRange(change.Patches);
        }

        // 上一构建的加载顺序可能已过期（包顺序变化），BuildDefDatabase 内部按本次 packs 的
        // loadOrder 统一排序（LoadOrderedPack 按 packageId 解析），此处无需处理顺序。
        var defs = new List<DefRecord>(Math.Max(0, prevDb.Defs.Count - affectedFiles.Count) + newDefs.Count);
        foreach (var d in prevDb.Defs)
            if (!affectedFiles.Contains((d.Pack.PackageId, d.File))) defs.Add(d);
        defs.AddRange(newDefs);

        var templates = new List<TemplateRecord>(Math.Max(0, prevDb.Templates.Count - affectedFiles.Count) + newTemplates.Count);
        foreach (var t in prevDb.Templates)
            if (!affectedFiles.Contains((t.Pack.PackageId, t.File))) templates.Add(t);
        templates.AddRange(newTemplates);

        // 补丁顺序无关正确性（查询按关联集合工作），保持旧序 + 新补丁追加即可；PatchId 已由 ApplyFileChanges 同步。
        var patches = new List<PatchRecord>(Math.Max(0, prevDb.Patches.Count - affectedFiles.Count) + newPatches.Count);
        foreach (var p in prevDb.Patches)
            if (!affectedFiles.Contains((p.Pack.PackageId, p.File))) patches.Add(p);
        patches.AddRange(newPatches);

        return (defs.ToArray(), templates.ToArray(), patches.ToArray());
    }

    /// <summary>①（P0-3）无语言变更时复用内存 LocalizationIndex 的生效条目（零读取，~O(生效条目) 重构）。</summary>
    private static LocalizationBuildData ReuseLocalizationBuildData(DefDatabase prevDb)
    {
        var keyed = new List<KeyedEntry>();
        foreach (var map in prevDb.Localization.KeyedByLang.Values) keyed.AddRange(map.Values);
        var defInjected = new List<DefInjectedEntry>();
        foreach (var map in prevDb.Localization.DefInjectedByLang.Values) defInjected.AddRange(map.Values);
        return new LocalizationBuildData
        {
            Languages = prevDb.Localization.Languages,
            EffectiveKeyed = keyed,
            EffectiveDefInjected = defInjected
        };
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
        ContentPack pack, string folderPath,
        List<PendingFile> files, HashSet<string> seenKeys)
    {
        if (!Directory.Exists(folderPath)) return;
        // 一次遍历整个加载目录（旧实现对 Defs/Patches/Languages 各枚举一次目录树），
        // 按相对路径首段分类；文件 stat 用同一 FileInfo 实例取 Length + LastWriteTimeUtc（各 1 次 syscall）。
        foreach (var absPath in Directory.EnumerateFiles(folderPath, "*.xml", SearchOption.AllDirectories))
        {
            // 跳过以 "._" 或 "." 开头的文件（如 ".DS_Store"），与游戏 XmlAssetsInModFolder 一致。
            var fileName = Path.GetFileName(absPath);
            if (fileName.StartsWith("._", StringComparison.Ordinal) || fileName.StartsWith(".", StringComparison.Ordinal))
                continue;

            // 同名相对路径（相对加载目录根）高优先级目录优先：保留第一个出现的；统一用 "/" 分隔（规范约定）。
            var rel = Path.GetRelativePath(folderPath, absPath).Replace('\\', '/');
            var slash = rel.IndexOf('/');
            if (slash <= 0) continue; // 加载目录根下的 xml 不属于任何内容类（与旧实现只枚举三个子目录一致）
            var kind = rel[..slash] switch
            {
                "Defs" => FileKind.Defs,
                "Patches" => FileKind.Patches,
                "Languages" => FileKind.Languages,
                _ => (FileKind?)null
            };
            if (kind == null) continue; // 跳过 About/ 等其他目录

            var key = rel;
            if (!seenKeys.Add(pack.PackageId + "|" + key)) continue;

            var fi = new FileInfo(absPath);
            files.Add(new PendingFile
            {
                Pack = pack,
                Path = absPath,
                Key = key,
                Kind = kind.Value,
                Length = fi.Length,
                MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks
            });
        }
    }

    /// <summary>
    /// 收集 tar 语言包内全部 xml 条目为虚拟 PendingFile（Path=&lt;tar绝对路径&gt;!/&lt;条目&gt;，Key=Languages/&lt;语言名&gt;/&lt;条目&gt;）。
    /// 指纹取 tar 文件自身 (Length, MtimeUtcTicks)（每 tar 一次 stat）；tar 变化 → 全部条目判为 changed → 语言全量重解析。
    /// 损坏/不可读 tar 枚举为空，不产出任何条目。
    /// </summary>
    private static void CollectTarLanguageFiles(
        ContentPack pack, string tarPath, string langName,
        List<PendingFile> files, HashSet<string> seenKeys)
    {
        var entries = TarLanguageContent.EnumerateXmlEntries(tarPath);
        if (entries.Count == 0) return;

        var fi = new FileInfo(tarPath);
        var length = fi.Length;
        var mtimeTicks = fi.LastWriteTimeUtc.Ticks;
        foreach (var (entryName, _) in entries)
        {
            var key = $"Languages/{langName}/{entryName}";
            if (!seenKeys.Add(pack.PackageId + "|" + key)) continue;
            files.Add(new PendingFile
            {
                Pack = pack,
                Path = tarPath + TarLanguageContent.EntrySeparator + entryName,
                Key = key,
                Kind = FileKind.Languages,
                Length = length,
                MtimeUtcTicks = mtimeTicks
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

    /// <summary>默认缓存路径：与服务器同目录（程序集基目录）下的 defdb.db（无缓存存储时的兜底报告）。</summary>
    private static string DefaultCachePath()
        => Path.Combine(AppContext.BaseDirectory, "defdb.db");

    /// <summary>缓存数据库文件大小（字节）；文件缺失或不可访问返回 0。</summary>
    private static long GetDatabaseSizeBytes(string cachePath)
    {
        try
        {
            return File.Exists(cachePath) ? new FileInfo(cachePath).Length : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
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

        /// <summary>语言目录（遍历顺序 = DirSeq 升序）。</summary>
        public List<LanguageDir> LanguageDirs { get; init; } = new();

        public required bool ActiveModsKnown { get; init; }

        /// <summary>「已安装或激活」packageId 集合（MayRequire 判定用）。</summary>
        public required HashSet<string> InstalledOrActive { get; init; }
    }

    /// <summary>ParseFiles 的返回：Def/模板/补丁记录 + 本地化构建数据。</summary>
    internal sealed record ParseResult(
        List<DefRecord> Defs, List<TemplateRecord> Templates, List<PatchRecord> Patches,
        LocalizationBuildData Localization);

    /// <summary>语言构建期可变中间态（最终转成 LanguageRecord）。</summary>
    private sealed class LanguageBuilder
    {
        public required string FolderName { get; init; }
        public string? LegacyFolderName { get; init; }
        public string? FriendlyNameEnglish { get; set; }
        public readonly List<LanguageDir> Dirs = new();
    }

    private sealed record FileDiff(List<FileFingerprint> Changed, List<FileFingerprint> Added, List<FileFingerprint> Removed);

    /// <summary>
    /// 补丁相关性重算选项。null = 不重算（cache-hit / 索引级更新，关联来自缓存）；
    /// Full = 全量重算（forceRefresh 全量构建，全部补丁在完整文档上重跑）；
    /// 文件级增量 = 增量合并：仅变更补丁文件的补丁在完整文档上重算，其余补丁用「变更 def 子集」
    /// 小文档做 delta 合并，避免 8k+ 补丁 × 完整文档 XPath 求值（全量构建最大单项开销，P0-1 优化）。
    /// </summary>
    internal sealed record PatchRecomputeOptions
    {
        public static PatchRecomputeOptions Full { get; } = new() { RecomputeAll = true };

        /// <summary>true：全部补丁在完整文档上重算（全量构建）。</summary>
        public bool RecomputeAll { get; init; }

        /// <summary>需在完整文档上重算的补丁来源文件（变更补丁文件；ParseFiles 产出空关联）。
        /// 键 (packageId, 相对路径) 忽略大小写。</summary>
        public HashSet<(string PackId, string File)>? FullRecomputePatchFiles { get; init; }

        /// <summary>本次变更新增/修改的 Def（增量匹配小文档）。</summary>
        public IReadOnlyList<DefRecord> ChangedDefs { get; init; } = Array.Empty<DefRecord>();

        /// <summary>本次变更新增/修改的模板（含 Name-only，供 @Name 匹配）。</summary>
        public IReadOnlyList<TemplateRecord> ChangedTemplates { get; init; } = Array.Empty<TemplateRecord>();

        /// <summary>delta 重算后填写：关联发生变化的补丁 patch_id（定向重写 patch_defs/patch_types 用，P0-4）。</summary>
        public ConcurrentDictionary<int, byte> AffectedPatchIds { get; init; } = new();
    }

    private sealed record PackEntry(ContentPack Pack, ModRecord? Mod);

    private sealed record PendingFile
    {
        public required ContentPack Pack { get; init; }
        public required string Path { get; init; }
        public required string Key { get; init; }
        public required FileKind Kind { get; init; }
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
