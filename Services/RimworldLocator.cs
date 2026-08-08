using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RimworldDataServer.Services;

/// <summary>
/// 定位 Rimworld 主目录与创意工坊目录的选项。
/// 优先级：显式 GameDir/WorkshopDir（MCP 启动参数） &gt; Steam 库自动定位 &gt; 默认候选路径。
/// </summary>
public class RimworldLocatorOptions
{
    /// <summary>显式指定的游戏目录（--game-dir），优先于自动定位。</summary>
    public string? GameDir { get; set; }

    /// <summary>显式指定的创意工坊目录（--workshop-dir），优先于自动定位。</summary>
    public string? WorkshopDir { get; set; }

    /// <summary>显式指定的 Steam 根目录（--steam-root）；测试用注入缝。</summary>
    public string? SteamRootOverride { get; set; }

    /// <summary>显式指定的 Rimworld 用户数据目录；测试用注入缝（默认按平台自动定位）。</summary>
    public string? UserDataDirOverride { get; set; }

    /// <summary>额外的候选游戏目录（测试用注入缝）。</summary>
    public List<string> CandidatePaths { get; } = new();

    /// <summary>是否允许读取 Windows 注册表定位 Steam（测试可关闭）。</summary>
    public bool UseRegistry { get; set; } = true;

    /// <summary>是否允许使用内置默认候选路径兜底（测试可关闭）。</summary>
    public bool UseDefaultCandidates { get; set; } = true;

    public static RimworldLocatorOptions FromCommandLine(string[] args)
    {
        var options = new RimworldLocatorOptions();

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value = null;
            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                value = arg[(eq + 1)..];
                arg = arg[..eq];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
            {
                value = args[++i];
            }

            switch (arg)
            {
                case "--game-dir":
                case "--gameDir":
                    options.GameDir = value;
                    break;
                case "--workshop-dir":
                case "--workshopDir":
                    options.WorkshopDir = value;
                    break;
                case "--steam-root":
                case "--steamRoot":
                    options.SteamRootOverride = value;
                    break;
            }
        }

        return options;
    }
}

/// <summary>
/// 自动定位 Rimworld 主目录（Steam appid 294100）与创意工坊目录。
/// 检测顺序：显式参数 &gt; Steam 注册表 SteamPath + libraryfolders.vdf 各库 &gt; 默认候选路径。
/// </summary>
public class RimworldLocator
{
    private const string RimWorldAppId = "294100";
    private const string DefaultAssemblyFile = "Assembly-CSharp.dll";

    private readonly RimworldLocatorOptions _options;

    public RimworldLocator(RimworldLocatorOptions options)
    {
        _options = options;
    }

    public RimworldInstall Locate()
    {
        string? gameDir = _options.GameDir;
        string? workshopDir = _options.WorkshopDir;
        var sources = new List<string>();

        // 显式路径优先；显式路径无效时直接报错，不静默回退。
        if (gameDir != null)
        {
            if (!IsValidGameDir(gameDir))
                throw InvalidExplicitPath("游戏目录", gameDir, "缺少 RimWorldWin64_Data 或 Version.txt 等游戏标记");
            sources.Add("command-line-arg");
        }

        if (workshopDir != null)
        {
            if (!Directory.Exists(workshopDir))
                throw InvalidExplicitPath("创意工坊目录", workshopDir, "目录不存在");
            sources.Add("command-line-arg");
        }

        // 自动定位缺失的部分。
        if (gameDir == null || workshopDir == null)
        {
            var detected = DetectFromSteam();
            if (detected != null)
            {
                gameDir ??= detected.Value.GameDir;
                workshopDir ??= detected.Value.WorkshopDir;
                sources.Add(detected.Value.Source);
            }
        }

        // 默认候选路径兜底（仅游戏目录）。
        if (gameDir == null)
        {
            foreach (var candidate in DefaultCandidateGameDirs())
            {
                if (IsValidGameDir(candidate))
                {
                    gameDir = candidate;
                    sources.Add("default-path");
                    break;
                }
            }
        }

        if (gameDir == null)
        {
            throw new ToolErrorException(
                "rimworld_not_found",
                "未定位到 Rimworld 游戏目录。可安装到 Steam 后重试，或通过 MCP 启动参数 --game-dir 显式指定。",
                details: new { checkedLocations = CheckedLocations() },
                hints: new[]
                {
                    new ToolErrorHint("get_game_info", new { }, "通过 Steam 安装 RimWorld，或使用 --game-dir 指定游戏目录"),
                    new ToolErrorHint("get_game_info", new { }, "使用 --workshop-dir 指定创意工坊目录（steamapps/workshop/content/294100）")
                });
        }

        return new RimworldInstall
        {
            GameDir = gameDir,
            WorkshopDir = workshopDir,
            ManagedDir = FindManagedDir(gameDir),
            AssemblyFile = DefaultAssemblyFile,
            DetectionSource = sources.FirstOrDefault() ?? "unknown",
            Version = ReadGameVersion(gameDir)
        };
    }

    /// <summary>
    /// 解析 &lt;gameDir&gt;/Version.txt 得到当前游戏版本（如 "1.6.4871 rev590"）。
    /// 文件缺失、读取失败或内容无法解析时返回 null。
    /// </summary>
    public static GameVersion? ReadGameVersion(string gameDir)
    {
        var path = Path.Combine(gameDir, "Version.txt");
        try
        {
            if (!File.Exists(path)) return null;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                return ParseVersionLine(line, path);
            }
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>解析形如 "major.minor[.build][ revN]" 的版本行；不匹配时返回 null。</summary>
    private static GameVersion? ParseVersionLine(string line, string path)
    {
        var m = Regex.Match(line, @"^(\d+)\.(\d+)(?:\.(\d+))?(?:\s+rev(\d+))?", RegexOptions.CultureInvariant);
        if (!m.Success) return null;

        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        int? build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : null;
        int? revision = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : null;

        var versionString = build.HasValue ? $"{major}.{minor}.{build}" : $"{major}.{minor}";
        return new GameVersion
        {
            VersionString = versionString,
            VersionStringWithRev = revision.HasValue ? $"{versionString} rev{revision}" : versionString,
            VersionStringWithoutBuild = $"{major}.{minor}",
            Major = major,
            Minor = minor,
            Build = build,
            Revision = revision,
            SourceFile = path
        };
    }

    /// <summary>
    /// 定位 Rimworld 用户数据目录（存档/配置/日志等）。
    /// Windows: %USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios
    /// macOS:   ~/Library/Application Support/unity.Ludeon Studios.RimWorld by Ludeon Studios
    /// Linux:   ~/.config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios
    /// </summary>
    public string? GetUserDataDir()
    {
        if (_options.UserDataDirOverride != null)
            return _options.UserDataDirOverride;

        if (OperatingSystem.IsWindows())
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(roaming)) return null;
            return Path.GetFullPath(Path.Combine(roaming, "..", "LocalLow", "Ludeon Studios", "RimWorld by Ludeon Studios"));
        }

        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return null;
            return Path.Combine(home, "Library", "Application Support", "unity.Ludeon Studios.RimWorld by Ludeon Studios");
        }

        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return null;
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var baseDir = string.IsNullOrEmpty(configHome) ? Path.Combine(home, ".config") : configHome;
            return Path.Combine(baseDir, "unity3d", "Ludeon Studios", "RimWorld by Ludeon Studios");
        }

        return null;
    }

    private static ToolErrorException InvalidExplicitPath(string label, string path, string reason)
    {
        return new ToolErrorException(
            "rimworld_not_found",
            $"显式指定的{label}无效: {path}（{reason}）。",
            details: new { label, path, reason });
    }

    /// <summary>通过 Steam 注册表 SteamPath + libraryfolders.vdf 定位游戏目录与创意工坊目录。</summary>
    private (string? GameDir, string? WorkshopDir, string Source)? DetectFromSteam()
    {
        string? steamRoot = _options.SteamRootOverride;
        var source = "steam-root-override";

        if (steamRoot == null && _options.UseRegistry && OperatingSystem.IsWindows())
        {
            steamRoot = ReadSteamPathFromRegistry();
            source = "steam-registry";
        }

        if (string.IsNullOrEmpty(steamRoot) || !Directory.Exists(steamRoot))
            return null;

        // Steam 根目录本身也是一个库；另外解析 libraryfolders.vdf 中的其他库。
        var libraries = new List<string> { steamRoot };
        var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
            libraries.AddRange(ParseLibraryFoldersVdf(vdfPath));

        foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var gameDir = Path.Combine(lib, "steamapps", "common", "RimWorld");
            var workshopDir = Path.Combine(lib, "steamapps", "workshop", "content", RimWorldAppId);
            if (IsValidGameDir(gameDir))
                return (gameDir, Directory.Exists(workshopDir) ? workshopDir : null, source);
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadSteamPathFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var value = key?.GetValue("SteamPath") as string;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解析 libraryfolders.vdf 中所有库的 path（最小化逐行解析，处理 \\ 与 \" 转义）。</summary>
    internal static IEnumerable<string> ParseLibraryFoldersVdf(string vdfPath)
    {
        foreach (var rawLine in File.ReadLines(vdfPath))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("\"path\"", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = ExtractVdfStringValue(line);
            if (!string.IsNullOrEmpty(value))
                yield return value;
        }
    }

    private static string? ExtractVdfStringValue(string line)
    {
        var firstQuote = line.IndexOf('"');
        if (firstQuote < 0) return null;
        var secondQuote = line.IndexOf('"', firstQuote + 1);
        if (secondQuote < 0) return null;
        var thirdQuote = line.IndexOf('"', secondQuote + 1);
        if (thirdQuote < 0) return null;
        var endQuote = line.IndexOf('"', thirdQuote + 1);
        if (endQuote < 0) return null;
        return UnescapeVdf(line.Substring(thirdQuote + 1, endQuote - thirdQuote - 1));
    }

    private static string UnescapeVdf(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                var next = raw[i + 1];
                if (next == '\\') { sb.Append('\\'); i++; continue; }
                if (next == '"') { sb.Append('"'); i++; continue; }
            }
            sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    /// <summary>游戏目录有效标记：存在 Version.txt，或存在 *_Data 目录。</summary>
    internal static bool IsValidGameDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;
        if (File.Exists(Path.Combine(dir, "Version.txt")))
            return true;
        return Directory.EnumerateDirectories(dir, "*_Data").Any();
    }

    internal static string? FindManagedDir(string gameDir)
    {
        foreach (var dataDir in Directory.EnumerateDirectories(gameDir, "*_Data"))
        {
            var managed = Path.Combine(dataDir, "Managed");
            if (Directory.Exists(managed) && File.Exists(Path.Combine(managed, "Assembly-CSharp.dll")))
                return managed;
        }
        return null;
    }

    private IEnumerable<string> DefaultCandidateGameDirs()
    {
        foreach (var candidate in _options.CandidatePaths)
            yield return candidate;

        if (!_options.UseDefaultCandidates)
            yield break;

        var roots = new List<string>
        {
            @"C:\Program Files (x86)\Steam",
            @"C:\Program Files\Steam",
        };
        foreach (var drive in new[] { "C", "D", "E", "F", "G" })
        {
            roots.Add($@"{drive}:\Steam");
            roots.Add($@"{drive}:\SteamLibrary");
            roots.Add($@"{drive}:\Games\Steam");
        }

        foreach (var root in roots)
            yield return Path.Combine(root, "steamapps", "common", "RimWorld");
    }

    private List<string> CheckedLocations()
    {
        var checkedList = new List<string>();
        if (_options.GameDir != null) checkedList.Add(_options.GameDir);

        string? steamRoot = _options.SteamRootOverride;
        if (steamRoot == null && _options.UseRegistry && OperatingSystem.IsWindows())
            steamRoot = ReadSteamPathFromRegistry();
        if (steamRoot != null)
        {
            checkedList.Add(Path.Combine(steamRoot, "steamapps", "common", "RimWorld"));
            var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                foreach (var lib in ParseLibraryFoldersVdf(vdfPath))
                    checkedList.Add(Path.Combine(lib, "steamapps", "common", "RimWorld"));
            }
        }

        foreach (var candidate in DefaultCandidateGameDirs())
            checkedList.Add(candidate);

        return checkedList.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
