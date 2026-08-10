using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace RimworldDataServer.Services;

/// <summary>
/// Def 数据库构建管线 + 查询 API：按游戏版本构建并缓存 Def 数据库
/// （统一内容包系统：游戏包 + 本地 mod + 创意工坊 mod；统一加载顺序由 ModsConfig 决定），
/// 提供 Def/模板/补丁查询、搜索、按类型列出与继承合并解析。
/// 构建管线 = Discover（内容包/文件发现，仅 stat）→ ParseFiles（并行解析 XML → 记录）
/// → BuildDefDatabase（记录 → 继承注册 + 索引，幂等）；Initialize 接入 SQLite 缓存
/// （cache-hit / 文件级增量 / 索引级增量 / forceRefresh 全量）。
/// 本类按职责拆分为 partial 分部文件：本文件为核心（字段/Initialize/GetDatabase/版本与缓存辅助），
/// 其余见 DefCatalogService.{Queries,Localization,Build,Incremental,ContentPacks,Types}.cs。
/// </summary>
public sealed partial class DefCatalogService
{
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
            // totalMs 从管线入口计时（含 discover 阶段）：与 timings[discover=...] 对照时不会出现
            // totalMs < discover 的误导性矛盾（旧实现 Stopwatch 在 discover 之后才启动）。
            var sw = Stopwatch.StartNew();
            Perf($"initialize start version={version ?? "current"} includeInactive={includeInactive} forceRefresh={forceRefresh}");
            var discovery = timings.Measure(ref timings.DiscoverMs, () => Discover(version, includeInactive));
            var tarLangCount = discovery.LanguageDirs.Count(d => d.TarPath != null);
            Perf($"discover done {timings.DiscoverMs}ms files={discovery.Fingerprint.Files.Count} packs={discovery.Packs.Count} langDirs={discovery.LanguageDirs.Count} tarLangs={tarLangCount} detail[{discovery.DiscoverDetail}]");
            var versionKey = discovery.VersionKey;
            // SQLite 缓存键与内存键一致（版本 + 模式）：两种模式分开缓存，互不覆盖。
            var cacheKey = DbCacheKey(versionKey, includeInactive);
            _lastParsedFiles = null;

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

                            // 内存 record 集套用：语言文件未变且内存有上一构建时，以它为基删旧加新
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
                 + $"cacheRead={timings.CacheReadMs} cacheWrite={timings.CacheWriteMs} diff={timings.DiffMs}]（totalMs 含 discover）");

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

    /// <summary>规范化版本键："current"/null/"" → 游戏版本 major.minor（无版本抛 game_version_unknown）；否则校验格式并返回 major.minor。</summary>
    public string ResolveVersionKey(string? version)
        => ResolveVersion(version).Key;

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
}
