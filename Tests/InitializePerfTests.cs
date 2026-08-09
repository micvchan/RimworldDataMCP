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
/// 目录可用环境变量覆盖：RIMWORLD_GAME_DIR / RIMWORLD_WORKSHOP_DIR。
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

    // 与 scripts/smoke_test.py 候选一致的探测顺序。
    private static readonly string[] GameDirCandidates =
    {
        @"D:\SteamLibrary\steamapps\common\RimWorld",
        @"C:\Program Files (x86)\Steam\steamapps\common\RimWorld",
        @"C:\Program Files\Steam\steamapps\common\RimWorld",
        @"D:\Steam\steamapps\common\RimWorld",
        @"E:\SteamLibrary\steamapps\common\RimWorld",
    };

    private static readonly string[] WorkshopCandidates =
    {
        @"D:\SteamLibrary\steamapps\workshop\content\294100",
        @"C:\Program Files (x86)\Steam\steamapps\workshop\content\294100",
        @"C:\Program Files\Steam\steamapps\workshop\content\294100",
        @"D:\Steam\steamapps\workshop\content\294100",
        @"E:\SteamLibrary\steamapps\workshop\content\294100",
    };

    [Fact]
    public async Task IncludeInactive_FullBuild_CompletesWithin90Seconds()
    {
        if (Environment.GetEnvironmentVariable(EnableEnvVar) != "1")
        {
            // 默认不开启：未设置 RIMWORLD_PERF_TESTS=1 时打印跳过，不执行耗时构建。
            _output.WriteLine($"[skip] 未设置 {EnableEnvVar}=1（性能测试默认不开启）。");
            return;
        }

        var gameDir = Environment.GetEnvironmentVariable("RIMWORLD_GAME_DIR")
                      ?? GameDirCandidates.FirstOrDefault(Directory.Exists);
        var workshopDir = Environment.GetEnvironmentVariable("RIMWORLD_WORKSHOP_DIR")
                          ?? WorkshopCandidates.FirstOrDefault(Directory.Exists);
        if (gameDir == null)
        {
            _output.WriteLine("[skip] 未定位到 RimWorld 游戏目录，跳过真实环境性能测试。");
            return;
        }

        using var temp = new TempFolder();
        var options = new RimworldLocatorOptions
        {
            GameDir = gameDir,
            WorkshopDir = workshopDir,
            UseRegistry = false,
            UseDefaultCandidates = false
        };
        var locator = new RimworldLocator(options);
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
