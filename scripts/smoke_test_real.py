#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""RimworldDataServer 真实环境冒烟测试 + 性能检测（MCP stdio 客户端）。

用本机真实的 Rimworld 安装（游戏数据 Data/ + 本地 Mods/ + 创意工坊 + 真实
ModsConfig.xml 激活顺序）启动 RimworldDataServer，验证阶段二「Def 数据数据库」
的 5 个工具在真实数据下返回合理结果，并检测性能：

- 初始化：`forceRefresh=true` 全量构建 vs 缓存命中加载（cache-hit）的墙钟耗时与加速比；
- 查询：get_def_data / get_def_patches / search_defs / list_defs_by_type 单次调用耗时；
- 搜索加速：同一查询非正则（SQLite 索引 + FTS5）与正则（内存扫描）路径耗时对比；
- XPath 查询：search_defs(query=..., xpath=true) 首次调用（惰性构建统一 Defs 文档，复刻游戏
  CombineIntoUnifiedXML）与 warm 求值耗时，覆盖类型级宽查询 / defName 级 / 条件谓词 /
  多 Def or / contains / mod 后置过滤与错误路径；
- 重启后懒加载：新进程直接调用查询工具（不经 initialize），测「缓存命中 + 查询」一次到位耗时；
- 查询默认只查已激活内容（`--test-inactive` 开启时）：`includeInactive=true` 初始化后查询结果
  与仅激活一致；重启后缓存为含未激活内容写入，懒加载查询仍只返回已激活内容；
- 激活/未激活性能拆分（`--test-inactive` 开启时）：`list_mods` 统计激活/未激活 mod 数，
  warm 下分别计时「仅激活」与「含未激活」全量构建，输出内容量与耗时差异分析。

未激活 mod 测试默认关闭（`--test-inactive`）：本机常见大量订阅未启用的创意工坊 mod，
含未激活内容的全量构建与模式切换可能耗时数十秒，仅在显式开启时执行。

只读约束：本脚本不修改任何真实游戏/mod/配置文件；SQLite 缓存写入临时目录
（--def-db-cache-dir），可用 --keep-cache 保留以便复跑观察 cache-hit。

用法：
    python scripts/smoke_test_real.py                     # 默认仅测已激活内容
    python scripts/smoke_test_real.py --test-inactive     # 额外测含未激活内容（耗时高）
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


def format_timings(data: dict) -> str:
    """提取 initialize_def_database（verbose=true）响应中的各阶段耗时（服务端，ms）供显示。"""
    t = data.get("timings") or {}
    parts = [
        f"discover={t.get('discoverMs', 0)}ms",
        f"parse={t.get('parseMs', 0)}ms",
        f"index={t.get('indexMs', 0)}ms",
        f"cacheRead={t.get('cacheReadMs', 0)}ms",
        f"cacheWrite={t.get('cacheWriteMs', 0)}ms",
        f"diff={t.get('diffMs', 0)}ms",
    ]
    return " ".join(parts)


def xpath_perf_queries(client: McpClient, perf: list[tuple[str, float]], knife_package_id: str) -> None:
    """XPath 查询（search_defs xpath 模式）正确性 + 性能冒烟。

    首次 xpath 调用会惰性构建统一 <Defs> 文档（全部有效 Def + 仅 Name 模板的原始节点，
    复刻游戏 CombineIntoUnifiedXML），该一次性成本单独计时；之后复用同一文档，仅对比
    不同 xpath 的求值开销（XPathExpression 按 xpath 字符串缓存，Select 在锁内串行）。
    knife_package_id 为 get_def_data 解析出的 MeleeWeapon_Knife 来源包（mod 后置过滤断言基准）。
    """
    print("--- XPath 查询性能（search_defs xpath 模式）---")

    # 1) 首次调用：触发分析器惰性构建（统一 Defs 文档），成本最高。
    (r1, ms_first) = measure('search_defs(query=[defName="MeleeWeapon_Knife"]) 首次(含文档构建)', perf,
                             lambda: ok(call_tool(client, "search_defs",
                                                  {"query": 'Defs/ThingDef[defName="MeleeWeapon_Knife"]', "xpath": True}),
                                        "search_defs(xpath defName级)"))
    check(r1["totalMatches"] == 1, f'MeleeWeapon_Knife 应恰好命中 1 个，实际: {r1["totalMatches"]}')
    check(r1["results"] and r1["results"][0]["defName"] == KNOWN_DEF and r1["results"][0]["type"] == "ThingDef",
          "首条结果应为 ThingDef 类型")
    print(f"[ok] search_defs(query=Defs/ThingDef[defName=\"{KNOWN_DEF}\"]) total={r1['totalMatches']} "
          f"matchedNodeCount={r1['matchedNodeCount']} 耗时={ms_first:.0f}ms（含首次统一文档构建）")

    # 2) 类型级宽查询：Defs/ThingDef 扫描全部原始节点（含 Name-only 模板/同名覆盖）。
    (r2, ms_wide) = measure('search_defs(query="Defs/ThingDef") 类型级(warm)', perf,
                            lambda: ok(call_tool(client, "search_defs", {"query": "Defs/ThingDef", "xpath": True, "limit": 50}),
                                       "search_defs(xpath 类型级)"))
    check(r2["matchedNodeCount"] >= 500, f"Defs/ThingDef 原始节点数应 >= 500，实际: {r2['matchedNodeCount']}")
    check(r2["totalMatches"] >= 100, f"Defs/ThingDef 有效 Def 数应 >= 100，实际: {r2['totalMatches']}")
    check(r2["matchedNodeCount"] >= r2["totalMatches"],
          "原始节点数应 >= 有效 Def 数（模板/覆盖只计原始节点）")
    check(r2["count"] == 50 and len(r2["results"]) == 50, "limit=50 应返回 50 条")
    print(f"[ok] search_defs(query=Defs/ThingDef) total={r2['totalMatches']} "
          f"matchedNodeCount={r2['matchedNodeCount']} 耗时={ms_wide:.0f}ms")

    # 3) 条件谓词（数字比较）；匹配数取决于真实数据，仅断言非空。
    (r3, ms_cond) = measure('search_defs(query="Defs/ThingDef[statBases/MoveSpeed > 5]") 条件', perf,
                            lambda: ok(call_tool(client, "search_defs",
                                                 {"query": "Defs/ThingDef[statBases/MoveSpeed > 5]", "xpath": True}),
                                       "search_defs(xpath 条件)"))
    check(r3["totalMatches"] >= 1, f'statBases/MoveSpeed > 5 应至少 1 个匹配，实际: {r3["totalMatches"]}')
    print(f"[ok] search_defs(query=Defs/ThingDef[statBases/MoveSpeed > 5]) total={r3['totalMatches']} "
          f"matchedNodeCount={r3['matchedNodeCount']} 耗时={ms_cond:.0f}ms")

    # 4) 多 Def：or 谓词一次命中两个已知 defName（Core 真实数据）。
    (r4, ms_or) = measure('search_defs(query="[defName=Knife or defName=Club]") 多Def', perf,
                          lambda: ok(call_tool(client, "search_defs",
                                               {"query": 'Defs/ThingDef[defName="MeleeWeapon_Knife" or defName="MeleeWeapon_Club"]', "xpath": True}),
                                     "search_defs(xpath or)"))
    names4 = {x["defName"] for x in r4["results"]}
    check(r4["totalMatches"] >= 2 and {"MeleeWeapon_Knife", "MeleeWeapon_Club"} <= names4,
          f'or 谓词应同时命中 Knife/Club，实际 total={r4["totalMatches"]} names={names4}')
    print(f"[ok] search_defs(query=or 双 def) total={r4['totalMatches']} "
          f"matchedNodeCount={r4['matchedNodeCount']} 耗时={ms_or:.0f}ms")

    # 5) contains 字符串谓词（真实 knife 描述含 "sharp"，XPath 字符串比较大小写敏感）。
    (r5, ms_cont) = measure("search_defs(query=[contains(description,'sharp')])", perf,
                            lambda: ok(call_tool(client, "search_defs",
                                                 {"query": "Defs/ThingDef[contains(description, 'sharp')]", "xpath": True}),
                                       "search_defs(xpath contains)"))
    check(r5["totalMatches"] >= 1, f'contains(description,"sharp") 应至少 1 个，实际: {r5["totalMatches"]}')
    print(f"[ok] search_defs(query=contains(description,'sharp')) total={r5['totalMatches']} "
          f"matchedNodeCount={r5['matchedNodeCount']} 耗时={ms_cont:.0f}ms")

    # 6) mod 后置过滤：与 get_def_data 解析出的来源动态对齐（Knife 是否被 mod 覆盖均成立）。
    (r6, ms_mod) = measure('search_defs(query=[defName=Knife], mod=ludeon.rimworld)', perf,
                           lambda: ok(call_tool(client, "search_defs",
                                                {"query": 'Defs/ThingDef[defName="MeleeWeapon_Knife"]', "xpath": True,
                                                 "mod": "ludeon.rimworld"}),
                                      "search_defs(xpath+mod)"))
    expected = 1 if knife_package_id.lower() == "ludeon.rimworld" else 0
    check(r6["totalMatches"] == expected and all(x["packageId"].lower() == "ludeon.rimworld" for x in r6["results"]),
          f"xpath+mod 后置过滤应命中 {expected} 个 ludeon.rimworld，"
          f"实际: total={r6['totalMatches']} pkgs={[x['packageId'] for x in r6['results']]}")
    print(f"[ok] search_defs(xpath+mod=ludeon.rimworld) total={r6['totalMatches']} 耗时={ms_mod:.0f}ms")

    # 7) 错误路径：无效 xpath → invalid_xpath；未知 mod → mod_not_found。
    (e, _) = measure("search_defs(invalid xpath) 错误路径", perf,
                     lambda: call_tool(client, "search_defs", {"query": "Defs/ThingDef[", "xpath": True}))
    check(e["status"] == "error" and e["error"]["code"] == "invalid_xpath",
          f"无效 xpath 应返回 invalid_xpath，实际: {e.get('error', {}).get('code')}")
    (e2, _) = measure("search_defs(xpath+未知mod) 错误路径", perf,
                      lambda: call_tool(client, "search_defs",
                                        {"query": 'Defs/ThingDef[defName="MeleeWeapon_Knife"]', "xpath": True, "mod": "no.such.mod"}))
    check(e2["status"] == "error" and e2["error"]["code"] == "mod_not_found",
          f"未知 mod 应返回 mod_not_found，实际: {e2.get('error', {}).get('code')}")
    print("[ok] search_defs（invalid_xpath / mod_not_found 错误路径）")

    # 8) 重复宽查询：复用文档 + 编译缓存，对比首次展示收益。
    (r2b, ms_wide2) = measure('search_defs(query="Defs/ThingDef") 再次(表达式缓存)', perf,
                              lambda: ok(call_tool(client, "search_defs", {"query": "Defs/ThingDef", "xpath": True, "limit": 50}),
                                         "search_defs(xpath 类型级再次)"))
    check(r2b["totalMatches"] == r2["totalMatches"], "相同 xpath 重复求值结果应一致")
    print(f"[ok] search_defs(query=Defs/ThingDef) 再次 total={r2b['totalMatches']} 耗时={ms_wide2:.0f}ms"
          + (f"（复用文档+编译表达式，较首次 {ms_wide:.0f}ms 快 {ms_wide / ms_wide2:.0f}x）" if ms_wide2 > 0 else ""))


def session_initialize_and_queries(client: McpClient, perf: list[tuple[str, float]], test_inactive: bool) -> dict:
    """会话一：forceRefresh 全量构建 → cache-hit → 各查询工具（含耗时检测）。

    test_inactive=true 时额外执行「未激活 mod 测试」（耗时高）：includeInactive=true 全量构建、
    激活/未激活拆分对比、查询隔离验证；并在会话一结尾把缓存写回含未激活，供会话二覆盖
    「缓存为含未激活写入 → 懒加载查询仍仅激活」。默认关闭，避免随意触发耗时测试。
    """
    if test_inactive:
        # --- includeInactive 隔离：查询默认只查已激活内容 ---
        # 先显式构建含未激活 mod 的数据库（真实环境 ModsConfig 之外的本地/创意工坊 mod），
        # 再验证查询路径（懒加载，仅激活）不受其影响。
        (inc, ms_inc) = measure("initialize_def_database(includeInactive=true)", perf,
                                lambda: ok(call_tool(client, "initialize_def_database", {"includeInactive": True}),
                                           "initialize_def_database(includeInactive=true)"))
        inc_count = inc["defCount"]
        # includeInactive=true 初始化后立即查询：查询路径应仍只返回已激活内容（不泄漏未激活 mod）。
        (d_inc_mode, ms_iso) = measure(f"查询隔离 get_def_data(defName={KNOWN_DEF})", perf,
                                       lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                                  "get_def_data(includeInactive 后查询)"))

        # --- 激活/未激活 mod 拆分与性能对比 ---
        # list_mods(includeInactive=true) 给出全部 mod 的激活状态（source: Local/Workshop）。
        # 注：无 packageId 的 mod 在 list_mods 中 isActive=false，但 Def 数据库按游戏语义视为激活，
        # 因此下方拆解数仅供观察，性能对比以两次 forceRefresh 的实际耗时与统计为准。
        mods_payload = ok(call_tool(client, "list_mods", {"includeInactive": True, "verbose": True}), "list_mods")
        mods = mods_payload.get("mods") or []
        act_l = sum(1 for m in mods if m.get("isActive") and m.get("source") == "Local")
        act_w = sum(1 for m in mods if m.get("isActive") and m.get("source") == "Workshop")
        inact_l = sum(1 for m in mods if not m.get("isActive") and m.get("source") == "Local")
        inact_w = sum(1 for m in mods if not m.get("isActive") and m.get("source") == "Workshop")

        # 公平对比：上方 inc 已全量解析过（JIT/SQLite 已预热），此处两次 forceRefresh 均为 warm。
        # verbose=true：拆分对比需 typeCount/patchFileCount，且可显示各阶段耗时。
        (all_warm, ms_all) = measure("forceRefresh 含未激活(warm) 全量构建", perf,
                                     lambda: ok(call_tool(client, "initialize_def_database",
                                                          {"includeInactive": True, "forceRefresh": True, "verbose": True}),
                                                "initialize_def_database(includeInactive=true, forceRefresh)"))
        check(all_warm["defCount"] >= inc_count,
              f"含未激活 defCount({all_warm['defCount']}) 应 >= 首次 inc({inc_count})")
    else:
        print("[info] 未激活 mod 测试已跳过（默认关闭，仅测已激活内容）。"
              "如需含未激活的全量构建与性能拆分，请显式传入 --test-inactive（耗时高）。")

    # --- 初始化：全量构建（仅激活，forceRefresh 保证确定性；warm）---
    # verbose=true：断言 typeCount/cachePath，并显示各阶段耗时（discover/parse/index/cacheRead/cacheWrite/diff）。
    (data, ms_full) = measure("forceRefresh 仅激活(warm) 全量构建", perf,
                              lambda: ok(call_tool(client, "initialize_def_database",
                                                   {"forceRefresh": True, "verbose": True}),
                                         "initialize_def_database(forceRefresh=true)"))
    check(data["updateMode"] == "full", f"forceRefresh 后应为 full，实际: {data['updateMode']}")
    check(data["defCount"] > 0, "真实数据 defCount 应大于 0")
    check(data["contentPackCounts"]["game"] >= 1, "游戏内容包数应 >= 1")
    check(data["typeCount"] > 0, "typeCount 应大于 0")
    check(str(data["cachePath"]).endswith("defdb.db"), "cachePath 应指向 defdb.db")
    print(f"[ok] initialize_def_database(forceRefresh=true) updateMode={data['updateMode']} "
          f"defCount={data['defCount']} 服务端buildDurationMs={data['buildDurationMs']} "
          f"阶段[{format_timings(data)}] 墙钟={ms_full:.0f}ms")
    if test_inactive:
        # 仅激活的 defCount 应不超过含未激活的 defCount（存在未激活内容时严格更小）。
        check(data["defCount"] <= all_warm["defCount"],
              f"仅激活 defCount({data['defCount']}) 应 <= 含未激活({all_warm['defCount']})")

        # --- 激活/未激活拆分性能分析（warm 计时，公平）---
        print(f"[ok] mod 拆分：激活 local={act_l} workshop={act_w}，未激活 local={inact_l} workshop={inact_w}")
        for tag, st, ms in (("仅激活", data, ms_full), ("含未激活", all_warm, ms_all)):
            print(f"     {tag}: def={st['defCount']} tpl={st['templateCount']} patch={st['patchOperationCount']} "
                  f"patchFile={st['patchFileCount']} type={st['typeCount']} packs={st['contentPackCounts']} "
                  f"构建={ms:.0f}ms(服务端{st['buildDurationMs']}ms)")
        d_def = all_warm["defCount"] - data["defCount"]
        d_tpl = all_warm["templateCount"] - data["templateCount"]
        d_patch = all_warm["patchOperationCount"] - data["patchOperationCount"]
        d_type = all_warm["typeCount"] - data["typeCount"]
        d_ms = ms_all - ms_full
        print(f"     未激活增量: def+{d_def} tpl+{d_tpl} patch+{d_patch} type+{d_type} 构建+{d_ms:.0f}ms"
              + (f"（+{d_ms / ms_full * 100:.0f}%）" if ms_full > 0 else ""))
        if data["defCount"] < inc_count:
            print(f"[ok] includeInactive 差异：仅激活 {data['defCount']} < 含未激活 {inc_count}（本机存在未激活内容）")

        # 查询隔离对比：includeInactive=true 前后查询同一 def，结果必须完全一致（查询固定仅激活）。
        (d_act, ms_cmp) = measure(f"查询隔离对比 get_def_data(defName={KNOWN_DEF})", perf,
                                  lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                             "get_def_data(仅激活后查询)"))
        check(d_act.get("label") == d_inc_mode.get("label")
              and d_act.get("parentName") == d_inc_mode.get("parentName")
              and d_act.get("mod", {}).get("packageId") == d_inc_mode.get("mod", {}).get("packageId"),
              "includeInactive=true 后查询结果应与仅激活一致（查询默认只查已激活内容）")
        print(f"[ok] 查询隔离：includeInactive=true 初始化后，查询仍只返回已激活内容（耗时={ms_iso:.0f}ms/{ms_cmp:.0f}ms）")

    # --- 初始化：缓存命中（同一进程内再次调用；verbose=true 显示服务端各阶段耗时）---
    (data2, ms_hit) = measure("initialize() 缓存命中(cache-hit)", perf,
                              lambda: ok(call_tool(client, "initialize_def_database", {"verbose": True}),
                                         "initialize_def_database"))
    check(data2["updateMode"] == "cache-hit", f"二次初始化应为 cache-hit，实际: {data2['updateMode']}")
    check(ms_hit < ms_full, f"cache-hit 应快于 full（full={ms_full:.0f}ms, hit={ms_hit:.0f}ms）")
    print(f"[ok] initialize_def_database（cache-hit）服务端buildDurationMs={data2['buildDurationMs']} "
          f"阶段[{format_timings(data2)}] 墙钟={ms_hit:.0f}ms，加速比={ms_full / ms_hit:.1f}x")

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

    # --- search_defs：xpath 模式（正确性 + 性能：首次文档构建 / warm 求值对比）---
    xpath_perf_queries(client, perf, d["mod"]["packageId"])

    # --- list_defs_by_type ---
    (l, ms) = measure('list_defs_by_type(type=ThingDef, limit=5)', perf,
                      lambda: ok(call_tool(client, "list_defs_by_type",
                                           {"type": "ThingDef", "limit": 5}), "list_defs_by_type"))
    check(l["total"] > 0, "ThingDef 类型 total 应大于 0")
    check(l["count"] == 5 and len(l["defNames"]) == 5, "limit=5 应返回 5 个 defName")
    check(all(isinstance(n, str) and n for n in l["defNames"]), "defNames 应为非空字符串列表")
    print(f"[ok] list_defs_by_type(type=ThingDef, limit=5) total={l['total']} 耗时={ms:.0f}ms")

    # --- 阶段三：本地化（语言）冒烟 ---
    (langs, ms) = measure("list_languages", perf,
                          lambda: ok(call_tool(client, "list_languages"), "list_languages"))
    check(isinstance(langs.get("languages"), list) and len(langs["languages"]) >= 1,
          "list_languages 应返回至少 1 个语言")
    check(langs.get("activeLanguage"), "list_languages 应返回激活语言")
    check(any(l == "English" for l in langs["languages"]), "已加载语言应包含 English（默认语言）")
    print(f"[ok] list_languages languages={langs['languages']} active={langs['activeLanguage']} 耗时={ms:.0f}ms")

    # find_keyed_translation：Core English Keyed 的常见键 "OK"。
    (k, ms) = measure('find_keyed_translation(query="OK", language="English")', perf,
                      lambda: ok(call_tool(client, "find_keyed_translation",
                                           {"query": "OK", "language": "English"}), "find_keyed_translation"))
    check(k["totalMatches"] >= 1, "English Keyed 中应能匹配到 OK")
    km = k["matches"][0]
    check(km.get("key") and km.get("file") and km.get("filePath") and km.get("mod", {}).get("packageId"),
          "find_keyed_translation 条目应含 key/file/filePath/mod")
    print(f"[ok] find_keyed_translation(OK) totalMatches={k['totalMatches']} 首条 key={km['key']} "
          f"file={km['file']} 耗时={ms:.0f}ms")

    # get_def_data：注入翻译（injectTranslation=true，language=English → 应成功并返回 translationLanguage）。
    (di, ms) = measure(f"get_def_data(defName={KNOWN_DEF}, injectTranslation=true)", perf,
                       lambda: ok(call_tool(client, "get_def_data",
                                            {"defName": KNOWN_DEF, "injectTranslation": True, "language": "English"}),
                                  "get_def_data(injectTranslation)"))
    check(di.get("xml") and "<ThingDef" in di["xml"], "注入后 xml 应为完整 Def XML")
    check(di.get("translationLanguage"), "应返回 translationLanguage")
    print(f"[ok] get_def_data(injectTranslation=true) translationLanguage={di['translationLanguage']} 耗时={ms:.0f}ms")

    # search_defs：language 参数（English → 翻译文本即原始 label）。
    (s3, ms) = measure('search_defs(query="knife", language="English")', perf,
                       lambda: ok(call_tool(client, "search_defs", {"query": "knife", "language": "English"}),
                                  "search_defs(language)"))
    check(s3["totalMatches"] >= 1, "search_defs(language=English) 应至少 1 个匹配")
    print(f"[ok] search_defs(language=English) totalMatches={s3['totalMatches']} 耗时={ms:.0f}ms")

    if test_inactive:
        # 会话一结束：把 SQLite 缓存切换为 includeInactive=true（含未激活内容），
        # 供会话二覆盖「重启后缓存为含未激活内容写入 → 懒加载查询仍只返回已激活内容」。
        (inc_last, _) = measure("initialize_def_database(includeInactive=true) 写回缓存", perf,
                                lambda: ok(call_tool(client, "initialize_def_database", {"includeInactive": True}),
                                           "initialize_def_database(includeInactive=true 写回)"))
        check(inc_last["defCount"] == inc_count,
              f"includeInactive=true 状态 defCount 应稳定（{inc_count}），实际: {inc_last['defCount']}")

    return d  # 供会话二对比


def session_restart_lazy_load(exe_path: Path, game_dir: str | None, workshop_dir: str | None,
                              cache_dir: Path, prev_parent_name: str, test_inactive: bool) -> list[tuple[str, float]]:
    """会话二：重启新进程，不经 initialize 直接查询（懒加载，应走缓存命中）。

    test_inactive=true 时会话一结束时缓存为 includeInactive=true（含未激活内容）写入，
    此处的懒加载查询覆盖「缓存含未激活 → 查询仍只返回已激活内容」（需增量移除未激活文件，
    耗时高于纯 cache-hit）；关闭时缓存为仅激活，懒加载为纯 cache-hit。返回会话二耗时表。"""
    print("\n--- 会话二：重启后懒加载（缓存命中 + 查询一次到位）---")
    proc, stderr_lines = start_server(exe_path, game_dir, workshop_dir, cache_dir)
    t_start = time.perf_counter()
    client = McpClient(proc)
    handshake(client)
    startup_ms = (time.perf_counter() - t_start) * 1000
    try:
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 12, f"tools/list 应返回 12 个工具，实际 {len(tools)}")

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
    full = by.get("forceRefresh 仅激活(warm) 全量构建")
    all_w = by.get("forceRefresh 含未激活(warm) 全量构建")
    hit = by.get("initialize() 缓存命中(cache-hit)")
    if full and hit:
        print(f"  -> 缓存命中加速比: {full / hit:.1f}x（full {full:.0f}ms → cache-hit {hit:.0f}ms）")
    if full and all_w:
        print(f"  -> 含未激活构建增量: +{all_w - full:.0f}ms（{all_w:.0f}ms vs 仅激活 {full:.0f}ms）")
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
    parser.add_argument("--test-inactive", action="store_true",
                        help="启用未激活 mod 测试：includeInactive=true 全量构建 + 激活/未激活性能拆分对比"
                             "+ 查询隔离（默认关闭；含大量未激活 mod 时耗时可达数十秒）")
    args = parser.parse_args()

    if args.build:
        print("正在构建 RimworldDataServer...")
        subprocess.run(["dotnet", "build", "RimworldDataServer.slnx", "-c", "Release"],
                       cwd=REPO_ROOT, check=True)

    if args.test_inactive:
        # 耗时高提示：显式开启未激活测试时提醒，避免随意运行。
        print("⚠ 已开启 --test-inactive：将构建含未激活 mod 的数据库（本机可能存在成百上千个"
              "订阅未启用的创意工坊 mod），全量构建与模式切换耗时可达数十秒。")
    else:
        print("[info] 未激活 mod 测试默认关闭，仅测已激活内容；如需含未激活的性能拆分，"
              "请显式传入 --test-inactive（耗时高）。")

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
    t_run = time.perf_counter()  # 脚本总耗时计时起点（含两个会话）
    try:
        # 会话一：全量构建 → 缓存命中 → 查询。
        proc, stderr_lines = start_server(exe, game_dir, workshop_dir, cache_dir)
        client = McpClient(proc)
        handshake(client)
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 12, f"tools/list 应返回 12 个工具，实际 {len(tools)}")
        print(f"[ok] MCP 握手完成，tools/list 返回 {len(tools)} 个工具\n--- 会话一：初始化与查询 ---")
        prev = session_initialize_and_queries(client, perf, args.test_inactive)

        # 结束会话一。
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        proc = None

        # 会话二：重启后懒加载（缓存命中）。
        perf2 = session_restart_lazy_load(exe, game_dir, workshop_dir, cache_dir, prev["parentName"], args.test_inactive)
        perf.extend(perf2)

        total_ms = (time.perf_counter() - t_run) * 1000
        print(f"\n===== 总耗时 ===== 会话一 + 会话二共 {total_ms / 1000:.1f}s（{total_ms:.0f}ms）")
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
