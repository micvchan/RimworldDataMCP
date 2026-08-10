using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// 本地化分部：语言查询/解析/索引（Keyed/DefInjected 贡献合并、惰性加载与翻译注入）。
/// </summary>
public sealed partial class DefCatalogService
{
    // ------------------------------------------------------------------
    // 本地化查询 API（）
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
    /// 构建期只合并默认+激活语言；其余语言（惰性）首次查询时按需重解析其文件（文件集取自
    /// db 自身指纹，随 (version, includeInactive) 隔离）。幂等；须在 _gate 锁内调用。
    /// </summary>
    private void EnsureLanguageLoaded(DefDatabase db, LanguageRecord lang)
    {
        var langId = lang.FolderName.ToLowerInvariant();
        lock (_gate)
        {
            if (db.Localization.KeyedByLang.ContainsKey(langId)) return;

            var (keyed, inj) = ReparseLanguage(db, lang);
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

    /// <summary>按需重解析单个语言的文件 → 贡献（重启后惰性加载）。
    /// 文件集取自 db 自身指纹（随 (version, includeInactive) 隔离），而非共享的最近一次 Discover 结果，
    /// 避免混用其它模式/版本的发现文件集（如未激活 mod 翻译泄漏进仅激活查询）。</summary>
    private (List<KeyedContribution> Keyed, List<DefInjectedContribution> DefInjected) ReparseLanguage(DefDatabase db, LanguageRecord lang)
    {
        var dirs = new Dictionary<(string PackId, string DirPath), LanguageDir>();
        foreach (var dir in lang.Dirs) dirs[(dir.Pack.PackageId, dir.Path)] = dir;
        if (dirs.Count == 0) return (new(), new());

        var files = db.Fingerprint.Files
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

    // ------------------------------------------------------------------
    // 本地化解析（语言身份 / 元数据 / Keyed / DefInjected 贡献）
    // ------------------------------------------------------------------

    /// <summary>语言身份构建（目录级合并 + LanguageInfo 元数据）：
    /// 仅遍历语言目录 + 每语言一次 LanguageInfo 读取，不解析 Keyed/DefInjected。
    /// 供 ParseFiles/ParseAllLanguages 先计算 eager 语言集合，再决定加载哪些语言文档。</summary>
    private static List<LanguageRecord> BuildLanguageRecords(BuildDiscoveryResult discovery)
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

        return builders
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
    }

    /// <summary>惰性加载语言集合 = 默认语言（"English" 或首个）∪ 激活语言（Prefs），至多 2 个。
    /// 与 BuildLocalizationIndex 的 eager 判定一致，供解析阶段决定加载哪些语言文档。</summary>
    private static HashSet<string> ComputeEagerFolderNames(IReadOnlyList<LanguageRecord> languages, string? prefsLangFolderName)
    {
        var byFolder = new Dictionary<string, LanguageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in languages)
        {
            byFolder[l.FolderName] = l;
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
        var eager = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (defaultLanguage != null) eager.Add(defaultLanguage.FolderName);
        if (prefsLangFolderName != null && byFolder.TryGetValue(prefsLangFolderName, out var activeLang))
            eager.Add(activeLang.FolderName);
        return eager;
    }

    /// <summary>只保留 eager 语言的文档加载：语言文件按所属语言目录过滤（defs/patches 全保留）；
    /// 惰性语言不加载文档，查询时由 EnsureLanguageLoaded → ReparseLanguage 按需重解析。</summary>
    private static IReadOnlyList<FileFingerprint> FilterLanguageFilesToEager(
        IReadOnlyList<FileFingerprint> files, HashSet<string> eagerFolderNames, IReadOnlyList<LanguageRecord> languages)
    {
        var eagerDirs = new Dictionary<(string PackId, string DirPath), LanguageDir>();
        foreach (var lang in languages)
        {
            if (!eagerFolderNames.Contains(lang.FolderName)) continue;
            foreach (var dir in lang.Dirs) eagerDirs[(dir.Pack.PackageId, dir.Path)] = dir;
        }
        var result = new List<FileFingerprint>(files.Count);
        foreach (var f in files)
        {
            if (f.Kind != FileKind.Languages) { result.Add(f); continue; }
            if (LanguageFileDirPath(f, eagerDirs) != null) result.Add(f);
        }
        return result;
    }

    private LocalizationBuildData ParseLocalization(
        BuildDiscoveryResult discovery, IReadOnlyList<FileFingerprint> files,
        ConcurrentDictionary<string, XDocument> parsed, Dictionary<string, ContentPack> packById,
        IReadOnlyList<LanguageRecord>? prebuiltLanguages = null)
    {
        // 语言身份由 BuildLanguageRecords 构建（供 eager 判定复用）；贡献仅消费已加载文档
        // （惰性语言的文档未加载 → 不产出贡献，查询时按需重解析）。
        var languages = (prebuiltLanguages ?? BuildLanguageRecords(discovery)).ToList();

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

    /// <summary>语言文件变化时重建本地化索引（SQLite 不再存 raw 贡献行，生效条目由
    /// BuildLocalizationIndex 内存合并后经 WriteLocalization 落库）。只加载 eager 语言文档；
    /// 惰性语言在查询时按需重解析。</summary>
    private LocalizationBuildData ParseAllLanguages(BuildDiscoveryResult discovery)
    {
        var langFiles = discovery.Fingerprint.Files.Where(f => f.Kind == FileKind.Languages).ToList();
        var languages = BuildLanguageRecords(discovery);
        var eager = ComputeEagerFolderNames(languages, ReadPrefsLanguage());
        var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discovery.Packs) packById[p.PackageId] = p;
        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        LoadDocuments(FilterLanguageFilesToEager(langFiles, eager, languages), parsed);
        return ParseLocalization(discovery, langFiles, parsed, packById, languages);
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

    // ------------------------------------------------------------------
    // 本地化索引（语言 / Keyed / DefInjected 合并）
    // ------------------------------------------------------------------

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
        // 其余语言在首次查询时按需重解析（EnsureLanguageLoaded）——SQLite 行写入量从全语言 55 万行降到 2 语言 ~3.8 万行。
        var eager = ComputeEagerFolderNames(languages, prefsLangFolderName);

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
            DefaultLanguage = defaultLanguage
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
}
