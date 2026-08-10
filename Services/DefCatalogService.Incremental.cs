namespace RimworldDataServer.Services;

/// <summary>
/// 增量更新分部：指纹 diff、文件级增量变更（FileChange）构造与补丁关联增量参数。
/// </summary>
public sealed partial class DefCatalogService
{
    // ------------------------------------------------------------------
    // 增量 diff
    // ------------------------------------------------------------------

    private static FileDiff DiffFingerprints(StoredFingerprint stored, DefFingerprint current)
    {
        var storedFiles = new Dictionary<(string PackId, string File), FileFingerprint>(PackFileComparer.Instance);
        foreach (var f in stored.Files) storedFiles[(f.PackId, f.Key)] = f;
        var currentFiles = new Dictionary<(string PackId, string File), FileFingerprint>(PackFileComparer.Instance);
        foreach (var f in current.Files) currentFiles[(f.PackId, f.Key)] = f;

        var changed = new List<FileFingerprint>();
        var added = new List<FileFingerprint>();
        foreach (var f in current.Files)
        {
            // 按 (packId, 相对路径) 对比；length/mtime 任一不同 = changed；当前有旧无 = added。
            if (!storedFiles.TryGetValue((f.PackId, f.Key), out var old)) added.Add(f);
            else if (old.Length != f.Length || old.MtimeUtcTicks != f.MtimeUtcTicks) changed.Add(f);
        }
        var removed = new List<FileFingerprint>();
        foreach (var f in stored.Files)
        {
            if (!currentFiles.ContainsKey((f.PackId, f.Key))) removed.Add(f);
        }
        return new FileDiff(changed, added, removed);
    }

    private (List<FileChange> Changes, List<LanguageRecord> Languages) BuildFileChanges(BuildDiscoveryResult discovery, FileDiff diff, BuildTimings? timings = null)
    {
        var filesToParse = new List<FileFingerprint>();
        filesToParse.AddRange(diff.Changed);
        filesToParse.AddRange(diff.Added);

        var changes = new List<FileChange>();
        var languages = new List<LanguageRecord>();
        if (filesToParse.Count > 0)
        {
            timings ??= new BuildTimings();
            var parsed = timings.Measure(ref timings.ParseMs, () => ParseFiles(discovery, filesToParse));
            languages = parsed.Localization.Languages;

            var defsByFile = new Dictionary<(string PackId, string File), List<DefRecord>>(PackFileComparer.Instance);
            foreach (var d in parsed.Defs)
            {
                if (!defsByFile.TryGetValue((d.Pack.PackageId, d.File), out var list))
                {
                    list = new List<DefRecord>();
                    defsByFile[(d.Pack.PackageId, d.File)] = list;
                }
                list.Add(d);
            }
            var templatesByFile = new Dictionary<(string PackId, string File), List<TemplateRecord>>(PackFileComparer.Instance);
            foreach (var t in parsed.Templates)
            {
                if (!templatesByFile.TryGetValue((t.Pack.PackageId, t.File), out var list))
                {
                    list = new List<TemplateRecord>();
                    templatesByFile[(t.Pack.PackageId, t.File)] = list;
                }
                list.Add(t);
            }
            var patchesByFile = new Dictionary<(string PackId, string File), List<PatchRecord>>(PackFileComparer.Instance);
            foreach (var p in parsed.Patches)
            {
                if (!patchesByFile.TryGetValue((p.Pack.PackageId, p.File), out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByFile[(p.Pack.PackageId, p.File)] = list;
                }
                list.Add(p);
            }
            var keyedByFile = new Dictionary<(string PackId, string File), List<KeyedContribution>>(PackFileComparer.Instance);
            foreach (var c in parsed.Localization.KeyedContributions ?? new List<KeyedContribution>())
            {
                if (!keyedByFile.TryGetValue((c.Pack.PackageId, c.File), out var list))
                {
                    list = new List<KeyedContribution>();
                    keyedByFile[(c.Pack.PackageId, c.File)] = list;
                }
                list.Add(c);
            }
            var defInjectedByFile = new Dictionary<(string PackId, string File), List<DefInjectedContribution>>(PackFileComparer.Instance);
            foreach (var c in parsed.Localization.DefInjectedContributions ?? new List<DefInjectedContribution>())
            {
                if (!defInjectedByFile.TryGetValue((c.Pack.PackageId, c.File), out var list))
                {
                    list = new List<DefInjectedContribution>();
                    defInjectedByFile[(c.Pack.PackageId, c.File)] = list;
                }
                list.Add(c);
            }

            var addedKeys = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
            foreach (var f in diff.Added) addedKeys.Add((f.PackId, f.Key));

            foreach (var f in filesToParse)
            {
                var fileKey = (f.PackId, f.Key);
                changes.Add(new FileChange
                {
                    PackId = f.PackId,
                    File = f.Key,
                    Kind = addedKeys.Contains(fileKey) ? ChangeKind.Added : ChangeKind.Changed,
                    Fingerprint = f,
                    FileKind = f.Kind,
                    Defs = defsByFile.GetValueOrDefault(fileKey) ?? new List<DefRecord>(),
                    Templates = templatesByFile.GetValueOrDefault(fileKey) ?? new List<TemplateRecord>(),
                    Patches = patchesByFile.GetValueOrDefault(fileKey) ?? new List<PatchRecord>(),
                    Keyed = keyedByFile.GetValueOrDefault(fileKey),
                    DefInjected = defInjectedByFile.GetValueOrDefault(fileKey)
                });
            }
        }

        foreach (var f in diff.Removed)
        {
            changes.Add(new FileChange
            {
                PackId = f.PackId,
                File = f.Key,
                Kind = ChangeKind.Removed,
                FileKind = f.Kind
            });
        }
        return (changes, languages);
    }

    /// <summary>由文件级增量 changes 构造补丁关联增量合并参数（P0-1）：收集变更/新增 def、模板与变更补丁文件。</summary>
    private static PatchRecomputeOptions BuildIncrementalPatchRecompute(IReadOnlyList<FileChange> changes)
    {
        var changedDefs = new List<DefRecord>();
        var changedTemplates = new List<TemplateRecord>();
        var fullRecomputePatchFiles = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
        foreach (var change in changes)
        {
            if (change.Kind == ChangeKind.Removed) continue;
            if (change.Defs is { Count: > 0 }) changedDefs.AddRange(change.Defs);
            if (change.Templates is { Count: > 0 }) changedTemplates.AddRange(change.Templates);
            if (change.Patches is { Count: > 0 }) fullRecomputePatchFiles.Add((change.PackId, change.File));
        }
        return new PatchRecomputeOptions
        {
            ChangedDefs = changedDefs,
            ChangedTemplates = changedTemplates,
            FullRecomputePatchFiles = fullRecomputePatchFiles
        };
    }

    /// <summary>
    /// ①（P0-3）以内存中上一构建的 DefDatabase 为基，按 FileChange 删旧加新生成更新后的
    /// def/模板/补丁数组（跳过 ReadAllRows 全量行读取）。仅适用于无语言文件变更的场景。
    /// 数组无需整体重排：BuildDefDatabase 内部按 (loadOrder, file, seq) 排序，
    /// 同 (loadOrder, file) 组的有效 def 判定只依赖组内 seq 序（旧记录保持原序，新记录为解析序）。
    /// </summary>
    private static (DefRecord[] Defs, TemplateRecord[] Templates, PatchRecord[] Patches) ApplyIncrementalChanges(
        DefDatabase prevDb, IReadOnlyList<FileChange> changes)
    {
        var affectedFiles = new HashSet<(string PackId, string File)>(PackFileComparer.Instance);
        var newDefs = new List<DefRecord>();
        var newTemplates = new List<TemplateRecord>();
        var newPatches = new List<PatchRecord>();
        foreach (var change in changes)
        {
            affectedFiles.Add((change.PackId, change.File));
            if (change.Kind == ChangeKind.Removed) continue;
            if (change.Defs is { Count: > 0 }) newDefs.AddRange(change.Defs);
            if (change.Templates is { Count: > 0 }) newTemplates.AddRange(change.Templates);
            if (change.Patches is { Count: > 0 }) newPatches.AddRange(change.Patches);
        }

        // 上一构建的加载顺序可能已过期（包顺序变化），BuildDefDatabase 内部按本次 packs 的
        // loadOrder 统一排序（LoadOrderedPack 按 packageId 解析），此处无需处理顺序。
        var defs = new List<DefRecord>(Math.Max(0, prevDb.Defs.Count - affectedFiles.Count) + newDefs.Count);
        foreach (var d in prevDb.Defs)
            if (!affectedFiles.Contains((d.Pack.PackageId, d.File))) defs.Add(d);
        defs.AddRange(newDefs);

        var templates = new List<TemplateRecord>(Math.Max(0, prevDb.Templates.Count - affectedFiles.Count) + newTemplates.Count);
        foreach (var t in prevDb.Templates)
            if (!affectedFiles.Contains((t.Pack.PackageId, t.File))) templates.Add(t);
        templates.AddRange(newTemplates);

        // 补丁顺序无关正确性（查询按关联集合工作），保持旧序 + 新补丁追加即可；PatchId 已由 ApplyFileChanges 同步。
        var patches = new List<PatchRecord>(Math.Max(0, prevDb.Patches.Count - affectedFiles.Count) + newPatches.Count);
        foreach (var p in prevDb.Patches)
            if (!affectedFiles.Contains((p.Pack.PackageId, p.File))) patches.Add(p);
        patches.AddRange(newPatches);

        return (defs.ToArray(), templates.ToArray(), patches.ToArray());
    }

    /// <summary>①（P0-3）无语言变更时复用内存 LocalizationIndex 的生效条目（零读取，~O(生效条目) 重构）。</summary>
    private static LocalizationBuildData ReuseLocalizationBuildData(DefDatabase prevDb)
    {
        var keyed = new List<KeyedEntry>();
        foreach (var map in prevDb.Localization.KeyedByLang.Values) keyed.AddRange(map.Values);
        var defInjected = new List<DefInjectedEntry>();
        foreach (var map in prevDb.Localization.DefInjectedByLang.Values) defInjected.AddRange(map.Values);
        return new LocalizationBuildData
        {
            Languages = prevDb.Localization.Languages,
            EffectiveKeyed = keyed,
            EffectiveDefInjected = defInjected
        };
    }

    private static bool SequenceEqualsIgnoreCase(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static List<string> AllFileKeys(BuildDiscoveryResult discovery)
        => discovery.Fingerprint.Files.Select(f => f.Key).ToList();
}
