using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// 扫描本地 Mods 目录与创意工坊中的全部 mod，应用「本地优先」去重规则，
/// 支持按包名/目录名解析 mod，并发现 mod 内全部程序集。
/// </summary>
public class ModCatalogService
{
    private readonly RimworldLocator _locator;
    private readonly object _gate = new();
    private ModCatalog? _catalog;

    public ModCatalogService(RimworldLocator locator)
    {
        _locator = locator;
    }

    /// <summary>懒扫描并缓存目录（线程安全）。</summary>
    public ModCatalog GetCatalog()
    {
        if (_catalog != null) return _catalog;
        lock (_gate)
        {
            if (_catalog != null) return _catalog;
            var install = _locator.Locate();
            _catalog = Scan(install);
            return _catalog;
        }
    }

    /// <summary>按目录名或包名解析 mod；歧义抛 ambiguous_mod，无匹配抛 mod_not_found。</summary>
    public ModRecord ResolveMod(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException("mod 标识不能为空。", nameof(identifier));

        var catalog = GetCatalog();

        // 目录名匹配优先。
        var dirMatches = catalog.Mods
            .Where(m => string.Equals(m.DirectoryName, identifier, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (dirMatches.Count == 1) return dirMatches[0];
        if (dirMatches.Count > 1)
        {
            throw new ToolErrorException(
                "ambiguous_mod",
                $"目录名 '{identifier}' 匹配到多个 mod，请改用完整路径。",
                details: ToModDetail(dirMatches),
                hints: new[] { new ToolErrorHint("get_mod_info", new { mod = identifier }, "传入 mod 的完整路径以消除歧义") });
        }

        // 标识命中了重复键（有效目录已去重，须查冲突组才能发现重复）→ 歧义，建议用目录名。
        var dup = catalog.Duplicates.FirstOrDefault(d =>
            string.Equals(d.Key, identifier, StringComparison.OrdinalIgnoreCase));
        if (dup != null)
        {
            throw new ToolErrorException(
                "ambiguous_mod",
                $"标识 '{identifier}' 存在重复（{dup.Mods.Count} 个 mod 使用同一包名），请改用目录名。",
                details: ToModDetail(dup.Mods),
                hints: new[] { new ToolErrorHint("list_mods", new { }, "查看所有 mod 的 directoryName，改用目录名重新查询") });
        }

        // 包名匹配。
        var pkgMatches = catalog.Mods
            .Where(m => string.Equals(m.PackageId, identifier, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (pkgMatches.Count == 1) return pkgMatches[0];
        if (pkgMatches.Count > 1)
        {
            throw new ToolErrorException(
                "ambiguous_mod",
                $"包名 '{identifier}' 存在重复，请改用目录名。",
                details: ToModDetail(pkgMatches),
                hints: new[] { new ToolErrorHint("list_mods", new { }, "查看所有 mod 的 directoryName，改用目录名重新查询") });
        }

        // 游戏本体内容包（原版 Core / 官方 DLC）：目录名与包名均可解析；mod 匹配优先，内容包兜底。
        var gamePacks = GetGameContentPackRecords();
        var gameDirMatch = gamePacks.FirstOrDefault(p =>
            string.Equals(p.DirectoryName, identifier, StringComparison.OrdinalIgnoreCase));
        if (gameDirMatch != null) return gameDirMatch;
        var gamePkgMatch = gamePacks.FirstOrDefault(p =>
            string.Equals(p.PackageId, identifier, StringComparison.OrdinalIgnoreCase));
        if (gamePkgMatch != null) return gamePkgMatch;

        // 无匹配：给出相近候选。
        var candidates = catalog.Mods
            .Where(m => (m.PackageId?.Contains(identifier, StringComparison.OrdinalIgnoreCase) ?? false)
                        || m.DirectoryName.Contains(identifier, StringComparison.OrdinalIgnoreCase))
            .Select(m => new { m.PackageId, m.DirectoryName, m.Source })
            .Take(10)
            .ToList();

        throw new ToolErrorException(
            "mod_not_found",
            $"未找到 mod: '{identifier}'。可先用 list_mods 查看全部包名。",
            details: candidates.Count > 0 ? new { candidates } : null,
            hints: new[] { new ToolErrorHint("list_mods", new { }, "列出全部 mod 的包名与目录名") });
    }

    /// <summary>
    /// 按版本解析 mod 实际会加载的程序集。
    /// 加载目录由 ModContentResolver 解析（loadFolders 配置优先，否则 版本目录 → Common → 根目录），
    /// 程序集从各加载目录的 Assemblies 子目录递归收集，同名相对路径高优先级文件夹优先（与 ModAssemblyHandler.ReloadAll 一致）。
    /// </summary>
    public ModAssemblyResolution GetAssembliesForVersion(ModRecord mod, string? version)
    {
        var catalog = GetCatalog();
        var gameVersion = catalog.Install?.Version;
        var (requestedVersion, target, versionString) = ResolveTargetVersion(version, gameVersion);
        // ModsConfig.xml 无法读取（激活状态未知）时，loadFolders 的激活条件按「全部可加载」处理。
        var activePackageIds = catalog.ModsConfigPath != null ? catalog.ActivePackageIds : null;

        var resolution = ModContentResolver.ResolveLoadFolders(
            mod.ModPath, target, versionString, mod.LoadFolders, activePackageIds);

        var groups = resolution.Folders.Select(folder => new ModVersionFolder
        {
            Folder = folder.Folder,
            Path = folder.Path,
            Assemblies = ModContentResolver.CollectContentFiles(folder.Path, "Assemblies", "*.dll")
        }).ToList();

        // 高优先级优先去重（与游戏 GetAllFilesForModPreserveOrder 一致：同名相对路径保留高优先级文件夹的文件）。
        var effective = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            foreach (var dll in group.Assemblies)
            {
                if (seen.Add(Path.GetRelativePath(group.Path, dll)))
                    effective.Add(dll);
            }
        }

        return new ModAssemblyResolution
        {
            RequestedVersion = requestedVersion,
            ResolvedVersion = resolution.ResolvedVersion,
            GameVersion = gameVersion,
            Groups = groups,
            EffectiveAssemblies = effective
        };
    }

    /// <summary>
    /// 枚举游戏本体内容包（&lt;游戏目录&gt;/Data/* 下含 About/About.xml 或含 Defs/Patches 目录的子目录）。
    /// 发现列表顺序仅用于展示：Core 在前，官方 DLC 按 royalty/ideology/biotech/anomaly/odyssey 顺序，其余按目录名。
    /// 实际加载顺序不由本方法决定（由 ModsConfig 决定，见 GetActiveModOrder）。
    /// </summary>
    public List<GameContentPack> GetGameContentPacks()
    {
        var gameDir = GetCatalog().Install?.GameDir;
        if (string.IsNullOrEmpty(gameDir)) return new List<GameContentPack>();

        var dataDir = Path.Combine(gameDir, "Data");
        if (!Directory.Exists(dataDir)) return new List<GameContentPack>();

        var packs = new List<GameContentPack>();
        foreach (var dir in Directory.EnumerateDirectories(dataDir))
        {
            if (!IsGameContentPack(dir)) continue;

            var dirName = Path.GetFileName(dir);
            var (packageId, name) = ReadAbout(Path.Combine(dir, "About", "About.xml"));
            packs.Add(new GameContentPack
            {
                PackageId = packageId ?? MapDefaultPackageId(dirName),
                Name = name,
                DirectoryName = dirName,
                RootPath = Path.GetFullPath(dir)
            });
        }

        return packs
            .OrderBy(p => ContentPackDisplayRank(p.DirectoryName))
            .ThenBy(p => p.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>将游戏本体内容包（原版 Core 与官方 DLC）转换为与 mod 相同的记录形式（Source=Game），供统一搜索与列表使用。</summary>
    public List<ModRecord> GetGameContentPackRecords()
    {
        return GetGameContentPacks()
            .Select(p => new ModRecord
            {
                PackageId = p.PackageId,
                Name = p.Name,
                DirectoryName = p.DirectoryName,
                Source = ModSource.Game,
                ModPath = p.RootPath,
                WorkshopId = null
            })
            .ToList();
    }

    /// <summary>判定目录是否为游戏内容包：含 About/About.xml，或含 Defs/Patches 子目录。</summary>
    private static bool IsGameContentPack(string dir)
        => File.Exists(Path.Combine(dir, "About", "About.xml"))
           || Directory.Exists(Path.Combine(dir, "Defs"))
           || Directory.Exists(Path.Combine(dir, "Patches"));

    /// <summary>About.xml 的 packageId 缺失时按目录名映射默认包标识；未知目录名原样兜底。</summary>
    private static string MapDefaultPackageId(string dirName)
    {
        foreach (var (dir, packageId) in DefaultPackageIdMappings)
        {
            if (string.Equals(dirName, dir, StringComparison.OrdinalIgnoreCase)) return packageId;
        }
        return dirName;
    }

    private static readonly (string Dir, string PackageId)[] DefaultPackageIdMappings =
    {
        ("Core", "ludeon.rimworld"),
        ("Royalty", "ludeon.rimworld.royalty"),
        ("Ideology", "ludeon.rimworld.ideology"),
        ("Biotech", "ludeon.rimworld.biotech"),
        ("Anomaly", "ludeon.rimworld.anomaly"),
        ("Odyssey", "ludeon.rimworld.odyssey")
    };

    /// <summary>展示用排序键：Core 恒第一，官方 DLC 固定顺序在前，其余统一排后。</summary>
    private static int ContentPackDisplayRank(string dirName)
    {
        foreach (var (dir, order) in OfficialDlcDisplayOrder)
        {
            if (string.Equals(dirName, dir, StringComparison.OrdinalIgnoreCase)) return order;
        }
        return 100;
    }

    private static readonly (string Dir, int Order)[] OfficialDlcDisplayOrder =
    {
        ("Core", 0),
        ("Royalty", 1),
        ("Ideology", 2),
        ("Biotech", 3),
        ("Anomaly", 4),
        ("Odyssey", 5)
    };

    /// <summary>
    /// 读取 ModsConfig.xml 的 &lt;activeMods&gt;&lt;li&gt; 顺序（用户数据目录优先，回退游戏目录）。
    /// 返回有序 packageId 列表（含游戏包 packageId，如 ludeon.rimworld），作为统一加载顺序；
    /// 文件缺失或解析失败返回 null。
    /// </summary>
    public List<string>? GetActiveModOrder()
    {
        var gameDir = GetCatalog().Install?.GameDir;
        if (string.IsNullOrEmpty(gameDir)) return null;

        var candidates = new List<string>();
        var userDataDir = _locator.GetUserDataDir();
        if (!string.IsNullOrEmpty(userDataDir))
            candidates.Add(Path.Combine(userDataDir, "Config", "ModsConfig.xml"));
        candidates.Add(Path.Combine(gameDir, "Config", "ModsConfig.xml"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            return TryReadActiveModOrder(path);
        }

        return null;
    }

    /// <summary>读取 ModsConfig.xml 的 activeMods 有序列表；文件存在但解析失败（XmlException/IO/权限）返回 null。</summary>
    private static List<string>? TryReadActiveModOrder(string path)
    {
        var order = new List<string>();
        try
        {
            var doc = XDocument.Load(path, LoadOptions.None);
            foreach (var li in doc.Root?.Element("activeMods")?.Elements("li") ?? Enumerable.Empty<XElement>())
            {
                var value = li.Value.Trim();
                if (value.Length > 0) order.Add(value);
            }
            return order;
        }
        catch (XmlException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>解析目标版本："current"/空 使用游戏当前版本；否则解析 "major.minor"（允许带 build）。</summary>
    private static (string RequestedVersion, Version Target, string? VersionString) ResolveTargetVersion(string? version, GameVersion? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            if (gameVersion == null)
            {
                throw new ToolErrorException(
                    "game_version_unknown",
                    "无法确定当前游戏版本（游戏目录缺少可解析的 Version.txt）。请显式传入 version 参数。",
                    hints: new[] { new ToolErrorHint("get_game_info", new { }, "查看游戏目录与版本信息") });
            }
            return ("current", new Version(gameVersion.Major, gameVersion.Minor), gameVersion.VersionString);
        }

        if (ModContentResolver.TryParseVersionString(version, out var target))
            return (version, target, version);

        throw new ToolErrorException(
            "invalid_version",
            $"无法解析版本 '{version}'，应为 \"major.minor\" 格式（如 \"1.6\"），或省略该参数以使用当前游戏版本。",
            hints: new[] { new ToolErrorHint("get_mod_info", new { version = "1.6" }, "传入类似 \"1.6\" 的版本号") });
    }

    private ModCatalog Scan(RimworldInstall install)
    {
        var localMods = ScanModsRoot(Path.Combine(install.GameDir, "Mods"), ModSource.Local);
        var workshopMods = string.IsNullOrEmpty(install.WorkshopDir)
            ? new List<ModRecord>()
            : ScanModsRoot(install.WorkshopDir, ModSource.Workshop);

        // 本地优先：同一键（packageId ?? 目录名，忽略大小写）本地条目覆盖创意工坊条目。
        var effective = new Dictionary<string, ModRecord>(StringComparer.OrdinalIgnoreCase);
        var dupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in localMods)
        {
            if (!effective.TryAdd(KeyOf(m), m))
                dupKeys.Add(KeyOf(m));
        }
        foreach (var m in workshopMods)
        {
            var key = KeyOf(m);
            if (effective.TryAdd(key, m)) continue;
            // 键已存在：若已存在的是本地条目，本地优先规则直接忽略创意工坊条目；
            // 若已存在的是创意工坊条目，则属于重复包名，记入冲突。
            if (effective[key].Source == ModSource.Workshop)
                dupKeys.Add(key);
        }

        var mods = effective.Values
            .OrderBy(m => m.Source)
            .ThenBy(m => m.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var duplicates = (localMods.Concat(workshopMods))
            .GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase)
            .Where(g => dupKeys.Contains(g.Key))
            .Select(g => new DuplicateGroup
            {
                Key = g.Key,
                Mods = g.OrderBy(m => m.Source).ThenBy(m => m.DirectoryName, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (activePackageIds, modsConfigPath) = ReadActivePackageIds(install.GameDir, _locator.GetUserDataDir());

        return new ModCatalog
        {
            Mods = mods,
            Duplicates = duplicates,
            ActivePackageIds = activePackageIds,
            ModsConfigPath = modsConfigPath,
            Install = install
        };
    }

    /// <summary>
    /// mod 是否处于激活状态（packageId 是否在 ModsConfig.xml 的 activeMods 中）。
    /// 无 packageId 的 mod 视为激活（ModsConfig 无法引用无包名 mod，游戏视为加载；与 DefCatalogService 一致）。
    /// </summary>
    public bool IsActive(ModRecord mod)
        => string.IsNullOrEmpty(mod.PackageId) || GetCatalog().ActivePackageIds.Contains(mod.PackageId);

    /// <summary>
    /// 按名称（包名 packageId / 目录名 directoryName）或正则表达式搜索 mod 及游戏本体内容包（原版 Core 与官方 DLC），按匹配程度排序。
    /// 游戏内容包与 mod 形式相同，以 Source=Game 纳入统一搜索。
    /// </summary>
    public (List<ModMatch> Items, int Total) SearchMods(string query, bool useRegex, int limit)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query 不能为空。", nameof(query));

        var catalog = GetCatalog();
        var results = new List<ModMatch>();
        var pool = catalog.Mods.Concat(GetGameContentPackRecords());

        if (useRegex)
        {
            Regex regex;
            try
            {
                regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException ex)
            {
                throw new ToolErrorException("invalid_regex", $"正则表达式无效: {query}", ex.Message,
                    hints: new[] { new ToolErrorHint("search_mods", new { regex = false, query }, "关闭 regex 按普通文本匹配") });
            }

            foreach (var m in pool)
            {
                var score = 0;
                if (m.PackageId != null && regex.IsMatch(m.PackageId)) score = Math.Max(score, 50);
                if (regex.IsMatch(m.DirectoryName)) score = Math.Max(score, 50);
                if (score > 0) results.Add(new ModMatch(m, score, IsActive(m)));
            }
        }
        else
        {
            foreach (var m in pool)
            {
                var score = ScoreMod(m, query);
                if (score > 0) results.Add(new ModMatch(m, score, IsActive(m)));
            }
        }

        results.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            if (byScore != 0) return byScore;
            var byName = string.Compare(a.Mod.DirectoryName, b.Mod.DirectoryName, StringComparison.OrdinalIgnoreCase);
            if (byName != 0) return byName;
            return a.Mod.Source.CompareTo(b.Mod.Source);
        });

        var clampedLimit = Math.Clamp(limit, 1, 50);
        return (results.Take(clampedLimit).ToList(), results.Count);
    }

    /// <summary>普通文本匹配度：精确 100 &gt; 前缀 80 &gt; 包含 60。</summary>
    private static int ScoreMod(ModRecord m, string query)
    {
        var best = 0;
        foreach (var field in new[] { m.PackageId, m.DirectoryName })
        {
            if (string.IsNullOrEmpty(field)) continue;
            if (field.Equals(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 100);
            else if (field.StartsWith(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 80);
            else if (field.Contains(query, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 60);
        }
        return best;
    }

    /// <summary>
    /// 读取 ModsConfig.xml 的 activeMods 集合。
    /// RimWorld 1.5+ 的 ModsConfig.xml 位于用户数据目录（&lt;用户数据目录&gt;/Config/ModsConfig.xml），
    /// 旧版本/无用户数据目录时回退到游戏目录（&lt;游戏目录&gt;/Config/ModsConfig.xml）。
    /// </summary>
    private static (IReadOnlySet<string> ActivePackageIds, string? ModsConfigPath) ReadActivePackageIds(string gameDir, string? userDataDir)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(userDataDir))
            candidates.Add(Path.Combine(userDataDir, "Config", "ModsConfig.xml"));
        candidates.Add(Path.Combine(gameDir, "Config", "ModsConfig.xml"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            return (TryReadActivePackageIds(path), path);
        }

        return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
    }

    private static IReadOnlySet<string> TryReadActivePackageIds(string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = XDocument.Load(path, LoadOptions.None);
            foreach (var li in doc.Root?.Element("activeMods")?.Elements("li") ?? Enumerable.Empty<XElement>())
            {
                var value = li.Value.Trim();
                if (value.Length > 0) set.Add(value);
            }
        }
        catch (XmlException) { /* 忽略损坏的配置文件，按空激活集合处理 */ }
        catch (IOException) { /* 忽略读取失败 */ }
        catch (UnauthorizedAccessException) { /* 忽略权限问题 */ }

        return set;
    }

    private static List<ModRecord> ScanModsRoot(string root, ModSource source)
    {
        if (!Directory.Exists(root)) return new List<ModRecord>();

        // 并行扫描 mod 目录：每个目录独立做 2~3 次文件读取 + About.xml/LoadFolders.xml 解析（IO 密集，无共享状态）。
        // 结果顺序由调用方（Scan）统一排序（Source + DirectoryName），与扫描顺序无关。
        var dirs = Directory.EnumerateDirectories(root).ToArray();
        var result = new ConcurrentBag<ModRecord>();
        Parallel.ForEach(dirs, dir =>
        {
            var aboutPath = Path.Combine(dir, "About", "About.xml");
            if (!File.Exists(aboutPath)) return;

            var (packageId, name) = ReadAbout(aboutPath);
            result.Add(new ModRecord
            {
                PackageId = packageId,
                Name = name,
                DirectoryName = Path.GetFileName(dir),
                Source = source,
                ModPath = Path.GetFullPath(dir),
                WorkshopId = ReadPublishedFileId(Path.Combine(dir, "About")),
                LoadFolders = LoadFoldersConfig.ParseFromFile(Path.GetFullPath(dir))
            });
        });

        return result.ToList();
    }

    private static (string? PackageId, string? Name) ReadAbout(string aboutPath)
    {
        string? packageId = null;
        string? name = null;
        try
        {
            var doc = XDocument.Load(aboutPath, LoadOptions.None);
            packageId = doc.Root?.Element("packageId")?.Value?.Trim();
            name = doc.Root?.Element("name")?.Value?.Trim();
        }
        catch (XmlException)
        {
            // 忽略损坏的 About.xml，按无 packageId/name 处理。
        }
        catch (IOException)
        {
            // 忽略读取失败。
        }
        catch (UnauthorizedAccessException)
        {
            // 忽略权限问题。
        }

        return (string.IsNullOrEmpty(packageId) ? null : packageId,
                string.IsNullOrEmpty(name) ? null : name);
    }

    /// <summary>读取 About 目录中 PublishedFileId.txt 的数字；文件缺失或内容非数字时为 null。</summary>
    private static string? ReadPublishedFileId(string aboutDir)
    {
        var path = Path.Combine(aboutDir, "PublishedFileId.txt");
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
            return digits.Length > 0 ? digits : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string KeyOf(ModRecord mod)
        => string.IsNullOrEmpty(mod.PackageId) ? mod.DirectoryName : mod.PackageId;

    /// <summary>将 ModRecord 映射为与工具成功响应一致的形状（path 而非 modPath）。</summary>
    private static object ToModDetail(IEnumerable<ModRecord> mods)
    {
        return mods
            .OrderBy(m => m.Source)
            .ThenBy(m => m.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .Select(m => new
            {
                m.PackageId,
                m.Name,
                m.DirectoryName,
                source = m.Source,
                path = m.ModPath,
                m.WorkshopId
            })
            .ToList();
    }
}
