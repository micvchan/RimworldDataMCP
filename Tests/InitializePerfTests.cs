using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.XPath;
using RimworldDataServer.Services;
using Xunit.Abstractions;

namespace RimworldDataServer.Tests;

/// <summary>
/// initialize_def_database 性能测试（真实环境，需安装 RimWorld + 创意工坊）。默认不开启：
/// 必须设置环境变量 RIMWORLD_PERF_TESTS=1 才会真正执行（防止普通 dotnet test 变慢）；
/// 归入 Category=Perf，可用 --filter 单独运行。游戏目录缺失时打印跳过。
///
/// 运行（两步：先静默构建，再 --no-build 跑测试，避免 csc 命令行与拷贝日志刷屏；
/// 构建失败（$LASTEXITCODE≠0）时跳过测试，不执行 --no-build 的旧产物）：
///   $env:RIMWORLD_PERF_TESTS = "1"
///   dotnet build Tests/Tests.csproj -c Release --nologo -v q
///   if ($LASTEXITCODE -eq 0) { dotnet test Tests/Tests.csproj -c Release --no-build --nologo -v n --filter "Category=Perf" }
/// 游戏目录/创意工坊目录由 RimworldLocator 自动探测（Steam 注册表 → libraryfolders.vdf 各库 →
/// 默认候选路径），并验证自动探测是否生效（DetectionSource 应为自动探测来源，而非显式指定）。
///
/// 默认只跑 includeInactive=false 两组（全量 + 增量，速度更快）；includeInactive=true 两组
/// 需额外设置 RIMWORLD_PERF_TESTS_INCLUDE_INACTIVE=1 才会执行（覆盖此前挂起的场景）。
/// 各用例：
///   - 全量（forceRefresh 重建）：ExcludeInactive 10s 看门狗 / IncludeInactive 60s 看门狗；
///   - 增量：真实安装目录只读（不可写入 mock），故在临时「shadow」游戏目录中构造——
///     Data 用 junction 指向真实 &lt;游戏目录&gt;/Data（只读复用真实内容），创意工坊仍指向真实目录，
///     仅 Mods/ 为可写临时目录，内含临时 mock mod（About.xml 不含 packageId → 视为激活，
///     两类 includeInactive 均纳入构建）。forceRefresh 全量建缓存后新增一个 Defs XML 触发
///     文件级增量；用例结束先删除 junction（仅删链接，不触碰真实数据），再清理 shadow 目录。
///     看门狗：ExcludeInactive 15s / IncludeInactive 45s。
/// 通过 PerfSink 订阅服务端 [perf] 阶段日志，实时显示每个阶段进度
/// （discover/parse/index/recompute/cacheWrite/total），挂起时可直接看到卡在哪个阶段。
/// </summary>
[Trait("Category", "Perf")]
public class InitializePerfTests
{
    private const string EnableEnvVar = "RIMWORLD_PERF_TESTS";
    private const string IncludeInactiveEnvVar = "RIMWORLD_PERF_TESTS_INCLUDE_INACTIVE";

    private readonly ITestOutputHelper _output;
    private readonly object _logLock = new();

    public InitializePerfTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task IncludeInactive_FullBuild_CompletesWithin60Seconds()
    {
        if (SkipIncludeInactive(out var reason))
        {
            _output.WriteLine(reason);
            return;
        }
        await RunFullBuild(includeInactive: true, timeout: TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ExcludeInactive_FullBuild_CompletesWithin10Seconds()
    {
        await RunFullBuild(includeInactive: false, timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task IncludeInactive_IncrementalBuild_CompletesWithin45Seconds()
    {
        if (SkipIncludeInactive(out var reason))
        {
            _output.WriteLine(reason);
            return;
        }
        await RunIncrementalBuild(includeInactive: true, timeout: TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task ExcludeInactive_IncrementalBuild_CompletesWithin15Seconds()
    {
        await RunIncrementalBuild(includeInactive: false, timeout: TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// recompute 扩展性验证（仅 includeInactive=true 全量，patch 数/唯一 xpath 数最大）：
    /// 构建一次后，用同一 XpathAnalyzer 对互不相交的 xpath 子集按不同线程数（1/2/4/8/16/32）
    /// 求值，测并行扩展比（各组互不重复 → 不受 match cache 干扰；打乱均匀分摊复杂/简单 xpath）。
    /// 同时报告统一文档构造耗时与 12k xpath 的编译耗时，区分「并行扩展不足」与「单查询本身慢」。
    /// 默认不运行：与其它 includeInactive=true 用例一致，须设置 RIMWORLD_PERF_TESTS=1 且
    /// RIMWORLD_PERF_TESTS_INCLUDE_INACTIVE=1 才会执行（否则打印跳过）。
    /// 若无详细分析Recompute需求则不要运行！
    /// </summary>
    [Fact]
    public async Task RecomputeScaling_SingleVsParallel()
    {
        if (SkipIncludeInactive(out var reason))
        {
            _output.WriteLine(reason);
            return;
        }
        var real = LocateRealInstall();
        if (real == null) return;

        using var temp = new TempFolder();
        var locator = new RimworldLocator(new RimworldLocatorOptions());
        var service = CreateService(locator, temp);
        var state = await RunInitialize(service, includeInactive: true, forceRefresh: true,
            TimeSpan.FromSeconds(120), "扩展性测试铺垫构建");
        var db = service.GetDatabase(state.Version, includeInactive: true);

        // 复刻 BuildDefDatabase 的 ToAnalyzerNodes：全部 Def + Name-only 模板。
        var nodes = new List<XpathDefNode>(db.Defs.Count + db.Templates.Count);
        foreach (var def in db.Defs)
            nodes.Add(new XpathDefNode
            {
                DefName = def.DefName,
                Name = def.Name,
                Type = def.Type,
                RawXml = def.RawXml,
                LoadOrder = def.Pack.LoadOrder,
                File = def.File,
                Seq = def.Seq
            });
        foreach (var t in db.Templates)
        {
            if (t.DefName != null) continue;
            nodes.Add(new XpathDefNode
            {
                DefName = null,
                Name = t.Name,
                Type = t.Type,
                RawXml = t.RawXml,
                LoadOrder = t.Pack.LoadOrder,
                File = t.File,
                Seq = t.Seq
            });
        }

        var buildSw = Stopwatch.StartNew();
        var analyzer = new XpathAnalyzer(nodes);
        buildSw.Stop();
        _output.WriteLine($"[scale] 统一文档构造: {buildSw.ElapsedMilliseconds}ms nodes={nodes.Count}");

        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in db.Patches)
            foreach (var x in p.XPaths) unique.Add(x);
        var all = unique.ToArray();
        _output.WriteLine($"[scale] 唯一 xpath 数={all.Length} patches={db.Patches.Count}");

        // XPathExpression.Compile 耗时（单查询成本中「编译」分量的上限估计）。
        // 无效 xpath（如 mod 里 "{DEF}/..." 占位符）与生产 Match 一致跳过。
        var compileSw = Stopwatch.StartNew();
        foreach (var x in all)
        {
            try { XPathExpression.Compile(x); }
            catch (XPathException) { }
        }
        compileSw.Stop();
        _output.WriteLine($"[scale] 编译 {all.Length} 个 xpath: {compileSw.ElapsedMilliseconds}ms（{compileSw.Elapsed.TotalMilliseconds / all.Length:F3}ms/xpath）");

        // xpath 形态分布：精确复刻 XpathAnalyzer 快速路径的覆盖判定
        // （defName 谓词[可带额外条件，无 or/not/病态轴] + @Name 谓词，谓词后空或 /子路径），
        // 统计真正走引擎的 xpath 数量。
        var defNamePred = new Regex("@?defName\\s*=\\s*[\"'][^\"']+[\"']",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var fastPredPath = new Regex(@"^/?Defs/[^/\[\]]+\[[^\]]+\]",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var fastNamePath = new Regex(@"^/?Defs/[^/\[\]]+\[\s*@Name\s*=\s*[""'][^""']+[""']\s*\]",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        static bool RestEligible(string x, int len)
        {
            var rest = x[len..];
            return rest.Length == 0 || (rest[0] == '/' && rest.Length > 1 && rest[1] != '/');
        }
        var fastEligible = new List<string>();
        var engineOnly = new List<string>();
        foreach (var x in all)
        {
            bool eligible = false;
            var m = fastPredPath.Match(x);
            if (m.Success && RestEligible(x, m.Length))
            {
                var pred = x[(x.IndexOf('[') + 1)..m.Length];
                var dm = defNamePred.Match(pred);
                eligible = dm.Success
                           && pred.IndexOf(" or ", StringComparison.OrdinalIgnoreCase) < 0
                           && pred.IndexOf(" not ", StringComparison.OrdinalIgnoreCase) < 0
                           && defNamePred.Matches(pred).Count == 1
                           && !pred.Contains("position(", StringComparison.OrdinalIgnoreCase)
                           && !pred.Contains("last()", StringComparison.OrdinalIgnoreCase)
                           && !pred.Contains("preceding", StringComparison.OrdinalIgnoreCase)
                           && !pred.Contains("following", StringComparison.OrdinalIgnoreCase)
                           && !pred.Contains("//", StringComparison.Ordinal);
            }
            if (!eligible)
            {
                var nm = fastNamePath.Match(x);
                eligible = nm.Success && RestEligible(x, nm.Length);
            }
            if (eligible) fastEligible.Add(x); else engineOnly.Add(x);
        }
        _output.WriteLine($"[scale] 快速路径可覆盖={fastEligible.Count} 需引擎={engineOnly.Count}（共 {all.Length}）");
        if (engineOnly.Count > 0)
            _output.WriteLine($"[scale] 引擎 xpath 样例: {string.Join(" | ", engineOnly.Take(8))}");

        // 分类串行耗时（互不相交子集，同一 analyzer 无缓存干扰）：定位剩余 recompute 时间去向。
        var fastSample = fastEligible.Take(2000).ToArray();
        var swFast = Stopwatch.StartNew();
        foreach (var x in fastSample) analyzer.Match(x);
        swFast.Stop();
        _output.WriteLine($"[scale] 快速路径串行: {fastSample.Length} xpath = {swFast.ElapsedMilliseconds}ms " +
                          $"（{swFast.Elapsed.TotalMilliseconds / fastSample.Length:F4}ms/xpath）");

        // 全量 recompute 串行模拟（复刻 RecomputePatchMatches 的 ApplyPatchMatches 逻辑，全新 analyzer
        // 避免缓存）→ 与「引擎 xpath 分量 + 快速路径分量」对比，定位 UnionWith/type 判定等附加开销。
        var simAnalyzer = new XpathAnalyzer(nodes);
        var swSim = Stopwatch.StartNew();
        foreach (var patch in db.Patches)
        {
            patch.MatchedDefNames.Clear();
            patch.MatchedTypes.Clear();
            foreach (var xp in patch.XPaths)
            {
                var r = simAnalyzer.Match(xp);
                if (!r.IsValid || r.MatchedNodeCount == 0) continue;
                var typeLevel = !r.HasDefNamePredicate && r.Types.Count > 0
                                && r.Types.All(t => simAnalyzer.DefNamesByType.TryGetValue(t, out var all)
                                                    && all.Count > 0 && all.IsSubsetOf(r.DefNames));
                if (!typeLevel) patch.MatchedDefNames.UnionWith(r.DefNames);
                patch.MatchedTypes.UnionWith(r.Types);
            }
        }
        swSim.Stop();
        _output.WriteLine($"[scale] 全量 recompute 串行模拟: {swSim.ElapsedMilliseconds}ms " +
                          $"（约 {swSim.Elapsed.TotalMilliseconds / all.Length:F3}ms/唯一xpath，含 UnionWith/type 判定）");

        // 打乱 → 每线程档位取互不相交的 500 条子集（同一 analyzer 上各组无 cache 命中）。
        var shuffled = all.OrderBy(_ => Random.Shared.Next()).ToArray();
        const int groupSize = 500;
        var threadLevels = new[] { 1, 2, 4, 8, 16, 32 };
        long serialMs = 0;
        for (int i = 0; i < threadLevels.Length; i++)
        {
            var slice = shuffled.Skip(i * groupSize).Take(groupSize).ToArray();
            if (slice.Length == 0) break;
            var threads = threadLevels[i];
            var sw = Stopwatch.StartNew();
            if (threads == 1)
            {
                foreach (var x in slice) analyzer.Match(x);
            }
            else
            {
                Parallel.ForEach(slice, new ParallelOptions { MaxDegreeOfParallelism = threads }, x => analyzer.Match(x));
            }
            sw.Stop();
            if (threads == 1) serialMs = sw.ElapsedMilliseconds;
            var ratio = threads == 1 ? 1.0 : (double)serialMs / Math.Max(1, sw.ElapsedMilliseconds);
            _output.WriteLine($"[scale] threads={threads,2}: {slice.Length} xpath 用时 {sw.ElapsedMilliseconds}ms " +
                              $"（{sw.Elapsed.TotalMilliseconds / slice.Length:F2}ms/xpath，对串行加速比 {ratio:F2}x）");
        }

        _output.WriteLine($"[scale] 参考：本次全量 index 阶段（recompute + 纯索引）={state.Timings.IndexMs}ms，实际 recompute 见上方 [perf] recompute done 行");
    }

    private record TestEnv(TempFolder Temp, DefCatalogService Service, string GameDir);

    /// <summary>
    /// includeInactive=true 用例默认跳过（速度慢）：仅当设置
    /// RIMWORLD_PERF_TESTS_INCLUDE_INACTIVE=1 时才执行。
    /// </summary>
    private bool SkipIncludeInactive(out string reason)
    {
        if (Environment.GetEnvironmentVariable(IncludeInactiveEnvVar) != "1")
        {
            reason = $"[skip] 未设置 {IncludeInactiveEnvVar}=1（includeInactive=true 用例默认不开启，只跑 includeInactive=false 以提速）。";
            return true;
        }
        reason = "";
        return false;
    }

    /// <summary>自动探测真实 RimWorld 安装；未启用性能测试/未定位到游戏/无创意工坊时打印跳过并返回 null。</summary>
    private (string GameDir, string WorkshopDir, string VersionText)? LocateRealInstall()
    {
        if (Environment.GetEnvironmentVariable(EnableEnvVar) != "1")
        {
            // 默认不开启：未设置 RIMWORLD_PERF_TESTS=1 时打印跳过，不执行耗时构建。
            _output.WriteLine($"[skip] 未设置 {EnableEnvVar}=1（性能测试默认不开启）。");
            return null;
        }

        // 不显式指定游戏/创意工坊目录：由 RimworldLocator 自动探测（Steam 注册表 →
        // libraryfolders.vdf 各库 → 默认候选路径），并验证自动探测确实生效
        // （DetectionSource 应为自动探测来源，而非显式指定产生的 command-line-arg）。
        var options = new RimworldLocatorOptions();
        var locator = new RimworldLocator(options);
        RimworldInstall install;
        try
        {
            install = locator.Locate();
        }
        catch (ToolErrorException ex)
        {
            _output.WriteLine($"[skip] 自动探测未定位到 RimWorld 游戏目录: {ex.Message}");
            return null;
        }
        var gameDir = install.GameDir;
        var workshopDir = install.WorkshopDir;
        Assert.NotEqual("command-line-arg", install.DetectionSource);
        _output.WriteLine($"[ok] 自动探测生效: detectionSource={install.DetectionSource}");

        _output.WriteLine($"游戏目录: {gameDir}");
        _output.WriteLine($"创意工坊: {workshopDir ?? "（未找到，跳过）"}");
        if (workshopDir == null)
        {
            _output.WriteLine("[skip] 未定位到创意工坊目录，跳过真实环境性能测试。");
            return null;
        }

        var versionPath = Path.Combine(gameDir, "Version.txt");
        string? versionText = File.Exists(versionPath) ? File.ReadAllText(versionPath) : null;
        if (string.IsNullOrWhiteSpace(versionText))
        {
            _output.WriteLine($"[skip] 游戏目录缺少可读的 Version.txt，无法解析版本，跳过增量用例。");
            return null;
        }

        return (gameDir, workshopDir, versionText);
    }

    private DefCatalogService CreateService(RimworldLocator locator, TempFolder temp)
    {
        var mods = new ModCatalogService(locator);
        var store = new DefCacheStore(temp.CreateDir("cache"));
        var service = new DefCatalogService(locator, mods, store);

        // 订阅阶段级进度：每次构建的 discover/parse/index/recompute/cacheWrite/total 实时打印。
        service.PerfSink = line =>
        {
            lock (_logLock)
            {
                _output.WriteLine(line);
            }
        };
        return service;
    }

    private TestEnv? SetupEnvironment()
    {
        var real = LocateRealInstall();
        if (real == null) return null;

        var temp = new TempFolder();
        var locator = new RimworldLocator(new RimworldLocatorOptions());
        var service = CreateService(locator, temp);
        return new TestEnv(temp, service, real.Value.GameDir);
    }

    private async Task<DefDatabaseState> RunInitialize(
        DefCatalogService service, bool includeInactive, bool forceRefresh, TimeSpan timeout, string phase)
    {
        try
        {
            return await Task.Run(() => service.Initialize(version: null, includeInactive: includeInactive, forceRefresh: forceRefresh))
                        .WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            Assert.Fail(
                $"includeInactive={includeInactive} {phase} 超过 {timeout.TotalSeconds:F0}s。" +
                "上方 PerfSink 阶段日志可定位挂起阶段（discover/parse/index/recompute/cacheWrite）。");
            throw; // Assert.Fail 已抛出测试失败异常，此处仅满足编译器。
        }
    }

    private void PrintPerf(string label, DefDatabaseState state, long elapsedMs)
    {
        var t = state.Timings;
        _output.WriteLine($"[perf] {label}: updateMode={state.UpdateMode} defCount={state.DefCount} " +
                          $"packs=game{state.GamePackCount}+local{state.LocalPackCount}+workshop{state.WorkshopPackCount}");
        _output.WriteLine($"[perf] {label}: total={elapsedMs}ms " +
                          $"discover={t.DiscoverMs}ms parse={t.ParseMs}ms index={t.IndexMs}ms " +
                          $"cacheRead={t.CacheReadMs}ms cacheWrite={t.CacheWriteMs}ms diff={t.DiffMs}ms");
    }

    private async Task RunFullBuild(bool includeInactive, TimeSpan timeout)
    {
        var env = SetupEnvironment();
        if (env == null) return;
        using var temp = env.Temp;

        var sw = Stopwatch.StartNew();
        var state = await RunInitialize(env.Service, includeInactive, forceRefresh: true, timeout, "forceRefresh 全量构建");
        sw.Stop();
        PrintPerf(includeInactive ? "includeInactive=true 全量" : "includeInactive=false 全量", state, sw.ElapsedMilliseconds);

        Assert.Equal("full", state.UpdateMode);
        Assert.True(sw.ElapsedMilliseconds < timeout.TotalMilliseconds,
            $"includeInactive={includeInactive} 全量构建应在 {timeout.TotalSeconds:F0}s 内出结果，实际 {sw.ElapsedMilliseconds}ms。");
        Assert.True(state.DefCount > 0, "全量构建后 defCount 应大于 0。");
    }

    private async Task RunIncrementalBuild(bool includeInactive, TimeSpan timeout)
    {
        var real = LocateRealInstall();
        if (real == null) return;

        using var temp = new TempFolder();
        var shadowGame = temp.CreateDir("shadow");
        File.WriteAllText(Path.Combine(shadowGame, "Version.txt"), real.Value.VersionText);

        // 真实安装目录只读（Steam 库无写权限），无法在其中放 mock mod：
        // 用 junction 让 shadow 的 Data 指向真实 <游戏目录>/Data（只读复用真实内容），
        // 创意工坊仍指向真实目录（只读扫描），Mods/ 则为可写临时目录。
        var dataLink = Path.Combine(shadowGame, "Data");
        Junction.Create(dataLink, Path.Combine(real.Value.GameDir, "Data"));

        // 临时 mock mod：About.xml 不含 packageId → 按 ModCatalogService 规则视为激活 mod，
        // 两类 includeInactive 均纳入构建。
        var mockDirName = $"__PerfTestMock_{Guid.NewGuid():N}";
        var mockRoot = Path.Combine(shadowGame, "Mods", mockDirName);
        Directory.CreateDirectory(Path.Combine(mockRoot, "About"));
        Directory.CreateDirectory(Path.Combine(mockRoot, "Defs"));
        File.WriteAllText(Path.Combine(mockRoot, "About", "About.xml"),
            "<About><name>PerfTestMock</name></About>");
        File.WriteAllText(Path.Combine(mockRoot, "Defs", "Initial.xml"), MockDefXml("PerfTestMockThing1"));

        var locator = new RimworldLocator(new RimworldLocatorOptions
        {
            GameDir = shadowGame,
            WorkshopDir = real.Value.WorkshopDir
        });
        var service = CreateService(locator, temp);
        _output.WriteLine($"[ok] 增量用例使用 shadow 游戏目录: {shadowGame}（Data → junction 到真实游戏目录）");
        try
        {
            // 第一次：forceRefresh 全量构建并写入缓存（包含 mock mod）。
            var sw = Stopwatch.StartNew();
            var full = await RunInitialize(service, includeInactive, forceRefresh: true, timeout, "forceRefresh 全量构建（增量用例铺垫）");
            sw.Stop();
            PrintPerf(includeInactive ? "includeInactive=true 全量（铺垫）" : "includeInactive=false 全量（铺垫）", full, sw.ElapsedMilliseconds);
            Assert.Equal("full", full.UpdateMode);

            // 新增一个 Defs XML → 指纹 Files 增加 → 第二次构建走文件级增量。
            File.WriteAllText(Path.Combine(mockRoot, "Defs", "Extra.xml"), MockDefXml("PerfTestMockThing2"));

            sw.Restart();
            var inc = await RunInitialize(service, includeInactive, forceRefresh: false, timeout, "文件级增量构建");
            sw.Stop();
            PrintPerf(includeInactive ? "includeInactive=true 增量" : "includeInactive=false 增量", inc, sw.ElapsedMilliseconds);

            Assert.Equal("incremental", inc.UpdateMode);
            Assert.True(sw.ElapsedMilliseconds < timeout.TotalMilliseconds,
                $"includeInactive={includeInactive} 增量构建应在 {timeout.TotalSeconds:F0}s 内出结果，实际 {sw.ElapsedMilliseconds}ms。");
            Assert.True(inc.DefCount > full.DefCount,
                $"新增 mock def 后 defCount 应增加：full={full.DefCount} inc={inc.DefCount}。");
        }
        finally
        {
            // 先删 junction（仅删除链接本身，不触碰真实 Data）；TempFolder 随后清理其余 shadow 内容。
            try
            {
                Junction.Delete(dataLink);
            }
            catch (IOException) { /* 清理失败不阻断用例 */ }
            catch (UnauthorizedAccessException) { /* 同上 */ }
        }
    }

    private static string MockDefXml(string defName) =>
        $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <Defs>
          <ThingDef>
            <defName>{{defName}}</defName>
            <category>Item</category>
            <label>{{defName}}</label>
            <description>性能测试临时 mock def，用例结束后即删除。</description>
          </ThingDef>
        </Defs>
        """;

    /// <summary>
    /// Windows 目录链接创建/删除（shadow 游戏目录 Data → 真实 Data）。
    /// 创建优先用 .NET Directory.CreateSymbolicLink（需开发者模式或管理员）；
    /// 失败时回退 cmd mklink /J 创建 junction 挂载点（无需任何特权，可靠）。
    /// 删除用 RemoveDirectory：只移除链接本身，绝不递归/触碰目标目录。
    /// </summary>
    private static class Junction
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectory(string path);

        public static void Create(string junctionPath, string targetPath)
        {
            var fullTarget = Path.GetFullPath(targetPath);
            try
            {
                Directory.CreateSymbolicLink(junctionPath, fullTarget);
                return;
            }
            catch (IOException) { /* 无特权创建符号链接 → 回退 mklink /J */ }
            catch (UnauthorizedAccessException) { /* 同上 */ }

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{fullTarget}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var process = Process.Start(psi) ?? throw new IOException("无法启动 mklink。");
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new IOException($"mklink /J 失败（exit={process.ExitCode}）: {error}");
        }

        /// <summary>删除链接本身（RemoveDirectory 只移除挂载点/链接，不递归目标）。</summary>
        public static void Delete(string junctionPath)
        {
            if (!Directory.Exists(junctionPath)) return;
            try
            {
                RemoveDirectory(junctionPath);
            }
            catch (Exception)
            {
                // 尽力清理：失败也不阻断用例（TempFolder 递归删除不跟随目录链接）。
            }
        }
    }
}
