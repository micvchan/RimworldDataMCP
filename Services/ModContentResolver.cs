using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>一个解析出的加载目录（路径已规范化）。</summary>
public record LoadFolderInfo
{
    /// <summary>文件夹标识：自动解析时版本目录为 "1.6" 等、共享目录为 "Common"、根目录为 "root"；loadFolders 配置时为配置的目录名（根目录为 "root"）。</summary>
    public required string Folder { get; init; }

    /// <summary>该文件夹的绝对路径。</summary>
    public required string Path { get; init; }
}

/// <summary>loadFolders 配置中的一条目录规则（对应一个 &lt;li&gt; 元素）。</summary>
public record LoadFolderRule
{
    /// <summary>相对于 mod 根的目录名；"/"（或 "\"）表示根目录，此时为空字符串。</summary>
    public required string FolderName { get; init; }

    /// <summary>IfModActive：任一激活才加载（逗号分隔）。</summary>
    public List<string>? RequiredAnyOfPackageIds { get; init; }

    /// <summary>IfModActiveAll：全部激活才加载（逗号分隔）。</summary>
    public List<string>? RequiredAllOfPackageIds { get; init; }

    /// <summary>IfModNotActive：任一激活则不加载（逗号分隔）。</summary>
    public List<string>? DisallowedAnyOfPackageIds { get; init; }

    /// <summary>是否应当加载（复刻游戏 LoadFolder.ShouldLoad 的激活条件；激活状态未知时视为加载）。</summary>
    public bool ShouldLoad(IReadOnlySet<string>? activePackageIds)
    {
        if (activePackageIds == null) return true;
        if (RequiredAnyOfPackageIds is { Count: > 0 } && !RequiredAnyOfPackageIds.Any(p => IsActiveNoSuffix(activePackageIds, p))) return false;
        if (RequiredAllOfPackageIds is { Count: > 0 } && !RequiredAllOfPackageIds.All(p => IsActiveNoSuffix(activePackageIds, p))) return false;
        if (DisallowedAnyOfPackageIds is { Count: > 0 } && DisallowedAnyOfPackageIds.Any(p => IsActiveNoSuffix(activePackageIds, p))) return false;
        return true;
    }

    /// <summary>激活匹配忽略 packageId 的 "@版本" 后缀（对应游戏 GetActiveModWithIdentifier(ignorePostfix: true)）。</summary>
    private static bool IsActiveNoSuffix(IReadOnlySet<string> activePackageIds, string id)
    {
        var at = id.IndexOf('@');
        var baseId = at >= 0 ? id[..at] : id;
        return activePackageIds.Contains(baseId);
    }
}

/// <summary>从 LoadFolders.xml 解析的加载目录配置（复刻游戏 Verse.ModLoadFolders）。</summary>
public class LoadFoldersConfig
{
    public const string DefaultVersionName = "default";

    private readonly Dictionary<string, List<LoadFolderRule>> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否定义了任意版本组（游戏 InitLoadFolders 的启用条件：DefinedVersions().Count &gt; 0）。</summary>
    public bool HasDefinedVersions => _folders.Count > 0;

    public List<string> DefinedVersions() => _folders.Keys.ToList();

    public List<LoadFolderRule>? FoldersForVersion(string version)
        => _folders.TryGetValue(version, out var list) ? list : null;

    /// <summary>
    /// 从 mod 根目录的 LoadFolders.xml 解析（游戏读取 &lt;mod根&gt;/LoadFolders.xml；部分旧 mod 放在 About/ 下，作为兜底）。
    /// 文件缺失、损坏或无可解析版本组时返回 null。
    /// </summary>
    public static LoadFoldersConfig? ParseFromFile(string rootDir)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(rootDir, "LoadFolders.xml"),
            Path.Combine(rootDir, "About", "LoadFolders.xml")
        })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var doc = XDocument.Load(candidate, LoadOptions.None);
                var config = Parse(doc.Root);
                if (config != null) return config;
            }
            catch (XmlException) { /* 损坏的 LoadFolders.xml 按无配置处理 */ }
            catch (IOException) { /* 忽略读取失败 */ }
            catch (UnauthorizedAccessException) { /* 忽略权限问题 */ }
        }
        return null;
    }

    /// <summary>解析 &lt;loadFolders&gt; 根节点：子节点为版本组（如 &lt;v1.5&gt;、&lt;default&gt;，v 前缀忽略、名称小写），组内 &lt;li&gt; 为目录规则。</summary>
    public static LoadFoldersConfig? Parse(XElement? root)
    {
        if (root == null) return null;
        var config = new LoadFoldersConfig();
        foreach (var versionNode in root.Elements())
        {
            var key = versionNode.Name.LocalName.ToLowerInvariant();
            if (key.StartsWith('v')) key = key[1..];
            if (!config._folders.TryGetValue(key, out var rules))
            {
                rules = new List<LoadFolderRule>();
                config._folders[key] = rules;
            }

            foreach (var itemNode in versionNode.Elements())
            {
                var folderName = itemNode.Value.Trim();
                if (folderName == "/" || folderName == "\\") folderName = "";
                else folderName = folderName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

                rules.Add(new LoadFolderRule
                {
                    FolderName = folderName,
                    RequiredAnyOfPackageIds = SplitCsv(itemNode.Attribute("IfModActive")?.Value),
                    RequiredAllOfPackageIds = SplitCsv(itemNode.Attribute("IfModActiveAll")?.Value),
                    DisallowedAnyOfPackageIds = SplitCsv(itemNode.Attribute("IfModNotActive")?.Value)
                });
            }
        }
        return config.HasDefinedVersions ? config : null;
    }

    private static List<string>? SplitCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
    }
}

/// <summary>加载目录解析结果。</summary>
public record LoadFolderResolution
{
    /// <summary>命中的版本标识：loadFolders 命中的版本键（如 "1.6"、"default"），或自动选择的版本目录名；无版本目录（仅 Common/根）时为 null。</summary>
    public string? ResolvedVersion { get; init; }

    /// <summary>加载目录，按优先级从高到低。</summary>
    public List<LoadFolderInfo> Folders { get; init; } = new();
}

/// <summary>
/// mod 内容加载目录解析器：复刻游戏 ModContentPack.InitLoadFolders 的目录选择逻辑，
/// 与 ModRecord 解耦、可对任意根目录复用（后续 Defs/Languages 等目录解析同样基于 ResolveLoadFolders）。
/// 优先级：loadFolders 配置（精确版本 → 最高 ≤ 目标 → default）&gt; 自动（版本目录 → Common → 根目录）。
/// </summary>
public static class ModContentResolver
{
    public const string CommonFolderName = "Common";

    /// <summary>
    /// 解析根目录在目标版本下的加载目录（优先级从高到低）。
    /// loadFolders 配置存在时优先；否则自动选择：版本目录（major.minor 精确，或最高 ≤ 目标，全高于取最小）→ Common → 根目录。
    /// </summary>
    public static LoadFolderResolution ResolveLoadFolders(
        string rootDir, Version targetVersion, string? versionString,
        LoadFoldersConfig? loadFolders, IReadOnlySet<string>? activePackageIds)
    {
        if (loadFolders != null && loadFolders.HasDefinedVersions)
        {
            var fromConfig = ResolveFromConfig(rootDir, versionString, targetVersion, loadFolders, activePackageIds);
            if (fromConfig != null) return fromConfig;
        }
        return ResolveAuto(rootDir, targetVersion);
    }

    private static LoadFolderResolution? ResolveFromConfig(
        string rootDir, string? versionString, Version targetVersion,
        LoadFoldersConfig loadFolders, IReadOnlySet<string>? activePackageIds)
    {
        // 1. 精确版本键（当前版本时传完整版本字符串，如 "1.6.4871"）。
        if (!string.IsNullOrEmpty(versionString))
        {
            var exact = loadFolders.FoldersForVersion(versionString);
            if (exact != null)
                return new LoadFolderResolution
                {
                    ResolvedVersion = versionString,
                    Folders = BuildFromRules(rootDir, exact, activePackageIds)
                };
        }

        // 2. 最高 ≤ 目标版本的已定义版本（与游戏 orderby x descending 一致，按字符串降序取第一个）。
        var candidate = loadFolders.DefinedVersions()
            .Where(v => v != LoadFoldersConfig.DefaultVersionName
                        && v.Length > 0
                        && v.Contains('.')
                        && TryParseVersionString(v, out var pv) && pv <= targetVersion)
            .OrderByDescending(v => v, StringComparer.Ordinal)
            .FirstOrDefault();
        if (candidate != null)
        {
            var rules = loadFolders.FoldersForVersion(candidate);
            if (rules != null)
                return new LoadFolderResolution
                {
                    ResolvedVersion = candidate,
                    Folders = BuildFromRules(rootDir, rules, activePackageIds)
                };
        }

        // 3. default 兜底组。
        var def = loadFolders.FoldersForVersion(LoadFoldersConfig.DefaultVersionName);
        if (def != null)
            return new LoadFolderResolution
            {
                ResolvedVersion = LoadFoldersConfig.DefaultVersionName,
                Folders = BuildFromRules(rootDir, def, activePackageIds)
            };

        return null;
    }

    /// <summary>将规则转为加载目录（与游戏 AddFolders 一致：列表反向遍历，最后的 &lt;li&gt; 优先级最高），并过滤 ShouldLoad。</summary>
    private static List<LoadFolderInfo> BuildFromRules(string rootDir, List<LoadFolderRule> rules, IReadOnlySet<string>? activePackageIds)
    {
        var result = new List<LoadFolderInfo>(rules.Count);
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (!rule.ShouldLoad(activePackageIds)) continue;
            var isEmptyRoot = string.IsNullOrEmpty(rule.FolderName);
            result.Add(new LoadFolderInfo
            {
                Folder = isEmptyRoot ? "root" : rule.FolderName,
                Path = isEmptyRoot ? Path.GetFullPath(rootDir) : Path.GetFullPath(Path.Combine(rootDir, rule.FolderName))
            });
        }
        return result;
    }

    /// <summary>自动目录选择：版本目录（精确 / 最高兼容 / 最小兜底）→ Common → 根目录。</summary>
    private static LoadFolderResolution ResolveAuto(string rootDir, Version targetVersion)
    {
        var folders = new List<LoadFolderInfo>();
        string? resolvedVersion = null;

        var exactName = $"{targetVersion.Major}.{targetVersion.Minor}";
        var exactPath = Path.Combine(rootDir, exactName);
        if (Directory.Exists(exactPath))
        {
            resolvedVersion = exactName;
            folders.Add(new LoadFolderInfo { Folder = exactName, Path = Path.GetFullPath(exactPath) });
        }
        else
        {
            var bestVersion = PickBestVersionFolder(rootDir, targetVersion);
            if (bestVersion != null)
            {
                resolvedVersion = bestVersion;
                folders.Add(new LoadFolderInfo { Folder = bestVersion, Path = Path.GetFullPath(Path.Combine(rootDir, bestVersion)) });
            }
        }

        var commonPath = Path.Combine(rootDir, CommonFolderName);
        if (Directory.Exists(commonPath))
            folders.Add(new LoadFolderInfo { Folder = CommonFolderName, Path = Path.GetFullPath(commonPath) });

        folders.Add(new LoadFolderInfo { Folder = "root", Path = Path.GetFullPath(rootDir) });

        return new LoadFolderResolution { ResolvedVersion = resolvedVersion, Folders = folders };
    }

    /// <summary>在根目录中挑选实际加载的版本目录：最高 ≤ 目标版本；全部高于目标时取最小（游戏兜底行为）。</summary>
    public static string? PickBestVersionFolder(string rootDir, Version targetVersion)
    {
        var candidates = new List<Version>();
        foreach (var dir in Directory.EnumerateDirectories(rootDir))
        {
            if (TryParseVersionString(Path.GetFileName(dir), out var v))
                candidates.Add(v);
        }
        if (candidates.Count == 0) return null;

        candidates.Sort();
        var best = candidates.LastOrDefault(v => v <= targetVersion);
        best ??= candidates[0];
        return $"{best.Major}.{best.Minor}";
    }

    /// <summary>解析 "major.minor[.build]" 形式的版本（与游戏 VersionControl.TryParseVersionString 一致，仅取前两段）。</summary>
    public static bool TryParseVersionString(string? str, out Version version)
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

    /// <summary>收集 &lt;folder&gt;/contentPath 下的全部文件（递归子目录，与游戏 GetAllFilesForMod 一致），去重排序返回绝对路径。</summary>
    public static List<string> CollectContentFiles(string folderPath, string contentPath, string searchPattern = "*.*")
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var contentDir = Path.Combine(folderPath, contentPath);
        if (!Directory.Exists(contentDir)) return result.ToList();

        foreach (var file in Directory.EnumerateFiles(contentDir, searchPattern, SearchOption.AllDirectories))
            result.Add(Path.GetFullPath(file));
        return result.ToList();
    }

    /// <summary>一个语言文件夹：真实目录或 tar 语言包（RimWorld 1.5+ 官方语言为 &lt;语言名&gt;.tar）。</summary>
    public sealed record LanguageFolderInfo(string Name, string Path, bool IsTar);

    /// <summary>
    /// 枚举 &lt;folderPath&gt;/Languages 下的语言文件夹：先真实目录后 tar 语言包（同名时调用方按此顺序去重 → 目录优先）。
    /// 复刻游戏 AbstractFilesystem 对 Languages 下目录与 .tar 归档的双重枚举；tar 的 Name = 文件名去 ".tar" 后缀。
    /// </summary>
    public static List<LanguageFolderInfo> CollectLanguageFolders(string folderPath)
    {
        var result = new List<LanguageFolderInfo>();
        var langsDir = Path.Combine(folderPath, "Languages");
        if (!Directory.Exists(langsDir)) return result;

        foreach (var dir in Directory.EnumerateDirectories(langsDir))
            result.Add(new LanguageFolderInfo(Path.GetFileName(dir), Path.GetFullPath(dir), IsTar: false));
        foreach (var tar in Directory.EnumerateFiles(langsDir, "*.tar"))
            result.Add(new LanguageFolderInfo(Path.GetFileNameWithoutExtension(tar), Path.GetFullPath(tar), IsTar: true));
        return result;
    }

    /// <summary>folderName 含 "(" 时取括号前部分并 Trim（复刻 LoadedLanguage.LegacyFolderName）；无括号返回 null。</summary>
    public static string? DeriveLegacyFolderName(string folderName)
    {
        var idx = folderName.IndexOf('(');
        if (idx < 0) return null;
        var legacy = folderName.Substring(0, idx).Trim();
        return legacy.Length == 0 ? null : legacy;
    }

    /// <summary>无 LanguageInfo.xml 时由 folderName 派生的友好名（复刻 InitMetadata 的括号解析：取 "(" 前部分）。</summary>
    public static string DeriveFriendlyName(string folderName)
    {
        var idx = folderName.IndexOf('(');
        if (idx > 0)
            return folderName.Substring(0, idx).Trim();
        return folderName;
    }
}
