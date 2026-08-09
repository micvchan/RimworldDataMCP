namespace RimworldDataServer.Services;

public enum ModSource
{
    Local,
    Workshop,
    /// <summary>游戏本体内容包（原版 Core 与官方 DLC）。</summary>
    Game
}

/// <summary>一条已扫描的 mod 记录。</summary>
public record ModRecord
{
    /// <summary>About.xml 中的 packageId；缺失时为 null。</summary>
    public string? PackageId { get; init; }

    /// <summary>About.xml 中的 mod 显示名。</summary>
    public string? Name { get; init; }

    /// <summary>mod 所在文件夹名。</summary>
    public required string DirectoryName { get; init; }

    public required ModSource Source { get; init; }

    /// <summary>mod 根目录的绝对路径。</summary>
    public required string ModPath { get; init; }

    /// <summary>About 目录中 PublishedFileId.txt 里的数字（创意工坊发布 id）；无该文件时为 null。</summary>
    public string? WorkshopId { get; init; }

    /// <summary>mod 根目录 LoadFolders.xml 解析出的加载目录配置（复刻游戏 ModLoadFolders）；无该文件时按自动版本目录解析。</summary>
    public LoadFoldersConfig? LoadFolders { get; init; }
}

/// <summary>游戏本体内容包（Data/ 下 Core 或 DLC）。</summary>
public record GameContentPack
{
    /// <summary>包标识：Core 为 "ludeon.rimworld"，DLC 取 About.xml 的 packageId（缺失时按目录名映射）。</summary>
    public required string PackageId { get; init; }

    /// <summary>About.xml 的 name；缺失时为 null。</summary>
    public string? Name { get; init; }

    /// <summary>目录名（Core、Biotech...）。</summary>
    public required string DirectoryName { get; init; }

    /// <summary>内容包根目录绝对路径（如 &lt;gameDir&gt;/Data/Core）。</summary>
    public required string RootPath { get; init; }
}

/// <summary>搜索结果条目（含匹配度）。</summary>
public record ModMatch(ModRecord Mod, int Score, bool IsActive);

/// <summary>本地优先处理后仍存在的重复键冲突组。</summary>
public record DuplicateGroup
{
    /// <summary>重复的键（packageId 或目录名）。</summary>
    public required string Key { get; init; }

    /// <summary>冲突的 mod 列表（含被本地优先规则覆盖前的全部条目）。</summary>
    public required List<ModRecord> Mods { get; init; }
}

/// <summary>一次扫描得到的完整 mod 目录。</summary>
public record ModCatalog
{
    /// <summary>本地优先去重后的有效 mod 列表。</summary>
    public required List<ModRecord> Mods { get; init; }

    public List<DuplicateGroup> Duplicates { get; init; } = new();

    /// <summary>已激活 mod 的 packageId 集合（读取 &lt;游戏目录&gt;/Config/ModsConfig.xml 的 activeMods）；无配置文件时为空集合。</summary>
    public IReadOnlySet<string> ActivePackageIds { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>ModsConfig.xml 的绝对路径；文件不存在时为 null。</summary>
    public string? ModsConfigPath { get; init; }

    public RimworldInstall? Install { get; init; }
}

/// <summary>Rimworld 游戏版本（解析自游戏目录的 Version.txt，如 "1.6.4871"）。</summary>
public record GameVersion
{
    /// <summary>完整版本字符串，如 "1.6.4871"（major.minor[.build]）。</summary>
    public required string VersionString { get; init; }

    /// <summary>不含 build 的版本字符串（即版本目录名），如 "1.6"。</summary>
    public required string VersionStringWithoutBuild { get; init; }

    public required int Major { get; init; }

    public required int Minor { get; init; }

    /// <summary>build 号；Version.txt 未提供时为 null。</summary>
    public int? Build { get; init; }

    /// <summary>Version.txt 的绝对路径。</summary>
    public required string SourceFile { get; init; }
}

/// <summary>Rimworld 安装信息。</summary>
public record RimworldInstall
{
    /// <summary>游戏根目录（含 RimWorldWin64_Data 或 Version.txt 等标记）。</summary>
    public required string GameDir { get; init; }

    /// <summary>Steam 创意工坊目录（steamapps/workshop/content/294100）；定位不到时为 null。</summary>
    public string? WorkshopDir { get; init; }

    /// <summary>游戏 Managed 目录（含 Assembly-CSharp.dll）；找不到时为 null。</summary>
    public string? ManagedDir { get; init; }

    /// <summary>供 DecompilerServer load_assembly(gameDir, assemblyFile) 使用的程序集文件名。</summary>
    public string AssemblyFile { get; init; } = "Assembly-CSharp.dll";

    /// <summary>目录来源：command-line-arg / steam-root-override / steam-registry / default-path。</summary>
    public required string DetectionSource { get; init; }

    /// <summary>当前游戏版本（解析自 &lt;游戏目录&gt;/Version.txt）；文件缺失或无法解析时为 null。</summary>
    public GameVersion? Version { get; init; }
}

/// <summary>mod 中按版本解析出的一个加载文件夹（即游戏实际会扫描的目录）。</summary>
public record ModVersionFolder
{
    /// <summary>文件夹标识：版本目录为 "1.6" 等，共享目录为 "Common"，根目录为 "root"。</summary>
    public required string Folder { get; init; }

    /// <summary>该文件夹的绝对路径。</summary>
    public required string Path { get; init; }

    /// <summary>该文件夹下发现的程序集（Assemblies 目录递归收集，绝对路径，排序去重）。</summary>
    public List<string> Assemblies { get; init; } = new();
}

/// <summary>按版本解析 mod 程序集的结果（复刻游戏 ModContentPack.InitLoadFolders 的目录选择逻辑）。</summary>
public record ModAssemblyResolution
{
    /// <summary>请求的版本："current"（或空）表示游戏当前版本，否则为传入的版本字符串。</summary>
    public string? RequestedVersion { get; init; }

    /// <summary>实际选中的版本目录名（如 "1.6"）；mod 无版本目录（仅 Common/根目录）时为 null。</summary>
    public string? ResolvedVersion { get; init; }

    /// <summary>解析所依据的游戏版本；Version.txt 无法解析时为 null。</summary>
    public GameVersion? GameVersion { get; init; }

    /// <summary>加载文件夹列表，按优先级从高到低：版本目录 &gt; Common &gt; 根目录。</summary>
    public List<ModVersionFolder> Groups { get; init; } = new();

    /// <summary>合并去重后的有效程序集列表（高优先级文件夹中的同名文件优先）。</summary>
    public List<string> EffectiveAssemblies { get; init; } = new();
}
