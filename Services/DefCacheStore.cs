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
}

/// <summary>SQLite 行读出的全部记录（重建 DefDatabase 用）。</summary>
public sealed record DbRows
{
    /// <summary>按 load_order 升序。</summary>
    public List<ContentPack> ContentPacks { get; init; } = new();

    public List<DefRecord> Defs { get; init; } = new();

    public List<TemplateRecord> Templates { get; init; } = new();

    public List<PatchRecord> Patches { get; init; } = new();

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
/// 缓存键 = 版本键（"major.minor"）。所有写操作在单事务内完成（BEGIN IMMEDIATE）；
/// FTS5 全文索引（defs_fts，优先 trigram 分词，SQLite ≥ 3.34，否则 unicode61）。
/// 损坏容错：Has / TryReadStoredFingerprint 对 SqliteException / IOException / schema 不兼容一律返回 false / null。
/// </summary>
public sealed class DefCacheStore
{
    public const string DbFileName = "defdb.db";

    private readonly object _gate = new();
    private bool _schemaReady;
    private bool _ftsAvailable;
    private bool _ftsTrigram;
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

    /// <summary>FTS5 全文索引可用（defs_fts 建表成功）。</summary>
    public bool FtsAvailable => _ftsAvailable;

    /// <summary>FTS 使用了 trigram 分词（SQLite ≥ 3.34）；false 表示回退 unicode61（或 FTS 不可用）。</summary>
    public bool FtsTrigram => _ftsTrigram;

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

    /// <summary>事务全量写入：删除该版本全部行（含 FTS），再批量插入全部记录 + cache_files + meta，并重建 FTS。</summary>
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
                        SELECT pack_id, file_key, path, length, mtime_utc_ticks, is_patch
                        FROM cache_files WHERE version = $version ORDER BY pack_id, file_key
                        """;
                    cmd.Parameters.AddWithValue("$version", version);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        files.Add(new FileFingerprint
                        {
                            PackId = reader.GetString(0),
                            Key = reader.GetString(1),
                            Path = reader.GetString(2),
                            Length = reader.GetInt64(3),
                            MtimeUtcTicks = reader.GetInt64(4),
                            IsPatch = reader.GetInt32(5) != 0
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
                    SELECT pack_id, file, file_path, seq, def_name, name, type, own_label, parent_name, is_abstract, may_require, raw_xml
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
                        ParentName = reader.IsDBNull(8) ? null : reader.GetString(8),
                        IsAbstract = reader.GetInt32(9) != 0,
                        MayRequire = reader.IsDBNull(10) ? null : reader.GetString(10),
                        RawXml = reader.GetString(11),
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

            var activeModsKnown = ReadActiveModsKnown(conn, version);
            return new DbRows
            {
                ContentPacks = packs,
                Defs = defs,
                Templates = templates,
                Patches = patches,
                ActiveModsKnown = activeModsKnown
            };
        }
    }

    /// <summary>增量：按 (packId, file) 删/插行 + 更新 cache_files。FTS 由调用方在重算后调用 RebuildFts 刷新。</summary>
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

    /// <summary>索引级更新：仅内容包/顺序/元数据变化（文件未变）。</summary>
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
            DeleteMeta(conn, tx, version);
            InsertMeta(conn, tx, version, updateMode, activeModsKnown, db);
            tx.Commit();
        }
    }

    /// <summary>重建该版本 FTS 索引（先删后插全部有效 Def 的 def_name + label）。</summary>
    public void RebuildFts(string version, IEnumerable<KeyValuePair<string, DefRecord>> effectiveDefs)
    {
        lock (_gate)
        {
            if (!File.Exists(CachePath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);
            if (!_ftsAvailable) return;
            using var tx = conn.BeginTransaction(deferred: false);
            RebuildFtsCore(conn, tx, version, effectiveDefs);
            tx.Commit();
        }
    }

    /// <summary>搜索候选 defName 数量上限（调用方在内存评分后截断到最终 limit）。</summary>
    public const int SearchCandidateLimit = 5000;

    /// <summary>
    /// 搜索候选 defName（DISTINCT，可能超过最终 limit）：defName 前缀/包含走 defs 表 LIKE
    /// （忽略大小写，通配符转义为字面量）；label 子串走 defs_fts（仅 FTS trigram 可用且 query.Length ≥ 3 时）。
    /// type/mod 过滤下推 SQL（type 忽略大小写；mod 匹配 pack_id 或 content_packs.directory_name，忽略大小写）；
    /// 两来源 UNION 后按 defs 表复核过滤。空结果返回空列表；
    /// 缓存缺失 / 任何 SQLite 或 IO 异常返回 null（调用方回退内存路径）。
    /// </summary>
    public List<string>? SearchDefNames(string version, string query, string? type, string? mod, int limit = SearchCandidateLimit)
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(CachePath)) return null;
                using var conn = OpenConnection();
                EnsureSchema(conn);

                // trigram 分词下 FTS MATCH（phrase）等价于子串匹配；不满足条件时仅用 defName 来源（label 不参与）。
                var useFts = _ftsAvailable && _ftsTrigram && query.Length >= 3;
                var like = EscapeLikePattern(query);
                var typeClause = string.IsNullOrWhiteSpace(type)
                    ? string.Empty
                    : "AND LOWER(d2.type) = LOWER($type)";
                var modClause = string.IsNullOrWhiteSpace(mod)
                    ? string.Empty
                    : """
                      AND (LOWER(d2.pack_id) = LOWER($mod) OR EXISTS (
                          SELECT 1 FROM content_packs cp
                          WHERE cp.version = d2.version AND cp.pack_id = d2.pack_id
                            AND LOWER(cp.directory_name) = LOWER($mod)))
                      """;
                var ftsSource = useFts
                    ? "UNION SELECT f.def_name FROM defs_fts f WHERE f.version = $version AND f.defs_fts MATCH $term"
                    : string.Empty;
                var sql = $"""
                    SELECT DISTINCT x.def_name FROM (
                        SELECT d.def_name FROM defs d
                        WHERE d.version = $version
                          AND (d.def_name LIKE $prefix ESCAPE '\' OR d.def_name LIKE $contains ESCAPE '\')
                        {ftsSource}
                    ) x
                    WHERE EXISTS (
                        SELECT 1 FROM defs d2
                        WHERE d2.version = $version AND d2.def_name = x.def_name
                        {typeClause}
                        {modClause}
                    )
                    LIMIT $limit
                    """;

                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$version", version);
                cmd.Parameters.AddWithValue("$prefix", like + "%");
                cmd.Parameters.AddWithValue("$contains", "%" + like + "%");
                if (useFts) cmd.Parameters.AddWithValue("$term", BuildFtsTerm(query));
                if (!string.IsNullOrWhiteSpace(type)) cmd.Parameters.AddWithValue("$type", type);
                if (!string.IsNullOrWhiteSpace(mod)) cmd.Parameters.AddWithValue("$mod", mod);
                cmd.Parameters.AddWithValue("$limit", limit);

                var result = new List<string>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) result.Add(reader.GetString(0));
                return result;
            }
        }
        catch (SqliteException) { return null; }
        catch (IOException) { return null; }
    }

    /// <summary>将 LIKE 通配符（\ % _）转义为字面量，保证 SQL 子串匹配与内存 Contains/StartsWith（OrdinalIgnoreCase）一致。</summary>
    private static string EscapeLikePattern(string s)
        => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>构造 FTS5 MATCH 的 phrase 查询词（双引号包裹，内部引号翻倍），trigram 下等价于子串匹配。</summary>
    private static string BuildFtsTerm(string query)
        => "\"" + query.Replace("\"", "\"\"") + "\"";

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
                    parent_name TEXT,
                    is_abstract INTEGER NOT NULL,
                    may_require TEXT,
                    raw_xml TEXT NOT NULL,
                    PRIMARY KEY (version, pack_id, file, seq)
                );
                CREATE INDEX IF NOT EXISTS idx_defs_name ON defs(def_name);
                CREATE INDEX IF NOT EXISTS idx_defs_type ON defs(type);
                CREATE INDEX IF NOT EXISTS idx_defs_type_name ON defs(type, def_name);
                CREATE INDEX IF NOT EXISTS idx_defs_pack ON defs(pack_id);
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
                CREATE INDEX IF NOT EXISTS idx_templates_name ON templates(name);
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
                """;
            cmd.ExecuteNonQuery();
        }

        // FTS5：优先 trigram（SQLite ≥ 3.34），否则回退 unicode61；建表失败跳过 FTS（不报错）。
        try
        {
            var hasFtsTable = false;
            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'defs_fts'";
                hasFtsTable = Convert.ToInt64(check.ExecuteScalar()) > 0;
            }
            if (!hasFtsTable)
            {
                string sqliteVersion;
                using (var ver = conn.CreateCommand())
                {
                    ver.CommandText = "SELECT sqlite_version()";
                    sqliteVersion = (string)ver.ExecuteScalar()!;
                }
                _ftsTrigram = SqliteVersionAtLeast(sqliteVersion, 3, 34);
                var tokenizer = _ftsTrigram ? "trigram" : "unicode61";
                using var fts = conn.CreateCommand();
                fts.CommandText = $"CREATE VIRTUAL TABLE IF NOT EXISTS defs_fts USING fts5(version UNINDEXED, def_name, label, tokenize='{tokenizer}')";
                fts.ExecuteNonQuery();
            }
            _ftsAvailable = true;
        }
        catch (SqliteException)
        {
            _ftsAvailable = false;
            _ftsTrigram = false;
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
        _ftsAvailable = false;
    }

    // ------------------------------------------------------------------
    // 内部：行写入
    // ------------------------------------------------------------------

    private void WriteFullCore(string version, DefDatabase db, bool activeModsKnown)
    {
        using var conn = OpenConnection();
        EnsureSchema(conn);
        using var tx = conn.BeginTransaction(deferred: false);
        DeleteVersionRows(conn, tx, version);

        foreach (var pack in db.ContentPacks)
            InsertContentPack(conn, tx, version, pack);

        InsertDefs(conn, tx, version, db.Defs);
        InsertTemplates(conn, tx, version, db.Templates);
        InsertPatches(conn, tx, version, db.Patches);
        foreach (var file in db.Fingerprint.Files)
            UpsertCacheFile(conn, tx, version, file);

        RebuildFtsCore(conn, tx, version, db.EffectiveDefs);
        InsertMeta(conn, tx, version, "full", activeModsKnown, db);
        tx.Commit();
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
            "DELETE FROM meta WHERE version = $version"
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$version", version);
            cmd.ExecuteNonQuery();
        }
        DeleteFtsVersionRows(conn, tx, version);
    }

    private static void DeleteFtsVersionRows(SqliteConnection conn, SqliteTransaction tx, string version)
    {
        // FTS 表可能不存在（建表失败时跳过 FTS），动态探测。
        if (!FtsTableExists(conn, tx)) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM defs_fts WHERE version = $version";
        cmd.Parameters.AddWithValue("$version", version);
        cmd.ExecuteNonQuery();
    }

    private static bool FtsTableExists(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'defs_fts'";
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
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
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO defs (version, pack_id, file, file_path, seq, def_name, name, type, own_label, parent_name, is_abstract, may_require, raw_xml)
            VALUES ($version, $pack_id, $file, $file_path, $seq, $def_name, $name, $type, $own_label, $parent_name, $is_abstract, $may_require, $raw_xml)
            """;
        cmd.Parameters.AddWithValue("$version", version);
        foreach (var p in new[] { "$pack_id", "$file", "$file_path", "$seq", "$def_name", "$name", "$type", "$own_label", "$parent_name", "$is_abstract", "$may_require", "$raw_xml" })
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
        int patchId = 0;
        foreach (var patch in patches)
        {
            patchId++;
            InsertPatch(conn, tx, version, patchId, patch);
        }
    }

    private static void InsertPatch(SqliteConnection conn, SqliteTransaction tx, string version, int patchId, PatchRecord patch)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO patches (version, patch_id, pack_id, file, file_path, operation, xpaths_json, raw_xml)
                VALUES ($version, $patch_id, $pack_id, $file, $file_path, $operation, $xpaths_json, $raw_xml)
                """;
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$patch_id", patchId);
            cmd.Parameters.AddWithValue("$pack_id", patch.Pack.PackageId);
            cmd.Parameters.AddWithValue("$file", patch.File);
            cmd.Parameters.AddWithValue("$file_path", patch.FilePath);
            cmd.Parameters.AddWithValue("$operation", patch.Operation);
            cmd.Parameters.AddWithValue("$xpaths_json", JsonSerializer.Serialize(patch.XPaths, JsonOpts));
            cmd.Parameters.AddWithValue("$raw_xml", patch.RawXml);
            cmd.ExecuteNonQuery();
        }
        foreach (var defName in patch.MatchedDefNames)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO patch_defs (version, patch_id, def_name) VALUES ($version, $patch_id, $def_name)";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$patch_id", patchId);
            cmd.Parameters.AddWithValue("$def_name", defName);
            cmd.ExecuteNonQuery();
        }
        foreach (var type in patch.MatchedTypes)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO patch_types (version, patch_id, type) VALUES ($version, $patch_id, $type)";
            cmd.Parameters.AddWithValue("$version", version);
            cmd.Parameters.AddWithValue("$patch_id", patchId);
            cmd.Parameters.AddWithValue("$type", type);
            cmd.ExecuteNonQuery();
        }
    }

    private static void UpsertCacheFile(SqliteConnection conn, SqliteTransaction tx, string version, FileFingerprint file)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cache_files (version, pack_id, file_key, path, length, mtime_utc_ticks, is_patch)
            VALUES ($version, $pack_id, $file_key, $path, $length, $mtime_utc_ticks, $is_patch)
            ON CONFLICT(version, pack_id, file_key) DO UPDATE SET
                path = excluded.path,
                length = excluded.length,
                mtime_utc_ticks = excluded.mtime_utc_ticks,
                is_patch = excluded.is_patch
            """;
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$pack_id", file.PackId);
        cmd.Parameters.AddWithValue("$file_key", file.Key);
        cmd.Parameters.AddWithValue("$path", file.Path);
        cmd.Parameters.AddWithValue("$length", file.Length);
        cmd.Parameters.AddWithValue("$mtime_utc_ticks", file.MtimeUtcTicks);
        cmd.Parameters.AddWithValue("$is_patch", file.IsPatch ? 1 : 0);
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

    private static void RebuildFtsCore(SqliteConnection conn, SqliteTransaction tx, string version, IEnumerable<KeyValuePair<string, DefRecord>> effectiveDefs)
    {
        DeleteFtsVersionRows(conn, tx, version);
        if (!FtsTableExists(conn, tx)) return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO defs_fts (version, def_name, label) VALUES ($version, $def_name, $label)";
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$def_name", string.Empty);
        cmd.Parameters.AddWithValue("$label", DBNull.Value);
        cmd.Prepare();
        foreach (var (defName, def) in effectiveDefs)
        {
            cmd.Parameters["$def_name"].Value = defName;
            cmd.Parameters["$label"].Value = (object?)def.Label ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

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
            stats.TypeCount
        }, JsonOpts);

    private static bool SqliteVersionAtLeast(string version, int major, int minor)
    {
        var parts = version.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out var mj) || !int.TryParse(parts[1], out var mn)) return false;
        return mj > major || (mj == major && mn >= minor);
    }
}
