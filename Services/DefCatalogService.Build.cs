using System.Collections.Concurrent;
using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// 构建管线分部：Discover（内容包/文件发现）→ ParseFiles（并行解析 XML → 记录）
/// → BuildDefDatabase（记录 → 继承注册 + 索引，幂等），含补丁相关性重算（全量/增量 delta）
/// 与继承辅助（加载顺序、父链计算、有效 label）。
/// </summary>
public sealed partial class DefCatalogService
{
    /// <summary>recompute 阶段并行上限：扩展性测试表明 8~16 线程已达收益平台，32 线程因争用不升反降。</summary>
    private const int RecomputeMaxParallelism = 16;

    // ------------------------------------------------------------------
    // 构建管线：Discover → ParseFiles → BuildDefDatabase
    // ------------------------------------------------------------------

    /// <summary>内容包发现 + 统一排序 + 加载目录 + 生效文件收集（仅 stat，不解析 XML）。</summary>
    internal BuildDiscoveryResult Discover(string? version, bool includeInactive)
    {
        // discover 子阶段计时：拆成 versionResolve/contentPacks/installedSet/tarCacheRead/collect/
        // tarWriteBack/merge/fingerprint，随 [perf] discover done 行输出（DiscoverDetail），
        // 便于定位冷启动耗时去向（首次 GetCatalog 扫描、目录枚举 stat、tar 枚举、合并/指纹等）。
        long msVersionResolve = 0, msContentPacks = 0, msInstalledSet = 0, msTarCacheRead = 0,
             msCollect = 0, msTarWriteBack = 0, msMerge = 0, msFingerprint = 0;
        var sw = Stopwatch.StartNew();

        var (key, target, versionString) = ResolveVersion(version);
        var catalog = _catalog.GetCatalog();
        sw.Stop(); msVersionResolve = sw.ElapsedMilliseconds;

        sw.Restart();
        var (packEntries, activeOrder, activeModsKnown) = BuildContentPacks(includeInactive);
        sw.Stop(); msContentPacks = sw.ElapsedMilliseconds;

        // MayRequire 判定集合：「已安装或激活」= activePackageIds ∪ 全部内容包 packageId ∪ 全部 mod packageId。
        sw.Restart();
        var installedOrActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (catalog.ActivePackageIds is { } activeIds) installedOrActive.UnionWith(activeIds);
        foreach (var entry in packEntries) installedOrActive.Add(entry.Pack.PackageId);
        foreach (var m in catalog.Mods) installedOrActive.Add(string.IsNullOrEmpty(m.PackageId) ? m.DirectoryName : m.PackageId);

        // ModsConfig.xml 无法读取（激活状态未知）时，loadFolders 的激活条件按「全部可加载」处理（与 ModCatalogService 一致）。
        var activePackageIds = catalog.ModsConfigPath != null ? catalog.ActivePackageIds : null;
        sw.Stop(); msInstalledSet = sw.ElapsedMilliseconds;

        // 2. 加载目录与文件收集（仅 stat；含 Defs/Patches/Languages 三类）。
        // 按内容包并行收集（目录枚举 + 文件 stat 是 IO 密集）；DirSeq 在合并阶段统一赋号，
        // 保证语言目录遍历顺序与旧实现（packEntries 顺序）一致。
        // tar 条目列表缓存：单连接读入内存字典（避免每 tar 一次连接）；枚举到的变更条目收集后单事务写回。
        sw.Restart();
        var tarEntryCache = _cacheStore?.ReadTarEntries()
                            ?? new ConcurrentDictionary<string, (long Length, long MtimeTicks, List<string> Names)>(StringComparer.OrdinalIgnoreCase);
        sw.Stop(); msTarCacheRead = sw.ElapsedMilliseconds;

        sw.Restart();
        var pendingTarWrites = new ConcurrentBag<(string TarPath, long Length, long MtimeTicks, List<string> Names)>();
        var packResults = new (List<PendingFile> Files, List<LanguageDir> LangDirs)[packEntries.Count];
        Parallel.For(0, packEntries.Count, i =>
        {
            var entry = packEntries[i];
            var resolution = ModContentResolver.ResolveLoadFolders(
                entry.Pack.RootPath, target, versionString, entry.Mod?.LoadFolders, activePackageIds);
            var localFiles = new List<PendingFile>();
            var seenFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var localLangs = new List<LanguageDir>();
            // 语言目录按绝对路径去重登记（而非按目录名）：同一 mod 的多加载目录（LoadFolders.xml 的
            // "1.6" 与 "1.6/Ideology" 等）可能各自带同名语言目录，而 CollectFolderFiles 会把它们全部收进
            // 指纹（key 不含加载目录）。每个目录都必须登记，否则解析时按文件路径反推语言目录会落空、
            // 该目录的翻译被静默丢弃。复刻游戏 LoadedLanguage.AllDirectories：翻译内容取自全部加载目录，
            // 仅元数据（LanguageInfo）按首个目录读取（BuildLanguageRecords 取 DirSeq 首个）。
            // 同名真实目录与 tar 的相对文件 key 相同：真实目录先收集 → tar 内容被 key 去重掉（目录优先）。
            var seenLangDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int folderIdx = 0; folderIdx < resolution.Folders.Count; folderIdx++)
            {
                var folder = resolution.Folders[folderIdx];
                CollectFolderFiles(entry.Pack, folder.Path, localFiles, seenFileKeys);

                foreach (var langFolder in ModContentResolver.CollectLanguageFolders(folder.Path))
                {
                    if (!seenLangDirPaths.Add(langFolder.Path)) continue;
                    if (langFolder.IsTar)
                        CollectTarLanguageFiles(entry.Pack, langFolder.Path, langFolder.Name, localFiles, seenFileKeys, tarEntryCache, pendingTarWrites);
                    localLangs.Add(new LanguageDir
                    {
                        Pack = entry.Pack,
                        LoadFolder = folder.Folder,
                        Path = langFolder.Path,
                        TarPath = langFolder.IsTar ? langFolder.Path : null,
                        FolderIdx = folderIdx,
                        DirSeq = 0 // 合并阶段统一赋号
                    });
                }
            }
            packResults[i] = (localFiles, localLangs);
        });
        sw.Stop(); msCollect = sw.ElapsedMilliseconds;

        // 单事务写回本次实际枚举过的 tar 条目列表（仅 tar 新增/变化时非空）。
        sw.Restart();
        if (_cacheStore != null && !pendingTarWrites.IsEmpty)
            _cacheStore.WriteTarEntries(pendingTarWrites.ToList());
        sw.Stop(); msTarWriteBack = sw.ElapsedMilliseconds;

        sw.Restart();
        var files = new List<PendingFile>();
        var languageDirs = new List<LanguageDir>();
        long langSeq = 0;
        foreach (var (pf, pl) in packResults)
        {
            files.AddRange(pf);
            foreach (var ld in pl)
                languageDirs.Add(ld with { DirSeq = langSeq++ });
        }
        sw.Stop(); msMerge = sw.ElapsedMilliseconds;

        sw.Restart();
        var fingerprint = new DefFingerprint
        {
            Version = key,
            ContentPackOrder = packEntries.Select(e => e.Pack.PackageId).ToList(),
            ActiveOrder = activeOrder ?? new List<string>(),
            Files = files.Select(f => new FileFingerprint
            {
                PackId = f.Pack.PackageId,
                Key = f.Key,
                Path = f.Path,
                Length = f.Length,
                MtimeUtcTicks = f.MtimeUtcTicks,
                Kind = f.Kind,
                IsPatch = f.Kind == FileKind.Patches
            }).ToList()
        };
        sw.Stop(); msFingerprint = sw.ElapsedMilliseconds;

        var detail = $"versionResolve={msVersionResolve}ms contentPacks={msContentPacks}ms installedSet={msInstalledSet}ms " +
                     $"tarCacheRead={msTarCacheRead}ms collect={msCollect}ms tarWriteBack={msTarWriteBack}ms " +
                     $"merge={msMerge}ms fingerprint={msFingerprint}ms";

        return new BuildDiscoveryResult
        {
            VersionKey = key,
            Packs = packEntries.Select(e => e.Pack).ToList(),
            Fingerprint = fingerprint,
            LanguageDirs = languageDirs,
            ActiveModsKnown = activeModsKnown,
            InstalledOrActive = installedOrActive,
            DiscoverDetail = detail
        };
    }

    /// <summary>并行解析指定生效文件 → 记录（MayRequire 仅记录；继承注册/索引由 BuildDefDatabase 完成）。同时解析语言文件（Keyed/DefInjected 贡献）与语言元数据。</summary>
    internal ParseResult ParseFiles(BuildDiscoveryResult discovery, IReadOnlyList<FileFingerprint> files)
    {
        var packById = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discovery.Packs) packById[p.PackageId] = p;

        // 语言身份先行：据此只加载「默认语言 + 激活语言（Prefs）」的语言文档（语言级惰性加载，
        // 其余语言查询时按需重解析）；条目级只保留 Keyed/DefInjected（LoadDocuments 内过滤）。
        var languages = BuildLanguageRecords(discovery);
        var eager = ComputeEagerFolderNames(languages, ReadPrefsLanguage());

        // 并行解析（受 CPU 数约束）；语言文件需要行号（LoadOptions.SetLineInfo），其余 LoadOptions.None。
        // tar 语言包条目按归档分组各打开一次逐条加载。
        var parsed = new ConcurrentDictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        LoadDocuments(FilterLanguageFilesToEager(files, eager, languages), parsed);

        var orderedFiles = files
            .OrderBy(f => packById.TryGetValue(f.PackId, out var p) ? p.LoadOrder : int.MaxValue)
            .ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var defs = new List<DefRecord>();
        var templates = new List<TemplateRecord>();
        var patches = new List<PatchRecord>();

        foreach (var f in orderedFiles)
        {
            if (f.Kind == FileKind.Languages) continue; // 语言文件在 ParseLocalization 单独处理
            if (!parsed.TryGetValue(f.Path, out var doc)) continue;
            var root = doc.Root;
            if (root == null) continue;
            if (!packById.TryGetValue(f.PackId, out var pack)) continue;

            if (f.IsPatch)
            {
                // 补丁解析：仅收集 xPath；defName/类型命中由 BuildDefDatabase 在统一 Defs 文档上游戏式求值。
                foreach (var op in root.Elements())
                {
                    if (op.Attribute("Class") == null) continue;
                    var patch = new PatchRecord
                    {
                        Operation = XpathAnalyzer.ExtractOperationClass(op),
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        XPaths = XpathAnalyzer.CollectXPaths(op),
                        RawXml = op.ToString()
                    };
                    patches.Add(patch);
                }
                continue;
            }

            // Defs 解析 + 模板解析（seq = 包内文件内节点序号，def/模板共用同一序号以还原文档顺序）。
            var seq = 0;
            foreach (var node in root.Elements())
            {
                // defName：1.5 及以前为属性形式（defName="X"）；1.6 起游戏数据改为直接子元素
                // （<defName>X</defName>）。两种形式都支持，保证真实 1.6 数据（defCount）与旧格式兼容。
                var defName = node.Attribute("defName")?.Value;
                if (string.IsNullOrWhiteSpace(defName))
                {
                    defName = node.Elements()
                        .FirstOrDefault(e => string.Equals(e.Name.LocalName, "defName", StringComparison.OrdinalIgnoreCase))
                        ?.Value?.Trim();
                }
                var name = node.Attribute("Name")?.Value;
                var hasDefName = !string.IsNullOrEmpty(defName);
                var hasName = !string.IsNullOrEmpty(name);
                if (!hasDefName && !hasName) continue;

                var nodeSeq = seq++;
                var ownLabel = node.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "label", StringComparison.OrdinalIgnoreCase))?.Value;
                var ownDescription = node.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "description", StringComparison.OrdinalIgnoreCase))?.Value;
                var parentName = node.Attribute("ParentName")?.Value;
                // 抽象标记属性名：游戏为 Abstract="True"（isAbstract 为历史别名，兼容读取）。
                var abstractAttr = node.Attributes().FirstOrDefault(
                    a => string.Equals(a.Name.LocalName, "Abstract", StringComparison.OrdinalIgnoreCase))
                    ?? node.Attributes().FirstOrDefault(
                        a => string.Equals(a.Name.LocalName, "isAbstract", StringComparison.OrdinalIgnoreCase));
                var isAbstract = string.Equals(abstractAttr?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                var mayRequire = node.Attribute("MayRequire")?.Value;
                var rawXml = node.ToString();

                if (hasDefName)
                {
                    var def = new DefRecord
                    {
                        DefName = defName!,
                        Name = hasName ? name : null,
                        Type = node.Name.LocalName,
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        OwnDescription = ownDescription,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        MayRequire = mayRequire,
                        RawXml = rawXml,
                        Seq = nodeSeq
                    };
                    def.Node = new XElement(node);
                    defs.Add(def);
                }

                if (hasName)
                {
                    var template = new TemplateRecord
                    {
                        Name = name!,
                        DefName = hasDefName ? defName : null,
                        Type = node.Name.LocalName,
                        Pack = pack,
                        File = f.Key,
                        FilePath = f.Path,
                        OwnLabel = ownLabel,
                        ParentName = parentName,
                        IsAbstract = isAbstract,
                        MayRequire = mayRequire,
                        RawXml = rawXml,
                        Seq = nodeSeq
                    };
                    template.Node = new XElement(node);
                    templates.Add(template);
                }
            }
        }

        var localization = ParseLocalization(discovery, files, parsed, packById, languages);
        return new ParseResult(defs, templates, patches, localization);
    }

    /// <summary>语言文件只需 Keyed/DefInjected（行号 + 翻译条目）；Strings/、LanguageInfo.xml 等
    /// 条目不索引，跳过 XDocument 加载（指纹仍含全部条目，变更检测不变）。</summary>
    private static bool IsIndexedLanguageFile(FileFingerprint f)
        => f.Kind != FileKind.Languages
           || f.Key.Contains("/Keyed/", StringComparison.OrdinalIgnoreCase)
           || f.Key.Contains("/DefInjected/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 并行加载文档：真实文件直接读盘（语言文件带行号），tar 语言包按归档分组各打开一次逐条读 XML。
    /// tar 解析单独计时（[perf] parse tar done），便于观察官方语言包（1.5+ 为 Languages/*.tar）的解析开销。
    /// </summary>
    private void LoadDocuments(IReadOnlyList<FileFingerprint> files, ConcurrentDictionary<string, XDocument> parsed)
    {
        var realFiles = files.Where(f => !TarLanguageContent.IsTarEntryPath(f.Path) && IsIndexedLanguageFile(f)).ToList();
        Parallel.ForEach(realFiles, f =>
        {
            try
            {
                parsed[f.Path] = XDocument.Load(f.Path, f.Kind == FileKind.Languages ? LoadOptions.SetLineInfo : LoadOptions.None);
            }
            catch (XmlException) { /* 损坏文件跳过 */ }
            catch (IOException) { /* 读取失败跳过 */ }
            catch (UnauthorizedAccessException) { /* 权限问题跳过 */ }
        });

        var tarFiles = files.Where(f => TarLanguageContent.IsTarEntryPath(f.Path) && IsIndexedLanguageFile(f)).ToList();
        if (tarFiles.Count == 0) return;

        var sw = Stopwatch.StartNew();
        // tar 语言条目按归档分组：每个 tar 打开一次，命中条目逐条加载（语言文件一律带行号）。
        var tarGroups = tarFiles
            .GroupBy(f => TarLanguageContent.TarPathOf(f.Path)!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Parallel.ForEach(tarGroups,
            g => TarLanguageContent.LoadXmlEntries(g.Key, g.Select(f => f.Path).ToList(), parsed, LoadOptions.SetLineInfo));
        sw.Stop();
        Perf($"parse tar done {sw.ElapsedMilliseconds}ms tars={tarGroups.Count} entries={tarFiles.Count}");
    }

    /// <summary>
    /// 纯记录 → 索引（幂等）：继承注册（按 pack loadOrder → file → seq 顺序；sourceKey = packageId + "|" + file；
    /// 同包 Name 重复保留先注册者；MayRequire 未满足不注册）、父链/深度/有效 label、
    /// DefsByDefName/EffectiveDefs/TemplatesByName/DefNamesByType/PatchesByDefName/PatchesByType/Stats。
    /// 加载顺序一律以 packs 参数为准（增量更新时内容包顺序可能已变化）。
    /// </summary>
    internal DefDatabase BuildDefDatabase(
        string version,
        List<ContentPack> packs,
        DefRecord[] defs,
        TemplateRecord[] templates,
        PatchRecord[] patches,
        DefFingerprint fingerprint,
        HashSet<string> installedOrActive,
        LocalizationBuildData localization,
        PatchRecomputeOptions? patchRecompute = null)
    {
        var packsByPackageId = new Dictionary<string, ContentPack>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs) packsByPackageId[pack.PackageId] = pack;

        // 0. 补丁相关性（游戏式）：在统一 Defs 文档（全部原始 def/模板节点）上 SelectNodes 求值每个 xPath。
        // defName 级：xpath 含 defName 谓词或命中子集；type 级：无 defName 谓词且命中该类型全部 Def（如 Defs/ThingDef）。
        XpathAnalyzer? analyzer = null;
        if (patchRecompute != null)
        {
            var recomputeSw = Stopwatch.StartNew();
            if (patchRecompute.RecomputeAll)
            {
                // 全量重算：并行求值全部补丁相关性（Match 按 xpath 记忆化，相同 xpath 只求值一次；
                // 文档构造后不可变，只读并发安全；各补丁仅写自己的关联集合，互不共享状态）。
                analyzer = new XpathAnalyzer(ToAnalyzerNodes(defs, templates));
                RecomputePatchMatches(patches, analyzer, recomputeSw);
            }
            else
            {
                // 文件级增量 delta：补丁关联已持久化（变更补丁文件的补丁除外，其关联为空），
                // 无需在完整文档上重跑全部补丁——只把「变更/新增 def 命中」增补进关联、剔除已删除
                // def，并对变更补丁文件的补丁在完整文档上重算（见 RecomputePatchMatchesDelta）。
                analyzer = RecomputePatchMatchesDelta(patches, defs, templates, patchRecompute, recomputeSw);
            }
            recomputeSw.Stop();
            Perf($"recompute done {recomputeSw.ElapsedMilliseconds}ms uniqueXpaths={analyzer?.MatchCount ?? 0} patches={patches.Length}");
            if (analyzer != null) Perf(analyzer.Stats.Describe());
        }

        // 1. 继承注册：def 与模板统一按 (pack loadOrder, file, seq) 排序；同节点（def+模板）共享 seq，def 在前。
        var events = new List<(ContentPack Pack, string File, int Seq, DefRecord? Def, TemplateRecord? Template)>();
        foreach (var def in defs)
            events.Add((LoadOrderedPack(def.Pack, packsByPackageId), def.File, def.Seq, def, null));
        foreach (var template in templates)
            events.Add((LoadOrderedPack(template.Pack, packsByPackageId), template.File, template.Seq, null, template));
        events.Sort(static (a, b) =>
        {
            var byLoad = a.Pack.LoadOrder.CompareTo(b.Pack.LoadOrder);
            if (byLoad != 0) return byLoad;
            var byFile = string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
            if (byFile != 0) return byFile;
            var bySeq = a.Seq.CompareTo(b.Seq);
            if (bySeq != 0) return bySeq;
            return a.Def != null ? 0 : 1; // 同节点 def 在前
        });

        var resolver = new XmlInheritanceResolver();
        var inheritLookup = new Dictionary<(string Name, string SourceKey), List<object>>(CaseInsensitivePairComparer.Instance);

        for (int i = 0; i < events.Count;)
        {
            var head = events[i];
            var sourceKey = head.Pack.PackageId + "|" + head.File;
            var nodeKey = sourceKey + "\u0000" + head.Seq;

            DefRecord? def = head.Def;
            TemplateRecord? template = head.Template;
            int j = i + 1;
            while (j < events.Count)
            {
                var next = events[j];
                if (!(next.Pack.PackageId + "|" + next.File + "\u0000" + next.Seq).Equals(nodeKey, StringComparison.Ordinal)) break;
                if (next.Def != null) def = next.Def;
                if (next.Template != null) template = next.Template;
                j++;
            }

            // 继承注册：MayRequire 未满足不注册；有 Name 或 ParentName 才注册（与全量解析一致）。
            var hasName = def?.Name != null || template != null;
            var parentName = def?.ParentName ?? template?.ParentName;
            var mayRequire = def?.MayRequire ?? template?.MayRequire;
            if (MayRequireMet(mayRequire, installedOrActive) && (hasName || !string.IsNullOrEmpty(parentName)))
            {
                var name = def?.Name ?? template?.Name ?? string.Empty;
                resolver.Register(name, parentName, head.Pack.LoadOrder, head.Pack.PackageId, sourceKey, node: null,
                    def?.RawXml ?? template!.RawXml);
                if (hasName)
                {
                    var lookupKey = (name, sourceKey);
                    if (!inheritLookup.TryGetValue(lookupKey, out var recs))
                    {
                        recs = new List<object>();
                        inheritLookup[lookupKey] = recs;
                    }
                    if (def != null) recs.Add(def);
                    if (template != null) recs.Add(template);
                }
            }
            i = j;
        }

        // 2. 父链/深度/有效 label（轻量，不解析 XML；父节点选择与 Resolver 合并一致）。
        var labelMemo = new Dictionary<(string Name, string SourceKey), string?>(CaseInsensitivePairComparer.Instance);
        var visiting = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        foreach (var def in defs)
        {
            def.ParentChain = ComputeParentChain(def, resolver, inheritLookup, packsByPackageId);
            def.InheritanceDepth = def.ParentChain.Count;
            def.Label = ComputeLabel(def, resolver, inheritLookup, labelMemo, visiting, packsByPackageId);
        }
        foreach (var template in templates)
        {
            template.Label = ComputeLabel(template, resolver, inheritLookup, labelMemo, visiting, packsByPackageId);
        }

        // 3. 索引构建。
        var defsByDefName = new Dictionary<string, List<DefRecord>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < defs.Length; i++)
        {
            var def = defs[i];
            if (!defsByDefName.TryGetValue(def.DefName, out var list))
            {
                list = new List<DefRecord>();
                defsByDefName[def.DefName] = list;
            }
            list.Add(def);
        }
        foreach (var (defName, list) in defsByDefName)
        {
            defsByDefName[defName] = list
                .Select((d, idx) => (d, idx))
                .OrderBy(x => LoadOrderOf(x.d.Pack, packsByPackageId))
                .ThenBy(x => x.d.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.idx)
                .Select(x => x.d)
                .ToList();
        }

        // 有效 Def：同一 (类型, defName) 内 loadOrder 最大者生效；跨类型同名各自独立（RimWorld 语义）。
        var effectiveDefs = new Dictionary<DefTypeNameKey, DefRecord>(DefTypeNameKeyComparer.Instance);
        foreach (var list in defsByDefName.Values)
            foreach (var def in list)
                effectiveDefs[new DefTypeNameKey(def.Type, def.DefName)] = def;

        var templatesByName = new Dictionary<string, List<TemplateRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in templates)
        {
            if (!templatesByName.TryGetValue(template.Name, out var list))
            {
                list = new List<TemplateRecord>();
                templatesByName[template.Name] = list;
            }
            list.Add(template);
        }
        foreach (var (name, list) in templatesByName)
            templatesByName[name] = list.OrderBy(t => LoadOrderOf(t.Pack, packsByPackageId)).ToList();

        var defNamesByType = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in effectiveDefs.Values)
        {
            if (!defNamesByType.TryGetValue(def.Type, out var list))
            {
                list = new List<string>();
                defNamesByType[def.Type] = list;
            }
            list.Add(def.DefName);
        }
        foreach (var list in defNamesByType.Values)
            list.Sort(StringComparer.OrdinalIgnoreCase);

        var patchesByDefName = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);
        var patchesByType = new Dictionary<string, List<PatchRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in patches)
        {
            foreach (var defName in patch.MatchedDefNames)
            {
                if (!patchesByDefName.TryGetValue(defName, out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByDefName[defName] = list;
                }
                list.Add(patch);
            }
            foreach (var t in patch.MatchedTypes)
            {
                if (!patchesByType.TryGetValue(t, out var list))
                {
                    list = new List<PatchRecord>();
                    patchesByType[t] = list;
                }
                list.Add(patch);
            }
        }

        // 4. 本地化索引（语言 / Keyed / DefInjected 合并；惰性加载：仅默认 + 激活语言入内存）。
        var localizationIndex = BuildLocalizationIndex(packsByPackageId, localization, ReadPrefsLanguage());

        var stats = new DefDatabaseStats
        {
            GamePackCount = packs.Count(p => p.Kind == DefSourceKind.Game),
            LocalPackCount = packs.Count(p => p.Kind == DefSourceKind.Local),
            WorkshopPackCount = packs.Count(p => p.Kind == DefSourceKind.Workshop),
            DefCount = effectiveDefs.Count,
            TemplateCount = templates.Length,
            PatchOperationCount = patches.Length,
            PatchFileCount = fingerprint.Files.Count(f => f.IsPatch),
            TypeCount = defNamesByType.Count,
            LanguageCount = localizationIndex.Languages.Count,
            KeyedCount = localizationIndex.KeyedByLang.Values.Sum(d => d.Count),
            DefInjectedCount = localizationIndex.DefInjectedByLang.Values.Sum(d => d.Count)
        };

        var db = new DefDatabase
        {
            Version = version,
            ContentPacks = packs,
            Defs = defs.ToList(),
            Templates = templates.ToList(),
            Patches = patches.ToList(),
            DefsByDefName = defsByDefName,
            EffectiveDefs = effectiveDefs,
            TemplatesByName = templatesByName,
            DefNamesByType = defNamesByType,
            PatchesByDefName = patchesByDefName,
            PatchesByType = patchesByType,
            Resolver = resolver,
            Fingerprint = fingerprint,
            Stats = stats,
            Localization = localizationIndex
        };
        if (analyzer != null) db.XpathAnalyzer = analyzer;
        return db;
    }

    /// <summary>并行重算全部补丁相关性（全量构建；ProgressStep 每 2000 个补丁输出一次进度，定位挂起阶段）。</summary>
    private void RecomputePatchMatches(PatchRecord[] patches, XpathAnalyzer analyzer, Stopwatch recomputeSw)
    {
        var patchCount = patches.Length;
        long completed = 0;
        const int ProgressStep = 2000;
        Perf($"recompute start patches={patchCount}");
        Parallel.ForEach(patches, new ParallelOptions { MaxDegreeOfParallelism = RecomputeMaxParallelism }, patch =>
        {
            ApplyPatchMatches(patch, analyzer);
            var done = Interlocked.Increment(ref completed);
            if (done == patchCount || done % ProgressStep == 0)
                Perf($"recompute progress {done}/{patchCount} elapsed={recomputeSw.ElapsedMilliseconds}ms cache={analyzer.MatchCount}");
        });
    }

    /// <summary>在统一文档上求值补丁全部 xpath → 重写关联（无效/零命中不产生关联，等价游戏补丁失败）。</summary>
    private static void ApplyPatchMatches(PatchRecord patch, XpathAnalyzer analyzer)
    {
        patch.MatchedDefNames.Clear();
        patch.MatchedTypes.Clear();
        foreach (var xpath in patch.XPaths)
        {
            var r = analyzer.Match(xpath);
            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
            var typeLevel = !r.HasDefNamePredicate && r.Types.Count > 0
                            && r.Types.All(t => analyzer.DefNamesByType.TryGetValue(t, out var all)
                                                && all.Count > 0 && all.IsSubsetOf(r.DefNames));
            if (!typeLevel) patch.MatchedDefNames.UnionWith(r.DefNames);
            patch.MatchedTypes.UnionWith(r.Types);
        }
    }

    /// <summary>
    /// 增量补丁关联（delta）：不做全量重跑。正确性依据——未变化 def 的匹配关系不变，故
    /// S_new = (S_old − 已删除 defName) ∪ {变更/新增 def 中命中者}。
    /// 变更补丁文件的补丁（ParseFiles 产出空关联）与含位置/兄弟轴 xpath 的病态补丁在完整文档上重算；
    /// 原 type 级补丁（关联 defName 为空、仅类型）保持 type 级语义，仅刷新类型集合。
    /// 已知近似：多 xpath 补丁中「原零命中、变更后部分命中的非 defName 谓词 xpath」会并入 type 级
    /// 而非 defName 级关联（RimWorld 补丁几乎不使用此类 xpath，且 type 级列表仍可命中该 def）。
    /// 返回完整文档分析器（构建过则返回，供 db.XpathAnalyzer 复用）；未构建返回 null。
    /// </summary>
    private XpathAnalyzer? RecomputePatchMatchesDelta(
        PatchRecord[] patches, DefRecord[] defs, TemplateRecord[] templates,
        PatchRecomputeOptions options, Stopwatch recomputeSw)
    {
        // 完整文档 defName 集合：剔除已删除文件 def 的关联用。
        var newDefNames = new HashSet<string>(defs.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var d in defs) newDefNames.Add(d.DefName);

        // 完整文档 类型 → 全部 defName（predicate-less xpath 的 type 级判定用）。
        var defsByType = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in defs)
        {
            if (!defsByType.TryGetValue(d.Type, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                defsByType[d.Type] = set;
            }
            set.Add(d.DefName);
        }

        // 评估预过滤集合：仅评估可能命中变更 def 的 xpath（defName 谓词引用变更 defName，
        // 或根元素类型 ∈ 变更 def/模板类型），避免 ~12k 个 xpath 全量在小文档上求值的固定开销。
        var changedDefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in options.ChangedDefs) changedDefNames.Add(d.DefName);
        var changedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in options.ChangedDefs) changedTypes.Add(d.Type);
        foreach (var t in options.ChangedTemplates) changedTypes.Add(t.Type);

        var fullRecomputeFiles = options.FullRecomputePatchFiles;
        // 病态 xpath 只在「目标类型有 def 变更」时才需完整文档重算（position()/兄弟轴受同类兄弟影响，
        // 其他类型 def 变更不影响其位置）；配合 XpathMayMatchChanged 避免无谓的完整文档分析器构建。
        var needFullAnalyzer = fullRecomputeFiles is { Count: > 0 }
                               || patches.Any(p => p.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)));
        var analyzer = needFullAnalyzer ? new XpathAnalyzer(ToAnalyzerNodes(defs, templates)) : null;

        // 变更 def/模板子集分析器（小文档，通常 1~5 节点）：判定变更 def 命中哪些 xpath。
        var changedNodes = new List<XpathDefNode>(options.ChangedDefs.Count + options.ChangedTemplates.Count);
        changedNodes.AddRange(ToAnalyzerNodes(options.ChangedDefs, options.ChangedTemplates));
        var smallAnalyzer = changedNodes.Count > 0 ? new XpathAnalyzer(changedNodes) : null;

        var patchCount = patches.Length;
        long completed = 0;
        const int ProgressStep = 2000;
        Perf($"recompute start patches={patchCount} mode=delta changedDefs={changedNodes.Count} " +
             $"fullRecomputeFiles={fullRecomputeFiles?.Count ?? 0} pathological={patches.Count(p => p.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)))}");
        var affectedIds = options.AffectedPatchIds ?? new ConcurrentDictionary<int, byte>();
        // 失去全部 defName 命中、type 级状态未知的补丁 → 阶段 2 在完整文档上复核（定向索引更新需精确关联）。
        var reverify = new List<PatchRecord>();
        var reverifyLock = new object();
        Parallel.ForEach(patches, new ParallelOptions { MaxDegreeOfParallelism = RecomputeMaxParallelism }, patch =>
        {
            if (fullRecomputeFiles?.Contains((patch.Pack.PackageId, patch.File)) == true)
            {
                // 变更补丁文件：ApplyFileChanges 已重插该文件补丁行（关联为空），须按新关联重写。
                ApplyPatchMatches(patch, analyzer!);
                affectedIds.TryAdd(patch.PatchId, 0);
            }
            else if (patch.XPaths.Any(x => PathologicalXpathNeedsRecompute(x, changedTypes)))
            {
                // 病态 xpath（目标类型有变更）：完整文档重算；结果与存储一致则无需重写。
                var oldDefs = new HashSet<string>(patch.MatchedDefNames, StringComparer.OrdinalIgnoreCase);
                var oldTypes = new HashSet<string>(patch.MatchedTypes, StringComparer.OrdinalIgnoreCase);
                ApplyPatchMatches(patch, analyzer!);
                if (!oldDefs.SetEquals(patch.MatchedDefNames) || !oldTypes.SetEquals(patch.MatchedTypes))
                    affectedIds.TryAdd(patch.PatchId, 0);
            }
            else
            {
                var changed = false;
                var hadDefNames = patch.MatchedDefNames.Count > 0;
                // 剔除已删除文件的 defName / 已无任何 def 的类型（与全量重算一致）。
                if (patch.MatchedDefNames.Count > 0)
                    changed |= patch.MatchedDefNames.RemoveWhere(dn => !newDefNames.Contains(dn)) > 0;
                if (patch.MatchedTypes.Count > 0)
                    changed |= patch.MatchedTypes.RemoveWhere(t => !defsByType.ContainsKey(t)) > 0;

                if (smallAnalyzer != null)
                {
                    if (patch.MatchedTypes.Count > 0 && patch.MatchedDefNames.Count == 0)
                    {
                        // 原 type 级补丁：保持 defName 关联为空；defName 谓词 xpath（此前零命中、现命中）
                        // 增补 defName；predicate-less xpath 仅刷新类型。
                        foreach (var xpath in patch.XPaths)
                        {
                            if (!XpathMayMatchChanged(xpath, changedDefNames, changedTypes)) continue;
                            var r = smallAnalyzer.Match(xpath);
                            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                            var beforeDefs = patch.MatchedDefNames.Count;
                            var beforeTypes = patch.MatchedTypes.Count;
                            if (r.HasDefNamePredicate)
                            {
                                patch.MatchedDefNames.UnionWith(r.DefNames);
                                patch.MatchedTypes.UnionWith(r.Types);
                            }
                            else
                            {
                                patch.MatchedTypes.UnionWith(r.Types);
                            }
                            changed |= patch.MatchedDefNames.Count != beforeDefs || patch.MatchedTypes.Count != beforeTypes;
                        }
                    }
                    else
                    {
                        // 常规补丁：变更 def 命中者增补进关联；predicate-less xpath 按完整文档 def 集做 type 级判定。
                        var fullMatched = new HashSet<string>(patch.MatchedDefNames, StringComparer.OrdinalIgnoreCase);
                        foreach (var xpath in patch.XPaths)
                        {
                            if (!XpathMayMatchChanged(xpath, changedDefNames, changedTypes)) continue;
                            var r = smallAnalyzer.Match(xpath);
                            if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                            var beforeDefs = patch.MatchedDefNames.Count;
                            var beforeTypes = patch.MatchedTypes.Count;
                            if (r.HasDefNamePredicate)
                            {
                                patch.MatchedDefNames.UnionWith(r.DefNames);
                                patch.MatchedTypes.UnionWith(r.Types);
                                fullMatched.UnionWith(r.DefNames);
                            }
                            else
                            {
                                var typeLevel = r.Types.Count > 0
                                                && r.Types.All(t => defsByType.TryGetValue(t, out var all)
                                                                    && all.Count > 0 && all.IsSubsetOf(fullMatched));
                                if (typeLevel)
                                {
                                    // 命中该类型全部 def → type 级：保持 defName 关联为空，仅记录类型。
                                    patch.MatchedTypes.UnionWith(r.Types);
                                }
                                else
                                {
                                    patch.MatchedDefNames.UnionWith(r.DefNames);
                                    patch.MatchedTypes.UnionWith(r.Types);
                                    fullMatched.UnionWith(r.DefNames);
                                }
                            }
                            changed |= patch.MatchedDefNames.Count != beforeDefs || patch.MatchedTypes.Count != beforeTypes;
                        }
                    }
                }

                // 非 type 级补丁失去全部 defName 命中：其 type 级状态未知（可能已零命中），
                // 须在完整文档上复核，避免查询将其实时误判为 type 级。
                if (hadDefNames && patch.MatchedDefNames.Count == 0)
                {
                    lock (reverifyLock) reverify.Add(patch);
                    changed = true;
                }
                if (changed) affectedIds.TryAdd(patch.PatchId, 0);
            }
            var done = Interlocked.Increment(ref completed);
            if (done == patchCount || done % ProgressStep == 0)
                Perf($"recompute progress {done}/{patchCount} elapsed={recomputeSw.ElapsedMilliseconds}ms cache={smallAnalyzer?.MatchCount ?? 0}");
        });

        // 阶段 2：复核失去全部 defName 命中的补丁（需完整文档分析器；仅此类补丁存在时才构建）。
        if (reverify.Count > 0)
        {
            analyzer ??= new XpathAnalyzer(ToAnalyzerNodes(defs, templates));
            foreach (var patch in reverify)
            {
                ApplyPatchMatches(patch, analyzer!);
                affectedIds.TryAdd(patch.PatchId, 0);
            }
        }
        return analyzer;
    }

    /// <summary>
    /// delta 评估预过滤：仅评估可能命中变更 def 的 xpath。
    /// defName 谓词 xpath 只能命中谓词值对应的 defName（子串判定保守偏多）；
    /// 无 defName 谓词的 xpath 根元素类型必须是变更 def/模板的类型（"Defs/&lt;类型&gt;[..]"，通配/无法解析保守评估）。
    /// 只可能多评估（安全），不会漏掉变更 def 的命中。
    /// </summary>
    private static bool XpathMayMatchChanged(string xpath, HashSet<string> changedDefNames, HashSet<string> changedTypes)
    {
        if (xpath.Contains("defName=", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var defName in changedDefNames)
                if (xpath.Contains(defName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        var type = ExtractRootType(xpath);
        return type == null || changedTypes.Contains(type);
    }

    /// <summary>提取 xpath 根元素类型候选："Defs/ThingDef[..]" / "Defs/ThingDef/.." → "ThingDef"；
    /// 通配/相对/无法解析返回 null（保守视为可匹配任何类型）。</summary>
    private static string? ExtractRootType(string xpath)
    {
        var trimmed = xpath.TrimStart('/');
        if (!trimmed.StartsWith("Defs/", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = trimmed["Defs/".Length..];
        var end = rest.IndexOfAny(new[] { '/', '[' });
        var type = end >= 0 ? rest[..end] : rest;
        return type.Length == 0 || type == "*" ? null : type;
    }

    /// <summary>
    /// 位置/兄弟轴敏感的 xpath：子集文档求值结果会与完整文档不一致（position()/last()/兄弟轴依赖
    /// 文档内全部同级节点），此类补丁必须回到完整文档上重算，保证 delta 合并精确。
    /// </summary>
    private static bool IsPathologicalXPath(string xpath)
        => xpath.Contains("position(", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("last()", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("preceding-sibling", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("following-sibling", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("preceding::", StringComparison.OrdinalIgnoreCase)
           || xpath.Contains("following::", StringComparison.OrdinalIgnoreCase);

    /// <summary>病态 xpath 是否需完整文档重算：仅当其目标类型有 def 变更（同类兄弟位置可能变化；
    /// 其他类型变更不影响）。通配/无法解析类型保守视为需重算。</summary>
    private static bool PathologicalXpathNeedsRecompute(string xpath, HashSet<string> changedTypes)
    {
        if (!IsPathologicalXPath(xpath)) return false;
        var type = ExtractRootType(xpath);
        return type == null || changedTypes.Contains(type);
    }

    /// <summary>BuildCore = Discover + ParseFiles + BuildDefDatabase（供 GetDatabase 懒加载复用）。</summary>
    internal (DefDatabase Db, bool ActiveModsKnown) BuildCore(string? version, bool includeInactive)
    {
        var discovery = Discover(version, includeInactive);
        return BuildFromDiscovery(discovery);
    }

    private (DefDatabase Db, bool ActiveModsKnown) BuildFromDiscovery(BuildDiscoveryResult discovery, BuildTimings? timings = null)
    {
        timings ??= new BuildTimings();
        var parsed = timings.Measure(ref timings.ParseMs, () => ParseFiles(discovery, discovery.Fingerprint.Files));
        Perf($"parse done {timings.ParseMs}ms defs={parsed.Defs.Count} templates={parsed.Templates.Count} patches={parsed.Patches.Count} languages={parsed.Localization.Languages.Count}");
        var db = timings.Measure(ref timings.IndexMs, () => BuildDefDatabase(discovery.VersionKey, discovery.Packs,
            parsed.Defs.ToArray(), parsed.Templates.ToArray(), parsed.Patches.ToArray(),
            discovery.Fingerprint, discovery.InstalledOrActive, parsed.Localization,
            PatchRecomputeOptions.Full));
        Perf($"index done {timings.IndexMs}ms defCount={db.Stats.DefCount}（全量，recompute）");
        foreach (var def in db.Defs) _defOwners[def] = db;
        return (db, discovery.ActiveModsKnown);
    }

    // ------------------------------------------------------------------
    // 继承辅助：加载顺序 / 父链 / 有效 label（BuildDefDatabase 使用；LoadOrderOf 亦被本地化合并使用）
    // ------------------------------------------------------------------

    private static ContentPack LoadOrderedPack(ContentPack pack, Dictionary<string, ContentPack> packsByPackageId)
        => packsByPackageId.TryGetValue(pack.PackageId, out var resolved) ? resolved : pack;

    private static int LoadOrderOf(ContentPack pack, Dictionary<string, ContentPack> packsByPackageId)
        => LoadOrderedPack(pack, packsByPackageId).LoadOrder;

    private static int GetLoadOrder(object record, Dictionary<string, ContentPack> packsByPackageId) => record switch
    {
        DefRecord d => LoadOrderOf(d.Pack, packsByPackageId),
        TemplateRecord t => LoadOrderOf(t.Pack, packsByPackageId),
        _ => 0
    };

    private static List<string> ComputeParentChain(
        object record, XmlInheritanceResolver resolver,
        Dictionary<(string Name, string SourceKey), List<object>> lookup,
        Dictionary<string, ContentPack> packsByPackageId)
    {
        var chain = new List<string>();
        if (GetParentName(record) is not { } parentName) return chain;

        var visited = new HashSet<(string Name, string SourceKey)>(CaseInsensitivePairComparer.Instance);
        object current = record;
        while (GetParentName(current) is { } currentParentName)
        {
            var best = resolver.GetBestParentFor(currentParentName, GetLoadOrder(current, packsByPackageId));
            if (best == null || string.IsNullOrEmpty(best.Name)) break;
            var parent = FindParentRecord(best.Name, best.SourceKey, lookup);
            if (parent == null) break;
            var traceKey = (best.Name, best.SourceKey);
            if (!visited.Add(traceKey)) break; // 环检测
            chain.Add(GetRecordId(parent));
            current = parent;
        }
        chain.Reverse(); // 最根祖先在前
        return chain;
    }

    private static string? ComputeLabel(
        object record, XmlInheritanceResolver resolver,
        Dictionary<(string Name, string SourceKey), List<object>> lookup,
        Dictionary<(string Name, string SourceKey), string?> memo,
        HashSet<(string Name, string SourceKey)> visiting,
        Dictionary<string, ContentPack> packsByPackageId)
    {
        if (GetOwnLabel(record) is { } own) return own;
        if (GetParentName(record) is not { } parentName) return null;

        var best = resolver.GetBestParentFor(parentName, GetLoadOrder(record, packsByPackageId));
        if (best == null || string.IsNullOrEmpty(best.Name)) return null;
        var parent = FindParentRecord(best.Name, best.SourceKey, lookup);
        if (parent == null) return null;

        var key = (best.Name, best.SourceKey);
        if (memo.TryGetValue(key, out var cached)) return cached;
        if (!visiting.Add(key)) return null; // 环：停止向上
        var label = ComputeLabel(parent, resolver, lookup, memo, visiting, packsByPackageId);
        visiting.Remove(key);
        memo[key] = label;
        return label;
    }

    private static object? FindParentRecord(
        string name, string sourceKey,
        Dictionary<(string Name, string SourceKey), List<object>> lookup)
    {
        if (lookup.TryGetValue((name, sourceKey), out var recs) && recs.Count > 0)
            return recs[0];
        return null;
    }

    private static string GetRecordId(object record) => record switch
    {
        DefRecord d => d.Name ?? d.DefName,
        TemplateRecord t => t.Name,
        _ => string.Empty
    };

    private static string? GetParentName(object record) => record switch
    {
        DefRecord d => d.ParentName,
        TemplateRecord t => t.ParentName,
        _ => null
    };

    private static string? GetOwnLabel(object record) => record switch
    {
        DefRecord d => d.OwnLabel,
        TemplateRecord t => t.OwnLabel,
        _ => null
    };
}
