#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""RimworldDataServer 真实环境冒烟测试 + 性能检测（MCP stdio 客户端）。

用本机真实的 Rimworld 安装（游戏数据 Data/ + 本地 Mods/ + 创意工坊 + 真实
ModsConfig.xml 激活顺序）启动 RimworldDataServer，验证阶段二「Def 数据数据库」
的 5 个工具在真实数据下返回合理结果，并检测性能：

- 初始化：`forceRefresh=true` 全量构建 vs 缓存命中加载（cache-hit）的墙钟耗时与加速比；
- 查询：get_def_data / get_def_patches / search_defs / list_defs_by_type 单次调用耗时；
- 搜索加速：同一查询非正则（SQLite 索引 + FTS5）与正则（内存扫描）路径耗时对比；
- 重启后懒加载：新进程直接调用查询工具（不经 initialize），测「缓存命中 + 查询」一次到位耗时。

只读约束：本脚本不修改任何真实游戏/mod/配置文件；SQLite 缓存写入临时目录
（--def-db-cache-dir），可用 --keep-cache 保留以便复跑观察 cache-hit。

用法：
    python scripts/smoke_test_real.py                     # 自动探测默认游戏/创意工坊目录
    python scripts/smoke_test_real.py --build             # 先 dotnet build -c Release
    python scripts/smoke_test_real.py --exe <path>        # 指定 RimworldDataServer.exe
    python scripts/smoke_test_real.py --game-dir <path> --workshop-dir <path>
    python scripts/smoke_test_real.py --cache-dir <path>  # 指定缓存目录（默认临时目录）
    python scripts/smoke_test_real.py --keep-cache        # 失败/结束时保留缓存目录

退出码：全部通过为 0，否则为 1。
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

from smoke_test import DEFAULT_EXE, PROTOCOL_VERSION, CheckFailed, McpClient

REPO_ROOT = Path(__file__).resolve().parent.parent

# 本机常见 RimWorld 安装候选（按顺序探测；均可被 --game-dir / --workshop-dir 覆盖）。
GAME_DIR_CANDIDATES = [
    r"D:\SteamLibrary\steamapps\common\RimWorld",
    r"C:\Program Files (x86)\Steam\steamapps\common\RimWorld",
    r"C:\Program Files\Steam\steamapps\common\RimWorld",
    r"D:\Steam\steamapps\common\RimWorld",
    r"E:\SteamLibrary\steamapps\common\RimWorld",
]
WORKSHOP_CANDIDATES = [
    r"D:\SteamLibrary\steamapps\workshop\content\294100",
    r"C:\Program Files (x86)\Steam\steamapps\workshop\content\294100",
    r"C:\Program Files\Steam\steamapps\workshop\content\294100",
    r"D:\Steam\steamapps\workshop\content\294100",
    r"E:\SteamLibrary\steamapps\workshop\content\294100",
]

# 真实 Core 中确定存在的示例 def（用于 get_def_data / get_def_patches / search 冒烟）。
KNOWN_DEF = "MeleeWeapon_Knife"


def pick_existing(candidates: list[str]) -> str | None:
    for c in candidates:
        if c and os.path.isdir(c):
            return c
    return None


def start_server(exe_path: Path, game_dir: str | None, workshop_dir: str | None, cache_dir: Path):
    cmd = [str(exe_path), "--def-db-cache-dir", str(cache_dir)]
    if game_dir:
        cmd += ["--game-dir", str(game_dir)]
    if workshop_dir:
        cmd += ["--workshop-dir", str(workshop_dir)]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    stderr_lines: list[str] = []

    def drain_stderr() -> None:
        for line in proc.stderr:
            stderr_lines.append(line.decode("utf-8", "replace").rstrip())

    threading.Thread(target=drain_stderr, daemon=True).start()
    return proc, stderr_lines


def check(cond: bool, message: str) -> None:
    if not cond:
        raise CheckFailed(message)


def handshake(client: McpClient) -> dict:
    result = client.request(
        "initialize",
        {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {},
            "clientInfo": {"name": "rimworld-real-smoke", "version": "1.0.0"},
        },
    )
    check(result.get("capabilities", {}).get("tools") is not None, "initialize 应声明 tools 能力")
    client.notify("notifications/initialized")
    return result


def call_tool(client: McpClient, name: str, arguments: dict | None = None) -> dict:
    """调用工具并解析 content[0].text 中的 JSON 负载。"""
    result = client.request("tools/call", {"name": name, "arguments": arguments or {}})
    content = result.get("content") or []
    texts = [c.get("text", "") for c in content if c.get("type") == "text"]
    if not texts:
        raise CheckFailed(f"工具 {name} 没有返回 text 内容: {json.dumps(result, ensure_ascii=False)[:300]}")
    try:
        return json.loads(texts[-1])
    except ValueError:
        raise CheckFailed(f"工具 {name} 的返回文本不是有效 JSON: {texts[-1][:300]}")


def measure(label: str, perf: list[tuple[str, float]], fn):
    """执行 fn 并记录耗时（ms），返回 (结果, 耗时ms)。"""
    t0 = time.perf_counter()
    result = fn()
    ms = (time.perf_counter() - t0) * 1000
    perf.append((label, ms))
    return result, ms


def ok(payload: dict, name: str) -> dict:
    check(payload["status"] == "ok", f"{name} 应成功")
    return payload["data"]


def session_initialize_and_queries(client: McpClient, perf: list[tuple[str, float]]) -> dict:
    """会话一：forceRefresh 全量构建 → cache-hit 加载 → 各查询工具（含耗时检测）。"""
    # --- 初始化：全量构建（forceRefresh 保证确定性）---
    (data, ms_full) = measure("initialize(forceRefresh=true) 全量构建", perf,
                              lambda: ok(call_tool(client, "initialize_def_database", {"forceRefresh": True}),
                                         "initialize_def_database(forceRefresh=true)"))
    check(data["updateMode"] == "full", f"forceRefresh 后应为 full，实际: {data['updateMode']}")
    check(data["defCount"] > 0, "真实数据 defCount 应大于 0")
    check(data["contentPackCounts"]["game"] >= 1, "游戏内容包数应 >= 1")
    check(data["typeCount"] > 0, "typeCount 应大于 0")
    check(str(data["cachePath"]).endswith("defdb.db"), "cachePath 应指向 defdb.db")
    print(f"[ok] initialize_def_database（full）defCount={data['defCount']} "
          f"templates={data['templateCount']} patches={data['patchOperationCount']} "
          f"types={data['typeCount']} packs={data['contentPackCounts']} "
          f"服务端buildDurationMs={data['buildDurationMs']} 墙钟={ms_full:.0f}ms")

    # --- 初始化：缓存命中（同一进程内再次调用）---
    (data2, ms_hit) = measure("initialize() 缓存命中(cache-hit)", perf,
                              lambda: ok(call_tool(client, "initialize_def_database"), "initialize_def_database"))
    check(data2["updateMode"] == "cache-hit", f"二次初始化应为 cache-hit，实际: {data2['updateMode']}")
    check(ms_hit < ms_full, f"cache-hit 应快于 full（full={ms_full:.0f}ms, hit={ms_hit:.0f}ms）")
    print(f"[ok] initialize_def_database（cache-hit）服务端buildDurationMs={data2['buildDurationMs']} "
          f"墙钟={ms_hit:.0f}ms，加速比={ms_full / ms_hit:.1f}x")

    # --- get_def_data（defName 模式）---
    (d, ms) = measure(f"get_def_data(defName={KNOWN_DEF})", perf,
                      lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}), "get_def_data(defName)"))
    check(d["type"] == "ThingDef", f"类型应为 ThingDef，实际: {d.get('type')}")
    check(d.get("parentName"), "应解析出 parentName")
    check(isinstance(d.get("parentChain"), list) and len(d["parentChain"]) > 0, "parentChain 应非空")
    check(isinstance(d.get("inheritanceDepth"), int), "inheritanceDepth 应为整数")
    check(d.get("mod", {}).get("packageId"), "应返回来源 mod 的 packageId")
    check(d.get("file") and d.get("filePath"), "应返回 file 与 filePath")
    check(isinstance(d.get("patchCount"), int) and isinstance(d.get("typeLevelPatchCount"), int), "patchCount 应为整数")
    check(d.get("xml") and "<ThingDef" in d["xml"], "xml 应为合并后的完整 Def XML")
    print(f"[ok] get_def_data(defName={KNOWN_DEF}) parentName={d['parentName']} "
          f"depth={d['inheritanceDepth']} label={d.get('label')} patchCount={d['patchCount']} "
          f"typeLevel={d['typeLevelPatchCount']} 耗时={ms:.0f}ms")

    # --- get_def_data（name 模板模式：用 defName 的父节点名动态推导，保证真实数据可用）---
    parent_name = d["parentName"]
    (t, ms) = measure(f"get_def_data(name={parent_name})", perf,
                      lambda: ok(call_tool(client, "get_def_data", {"name": parent_name}), "get_def_data(name)"))
    check(t["count"] >= 1, f"模板 {parent_name} 应至少 1 个")
    check(t["templates"][0]["name"] == parent_name, "模板 name 应匹配")
    check(t["templates"][0].get("xml"), "模板 xml 应为未继承原始 XML")
    print(f"[ok] get_def_data(name={parent_name}) count={t['count']} 耗时={ms:.0f}ms")

    # --- get_def_data 错误路径 ---
    (e, _) = measure("get_def_data(defName=不存在) 错误路径", perf,
                     lambda: call_tool(client, "get_def_data", {"defName": "NoSuchDef_ShouldNotExist"}))
    check(e["status"] == "error" and e["error"]["code"] == "def_not_found",
          f"不存在 defName 应返回 def_not_found，实际: {e.get('error', {}).get('code')}")
    print("[ok] get_def_data（def_not_found 错误路径）")

    # --- get_def_patches ---
    (p, ms) = measure(f"get_def_patches(defName={KNOWN_DEF}, includeTypeLevel=true)", perf,
                      lambda: ok(call_tool(client, "get_def_patches",
                                           {"defName": KNOWN_DEF, "includeTypeLevel": True}),
                                 "get_def_patches"))
    check(isinstance(p["total"], int) and p["total"] >= 0, "total 应为非负整数")
    check(isinstance(p["typeLevelCount"], int), "typeLevelCount 应为整数")
    for item in p["patches"]:
        check(item.get("operation"), "补丁应含 operation")
        check(isinstance(item.get("xpaths"), list), "补丁应含 xpaths 列表")
        check(item.get("matchLevel") in ("defName", "type"), "matchLevel 应为 defName/type")
        check(item.get("xml"), "补丁应含 xml")
    print(f"[ok] get_def_patches(defName={KNOWN_DEF}) total={p['total']} "
          f"defName级={p['defNameLevelCount']} type级={p['typeLevelCount']} 耗时={ms:.0f}ms")

    # --- search_defs：非正则（SQLite 索引 + FTS5 加速路径）---
    (s, ms_sql) = measure('search_defs(query="knife") 非正则/SQLite', perf,
                          lambda: ok(call_tool(client, "search_defs", {"query": "knife"}), "search_defs"))
    check(s["totalMatches"] >= 1, f"搜索 knife 应至少 1 个匹配，实际: {s['totalMatches']}")
    check(any(r["defName"] == KNOWN_DEF for r in s["results"]), f"结果应含 {KNOWN_DEF}")
    print(f"[ok] search_defs(query=knife) totalMatches={s['totalMatches']} 耗时={ms_sql:.0f}ms")

    # --- search_defs：正则（内存扫描回退路径，用于性能对比）---
    (s2, ms_re) = measure('search_defs(query="^Melee", regex=true) 正则/内存', perf,
                          lambda: ok(call_tool(client, "search_defs",
                                               {"query": "^Melee", "regex": True}), "search_defs(regex)"))
    check(s2["totalMatches"] >= 1, "正则 ^Melee 应至少 1 个匹配")
    print(f"[ok] search_defs(regex=^Melee) totalMatches={s2['totalMatches']} 耗时={ms_re:.0f}ms")

    # --- search_defs 错误路径 ---
    (e2, _) = measure("search_defs(invalid_regex) 错误路径", perf,
                      lambda: call_tool(client, "search_defs", {"query": "[", "regex": True}))
    check(e2["status"] == "error" and e2["error"]["code"] == "invalid_regex",
          f"无效正则应返回 invalid_regex，实际: {e2.get('error', {}).get('code')}")
    print("[ok] search_defs（invalid_regex 错误路径）")

    # --- list_defs_by_type ---
    (l, ms) = measure('list_defs_by_type(type=ThingDef, limit=5)', perf,
                      lambda: ok(call_tool(client, "list_defs_by_type",
                                           {"type": "ThingDef", "limit": 5}), "list_defs_by_type"))
    check(l["total"] > 0, "ThingDef 类型 total 应大于 0")
    check(l["count"] == 5 and len(l["defNames"]) == 5, "limit=5 应返回 5 个 defName")
    check(all(isinstance(n, str) and n for n in l["defNames"]), "defNames 应为非空字符串列表")
    print(f"[ok] list_defs_by_type(type=ThingDef, limit=5) total={l['total']} 耗时={ms:.0f}ms")

    return d  # 供会话二对比


def session_restart_lazy_load(exe_path: Path, game_dir: str | None, workshop_dir: str | None,
                              cache_dir: Path, prev_parent_name: str) -> list[tuple[str, float]]:
    """会话二：重启新进程，不经 initialize 直接查询（懒加载，应走缓存命中）。返回会话二耗时表。"""
    print("\n--- 会话二：重启后懒加载（缓存命中 + 查询一次到位）---")
    proc, stderr_lines = start_server(exe_path, game_dir, workshop_dir, cache_dir)
    t_start = time.perf_counter()
    client = McpClient(proc)
    handshake(client)
    startup_ms = (time.perf_counter() - t_start) * 1000
    try:
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 10, f"tools/list 应返回 10 个工具，实际 {len(tools)}")

        # 预热：首个 tools/call 会吸收进程一次性开销（DI 解析/反射/原生库加载等），单独测量以便隔离。
        perf: list[tuple[str, float]] = []
        (_, ms_warm) = measure("首请求预热 get_user_data_dir", perf,
                               lambda: ok(call_tool(client, "get_user_data_dir"), "get_user_data_dir"))

        # 懒加载：不经 initialize，首个 Def 查询应走「缓存命中加载 + 查询」。
        (d, ms) = measure(f"懒加载 get_def_data(defName={KNOWN_DEF})", perf,
                          lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                     "get_def_data(懒加载)"))
        check(d.get("parentName") == prev_parent_name,
              f"懒加载结果应与会话一一致（parentName={d.get('parentName')} vs {prev_parent_name}）")
        print(f"[ok] 重启后首查询 get_def_data({KNOWN_DEF}) parentName={d['parentName']} "
              f"懒加载耗时={ms:.0f}ms（冷进程：JIT + 缓存读取 + 索引重建 + 查询）")

        # 稳态：数据库已加载，再次查询应为毫秒级（内存命中）。
        (_, ms2) = measure(f"稳态 get_def_data(defName={KNOWN_DEF})", perf,
                           lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                      "get_def_data(稳态)"))
        print(f"[ok] 稳态查询 get_def_data({KNOWN_DEF}) 耗时={ms2:.0f}ms（内存命中）")
        print(f"[info] 服务器启动→握手耗时={startup_ms:.0f}ms，首请求预热耗时={ms_warm:.0f}ms，"
              f"懒加载/稳态比≈{ms / ms2:.0f}x")
        return perf
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()


def print_perf(perf: list[tuple[str, float]]) -> None:
    print("\n===== 性能检测汇总 =====")
    width = max(len(label) for label, _ in perf)
    for label, ms in perf:
        print(f"  {label:<{width}}  {ms:8.0f} ms")
    # 关键对比项。
    by = dict(perf)
    full = by.get("initialize(forceRefresh=true) 全量构建")
    hit = by.get("initialize() 缓存命中(cache-hit)")
    if full and hit:
        print(f"  -> 缓存命中加速比: {full / hit:.1f}x（full {full:.0f}ms → cache-hit {hit:.0f}ms）")
    sql = by.get('search_defs(query="knife") 非正则/SQLite')
    re_ = by.get('search_defs(query="^Melee", regex=true) 正则/内存')
    if sql and re_:
        print(f"  -> 搜索对比（不同查询，仅供参考）: SQLite/FTS5 {sql:.0f}ms vs 正则/内存 {re_:.0f}ms")
    print("=" * 40)


def main() -> int:
    parser = argparse.ArgumentParser(description="RimworldDataServer 真实环境冒烟测试（含性能检测）")
    parser.add_argument("--exe", help="RimworldDataServer.exe 路径（默认取 Release 构建产物）")
    parser.add_argument("--build", action="store_true", help="先执行 dotnet build -c Release")
    parser.add_argument("--game-dir", help="Rimworld 游戏目录（默认自动探测常见路径）")
    parser.add_argument("--workshop-dir", help="创意工坊目录 steamapps/workshop/content/294100（默认自动探测）")
    parser.add_argument("--cache-dir", help="SQLite 缓存目录（默认使用临时目录）")
    parser.add_argument("--keep-cache", action="store_true", help="结束时保留缓存目录（复跑可观察 cache-hit）")
    args = parser.parse_args()

    if args.build:
        print("正在构建 RimworldDataServer...")
        subprocess.run(["dotnet", "build", "RimworldDataServer.slnx", "-c", "Release"],
                       cwd=REPO_ROOT, check=True)

    exe = Path(args.exe).resolve() if args.exe else DEFAULT_EXE.resolve()
    if not exe.exists():
        print(f"错误: 未找到 {exe}。请先构建（--build 或 dotnet build RimworldDataServer.slnx -c Release）。",
              file=sys.stderr)
        return 1

    game_dir = args.game_dir or pick_existing(GAME_DIR_CANDIDATES)
    workshop_dir = args.workshop_dir or pick_existing(WORKSHOP_CANDIDATES)
    if not game_dir:
        print("错误: 未定位到 Rimworld 游戏目录，请用 --game-dir 显式指定。", file=sys.stderr)
        return 1
    print(f"使用游戏目录: {game_dir}")
    print(f"使用创意工坊: {workshop_dir or '（未找到，跳过）'}")

    keep = args.keep_cache
    base = Path(tempfile.mkdtemp(prefix="rimworld-real-smoke-"))
    cache_dir = Path(args.cache_dir).resolve() if args.cache_dir else base / "cache"
    cache_dir.mkdir(parents=True, exist_ok=True)
    print(f"SQLite 缓存目录: {cache_dir}（{'保留' if keep else '结束后删除'}）\n")

    proc = None
    stderr_lines: list[str] = []
    perf: list[tuple[str, float]] = []
    try:
        # 会话一：全量构建 → 缓存命中 → 查询。
        proc, stderr_lines = start_server(exe, game_dir, workshop_dir, cache_dir)
        client = McpClient(proc)
        handshake(client)
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 10, f"tools/list 应返回 10 个工具，实际 {len(tools)}")
        print(f"[ok] MCP 握手完成，tools/list 返回 {len(tools)} 个工具\n--- 会话一：初始化与查询 ---")
        prev = session_initialize_and_queries(client, perf)

        # 结束会话一。
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        proc = None

        # 会话二：重启后懒加载（缓存命中）。
        perf2 = session_restart_lazy_load(exe, game_dir, workshop_dir, cache_dir, prev["parentName"])
        perf.extend(perf2)

        print_perf(perf)
        print("\n真实环境冒烟测试全部通过 ✓")
        return 0
    except CheckFailed as ex:
        print(f"\n真实环境冒烟测试失败 ✗: {ex}", file=sys.stderr)
        if stderr_lines:
            print("--- 服务器 stderr（最近 20 行）---", file=sys.stderr)
            print("\n".join(stderr_lines[-20:]), file=sys.stderr)
        return 1
    except Exception as ex:
        print(f"\n真实环境冒烟测试异常 ✗: {ex!r}", file=sys.stderr)
        if stderr_lines:
            print("--- 服务器 stderr（最近 20 行）---", file=sys.stderr)
            print("\n".join(stderr_lines[-20:]), file=sys.stderr)
        return 1
    finally:
        if proc is not None:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
        if not keep:
            shutil.rmtree(base, ignore_errors=True)
            if not args.cache_dir:
                pass  # base 已被删除；自定义 --cache-dir 保留不动
        else:
            print(f"缓存目录已保留: {cache_dir}")


if __name__ == "__main__":
    sys.exit(main())
