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
                hints: new[] { new ToolErrorHint("get_mod_assemblies", new { mod = identifier }, "传入 mod 的完整路径以消除歧义") });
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
    /// 按版本解析 mod 实际会加载的程序集，复刻游戏 ModContentPack.InitLoadFolders 的目录选择逻辑：
    /// 优先级从高到低 = 版本目录（&lt;mod根&gt;/major.minor，精确匹配优先，否则选最高 ≤ 目标版本，全高于目标时取最小）&gt; Common 共享目录 &gt; 根目录。
    /// 程序集从各加载目录的 Assemblies 子目录递归收集，同名相对路径高优先级文件夹优先（与 ModAssemblyHandler.ReloadAll 一致）。
    /// </summary>
    public ModAssemblyResolution GetAssembliesForVersion(ModRecord mod, string? version)
    {
        var gameVersion = GetCatalog().Install?.Version;
        var (requestedVersion, target) = ResolveTargetVersion(version, gameVersion);

        var groups = new List<ModVersionFolder>();
        string? resolvedVersion = null;

        // 1. 版本目录：<root>/<major>.<minor> 精确匹配优先。
        var exactName = $"{target.Major}.{target.Minor}";
        var exactPath = Path.Combine(mod.ModPath, exactName);
        if (Directory.Exists(exactPath))
        {
            resolvedVersion = exactName;
            groups.Add(MakeFolder(exactName, exactPath));
        }
        else
        {
            var bestVersion = PickBestVersionFolder(mod.ModPath, target);
            if (bestVersion != null)
            {
                resolvedVersion = bestVersion;
                groups.Add(MakeFolder(bestVersion, Path.Combine(mod.ModPath, bestVersion)));
            }
        }

        // 2. Common 共享目录。
        var commonPath = Path.Combine(mod.ModPath, "Common");
        if (Directory.Exists(commonPath))
            groups.Add(MakeFolder("Common", commonPath));

        // 3. 根目录兜底（始终加载）。
        groups.Add(MakeFolder("root", mod.ModPath));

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
            ResolvedVersion = resolvedVersion,
            GameVersion = gameVersion,
            Groups = groups,
            EffectiveAssemblies = effective
        };
    }

    /// <summary>在 mod 根目录中挑选实际加载的版本目录：最高 ≤ 目标版本；全部高于目标时取最小（游戏兜底行为）。</summary>
    private static string? PickBestVersionFolder(string modPath, Version target)
    {
        var candidates = new List<Version>();
        foreach (var dir in Directory.EnumerateDirectories(modPath))
        {
            if (TryParseVersionString(Path.GetFileName(dir), out var v))
                candidates.Add(v);
        }
        if (candidates.Count == 0) return null;

        candidates.Sort();
        var best = candidates.LastOrDefault(v => v <= target);
        best ??= candidates[0];
        return $"{best.Major}.{best.Minor}";
    }

    /// <summary>解析目标版本："current"/空 使用游戏当前版本；否则解析 "major.minor"（允许带 build）。</summary>
    private static (string RequestedVersion, Version Target) ResolveTargetVersion(string? version, GameVersion? gameVersion)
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
            return ("current", new Version(gameVersion.Major, gameVersion.Minor));
        }

        if (TryParseVersionString(version, out var target))
            return (version, target);

        throw new ToolErrorException(
            "invalid_version",
            $"无法解析版本 '{version}'，应为 \"major.minor\" 格式（如 \"1.6\"），或省略该参数以使用当前游戏版本。",
            hints: new[] { new ToolErrorHint("get_mod_assemblies", new { version = "1.6" }, "传入类似 \"1.6\" 的版本号") });
    }

    /// <summary>解析 "major.minor[.build]" 形式的版本（与游戏 VersionControl.TryParseVersionString 一致，仅取前两段）。</summary>
    private static bool TryParseVersionString(string? str, out Version version)
    {
        version = null!;
        if (string.IsNullOrEmpty(str)) return false;
        var parts = str.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)) return false;
        if (major < 0 || minor < 0) return false;
        version = new Version(major, minor);
        return true;
    }

    private static ModVersionFolder MakeFolder(string folder, string path)
        => new() { Folder = folder, Path = path, Assemblies = FindAssemblies(path) };

    /// <summary>收集 &lt;folder&gt;/Assemblies 下的全部 *.dll（递归子目录，与游戏 GetAllFilesForMod 一致），去重排序返回绝对路径。</summary>
    private static List<string> FindAssemblies(string folderPath)
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var asmDir = Path.Combine(folderPath, "Assemblies");
        if (!Directory.Exists(asmDir)) return result.ToList();

        foreach (var dll in Directory.EnumerateFiles(asmDir, "*.dll", SearchOption.AllDirectories))
            result.Add(Path.GetFullPath(dll));
        return result.ToList();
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

    /// <summary>mod 是否处于激活状态（packageId 是否在 ModsConfig.xml 的 activeMods 中）。</summary>
    public bool IsActive(ModRecord mod)
        => string.IsNullOrEmpty(mod.PackageId) ? false : GetCatalog().ActivePackageIds.Contains(mod.PackageId);

    /// <summary>
    /// 按名称（包名 packageId / 目录名 directoryName）或正则表达式搜索 mod，按匹配程度排序。
    /// </summary>
    public (List<ModMatch> Items, int Total) SearchMods(string query, bool useRegex, int limit)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query 不能为空。", nameof(query));

        var catalog = GetCatalog();
        var results = new List<ModMatch>();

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

            foreach (var m in catalog.Mods)
            {
                var score = 0;
                if (m.PackageId != null && regex.IsMatch(m.PackageId)) score = Math.Max(score, 50);
                if (regex.IsMatch(m.DirectoryName)) score = Math.Max(score, 50);
                if (score > 0) results.Add(new ModMatch(m, score, IsActive(m)));
            }
        }
        else
        {
            foreach (var m in catalog.Mods)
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
        var result = new List<ModRecord>();
        if (!Directory.Exists(root)) return result;

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var aboutPath = Path.Combine(dir, "About", "About.xml");
            if (!File.Exists(aboutPath)) continue;

            var (packageId, name) = ReadAbout(aboutPath);
            result.Add(new ModRecord
            {
                PackageId = packageId,
                Name = name,
                DirectoryName = Path.GetFileName(dir),
                Source = source,
                ModPath = Path.GetFullPath(dir),
                WorkshopId = ReadPublishedFileId(Path.Combine(dir, "About"))
            });
        }

        return result;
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
