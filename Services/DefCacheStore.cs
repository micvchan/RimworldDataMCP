using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RimworldDataServer.Services;

/// <summary>增量更新的文件变化类型。</summary>
public enum ChangeKind
{
    Changed,
    Added,
    Removed
}

/// <summary>一个文件的增量变化（SQLite 行级增删的最小单位）。</summary>
public sealed record FileChange
{
    /// <summary>内容包 packageId（cache_files.pack_id）。</summary>
    public required string PackId { get; init; }

    /// <summary>内容包内相对路径（FileFingerprint.Key）。</summary>
    public required string File { get; init; }

    public required ChangeKind Kind { get; init; }

    /// <summary>Changed/Added 时提供（含绝对路径与 stat）。</summary>
    public FileFingerprint? Fingerprint { get; init; }

    /// <summary>Changed/Added 时提供（该文件解析出的新记录）。</summary>
    public List<DefRecord>? Defs { get; init; }

    public List<TemplateRecord>? Templates { get; init; }

    public List<PatchRecord>? Patches { get; init; }

    /// <summary>文件类别（语言文件走本地化增量；Removed 时由旧指纹提供）。</summary>
    public FileKind FileKind { get; init; } = FileKind.Defs;
}

/// <summary>SQLite 行读出的全部记录（重建 DefDatabase 用）。</summary>
public sealed record DbRows
{
    /// <summary>按 load_order 升序。</summary>
    public List<ContentPack> ContentPacks { get; init; } = new();

    public List<DefRecord> Defs { get; init; } = new();

    public List<TemplateRecord> Templates { get; init; } = new();

    public List<PatchRecord> Patches { get; init; } = new();

    /// <summary>本地化行数据（语言 + 生效 Keyed/DefInjected）。</summary>
    public LocalizationBuildData Localization { get; init; } = new();

    public bool ActiveModsKnown { get; init; }
}

/// <summary>缓存中持久化的指纹（等价 DefFingerprint 的持久化视图）。</summary>
public sealed record StoredFingerprint
{
    /// <summary>loadOrder 升序的 packageId 列表（来自 content_packs）。</summary>
    public required List<string> ContentPackOrder { get; init; }

    /// <summary>ModsConfig activeMods 顺序（来自 meta.active_order_json）。</summary>
    public required List<string> ActiveOrder { get; init; }

    /// <summary>文件级指纹（来自 cache_files）。</summary>
    public required List<FileFingerprint> Files { get; init; }
}

/// <summary>
/// Def 数据库 SQLite 持久化层：单文件缓存（defdb.db），低层行级读写，不做索引重算。
/// 缓存键 = 调用方传入的版本键（"major.minor"；含未激活模式时为 "major.minor#inactive"，
/// 两种模式在同一个 defdb.db 内分行存放、互不覆盖）。所有写操作在单事务内完成（BEGIN IMMEDIATE）；
/// 写入全部批量（多行 VALUES + UPSERT）。初始化优先：不建二级索引、无 FTS5 全文索引
/// （搜索统一走内存路径，搜索频率低，不值得为它付出写入开销）。
/// 损坏容错：Has / TryReadStoredFingerprint 对 SqliteException / IOException / schema 不兼容一律返回 false / null。
/// </summary>
public sealed class DefCacheStore
{
    public const string DbFileName = "defdb.db";

    private readonly object _gate = new();
    private bool _schemaReady;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public DefCacheStore(string cacheDir)
    {
        CacheDir = cacheDir;
        CachePath = Path.Combine(cacheDir, DbFileName);
        Directory.CreateDirectory(cacheDir);
    }

    /// <summary>缓存目录。</summary>
    public string CacheDir { get; }

    /// <summary>defdb.db 完整路径。</summary>
    public string CachePath { get; }

    /// <summary>写阶段级进度观察者（可选；注入以定位 cacheWrite 内部各分块耗时）。</summary>
    public Action<string>? PerfSink { get; set; }

    private void Perf(string message) => PerfSink?.Invoke($"[store] {message}");

    /// <summary>该版本缓存存在且 schema 可用（meta 中有该版本行）。损坏/缺失/不兼容返回 false。</summary>
    public bool Has(string version)
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(CachePath)) return false;
                using var conn = OpenConnection();
                EnsureSchema(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM meta WHERE version = $version";
                cmd.Parameters.AddWithValue("$version", version);
                return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
            }
        }
        catch (SqliteException) { return false; }
        catch (IOException) { return false; }
    }

    /// <summary>删除该版本全部相关行（forceRefresh 用）。</summary>
    public void Delete(string version)
    {
        lock (_gate)
        {
            if (!File.Exists(CachePath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            DeleteVersionRows(conn, tx, version);
            tx.Commit();
        }
    }

    /// <summary>分块事务全量写入：删除该版本全部行，再分批插入全部记录 + cache_files + meta（meta 最后写）。</summary>
    public void WriteFull(string version, DefDatabase db, bool activeModsKnown)
    {
        lock (_gate)
        {
            try
            {
                WriteFullCore(version, db, activeModsKnown);
            }
            catch (SqliteException) when (File.Exists(CachePath))
            {
                // 损坏文件（如被外部改写）：删除后重建一次。
                TryDeleteDbFile();
                WriteFullCore(version, db, activeModsKnown);
            }
        }
    }

    /// <summary>读缓存中的指纹；文件缺失/损坏/schema 不兼容返回 null。</summary>
    public StoredFingerprint? TryReadStoredFingerprint(string version)
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(CachePath)) return null;
                using var conn = OpenConnection();
                EnsureSchema(conn);

                string? activeOrderJson;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT active_order_json FROM meta WHERE version = $version";
                    cmd.Parameters.AddWithValue("$version", version);
                    activeOrderJson = cmd.ExecuteScalar() as string;
                }
                if (activeOrderJson == null) return null;

                var contentPackOrder = new List<string>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT pack_id FROM content_packs WHERE version = $version ORDER BY load_order";
                    cmd.Parameters.AddWithValue("$version", version);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) contentPackOrder.Add(reader.GetString(0));
                }

                var files = new List<FileFingerprint>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT pack_id, file_key, path, length, mtime_utc_ticks, is_patch, kind
                        FROM cache_files WHERE version = $version ORDER BY pack_id, file_key
                        """;
                    cmd.Parameters.AddWithValue("$version", version);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var kind = ParseFileKind(reader.IsDBNull(6) ? null : reader.GetString(6));
                        files.Add(new FileFingerprint
                        {
                            PackId = reader.GetString(0),
                            Key = reader.GetString(1),
                            Path = reader.GetString(2),
                            Length = reader.GetInt64(3),
                            MtimeUtcTicks = reader.GetInt64(4),
                            IsPatch = reader.GetInt32(5) != 0,
                            Kind = kind
                        });
                    }
                }

                var activeOrder = JsonSerializer.Deserialize<List<string>>(activeOrderJson, JsonOpts) ?? new List<string>();
                return new StoredFingerprint
                {
                    ContentPackOrder = contentPackOrder,
                    ActiveOrder = activeOrder,
                    Files = files
                };
            }
        }
        catch (SqliteException) { return null; }
        catch (IOException) { return null; }
    }

    /// <summary>读全部行重建记录（Node 惰性，不解析 XML）；文件缺失抛异常由调用方处理。</summary>
    public DbRows ReadAllRows(string version)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);

            var packs = new List<ContentPack>();
            var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT pack_id, kind, package_id, name, directory_name, root_path, load_order, is_active
                    FROM content_packs WHERE version = $version ORDER BY load_order
                    """;
                cmd.Parameters.AddWithValue("$version", version);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var pack = new ContentPack
                    {
                        Kind = ParseKind(reader.GetString(1)),
                        PackageId = reader.GetString(2),
                        Name = reader.IsDBNull(3) ? null : reader.GetString(3),
                        DirectoryName = reader.GetString(4),
                        RootPath = reader.GetString(5),
                        LoadOrder = reader.GetInt32(6),
                        IsActive = reader.GetInt32(7) != 0
                    };
                    packs.Add(pack);
                    packById[pack.PackageId] = pack;
                }
            }

            var defs = new List<DefRecord>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT pack_id, file, file_path, seq, def_name, name, type, own_label, own_description, parent_name, is_abstract, may_require, raw_xml
                    FROM defs WHERE version = $version
                    """;
                cmd.Parameters.AddWithValue("$version", version);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var packId = reader.GetString(0);
                    defs.Add(new DefRecord
                    {
                        DefName = reader.GetString(4),
                        Name = reader.IsDBNull(5) ? null : reader.GetString(5),
                        Type = reader.GetString(6),
                        Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                        File = reader.GetString(1),
                        FilePath = reader.GetString(2),
                        OwnLabel = reader.IsDBNull(7) ? null : reader.GetString(7),
                        OwnDescription = reader.IsDBNull(8) ? null : reader.GetString(8),
                        ParentName = reader.IsDBNull(9) ? null : reader.GetString(9),
                        IsAbstract = reader.GetInt32(10) != 0,
                        MayRequire = reader.IsDBNull(11) ? null : reader.GetString(11),
                        RawXml = reader.GetString(12),
                        Seq = reader.GetInt32(3)
                    });
                }
            }

            var templates = new List<TemplateRecord>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT pack_id, file, file_path, seq, name, def_name, type, own_label, parent_name, is_abstract, may_require, raw_xml
                    FROM templates WHERE version = $version
                    """;
                cmd.Parameters.AddWithValue("$version", version);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var packId = reader.GetString(0);
                    templates.Add(new TemplateRecord
                    {
                        Name = reader.GetString(4),
                        DefName = reader.IsDBNull(5) ? null : reader.GetString(5),
                        Type = reader.GetString(6),
                        Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                        File = reader.GetString(1),
                        FilePath = reader.GetString(2),
                        OwnLabel = reader.IsDBNull(7) ? null : reader.GetString(7),
                        ParentName = reader.IsDBNull(8) ? null : reader.GetString(8),
                        IsAbstract = reader.GetInt32(9) != 0,
                        MayRequire = reader.IsDBNull(10) ? null : reader.GetString(10),
                        RawXml = reader.GetString(11),
                        Seq = reader.GetInt32(3)
                    });
                }
            }

            // patches + patch_defs/patch_types。
            var patches = new List<PatchRecord>();
            var patchRows = new List<(int PatchId, string PackId, string File, string FilePath, string Operation, string XPathsJson, string RawXml)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT patch_id, pack_id, file, file_path, operation, xpaths_json, raw_xml
                    FROM patches WHERE version = $version ORDER BY patch_id
                    """;
                cmd.Parameters.AddWithValue("$version", version);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    patchRows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
                }
            }

            var defNamesByPatch = ReadStringMap(conn, version, "patch_defs");
            var typesByPatch = ReadStringMap(conn, version, "patch_types");
            foreach (var (patchId, packId, file, filePath, operation, xpathsJson, rawXml) in patchRows)
            {
                patches.Add(new PatchRecord
                {
                    PatchId = patchId,
                    Operation = operation,
                    Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                    File = file,
                    FilePath = filePath,
                    XPaths = JsonSerializer.Deserialize<List<string>>(xpathsJson, JsonOpts) ?? new List<string>(),
                    MatchedDefNames = defNamesByPatch.TryGetValue(patchId, out var dn) ? dn : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    MatchedTypes = typesByPatch.TryGetValue(patchId, out var tp) ? tp : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    RawXml = rawXml
                });
            }

            // 与全量构建一致：按 (pack load_order, file, seq) 排序。
            defs.Sort(CompareByPackFileSeq(packById));
            templates.Sort(CompareTemplateByPackFileSeq(packById));

            var localization = ReadLocalization(conn, version, packById);
            var activeModsKnown = ReadActiveModsKnown(conn, version);
            return new DbRows
            {
                ContentPacks = packs,
                Defs = defs,
                Templates = templates,
                Patches = patches,
                Localization = localization,
                ActiveModsKnown = activeModsKnown
            };
        }
    }

    /// <summary>读取本地化行（语言 + 生效 Keyed/DefInjected），供缓存加载重建 LocalizationIndex。</summary>
    private static LocalizationBuildData ReadLocalization(
        SqliteConnection conn, string version, Dictionary<string, ContentPack> packById)
    {
        var languages = new List<LanguageRecord>();
        var langById = new Dictionary<string, LanguageRecord>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT folder_name, friendly_name_english, is_default
                FROM languages WHERE version = $version ORDER BY folder_name
                """;
            cmd.Parameters.AddWithValue("$version", version);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var folderName = reader.GetString(0);
                var lang = new LanguageRecord
                {
                    FolderName = folderName,
                    LegacyFolderName = ModContentResolver.DeriveLegacyFolderName(folderName),
                    FriendlyNameEnglish = reader.GetString(1),
                    IsDefault = reader.GetInt32(2) != 0
                };
                languages.Add(lang);
                langById[folderName] = lang;
            }
        }

        if (langById.Count > 0)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT folder_name, pack_id, load_folder, dir_path, folder_idx, dir_seq
                    FROM language_dirs WHERE version = $version ORDER BY folder_name, dir_seq
                    """;
                cmd.Parameters.AddWithValue("$version", version);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var folderName = reader.GetString(0);
                    if (!langById.TryGetValue(folderName, out var lang)) continue;
                    var packId = reader.GetString(1);
                    var dirPath = reader.GetString(3);
                    lang.Dirs.Add(new LanguageDir
                    {
                        Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                        LoadFolder = reader.GetString(2),
                        Path = dirPath,
                        // 缓存不存 tar 标记：dir_path 以 ".tar" 结尾即 tar 语言包（真实语言目录不会以 ".tar" 结尾）。
                        TarPath = dirPath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) ? dirPath : null,
                        FolderIdx = reader.GetInt32(4),
                        DirSeq = reader.GetInt64(5)
                    });
                }
            }
        }

        var keyed = new List<KeyedEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT folder_name, key, value, is_placeholder, line, pack_id, load_folder, file, file_path
                FROM keyed WHERE version = $version
                """;
            cmd.Parameters.AddWithValue("$version", version);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var folderName = reader.GetString(0);
                if (!langById.TryGetValue(folderName, out var lang)) continue;
                var packId = reader.GetString(5);
                keyed.Add(new KeyedEntry
                {
                    Language = lang,
                    Key = reader.GetString(1),
                    Value = reader.GetString(2),
                    IsPlaceholder = reader.GetInt32(3) != 0,
                    Line = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                    LoadFolder = reader.GetString(6),
                    File = reader.GetString(7),
                    FilePath = reader.GetString(8)
                });
            }
        }

        var defInjected = new List<DefInjectedEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT folder_name, def_type, def_name, field, value, is_placeholder, line, pack_id, load_folder, file, file_path
                FROM def_injected WHERE version = $version
                """;
            cmd.Parameters.AddWithValue("$version", version);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var folderName = reader.GetString(0);
                if (!langById.TryGetValue(folderName, out var lang)) continue;
                var packId = reader.GetString(7);
                defInjected.Add(new DefInjectedEntry
                {
                    Language = lang,
                    DefType = reader.GetString(1),
                    DefName = reader.GetString(2),
                    Field = reader.GetString(3),
                    Value = reader.GetString(4),
                    IsPlaceholder = reader.GetInt32(5) != 0,
                    Line = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    Pack = packById.TryGetValue(packId, out var p) ? p : CreateFallbackPack(packId),
                    LoadFolder = reader.GetString(8),
                    File = reader.GetString(9),
                    FilePath = reader.GetString(10)
                });
            }
        }

        return new LocalizationBuildData
        {
            Languages = languages,
            EffectiveKeyed = keyed,
            EffectiveDefInjected = defInjected
        };
    }

    /// <summary>增量：按 (packId, file) 删/插行 + 更新 cache_files。
    /// 语言文件变化不在此维护生效行：调用方在内存合并后调用 WriteLocalization 整组重写
    /// keyed/def_injected（SQLite 不再存 raw 贡献行，也无须 SQL 端重算）。</summary>
    public void ApplyFileChanges(string version, IReadOnlyList<FileChange> changes)
    {
        if (changes.Count == 0) return;
        lock (_gate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            var nextPatchId = GetMaxPatchId(conn, tx, version) + 1;

            foreach (var change in changes)
            {
                if (change.FileKind == FileKind.Languages)
                {
                    // 语言文件：仅维护 cache_files 指纹（新增/修改 upsert，删除时清理行）。
                    if (change.Kind == ChangeKind.Removed)
                        DeleteCacheFileRow(conn, tx, version, change.PackId, change.File);
                    else if (change.Fingerprint != null)
                        UpsertCacheFile(conn, tx, version, change.Fingerprint);
                    continue;
                }

                if (change.Kind == ChangeKind.Removed)
                {
                    DeleteFileRows(conn, tx, version, change.PackId, change.File);
                    continue;
                }

                // Changed / Added：删除旧行再插入新行 + UPSERT cache_files。
                DeleteFileRows(conn, tx, version, change.PackId, change.File);
                InsertFileRows(conn, tx, version, change, ref nextPatchId);
                if (change.Fingerprint != null)
                    UpsertCacheFile(conn, tx, version, change.Fingerprint);
            }
            tx.Commit();
        }
    }

    /// <summary>一次性读取全部 tar 语言包条目列表缓存（单连接）：tar 路径 → (length, mtime, 条目名)。
    /// 命中判定在调用方完成（stat 与缓存一致才复用）。tar 条目与版本/模式无关，表不按 version 隔离。</summary>
    public ConcurrentDictionary<string, (long Length, long MtimeTicks, List<string> Names)> ReadTarEntries()
    {
        lock (_gate)
        {
            var result = new ConcurrentDictionary<string, (long, long, List<string>)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT tar_path, length, mtime_ticks, entries FROM tar_entries";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var names = JsonSerializer.Deserialize<List<string>>(reader.GetString(3));
                    if (names == null || names.Count == 0) continue;
                    result[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2), names);
                }
            }
            catch (SqliteException) { /* 读取失败按空处理 */ }
            catch (IOException) { /* 同上 */ }
            catch (UnauthorizedAccessException) { /* 同上 */ }
            return result;
        }
    }

    /// <summary>批量写回 tar 语言包条目列表缓存（单连接单事务）：覆盖各 tar 的旧行。
    /// 只传本次 Discover 中实际枚举过的 tar；写入失败不阻断构建（下次全包枚举兜底）。</summary>
    public void WriteTarEntries(IReadOnlyList<(string TarPath, long Length, long MtimeTicks, List<string> Names)> rows)
    {
        if (rows.Count == 0) return;
        lock (_gate)
        {
            try
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                using var tx = conn.BeginTransaction(deferred: false);
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM tar_entries WHERE tar_path = $p";
                    var p = del.Parameters.Add("$p", SqliteType.Text);
                    foreach (var row in rows)
                    {
                        p.Value = row.TarPath;
                        del.ExecuteNonQuery();
                    }
                }
                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO tar_entries (tar_path, length, mtime_ticks, entries) VALUES ($p, $l, $m, $e)";
                    var p = ins.Parameters.Add("$p", SqliteType.Text);
                    var l = ins.Parameters.Add("$l", SqliteType.Integer);
                    var m = ins.Parameters.Add("$m", SqliteType.Integer);
                    var e = ins.Parameters.Add("$e", SqliteType.Text);
                    foreach (var row in rows)
                    {
                        p.Value = row.TarPath;
                        l.Value = row.Length;
                        m.Value = row.MtimeTicks;
                        e.Value = JsonSerializer.Serialize(row.Names);
                        ins.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
            catch (SqliteException) { /* 缓存写入失败不影响构建 */ }
            catch (IOException) { /* 同上 */ }
            catch (UnauthorizedAccessException) { /* 同上 */ }
        }
    }

    /// <summary>索引级更新：仅内容包/顺序/元数据变化（文件未变）；重写本地化（顺序变化影响生效条目）。</summary>
    public void UpdateContentPacksAndMeta(string version, DefDatabase db, bool activeModsKnown, string updateMode)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            DeleteContentPacks(conn, tx, version);
            foreach (var pack in db.ContentPacks)
                InsertContentPack(conn, tx, version, pack);
            WriteLocalization(conn, tx, version, db.Localization);
            DeleteMeta(conn, tx, version);
            InsertMeta(conn, tx, version, updateMode, activeModsKnown, db);
            tx.Commit();
        }
    }

    /// <summary>重写该版本全部生效本地化（languages/language_dirs/keyed/def_injected）：
    /// 以内存 LocalizationIndex 合并结果为准，替代 raw 贡献行 + SQL 窗口重算。</summary>
    public void WriteLocalization(string version, LocalizationIndex loc)
    {
        lock (_gate)
        {
            if (!File.Exists(CachePath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            WriteLocalization(conn, tx, version, loc);
            tx.Commit();
        }
    }

    /// <summary>
    /// 重写该版本的补丁行与关联索引（patches/patch_defs/patch_types）：先删后按 db.Patches 重插。
    /// 文件级增量路径 changed 补丁由 ParseFiles 产出空关联，须按全量 defs 重算（recompute）后落库，
    /// 保证后续 cache-hit 读到正确关联；patch_id 按 db.Patches 顺序从 1 分配（与全量 InsertPatches 一致）。
    /// </summary>
    public void RebuildPatchIndex(string version, IEnumerable<PatchRecord> patches)
    {
        lock (_gate)
        {
            if (!File.Exists(CachePath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM patch_defs WHERE version = $version";
                del.Parameters.AddWithValue("$version", version);
                del.ExecuteNonQuery();
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM patch_types WHERE version = $version";
                del.Parameters.AddWithValue("$version", version);
                del.ExecuteNonQuery();
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM patches WHERE version = $version";
                del.Parameters.AddWithValue("$version", version);
                del.ExecuteNonQuery();
            }
            InsertPatches(conn, tx, version, patches);
            tx.Commit();
        }
    }

    /// <summary>
    /// 定向更新补丁关联（patch_defs / patch_types）：只重写关联变化的补丁（按 PatchRecord.PatchId），
    /// 替代 RebuildPatchIndex 的全量重写（文件级增量路径：8k+ 补丁全量重写 ~0.9s，此处只写变化者）。
    /// 补丁行本身不变（ApplyFileChanges 已维护），仅关联行需要与内存中 delta 合并后的结果一致。
    /// </summary>
    public void UpdatePatchAssociations(string version, IEnumerable<PatchRecord> affectedPatches)
    {
        lock (_gate)
        {
            if (!File.Exists(CachePath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction(deferred: false);
            var patchDefs = new BatchWriter(conn, tx,
                "INSERT INTO patch_defs (version, patch_id, def_name) VALUES ", 3);
            var patchTypes = new BatchWriter(conn, tx,
                "INSERT INTO patch_types (version, patch_id, type) VALUES ", 3);
            foreach (var patch in affectedPatches)
            {
                // 先删该补丁的旧关联行，再按内存中的新关联插入。
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM patch_defs WHERE version = $version AND patch_id = $patch_id";
                    del.Parameters.AddWithValue("$version", version);
                    del.Parameters.AddWithValue("$patch_id", patch.PatchId);
                    del.ExecuteNonQuery();
                }
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM patch_types WHERE version = $version AND patch_id = $patch_id";
                    del.Parameters.AddWithValue("$version", version);
                    del.Parameters.AddWithValue("$patch_id", patch.PatchId);
                    del.ExecuteNonQuery();
                }
                foreach (var defName in patch.MatchedDefNames)
                    patchDefs.Add(version, patch.PatchId, defName);
                foreach (var type in patch.MatchedTypes)
                    patchTypes.Add(version, patch.PatchId, type);
            }
            patchDefs.Flush();
            patchTypes.Flush();
            tx.Commit();
        }
    }

    // ------------------------------------------------------------------
    // 内部：schema / 连接
    // ------------------------------------------------------------------

    private SqliteConnection OpenConnection()
    {
        // 禁用连接池：缓存文件可被外部删除/覆写（损坏恢复、测试模拟损坏），避免文件句柄残留。
        var conn = new SqliteConnection($"Data Source={CachePath};Pooling=False");
        try
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            pragma.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            // 打开失败（如文件损坏）也释放句柄，便于后续删除重建。
            conn.Dispose();
            throw;
        }
    }

    private void EnsureSchema(SqliteConnection conn)
    {
        if (_schemaReady) return;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS meta (
                    version TEXT PRIMARY KEY,
                    update_mode TEXT NOT NULL,
                    built_at TEXT NOT NULL,
                    active_order_json TEXT NOT NULL,
                    active_mods_known INTEGER NOT NULL,
                    stats_json TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS cache_files (
                    version TEXT NOT NULL,
                    pack_id TEXT NOT NULL,
                    file_key TEXT NOT NULL,
                    path TEXT NOT NULL,
                    length INTEGER NOT NULL,
                    mtime_utc_ticks INTEGER NOT NULL,
                    is_patch INTEGER NOT NULL,
                    kind TEXT NOT NULL DEFAULT 'Defs',
                    PRIMARY KEY (version, pack_id, file_key)
                );
                CREATE TABLE IF NOT EXISTS content_packs (
                    version TEXT NOT NULL,
                    pack_id TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    package_id TEXT NOT NULL,
                    name TEXT,
                    directory_name TEXT NOT NULL,
                    root_path TEXT NOT NULL,
                    load_order INTEGER NOT NULL,
                    is_active INTEGER NOT NULL,
                    PRIMARY KEY (version, pack_id)
                );
                CREATE TABLE IF NOT EXISTS defs (
                    version TEXT NOT NULL,
                    pack_id TEXT NOT NULL,
                    file TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    def_name TEXT NOT NULL,
                    name TEXT,
                    type TEXT NOT NULL,
                    own_label TEXT,
                    own_description TEXT,
                    parent_name TEXT,
                    is_abstract INTEGER NOT NULL,
                    may_require TEXT,
                    raw_xml TEXT NOT NULL,
                    PRIMARY KEY (version, pack_id, file, seq)
                );
                CREATE TABLE IF NOT EXISTS templates (
                    version TEXT NOT NULL,
                    pack_id TEXT NOT NULL,
                    file TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    name TEXT NOT NULL,
                    def_name TEXT,
                    type TEXT NOT NULL,
                    own_label TEXT,
                    parent_name TEXT,
                    is_abstract INTEGER NOT NULL,
                    may_require TEXT,
                    raw_xml TEXT NOT NULL,
                    PRIMARY KEY (version, pack_id, file, seq)
                );
                CREATE TABLE IF NOT EXISTS patches (
                    version TEXT NOT NULL,
                    patch_id INTEGER NOT NULL,
                    pack_id TEXT NOT NULL,
                    file TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    operation TEXT NOT NULL,
                    xpaths_json TEXT NOT NULL,
                    raw_xml TEXT NOT NULL,
                    PRIMARY KEY (version, patch_id)
                );
                CREATE INDEX IF NOT EXISTS idx_patches_pack_file ON patches(pack_id, file);
                CREATE TABLE IF NOT EXISTS patch_defs (
                    version TEXT NOT NULL,
                    patch_id INTEGER NOT NULL,
                    def_name TEXT NOT NULL,
                    PRIMARY KEY (version, patch_id, def_name)
                );
                CREATE TABLE IF NOT EXISTS patch_types (
                    version TEXT NOT NULL,
                    patch_id INTEGER NOT NULL,
                    type TEXT NOT NULL,
                    PRIMARY KEY (version, patch_id, type)
                );
                CREATE TABLE IF NOT EXISTS languages (
                    version TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    friendly_name_english TEXT NOT NULL,
                    is_default INTEGER NOT NULL,
                    PRIMARY KEY (version, folder_name)
                );
                CREATE TABLE IF NOT EXISTS language_dirs (
                    version TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    pack_id TEXT NOT NULL,
                    load_folder TEXT NOT NULL,
                    dir_path TEXT NOT NULL,
                    folder_idx INTEGER NOT NULL,
                    dir_seq INTEGER NOT NULL,
                    PRIMARY KEY (version, folder_name, pack_id, dir_path)
                );
                CREATE TABLE IF NOT EXISTS keyed (
                    version TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    key TEXT NOT NULL,
                    value TEXT NOT NULL,
                    is_placeholder INTEGER NOT NULL,
                    line INTEGER,
                    pack_id TEXT NOT NULL,
                    load_folder TEXT NOT NULL,
                    file TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    PRIMARY KEY (version, folder_name, key)
                );
                CREATE TABLE IF NOT EXISTS def_injected (
                    version TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    def_type TEXT NOT NULL,
                    def_name TEXT NOT NULL,
                    field TEXT NOT NULL,
                    value TEXT NOT NULL,
                    is_placeholder INTEGER NOT NULL,
                    line INTEGER,
                    pack_id TEXT NOT NULL,
                    load_folder TEXT NOT NULL,
                    file TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    PRIMARY KEY (version, folder_name, def_type, def_name, field)
                );
                -- tar 语言包条目列表缓存：按 (length, mtime) 判定 tar 未变则跳过全包枚举
                -- （tar 指纹语义与 cache_files 一致：length+mtime 不变即视为内容不变）。
                CREATE TABLE IF NOT EXISTS tar_entries (
                    tar_path TEXT PRIMARY KEY,
                    length INTEGER NOT NULL,
                    mtime_ticks INTEGER NOT NULL,
                    entries TEXT NOT NULL
                );
                -- 旧缓存清理：生效条目以内存合并结果为准（WriteLocalization 直接落库），
                -- 不再保留 raw 贡献表与 SQL 端 RecomputeEffective 重算路径。
                DROP TABLE IF EXISTS keyed_raw;
                DROP TABLE IF EXISTS def_injected_raw;
                """;
            cmd.ExecuteNonQuery();
        }

        // 旧缓存清理：移除已废弃的二级索引（初始化优先：写入开销大、搜索收益小；搜索走内存路径）。
        foreach (var idx in new[]
                 {
                     "idx_defs_name", "idx_defs_type", "idx_defs_type_name", "idx_defs_pack",
                     "idx_templates_name", "idx_keyed_value", "idx_def_injected_name", "idx_def_injected_value"
                 })
        {
            using var drop = conn.CreateCommand();
            drop.CommandText = $"DROP INDEX IF EXISTS {idx}";
            drop.ExecuteNonQuery();
        }

        _schemaReady = true;
    }

    private void TryDeleteDbFile()
    {
        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch { /* 忽略 */ }
        try
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = CachePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
        catch (IOException) { /* 删除失败可忽略，后续操作会再报错 */ }
        catch (UnauthorizedAccessException) { /* 同上 */ }
        _schemaReady = false;
    }

    // ------------------------------------------------------------------
    // 内部：行写入
    // ------------------------------------------------------------------

    private void WriteFullCore(string version, DefDatabase db, bool activeModsKnown)
    {
        using var conn = OpenConnection();
        // 全量重建写入的是「可丢弃缓存」：关掉 synchronous 消除每次提交的 WAL fsync，加大页缓存减少换页。
        // 崩溃/掉电最多导致缓存损坏，已由损坏容错自动重建（Has / TryReadStoredFingerprint 返回 false / null），语义安全。
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous=OFF; PRAGMA cache_size=20000; PRAGMA temp_store=MEMORY;";
            pragma.ExecuteNonQuery();
        }
        EnsureSchema(conn);

        // 分块提交：全量写入数据量达数百 MB，单事务提交时把整段 WAL 一次性冲刷到磁盘极慢（实测 ~4s）。
        // 每块独立事务，WAL 随提交渐进落盘；meta 最后写入——任一块崩溃都只留下无 meta 的部分数据，
        // Has(version) 返回 false，下次全量重建，语义与单事务一致（不会读到半成品）。
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            DeleteVersionRows(conn, tx, version);
            var packs = new BatchWriter(conn, tx,
                "INSERT INTO content_packs (version, pack_id, kind, package_id, name, directory_name, root_path, load_order, is_active) VALUES ", 9);
            foreach (var pack in db.ContentPacks)
                packs.Add(version, pack.PackageId, pack.Kind.ToString(), pack.PackageId, pack.Name, pack.DirectoryName,
                    pack.RootPath, pack.LoadOrder, pack.IsActive ? 1 : 0);
            packs.Flush();
            tx.Commit();
            Perf($"chunk1 删除旧行+content_packs({db.ContentPacks.Count}) {sw.ElapsedMilliseconds}ms");
        }

        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            InsertDefs(conn, tx, version, db.Defs);
            tx.Commit();
            Perf($"chunk2 defs({db.Defs.Count}) {sw.ElapsedMilliseconds}ms");
        }

        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            InsertTemplates(conn, tx, version, db.Templates);
            InsertPatches(conn, tx, version, db.Patches);
            tx.Commit();
            Perf($"chunk3 templates({db.Templates.Count})+patches({db.Patches.Count}) {sw.ElapsedMilliseconds}ms");
        }

        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            InsertCacheFiles(conn, tx, version, db.Fingerprint.Files);
            tx.Commit();
            Perf($"chunk4 cache_files({db.Fingerprint.Files.Count}) {sw.ElapsedMilliseconds}ms");
        }

        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            // 生效条目以内存合并结果为准直写（替代 raw 贡献行 + SQL ROW_NUMBER 重算）：行数减半且省掉排序。
            WriteLocalization(conn, tx, version, db.Localization);
            tx.Commit();
            Perf($"chunk5 本地化生效行(languages({db.Localization.Languages.Count}) " +
                 $"keyed({CountKeyedEntries(db.Localization)}) def_injected({CountDefInjectedEntries(db.Localization)})) {sw.ElapsedMilliseconds}ms");
        }

        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var sw = Stopwatch.StartNew();
            InsertMeta(conn, tx, version, "full", activeModsKnown, db);
            tx.Commit();
            Perf($"chunk6 meta {sw.ElapsedMilliseconds}ms");
        }
    }

    private static void DeleteVersionRows(SqliteConnection conn, SqliteTransaction tx, string version)
    {
        foreach (var sql in new[]
        {
            "DELETE FROM patch_defs WHERE version = $version",
            "DELETE FROM patch_types WHERE version = $version",
            "DELETE FROM patches WHERE version = $version",
            "DELETE FROM templates WHERE version = $version",
            "DELETE FROM defs WHERE version = $version",
            "DELETE FROM content_packs WHERE version = $version",
            "DELETE FROM cache_files WHERE version = $version",
            "DELETE FROM def_injected WHERE version = $version",
            "DELETE FROM keyed WHERE version = $version",
            "DELETE FROM language_dirs WHERE version = $version",
            "DELETE FROM languages WHERE version = $version",
            "DELETE FROM meta WHERE version = $version"
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$version", version);
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertContentPack(SqliteConnection conn, SqliteTransaction tx, string version, ContentPack pack)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO content_packs (version, pack_id, kind, package_id, name, directory_name, root_path, load_order, is_active)
            VALUES ($version, $pack_id, $kind, $package_id, $name, $directory_name, $root_path, $load_order, $is_active)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$pack_id", pack.PackageId);
        cmd.Parameters.AddWithValue("$kind", pack.Kind.ToString());
        cmd.Parameters.AddWithValue("$package_id", pack.PackageId);
        cmd.Parameters.AddWithValue("$name", (object?)pack.Name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$directory_name", pack.DirectoryName);
        cmd.Parameters.AddWithValue("$root_path", pack.RootPath);
        cmd.Parameters.AddWithValue("$load_order", pack.LoadOrder);
        cmd.Parameters.AddWithValue("$is_active", pack.IsActive ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private static void InsertDefs(SqliteConnection conn, SqliteTransaction tx, string version, IEnumerable<DefRecord> defs)
    {
        // 大数据表用预编译单行循环（SQLite 内嵌无往返，多行 VALUES 反而因每次编译大语句更慢）。
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO defs (version, pack_id, file, file_path, seq, def_name, name, type, own_label, own_description, parent_name, is_abstract, may_require, raw_xml)
            VALUES ($version, $pack_id, $file, $file_path, $seq, $def_name, $name, $type, $own_label, $own_description, $parent_name, $is_abstract, $may_require, $raw_xml)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$pack_id", "$file", "$file_path", "$seq", "$def_name", "$name", "$type", "$own_label", "$own_description", "$parent_name", "$is_abstract", "$may_require", "$raw_xml" })
            cmd.Parameters.AddWithValue(p, DBNull.Value);
        cmd.Prepare();
        foreach (var def in defs)
        {
            cmd.Parameters["$pack_id"].Value = def.Pack.PackageId;
            cmd.Parameters["$file"].Value = def.File;
            cmd.Parameters["$file_path"].Value = def.FilePath;
            cmd.Parameters["$seq"].Value = def.Seq;
            cmd.Parameters["$def_name"].Value = def.DefName;
            cmd.Parameters["$name"].Value = (object?)def.Name ?? DBNull.Value;
            cmd.Parameters["$type"].Value = def.Type;
            cmd.Parameters["$own_label"].Value = (object?)def.OwnLabel ?? DBNull.Value;
            cmd.Parameters["$own_description"].Value = (object?)def.OwnDescription ?? DBNull.Value;
            cmd.Parameters["$parent_name"].Value = (object?)def.ParentName ?? DBNull.Value;
            cmd.Parameters["$is_abstract"].Value = def.IsAbstract ? 1 : 0;
            cmd.Parameters["$may_require"].Value = (object?)def.MayRequire ?? DBNull.Value;
            cmd.Parameters["$raw_xml"].Value = def.RawXml;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertTemplates(SqliteConnection conn, SqliteTransaction tx, string version, IEnumerable<TemplateRecord> templates)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO templates (version, pack_id, file, file_path, seq, name, def_name, type, own_label, parent_name, is_abstract, may_require, raw_xml)
            VALUES ($version, $pack_id, $file, $file_path, $seq, $name, $def_name, $type, $own_label, $parent_name, $is_abstract, $may_require, $raw_xml)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$pack_id", "$file", "$file_path", "$seq", "$name", "$def_name", "$type", "$own_label", "$parent_name", "$is_abstract", "$may_require", "$raw_xml" })
            cmd.Parameters.AddWithValue(p, DBNull.Value);
        cmd.Prepare();
        foreach (var template in templates)
        {
            cmd.Parameters["$pack_id"].Value = template.Pack.PackageId;
            cmd.Parameters["$file"].Value = template.File;
            cmd.Parameters["$file_path"].Value = template.FilePath;
            cmd.Parameters["$seq"].Value = template.Seq;
            cmd.Parameters["$name"].Value = template.Name;
            cmd.Parameters["$def_name"].Value = (object?)template.DefName ?? DBNull.Value;
            cmd.Parameters["$type"].Value = template.Type;
            cmd.Parameters["$own_label"].Value = (object?)template.OwnLabel ?? DBNull.Value;
            cmd.Parameters["$parent_name"].Value = (object?)template.ParentName ?? DBNull.Value;
            cmd.Parameters["$is_abstract"].Value = template.IsAbstract ? 1 : 0;
            cmd.Parameters["$may_require"].Value = (object?)template.MayRequire ?? DBNull.Value;
            cmd.Parameters["$raw_xml"].Value = template.RawXml;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertPatches(SqliteConnection conn, SqliteTransaction tx, string version, IEnumerable<PatchRecord> patches)
    {
        var rows = new List<(int PatchId, PatchRecord Patch)>();
        int patchId = 0;
        foreach (var patch in patches)
        {
            patch.PatchId = ++patchId; // 同步内存补丁的 patch_id，供定向索引更新定位
            rows.Add((patchId, patch));
        }
        InsertPatchesBatched(conn, tx, version, rows);
    }

    private static void InsertPatch(SqliteConnection conn, SqliteTransaction tx, string version, int patchId, PatchRecord patch)
    {
        patch.PatchId = patchId; // 增量插入时同步内存补丁的 patch_id
        InsertPatchesBatched(conn, tx, version, new[] { (patchId, patch) });
    }

    /// <summary>批量写补丁行 + 关联行（patch_defs / patch_types）：预编译单行循环
    /// （多行 VALUES 需反复编译大语句 + 海量参数分配，实测慢于预编译循环）。</summary>
    private static void InsertPatchesBatched(
        SqliteConnection conn, SqliteTransaction tx, string version,
        IReadOnlyList<(int PatchId, PatchRecord Patch)> rows)
    {
        using var patches = conn.CreateCommand();
        patches.Transaction = tx;
        patches.CommandText = """
            INSERT INTO patches (version, patch_id, pack_id, file, file_path, operation, xpaths_json, raw_xml)
            VALUES ($version, $patch_id, $pack_id, $file, $file_path, $operation, $xpaths_json, $raw_xml)
            """;
        patches.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$patch_id", "$pack_id", "$file", "$file_path", "$operation", "$xpaths_json", "$raw_xml" })
            patches.Parameters.AddWithValue(p, DBNull.Value);
        patches.Prepare();

        using var patchDefs = conn.CreateCommand();
        patchDefs.Transaction = tx;
        patchDefs.CommandText = "INSERT INTO patch_defs (version, patch_id, def_name) VALUES ($version, $patch_id, $def_name)";
        patchDefs.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$patch_id", "$def_name" })
            patchDefs.Parameters.AddWithValue(p, DBNull.Value);
        patchDefs.Prepare();

        using var patchTypes = conn.CreateCommand();
        patchTypes.Transaction = tx;
        patchTypes.CommandText = "INSERT INTO patch_types (version, patch_id, type) VALUES ($version, $patch_id, $type)";
        patchTypes.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$patch_id", "$type" })
            patchTypes.Parameters.AddWithValue(p, DBNull.Value);
        patchTypes.Prepare();

        foreach (var (patchId, patch) in rows)
        {
            patches.Parameters["$patch_id"].Value = patchId;
            patches.Parameters["$pack_id"].Value = patch.Pack.PackageId;
            patches.Parameters["$file"].Value = patch.File;
            patches.Parameters["$file_path"].Value = patch.FilePath;
            patches.Parameters["$operation"].Value = patch.Operation;
            patches.Parameters["$xpaths_json"].Value = JsonSerializer.Serialize(patch.XPaths, JsonOpts);
            patches.Parameters["$raw_xml"].Value = patch.RawXml;
            patches.ExecuteNonQuery();
            foreach (var defName in patch.MatchedDefNames)
            {
                patchDefs.Parameters["$patch_id"].Value = patchId;
                patchDefs.Parameters["$def_name"].Value = defName;
                patchDefs.ExecuteNonQuery();
            }
            foreach (var type in patch.MatchedTypes)
            {
                patchTypes.Parameters["$patch_id"].Value = patchId;
                patchTypes.Parameters["$type"].Value = type;
                patchTypes.ExecuteNonQuery();
            }
        }
    }

    private static void UpsertCacheFile(SqliteConnection conn, SqliteTransaction tx, string version, FileFingerprint file)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cache_files (version, pack_id, file_key, path, length, mtime_utc_ticks, is_patch, kind)
            VALUES ($version, $pack_id, $file_key, $path, $length, $mtime_utc_ticks, $is_patch, $kind)
            ON CONFLICT(version, pack_id, file_key) DO UPDATE SET
                path = excluded.path,
                length = excluded.length,
                mtime_utc_ticks = excluded.mtime_utc_ticks,
                is_patch = excluded.is_patch,
                kind = excluded.kind
            """;
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$pack_id", file.PackId);
        cmd.Parameters.AddWithValue("$file_key", file.Key);
        cmd.Parameters.AddWithValue("$path", file.Path);
        cmd.Parameters.AddWithValue("$length", file.Length);
        cmd.Parameters.AddWithValue("$mtime_utc_ticks", file.MtimeUtcTicks);
        cmd.Parameters.AddWithValue("$is_patch", file.IsPatch ? 1 : 0);
        cmd.Parameters.AddWithValue("$kind", file.Kind.ToString());
        cmd.ExecuteNonQuery();
    }

    private static void InsertMeta(SqliteConnection conn, SqliteTransaction tx, string version, string updateMode, bool activeModsKnown, DefDatabase db)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO meta (version, update_mode, built_at, active_order_json, active_mods_known, stats_json)
            VALUES ($version, $update_mode, $built_at, $active_order_json, $active_mods_known, $stats_json)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$update_mode", updateMode);
        cmd.Parameters.AddWithValue("$built_at", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$active_order_json", JsonSerializer.Serialize(db.Fingerprint.ActiveOrder, JsonOpts));
        cmd.Parameters.AddWithValue("$active_mods_known", activeModsKnown ? 1 : 0);
        cmd.Parameters.AddWithValue("$stats_json", SerializeStats(db.Stats));
        cmd.ExecuteNonQuery();
    }

    private static void DeleteContentPacks(SqliteConnection conn, SqliteTransaction tx, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM content_packs WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        cmd.ExecuteNonQuery();
    }

    private static void DeleteMeta(SqliteConnection conn, SqliteTransaction tx, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM meta WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        cmd.ExecuteNonQuery();
    }

    private static void DeleteFileRows(SqliteConnection conn, SqliteTransaction tx, string version, string packId, string file)
    {
        // 补丁关联行按补丁 id 级联删除。
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM patch_defs WHERE version = $version AND patch_id IN (SELECT patch_id FROM patches WHERE version = $version AND pack_id = $pack_id AND file = $file)";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$pack_id", packId);
            cmd.Parameters.AddWithValue("$file", file);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM patch_types WHERE version = $version AND patch_id IN (SELECT patch_id FROM patches WHERE version = $version AND pack_id = $pack_id AND file = $file)";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$pack_id", packId);
            cmd.Parameters.AddWithValue("$file", file);
            cmd.ExecuteNonQuery();
        }
        foreach (var table in new[] { "patches", "templates", "defs" })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM {table} WHERE version = $version AND pack_id = $pack_id AND file = $file";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$pack_id", packId);
            cmd.Parameters.AddWithValue("$file", file);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM cache_files WHERE version = $version AND pack_id = $pack_id AND file_key = $file";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$pack_id", packId);
            cmd.Parameters.AddWithValue("$file", file);
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertFileRows(SqliteConnection conn, SqliteTransaction tx, string version, FileChange change, ref long nextPatchId)
    {
        if (change.Defs is { Count: > 0 })
            InsertDefs(conn, tx, version, change.Defs);
        if (change.Templates is { Count: > 0 })
            InsertTemplates(conn, tx, version, change.Templates);
        if (change.Patches is { Count: > 0 })
        {
            foreach (var patch in change.Patches)
            {
                InsertPatch(conn, tx, version, checked((int)nextPatchId), patch);
                nextPatchId++;
            }
        }
    }

    private static long GetMaxPatchId(SqliteConnection conn, SqliteTransaction tx, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(patch_id), 0) FROM patches WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // ------------------------------------------------------------------
    // 内部：本地化行写入 / 生效重算
    // ------------------------------------------------------------------

    /// <summary>重写 languages + language_dirs（语言目录集合变化 / 全量构建）。language_dirs 批量写入。</summary>
    private static void RewriteLanguages(SqliteConnection conn, SqliteTransaction tx, string version, IReadOnlyList<LanguageRecord> languages)
    {
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM language_dirs WHERE version = $version";
            del.Parameters.AddWithValue("$version", version);
            del.ExecuteNonQuery();
        }
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM languages WHERE version = $version";
            del.Parameters.AddWithValue("$version", version);
            del.ExecuteNonQuery();
        }

        var dirs = new BatchWriter(conn, tx,
            "INSERT INTO language_dirs (version, folder_name, pack_id, load_folder, dir_path, folder_idx, dir_seq) VALUES ", 7);
        foreach (var lang in languages)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO languages (version, folder_name, friendly_name_english, is_default)
                VALUES ($version, $folder_name, $friendly_name_english, $is_default)
                """;
            ins.Parameters.AddWithValue("$version", version);
            ins.Parameters.AddWithValue("$folder_name", lang.FolderName);
            ins.Parameters.AddWithValue("$friendly_name_english", lang.FriendlyNameEnglish);
            ins.Parameters.AddWithValue("$is_default", lang.IsDefault ? 1 : 0);
            ins.ExecuteNonQuery();

            foreach (var dir in lang.Dirs)
                dirs.Add(version, lang.FolderName, dir.Pack.PackageId, dir.LoadFolder, dir.Path, dir.FolderIdx, dir.DirSeq);
        }
        dirs.Flush();
    }

    /// <summary>批量插入 cache_files（预编译单行循环；多行 VALUES 大语句编译/参数分配实测更慢）。</summary>
    private static void InsertCacheFiles(SqliteConnection conn, SqliteTransaction tx, string version, IEnumerable<FileFingerprint> files)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cache_files (version, pack_id, file_key, path, length, mtime_utc_ticks, is_patch, kind)
            VALUES ($version, $pack_id, $file_key, $path, $length, $mtime_utc_ticks, $is_patch, $kind)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$pack_id", "$file_key", "$path", "$length", "$mtime_utc_ticks", "$is_patch", "$kind" })
            cmd.Parameters.AddWithValue(p, DBNull.Value);
        cmd.Prepare();
        foreach (var f in files)
        {
            cmd.Parameters["$pack_id"].Value = f.PackId;
            cmd.Parameters["$file_key"].Value = f.Key;
            cmd.Parameters["$path"].Value = f.Path;
            cmd.Parameters["$length"].Value = f.Length;
            cmd.Parameters["$mtime_utc_ticks"].Value = f.MtimeUtcTicks;
            cmd.Parameters["$is_patch"].Value = f.IsPatch ? 1 : 0;
            cmd.Parameters["$kind"].Value = f.Kind.ToString();
            cmd.ExecuteNonQuery();
        }
    }

    private static void DeleteCacheFileRow(SqliteConnection conn, SqliteTransaction tx, string version, string packId, string file)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM cache_files WHERE version = $version AND pack_id = $pack_id AND file_key = $file";
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$pack_id", packId);
        cmd.Parameters.AddWithValue("$file", file);
        cmd.ExecuteNonQuery();
    }

    /// <summary>重写该版本全部生效本地化（事务内）：语言目录 + keyed/def_injected 生效行（内存合并结果直写）。
    /// 生效行用预编译单行循环（实测快于多行 VALUES 批量：keyed 7µs/行 vs 批量 35µs/行）。</summary>
    private static void WriteLocalization(SqliteConnection conn, SqliteTransaction tx, string version, LocalizationIndex loc)
    {
        RewriteLanguages(conn, tx, version, loc.Languages);
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM keyed WHERE version = $version";
            del.Parameters.AddWithValue("$version", version);
            del.ExecuteNonQuery();
        }
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM def_injected WHERE version = $version";
            del.Parameters.AddWithValue("$version", version);
            del.ExecuteNonQuery();
        }

        using var keyed = conn.CreateCommand();
        keyed.Transaction = tx;
        keyed.CommandText = """
            INSERT INTO keyed (version, folder_name, key, value, is_placeholder, line, pack_id, load_folder, file, file_path)
            VALUES ($version, $folder_name, $key, $value, $is_placeholder, $line, $pack_id, $load_folder, $file, $file_path)
            """;
        keyed.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$folder_name", "$key", "$value", "$is_placeholder", "$line", "$pack_id", "$load_folder", "$file", "$file_path" })
            keyed.Parameters.AddWithValue(p, DBNull.Value);
        keyed.Prepare();
        foreach (var map in loc.KeyedByLang.Values)
        {
            foreach (var e in map.Values)
            {
                keyed.Parameters["$folder_name"].Value = e.Language.FolderName;
                keyed.Parameters["$key"].Value = e.Key;
                keyed.Parameters["$value"].Value = e.Value;
                keyed.Parameters["$is_placeholder"].Value = e.IsPlaceholder ? 1 : 0;
                keyed.Parameters["$line"].Value = (object?)e.Line ?? DBNull.Value;
                keyed.Parameters["$pack_id"].Value = e.Pack.PackageId;
                keyed.Parameters["$load_folder"].Value = e.LoadFolder;
                keyed.Parameters["$file"].Value = e.File;
                keyed.Parameters["$file_path"].Value = e.FilePath;
                keyed.ExecuteNonQuery();
            }
        }

        using var defInjected = conn.CreateCommand();
        defInjected.Transaction = tx;
        defInjected.CommandText = """
            INSERT INTO def_injected (version, folder_name, def_type, def_name, field, value, is_placeholder, line, pack_id, load_folder, file, file_path)
            VALUES ($version, $folder_name, $def_type, $def_name, $field, $value, $is_placeholder, $line, $pack_id, $load_folder, $file, $file_path)
            """;
        defInjected.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$folder_name", "$def_type", "$def_name", "$field", "$value", "$is_placeholder", "$line", "$pack_id", "$load_folder", "$file", "$file_path" })
            defInjected.Parameters.AddWithValue(p, DBNull.Value);
        defInjected.Prepare();
        foreach (var map in loc.DefInjectedByLang.Values)
        {
            foreach (var e in map.Values)
            {
                defInjected.Parameters["$folder_name"].Value = e.Language.FolderName;
                defInjected.Parameters["$def_type"].Value = e.DefType;
                defInjected.Parameters["$def_name"].Value = e.DefName;
                defInjected.Parameters["$field"].Value = e.Field;
                defInjected.Parameters["$value"].Value = e.Value;
                defInjected.Parameters["$is_placeholder"].Value = e.IsPlaceholder ? 1 : 0;
                defInjected.Parameters["$line"].Value = (object?)e.Line ?? DBNull.Value;
                defInjected.Parameters["$pack_id"].Value = e.Pack.PackageId;
                defInjected.Parameters["$load_folder"].Value = e.LoadFolder;
                defInjected.Parameters["$file"].Value = e.File;
                defInjected.Parameters["$file_path"].Value = e.FilePath;
                defInjected.ExecuteNonQuery();
            }
        }
    }

    private static int CountKeyedEntries(LocalizationIndex loc)
    {
        var n = 0;
        foreach (var map in loc.KeyedByLang.Values) n += map.Count;
        return n;
    }

    private static int CountDefInjectedEntries(LocalizationIndex loc)
    {
        var n = 0;
        foreach (var map in loc.DefInjectedByLang.Values) n += map.Count;
        return n;
    }

    private static FileKind ParseFileKind(string? kind)
        => Enum.TryParse<FileKind>(kind, ignoreCase: true, out var value) ? value : FileKind.Defs;

    // ------------------------------------------------------------------
    // 内部：行读取辅助
    // ------------------------------------------------------------------

    private static Dictionary<int, HashSet<string>> ReadStringMap(SqliteConnection conn, string version, string table)
    {
        var result = new Dictionary<int, HashSet<string>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = table == "patch_defs"
            ? "SELECT patch_id, def_name FROM patch_defs WHERE version = $version"
            : "SELECT patch_id, type FROM patch_types WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var patchId = reader.GetInt32(0);
            if (!result.TryGetValue(patchId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[patchId] = set;
            }
            set.Add(reader.GetString(1));
        }
        return result;
    }

    private static bool ReadActiveModsKnown(SqliteConnection conn, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT active_mods_known FROM meta WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        var value = cmd.ExecuteScalar();
        return value is long l ? l != 0 : value is int i && i != 0;
    }

    private static Comparison<DefRecord> CompareByPackFileSeq(Dictionary<string, ContentPack> packById)
        => (a, b) => CompareByPackFileSeqCore(a.Pack.PackageId, a.File, a.Seq, b.Pack.PackageId, b.File, b.Seq, packById);

    private static Comparison<TemplateRecord> CompareTemplateByPackFileSeq(Dictionary<string, ContentPack> packById)
        => (a, b) => CompareByPackFileSeqCore(a.Pack.PackageId, a.File, a.Seq, b.Pack.PackageId, b.File, b.Seq, packById);

    private static int CompareByPackFileSeqCore(
        string packIdA, string fileA, int seqA, string packIdB, string fileB, int seqB,
        Dictionary<string, ContentPack> packById)
    {
        var loA = packById.TryGetValue(packIdA, out var pa) ? pa.LoadOrder : int.MaxValue;
        var loB = packById.TryGetValue(packIdB, out var pb) ? pb.LoadOrder : int.MaxValue;
        var byLoad = loA.CompareTo(loB);
        if (byLoad != 0) return byLoad;
        var byFile = string.Compare(fileA, fileB, StringComparison.OrdinalIgnoreCase);
        if (byFile != 0) return byFile;
        return seqA.CompareTo(seqB);
    }

    private static ContentPack CreateFallbackPack(string packId) => new()
    {
        Kind = DefSourceKind.Local,
        PackageId = packId,
        DirectoryName = packId,
        RootPath = string.Empty,
        LoadOrder = int.MaxValue,
        IsActive = false
    };

    private static DefSourceKind ParseKind(string kind)
        => Enum.TryParse<DefSourceKind>(kind, ignoreCase: true, out var value) ? value : DefSourceKind.Local;

    private static string SerializeStats(DefDatabaseStats stats)
        => JsonSerializer.Serialize(new
        {
            stats.GamePackCount,
            stats.LocalPackCount,
            stats.WorkshopPackCount,
            stats.DefCount,
            stats.TemplateCount,
            stats.PatchOperationCount,
            stats.PatchFileCount,
            stats.TypeCount,
            stats.LanguageCount,
            stats.KeyedCount,
            stats.DefInjectedCount
        }, JsonOpts);

    /// <summary>
    /// 批量 INSERT 写入器：多行 VALUES 攒批后一次执行（可选 ON CONFLICT / OR REPLACE 语义）。
    /// 每行参数数不同，批大小按 SQLITE_MAX_VARIABLE_NUMBER 保守上限自动折算；替换「每行新建
    /// Command + 参数」的写法，消除全量写入的命令创建与往返开销。
    /// </summary>
    private sealed class BatchWriter
    {
        private const int MaxParamsPerBatch = 900; // 保守低于常见 999 变量数上限

        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;
        private readonly string _sqlPrefix;
        private readonly string _sqlSuffix;
        private readonly int _paramsPerRow;
        private readonly int _maxRows;
        private readonly List<string> _rows = new();
        private readonly List<SqliteParameter> _params = new();

        public BatchWriter(SqliteConnection conn, SqliteTransaction tx, string sqlPrefix, int paramsPerRow, string sqlSuffix = "")
        {
            _conn = conn;
            _tx = tx;
            _sqlPrefix = sqlPrefix;
            _sqlSuffix = sqlSuffix;
            _paramsPerRow = paramsPerRow;
            _maxRows = Math.Max(1, MaxParamsPerBatch / paramsPerRow);
        }

        /// <summary>追加一行（值个数必须等于建表时的每行参数数）；攒够一批即执行。</summary>
        public void Add(params object?[] values)
        {
            var placeholders = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                var name = $"$p{_params.Count}";
                _params.Add(new SqliteParameter(name, values[i] ?? DBNull.Value));
                placeholders[i] = name;
            }
            _rows.Add("(" + string.Join(", ", placeholders) + ")");
            if (_rows.Count >= _maxRows) Flush();
        }

        /// <summary>执行剩余批次（调用方必须在事务提交前调用一次以落库）。</summary>
        public void Flush()
        {
            if (_rows.Count == 0) return;
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = _tx;
            cmd.CommandText = _sqlPrefix + string.Join(", ", _rows) + _sqlSuffix;
            cmd.Parameters.AddRange(_params.ToArray());
            cmd.ExecuteNonQuery();
            _rows.Clear();
            _params.Clear();
        }
    }
}
