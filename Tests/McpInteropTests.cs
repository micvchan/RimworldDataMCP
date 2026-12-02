using RimworldDataServer.Services;

namespace RimworldDataServer.Tests;

/// <summary>McpInterop 的影子记录读写：增量 upsert、按名删除、清空、坏配置降级。</summary>
public class McpInteropTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _config;

    public McpInteropTests()
    {
        _config = Path.Combine(_temp.CreateDir("_State"), "mcp-interop.json");
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        Assert.Empty(McpInterop.Load(_config));
    }

    [Fact]
    public void Upsert_AddsEntry_AndIsReadBack()
    {
        var (changed, before) = McpInterop.Upsert("search_defs", "ToumanLin/RimArcho", "图鉴更全", _config);

        Assert.True(changed);
        Assert.Null(before);
        var saved = Assert.Single(McpInterop.Load(_config));
        Assert.Equal("search_defs", saved.Tool);
        Assert.Equal("ToumanLin/RimArcho", saved.By);
        Assert.Equal("图鉴更全", saved.Reason);
    }

    [Fact]
    public void Upsert_SameTool_OverwritesWithoutDuplicating()
    {
        McpInterop.Upsert("search_defs", "a", "第一次", _config);
        var (changed, before) = McpInterop.Upsert("search_defs", "b", "第二次", _config);

        Assert.True(changed);
        Assert.Equal("a", before!.By);
        var saved = Assert.Single(McpInterop.Load(_config));
        Assert.Equal("b", saved.By);
        Assert.Equal("第二次", saved.Reason);
    }

    [Fact]
    public void Upsert_IdenticalEntry_ReportsNoChange()
    {
        McpInterop.Upsert("search_defs", "a", "同样的理由", _config);
        var (changed, _) = McpInterop.Upsert("search_defs", "a", "同样的理由", _config);

        Assert.False(changed);
        Assert.Single(McpInterop.Load(_config));
    }

    [Fact]
    public void Upsert_KeepsOtherEntries()
    {
        McpInterop.Upsert("search_defs", "a", "", _config);
        McpInterop.Upsert("list_def_types", "b", "", _config);

        var saved = McpInterop.Load(_config);
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, s => s.Tool == "search_defs");
        Assert.Contains(saved, s => s.Tool == "list_def_types");
    }

    [Fact]
    public void Upsert_IsCaseInsensitiveOnToolName()
    {
        McpInterop.Upsert("search_defs", "a", "", _config);
        McpInterop.Upsert("SEARCH_DEFS", "b", "", _config);

        var saved = Assert.Single(McpInterop.Load(_config));
        Assert.Equal("SEARCH_DEFS", saved.Tool);
    }

    [Fact]
    public void Remove_DeletesOnlyTarget()
    {
        McpInterop.Upsert("search_defs", "a", "", _config);
        McpInterop.Upsert("list_def_types", "b", "", _config);

        var (changed, removed) = McpInterop.Remove("search_defs", _config);

        Assert.True(changed);
        Assert.Equal("search_defs", removed!.Tool);
        var saved = Assert.Single(McpInterop.Load(_config));
        Assert.Equal("list_def_types", saved.Tool);
    }

    [Fact]
    public void Remove_UnknownTool_IsNoOpNotAnError()
    {
        McpInterop.Upsert("search_defs", "a", "", _config);

        var (changed, removed) = McpInterop.Remove("nope", _config);

        Assert.False(changed);
        Assert.Null(removed);
        Assert.Single(McpInterop.Load(_config));
    }

    [Fact]
    public void Clear_EmptiesEverythingAndReportsCount()
    {
        McpInterop.Upsert("search_defs", "a", "", _config);
        McpInterop.Upsert("list_def_types", "b", "", _config);

        Assert.Equal(2, McpInterop.Clear(_config));
        Assert.Empty(McpInterop.Load(_config));
    }

    [Fact]
    public void Load_BrokenJson_DegradesToEmpty()
    {
        _temp.CreateFile(Path.Combine("_State", "mcp-interop.json"), "{ this is not json");

        Assert.Empty(McpInterop.Load(_config));
    }

    [Fact]
    public void AllToolNames_IncludesSetInterop_AndIsSorted()
    {
        var names = McpInterop.AllToolNames();

        Assert.Contains("set_interop", names);
        Assert.Contains("search_defs", names);
        Assert.Equal(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), names);
    }
}
