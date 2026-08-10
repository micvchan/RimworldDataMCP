using System.Collections.Concurrent;

namespace RimworldDataServer.Services;

/// <summary>
/// 内部嵌套类型分部：构建/解析/增量相关的记录、比较器与语言构建中间态。
/// </summary>
public sealed partial class DefCatalogService
{
    // ------------------------------------------------------------------
    // 内部类型
    // ------------------------------------------------------------------

    /// <summary>Discover 的结果：内容包 + 指纹 + MayRequire 判定集合。</summary>
    internal sealed record BuildDiscoveryResult
    {
        /// <summary>"major.minor"。</summary>
        public required string VersionKey { get; init; }

        public required List<ContentPack> Packs { get; init; }

        public required DefFingerprint Fingerprint { get; init; }

        /// <summary>语言目录（遍历顺序 = DirSeq 升序）。</summary>
        public List<LanguageDir> LanguageDirs { get; init; } = new();

        public required bool ActiveModsKnown { get; init; }

        /// <summary>「已安装或激活」packageId 集合（MayRequire 判定用）。</summary>
        public required HashSet<string> InstalledOrActive { get; init; }

        /// <summary>discover 子阶段耗时明细（versionResolve/contentPacks/installedSet/tarCacheRead/collect/tarWriteBack/merge/fingerprint）。</summary>
        public string DiscoverDetail { get; init; } = "";
    }

    /// <summary>ParseFiles 的返回：Def/模板/补丁记录 + 本地化构建数据。</summary>
    internal sealed record ParseResult(
        List<DefRecord> Defs, List<TemplateRecord> Templates, List<PatchRecord> Patches,
        LocalizationBuildData Localization);

    /// <summary>语言构建期可变中间态（最终转成 LanguageRecord）。</summary>
    private sealed class LanguageBuilder
    {
        public required string FolderName { get; init; }
        public string? LegacyFolderName { get; init; }
        public string? FriendlyNameEnglish { get; set; }
        public readonly List<LanguageDir> Dirs = new();
    }

    private sealed record FileDiff(List<FileFingerprint> Changed, List<FileFingerprint> Added, List<FileFingerprint> Removed);

    /// <summary>
    /// 补丁相关性重算选项。null = 不重算（cache-hit / 索引级更新，关联来自缓存）；
    /// Full = 全量重算（forceRefresh 全量构建，全部补丁在完整文档上重跑）；
    /// 文件级增量 = 增量合并：仅变更补丁文件的补丁在完整文档上重算，其余补丁用「变更 def 子集」
    /// 小文档做 delta 合并，避免 8k+ 补丁 × 完整文档 XPath 求值（全量构建最大单项开销，P0-1 优化）。
    /// </summary>
    internal sealed record PatchRecomputeOptions
    {
        public static PatchRecomputeOptions Full { get; } = new() { RecomputeAll = true };

        /// <summary>true：全部补丁在完整文档上重算（全量构建）。</summary>
        public bool RecomputeAll { get; init; }

        /// <summary>需在完整文档上重算的补丁来源文件（变更补丁文件；ParseFiles 产出空关联）。
        /// 键 (packageId, 相对路径) 忽略大小写。</summary>
        public HashSet<(string PackId, string File)>? FullRecomputePatchFiles { get; init; }

        /// <summary>本次变更新增/修改的 Def（增量匹配小文档）。</summary>
        public IReadOnlyList<DefRecord> ChangedDefs { get; init; } = Array.Empty<DefRecord>();

        /// <summary>本次变更新增/修改的模板（含 Name-only，供 @Name 匹配）。</summary>
        public IReadOnlyList<TemplateRecord> ChangedTemplates { get; init; } = Array.Empty<TemplateRecord>();

        /// <summary>delta 重算后填写：关联发生变化的补丁 patch_id（定向重写 patch_defs/patch_types 用，P0-4）。</summary>
        public ConcurrentDictionary<int, byte> AffectedPatchIds { get; init; } = new();
    }

    private sealed record PackEntry(ContentPack Pack, ModRecord? Mod);

    private sealed record PendingFile
    {
        public required ContentPack Pack { get; init; }
        public required string Path { get; init; }
        public required string Key { get; init; }
        public required FileKind Kind { get; init; }
        public required long Length { get; init; }
        public required long MtimeUtcTicks { get; init; }
    }

    private sealed class PackFileComparer : IEqualityComparer<(string PackId, string File)>
    {
        public static readonly PackFileComparer Instance = new();

        public bool Equals((string PackId, string File) x, (string PackId, string File) y)
            => string.Equals(x.PackId, y.PackId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string PackId, string File) obj)
            => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PackId) * 397
               ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.File);
    }

    private sealed class CaseInsensitivePairComparer : IEqualityComparer<(string Name, string SourceKey)>
    {
        public static readonly CaseInsensitivePairComparer Instance = new();

        public bool Equals((string Name, string SourceKey) x, (string Name, string SourceKey) y)
            => string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.SourceKey, y.SourceKey, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string SourceKey) obj)
            => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name) * 397
               ^ StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SourceKey);
    }
}
