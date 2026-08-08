namespace RimworldDataServer.Services;

public enum ModSource
{
    Local,
    Workshop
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
}
