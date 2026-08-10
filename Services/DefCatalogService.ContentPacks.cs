using System.Collections.Concurrent;

namespace RimworldDataServer.Services;

/// <summary>
/// 内容包排序与文件收集分部：统一加载顺序（ModsConfig 决定）、加载目录枚举、Defs/Patches/Languages 文件收集。
/// </summary>
public sealed partial class DefCatalogService
{
    /// <summary>官方游戏包目录名的展示/兜底顺序。</summary>
    private static readonly string[] OfficialGameOrder = { "Core", "Royalty", "Ideology", "Biotech", "Anomaly", "Odyssey" };

    // ------------------------------------------------------------------
    // 内容包排序
    // ------------------------------------------------------------------

    private (List<PackEntry> Packs, List<string>? ActiveOrder, bool ActiveModsKnown) BuildContentPacks(bool includeInactive)
    {
        var catalog = _catalog.GetCatalog();
        var activeOrder = _catalog.GetActiveModOrder();
        var activeModsKnown = activeOrder != null;
        var activeSet = activeOrder != null ? new HashSet<string>(activeOrder, StringComparer.OrdinalIgnoreCase) : null;

        var gamePacks = _catalog.GetGameContentPacks()
            .Select(p => new ContentPack
            {
                Kind = DefSourceKind.Game,
                PackageId = p.PackageId,
                Name = p.Name,
                DirectoryName = p.DirectoryName,
                RootPath = p.RootPath,
                LoadOrder = 0, // 占位，排序后重分配
                IsActive = true
            })
            .ToList();

        // 无 packageId 的 mod：PackageId=DirectoryName 兜底，且视为激活（ModsConfig 无法引用无包名 mod，游戏视为加载）。
        var modPacks = new List<PackEntry>();
        foreach (var m in catalog.Mods)
        {
            var packageId = string.IsNullOrEmpty(m.PackageId) ? m.DirectoryName : m.PackageId;
            var isActive = string.IsNullOrEmpty(m.PackageId) || activeSet == null || activeSet.Contains(packageId);
            modPacks.Add(new PackEntry(
                new ContentPack
                {
                    Kind = m.Source == ModSource.Local ? DefSourceKind.Local : DefSourceKind.Workshop,
                    PackageId = packageId,
                    Name = m.Name,
                    DirectoryName = m.DirectoryName,
                    RootPath = m.ModPath,
                    LoadOrder = 0,
                    IsActive = isActive
                },
                m));
        }

        var assigned = new List<PackEntry>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (activeOrder != null)
        {
            // 按 PackageId（忽略大小写）匹配；游戏包优先于 mod（一个 packageId 只配一个包）。
            var lookup = new Dictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in gamePacks) lookup.TryAdd(g.PackageId, new PackEntry(g, null));
            foreach (var e in modPacks) lookup.TryAdd(e.Pack.PackageId, e);

            foreach (var id in activeOrder)
            {
                if (!lookup.TryGetValue(id, out var entry)) continue; // 列表中的 id 无对应内容包（未安装）
                if (!usedIds.Add(entry.Pack.PackageId)) continue;
                assigned.Add(entry);
            }

            // 未列入的游戏包追加队尾（官方顺序）——游戏包始终纳入。
            foreach (var g in gamePacks
                         .OrderBy(GameOrderKey)
                         .ThenBy(p => p.DirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                if (usedIds.Add(g.PackageId))
                    assigned.Add(new PackEntry(g, null));
            }

            // 未列入的 mod：激活（无 packageId 或已在 activeOrder 之外视为激活）或 includeInactive=true 时纳入，按目录名排序。
            foreach (var e in modPacks.OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                if (usedIds.Contains(e.Pack.PackageId)) continue;
                if (e.Pack.IsActive || includeInactive)
                {
                    usedIds.Add(e.Pack.PackageId);
                    assigned.Add(e);
                }
            }
        }
        else
        {
            // ModsConfig 缺失兜底：游戏包（官方顺序）→ 本地 mod（目录名）→ 创意工坊 mod（目录名）。
            foreach (var g in gamePacks
                         .OrderBy(GameOrderKey)
                         .ThenBy(p => p.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(new PackEntry(g, null));
            foreach (var e in modPacks
                         .Where(x => x.Pack.Kind == DefSourceKind.Local)
                         .OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(e);
            foreach (var e in modPacks
                         .Where(x => x.Pack.Kind == DefSourceKind.Workshop)
                         .OrderBy(x => x.Pack.DirectoryName, StringComparer.OrdinalIgnoreCase))
                assigned.Add(e);
        }

        var result = new List<PackEntry>(assigned.Count);
        for (int i = 0; i < assigned.Count; i++)
        {
            var pack = assigned[i].Pack with { LoadOrder = i };
            result.Add(new PackEntry(pack, assigned[i].Mod));
        }
        return (result, activeOrder, activeModsKnown);
    }

    private static int GameOrderKey(ContentPack pack)
    {
        for (int i = 0; i < OfficialGameOrder.Length; i++)
        {
            if (string.Equals(OfficialGameOrder[i], pack.DirectoryName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return int.MaxValue;
    }

    // ------------------------------------------------------------------
    // 文件收集 / 版本解析 / 辅助
    // ------------------------------------------------------------------

    private static void CollectFolderFiles(
        ContentPack pack, string folderPath,
        List<PendingFile> files, HashSet<string> seenKeys)
    {
        if (!Directory.Exists(folderPath)) return;
        // 只递归加载目录顶层的三个内容子目录（Defs/Patches/Languages，精确大小写匹配，与旧实现
        // 按 rel 首段分类一致），不遍历整个加载目录：
        //   - 不下钻 Textures/Sounds 等非内容目录（旧实现全树 EnumerateFiles("*.xml") 仍会进入）；
        //   - 含版本目录（1.6/）的 mod 不再由 root 遍历重复下钻 1.6/Common 子树——同一物理
        //     Defs/Patches/Languages 树只被枚举一次，key 去重语义不变（root 级散文件本就因
        //     无内容目录前缀被旧实现跳过）。
        foreach (var contentDir in Directory.EnumerateDirectories(folderPath))
        {
            var kind = Path.GetFileName(contentDir) switch
            {
                "Defs" => FileKind.Defs,
                "Patches" => FileKind.Patches,
                "Languages" => FileKind.Languages,
                _ => (FileKind?)null
            };
            if (kind == null) continue;

            foreach (var absPath in Directory.EnumerateFiles(contentDir, "*.xml", SearchOption.AllDirectories))
            {
                // 跳过以 "._" 或 "." 开头的文件（如 ".DS_Store"），与游戏 XmlAssetsInModFolder 一致。
                var fileName = Path.GetFileName(absPath);
                if (fileName.StartsWith("._", StringComparison.Ordinal) || fileName.StartsWith(".", StringComparison.Ordinal))
                    continue;

                // 同名相对路径（相对加载目录根）高优先级目录优先：保留第一个出现的；统一用 "/" 分隔（规范约定）。
                var key = Path.GetRelativePath(folderPath, absPath).Replace('\\', '/');
                if (!seenKeys.Add(pack.PackageId + "|" + key)) continue;

                var fi = new FileInfo(absPath);
                files.Add(new PendingFile
                {
                    Pack = pack,
                    Path = absPath,
                    Key = key,
                    Kind = kind.Value,
                    Length = fi.Length,
                    MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks
                });
            }
        }
    }

    /// <summary>
    /// 收集 tar 语言包内全部 xml 条目为虚拟 PendingFile（Path=&lt;tar绝对路径&gt;!/&lt;条目&gt;，Key=Languages/&lt;语言名&gt;/&lt;条目&gt;）。
    /// 指纹取 tar 文件自身 (Length, MtimeUtcTicks)（每 tar 一次 stat）；tar 变化 → 全部条目判为 changed → 语言全量重解析。
    /// 损坏/不可读 tar 枚举为空，不产出任何条目。
    /// </summary>
    private static void CollectTarLanguageFiles(
        ContentPack pack, string tarPath, string langName,
        List<PendingFile> files, HashSet<string> seenKeys,
        ConcurrentDictionary<string, (long Length, long MtimeTicks, List<string> Names)>? tarEntryCache,
        ConcurrentBag<(string TarPath, long Length, long MtimeTicks, List<string> Names)>? pendingTarWrites)
    {
        // tar 条目列表按 (length, mtime) 缓存：stat 未变 → 跳过全包顺序枚举（tar 格式无随机访问）。
        var fi = new FileInfo(tarPath);
        var length = fi.Length;
        var mtimeTicks = fi.LastWriteTimeUtc.Ticks;
        List<(string Name, long Length)> entries;
        if (tarEntryCache != null && tarEntryCache.TryGetValue(tarPath, out var cached)
            && cached.Length == length && cached.MtimeTicks == mtimeTicks)
        {
            entries = cached.Names.Select(n => (n, 0L)).ToList();
        }
        else
        {
            entries = TarLanguageContent.EnumerateXmlEntries(tarPath);
            if (entries.Count > 0)
            {
                // 枚举后重新 stat（与旧实现一致：指纹反映枚举后的 tar），并按新 stat 缓存条目列表。
                fi.Refresh();
                length = fi.Length;
                mtimeTicks = fi.LastWriteTimeUtc.Ticks;
                var names = entries.Select(e => e.Name).ToList();
                tarEntryCache?[tarPath] = (length, mtimeTicks, names);
                pendingTarWrites?.Add((tarPath, length, mtimeTicks, names));
            }
        }
        if (entries.Count == 0) return;

        foreach (var (entryName, _) in entries)
        {
            var key = $"Languages/{langName}/{entryName}";
            if (!seenKeys.Add(pack.PackageId + "|" + key)) continue;
            files.Add(new PendingFile
            {
                Pack = pack,
                Path = tarPath + TarLanguageContent.EntrySeparator + entryName,
                Key = key,
                Kind = FileKind.Languages,
                Length = length,
                MtimeUtcTicks = mtimeTicks
            });
        }
    }

    private static bool MayRequireMet(string? mayRequire, HashSet<string> installedOrActive)
    {
        if (string.IsNullOrWhiteSpace(mayRequire)) return true;
        foreach (var id in mayRequire.Split(','))
        {
            var trimmed = id.Trim();
            if (trimmed.Length == 0) continue;
            if (!installedOrActive.Contains(trimmed)) return false;
        }
        return true;
    }
}
