using System.Diagnostics;
using RimworldDataServer.Services;
using Xunit.Abstractions;

namespace RimworldDataServer.Tests;

/// <summary>
/// initialize_def_database 性能测试（真实环境，需安装 RimWorld + 创意工坊）。默认不开启：
/// 必须设置环境变量 RIMWORLD_PERF_TESTS=1 才会真正执行（防止普通 dotnet test 变慢）；
/// 归入 Category=Perf，可用 --filter 单独运行。游戏目录缺失时打印跳过。
///
/// 运行：
///   $env:RIMWORLD_PERF_TESTS = "1"
///   dotnet test Tests/Tests.csproj --filter "Category=Perf" -c Release --nologo -v n
/// 游戏目录/创意工坊目录由 RimworldLocator 自动探测（Steam 注册表 → libraryfolders.vdf 各库 →
/// 默认候选路径），并验证自动探测是否生效（DetectionSource 应为自动探测来源，而非显式指定）。
///
/// 覆盖 includeInactive=true forceRefresh 全量构建（此前挂起的场景），用 90 秒看门狗
/// 保证「出结果」；通过 PerfSink 订阅服务端 [perf] 阶段日志，实时显示每个阶段进度
/// （discover/parse/index/recompute/cacheWrite/total），挂起时可直接看到卡在哪个阶段。
/// </summary>
[Trait("Category", "Perf")]
public class InitializePerfTests
{
    private const string EnableEnvVar = "RIMWORLD_PERF_TESTS";

    private readonly ITestOutputHelper _output;
    private readonly object _logLock = new();

    public InitializePerfTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task IncludeInactive_FullBuild_CompletesWithin90Seconds()
    {
        if (Environment.GetEnvironmentVariable(EnableEnvVar) != "1")
        {
            // 默认不开启：未设置 RIMWORLD_PERF_TESTS=1 时打印跳过，不执行耗时构建。
            _output.WriteLine($"[skip] 未设置 {EnableEnvVar}=1（性能测试默认不开启）。");
            return;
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
            return;
        }
        var gameDir = install.GameDir;
        var workshopDir = install.WorkshopDir;
        Assert.NotEqual("command-line-arg", install.DetectionSource);
        _output.WriteLine($"[ok] 自动探测生效: detectionSource={install.DetectionSource}");

        using var temp = new TempFolder();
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

        _output.WriteLine($"游戏目录: {gameDir}");
        _output.WriteLine($"创意工坊: {workshopDir ?? "（未找到，跳过）"}");
        if (workshopDir == null)
        {
            _output.WriteLine("[skip] 未定位到创意工坊目录，跳过真实环境性能测试。");
            return;
        }

        var timeout = TimeSpan.FromSeconds(90);
        var sw = Stopwatch.StartNew();
        DefDatabaseState? state = null;
        try
        {
            state = await Task.Run(() => service.Initialize(version: null, includeInactive: true, forceRefresh: true))
                        .WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            sw.Stop();
            Assert.Fail(
                $"includeInactive=true forceRefresh 全量构建超过 {timeout.TotalSeconds:F0}s（已耗时 {sw.ElapsedMilliseconds}ms）。" +
                "上方 PerfSink 阶段日志可定位挂起阶段（discover/parse/index/recompute/cacheWrite）。");
        }
        sw.Stop();

        var t = state.Timings;
        _output.WriteLine($"[perf] updateMode={state.UpdateMode} defCount={state.DefCount} " +
                          $"packs=game{state.GamePackCount}+local{state.LocalPackCount}+workshop{state.WorkshopPackCount}");
        _output.WriteLine($"[perf] total={sw.ElapsedMilliseconds}ms " +
                          $"discover={t.DiscoverMs}ms parse={t.ParseMs}ms index={t.IndexMs}ms " +
                          $"cacheRead={t.CacheReadMs}ms cacheWrite={t.CacheWriteMs}ms diff={t.DiffMs}ms");

        Assert.Equal("full", state.UpdateMode);
        Assert.True(sw.ElapsedMilliseconds < timeout.TotalMilliseconds,
            $"includeInactive 全量构建应在 {timeout.TotalSeconds:F0}s 内出结果，实际 {sw.ElapsedMilliseconds}ms。");
        Assert.True(state.DefCount > 0, "全量构建后 defCount 应大于 0。");
    }
}
