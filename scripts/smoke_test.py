#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""RimworldDataServer 冒烟测试（MCP stdio 客户端）。

通过 stdio 启动 RimworldDataServer，用一个临时伪造的 Rimworld 目录作为
--game-dir / --workshop-dir，完成 MCP 握手（initialize -> notifications/initialized
-> tools/list），并逐一调用全部工具，验证返回 JSON 的结构与关键字段。

特点：
- 不依赖真实游戏安装，可离线运行；目录定位走 command-line-arg（显式路径优先）。
- mod 目录、激活配置、程序集均为脚本构造，断言结果确定。
- 服务以 --user-data-dir 指向不存在的目录启动，伪造游戏目录的 Config/ModsConfig.xml
  成为唯一激活配置来源，激活状态断言与本机真实用户数据目录完全无关。

用法：
    python scripts/smoke_test.py                 # 使用已构建的 Release exe
    python scripts/smoke_test.py --build         # 先 dotnet build -c Release
    python scripts/smoke_test.py --exe <path>    # 指定 RimworldDataServer.exe
    python scripts/smoke_test.py --keep          # 失败时保留临时目录便于排查

退出码：全部通过为 0，否则为 1。
"""

from __future__ import annotations

import argparse
import json
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_EXE = REPO_ROOT / "bin" / "Release" / "net10.0" / "RimworldDataServer.exe"

PROTOCOL_VERSION = "2025-06-18"

EXPECTED_TOOLS = [
    "get_game_info",
    "get_user_data_dir",
    "list_mods",
    "search_mods",
    "get_mod_assemblies",
    "initialize_def_database",
    "get_def_data",
    "get_def_patches",
    "search_defs",
    "list_defs_by_type",
]

# 伪造目录下的预期 mod（本地优先去重后按 Source -> DirectoryName 排序）。
EXPECTED_ALL_MODS = ["Author.A", "Author.B", "lf.loadfolders", "brrainz.achtung"]


class CheckFailed(Exception):
    """断言失败。"""


def same_path(a: str, b: str) -> bool:
    """比较两个路径是否指向同一位置（规范化 + Windows 忽略大小写）。"""
    norm = lambda p: os.path.normpath(os.path.abspath(p))
    if os.name == "nt":
        return norm(a).lower() == norm(b).lower()
    return norm(a) == norm(b)


class McpClient:
    """极简 MCP stdio 客户端：按行分隔的 JSON-RPC 2.0。"""

    def __init__(self, proc: subprocess.Popen):
        self._proc = proc
        self._next_id = 0
        self._queues: dict[int, queue.Queue] = {}
        self._lock = threading.Lock()
        threading.Thread(target=self._read_loop, daemon=True).start()

    def _read_loop(self) -> None:
        for line in self._proc.stdout:
            line = line.strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except ValueError:
                continue  # 忽略 stdout 上的非 JSON 噪音
            rid = msg.get("id")
            if rid is None:
                continue  # 忽略服务端主动推送的通知
            with self._lock:
                q = self._queues.pop(rid, None)
            if q is not None:
                q.put(msg)

    def _write(self, payload: dict) -> None:
        self._proc.stdin.write(json.dumps(payload).encode("utf-8") + b"\n")
        self._proc.stdin.flush()

    def notify(self, method: str, params: dict | None = None) -> None:
        payload = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            payload["params"] = params
        self._write(payload)

    def request(self, method: str, params: dict | None = None, timeout: int = 30) -> dict:
        self._next_id += 1
        rid = self._next_id
        q: queue.Queue = queue.Queue(maxsize=1)
        with self._lock:
            self._queues[rid] = q
        payload = {"jsonrpc": "2.0", "id": rid, "method": method}
        if params is not None:
            payload["params"] = params
        self._write(payload)
        try:
            msg = q.get(timeout=timeout)
        except queue.Empty:
            raise CheckFailed(f"请求 {method} 超时（{timeout}s）")
        if "error" in msg:
            raise CheckFailed(f"请求 {method} 返回 JSON-RPC 错误: {msg['error']}")
        return msg.get("result", {})


def check(cond: bool, message: str) -> None:
    if not cond:
        raise CheckFailed(message)


class MockRimworld:
    """构造一个最小可用的伪造 Rimworld 目录。"""

    def __init__(self, base: Path):
        self.base = Path(base)
        self.game_dir = self.base / "game"
        self.workshop_dir = self.base / "workshop" / "content" / "294100"
        self._build()

    def _write(self, path: Path, content: str | bytes) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        if isinstance(content, bytes):
            path.write_bytes(content)
        else:
            path.write_text(content, encoding="utf-8")

    def _about(self, name: str, package_id: str) -> str:
        return (
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<ModMetaData>\n"
            f"  <name>{name}</name>\n"
            f"  <packageId>{package_id}</packageId>\n"
            "</ModMetaData>\n"
        )

    def _build(self) -> None:
        g = self.game_dir
        self._write(g / "Version.txt", "1.5.4104")
        # 使 managedDir 可被定位。
        self._write(g / "RimWorldWin64_Data" / "Managed" / "Assembly-CSharp.dll", b"")
        # 激活配置（仅在本机无真实用户数据目录时生效，用于兜底演示）。
        self._write(
            g / "Config" / "ModsConfig.xml",
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<ModsConfigData>\n"
            "  <activeMods>\n"
            "    <li>ludeon.rimworld</li>\n"
            "    <li>Author.A</li>\n"
            "  </activeMods>\n"
            "</ModsConfigData>\n",
        )
        # 本地 mod：ModA（含两级 Assemblies）、ModB。
        self._write(g / "Mods" / "ModA" / "About" / "About.xml", self._about("Mod A", "Author.A"))
        self._write(g / "Mods" / "ModA" / "Assemblies" / "ModA.dll", b"")
        self._write(g / "Mods" / "ModA" / "1.6" / "Assemblies" / "ModA.Core.dll", b"")
        self._write(g / "Mods" / "ModB" / "About" / "About.xml", self._about("Mod B", "Author.B"))
        # 本地 mod：ModLF（LoadFolders.xml 配置加载目录，覆盖自动版本目录解析）。
        self._write(g / "Mods" / "ModLF" / "About" / "About.xml", self._about("Load Folders", "lf.loadfolders"))
        self._write(
            g / "Mods" / "ModLF" / "LoadFolders.xml",
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<loadFolders>\n"
            "  <v1.5>\n"
            "    <li>Fifteens</li>\n"
            "    <li>Shared</li>\n"
            "  </v1.5>\n"
            "</loadFolders>\n",
        )
        self._write(g / "Mods" / "ModLF" / "Fifteens" / "Assemblies" / "LF15.dll", b"")
        self._write(g / "Mods" / "ModLF" / "Shared" / "Assemblies" / "LFShared.dll", b"")
        # --- 阶段二：Def 数据库数据 -------------------------------------------------
        # 游戏内容包 Core（About + Defs + Patches）：模板 BaseMeleeWeapon（Name/label/statBases）
        # + 2 个 ThingDef（MeleeWeapon_Knife / MeleeWeapon_Sword），statBases 供继承合并断言。
        # defName 用子元素形式（与真实 1.6 游戏数据一致；XPath 谓词 [defName="X"] 仅匹配子元素）。
        self._write(g / "Data" / "Core" / "About" / "About.xml", self._about("Core", "ludeon.rimworld"))
        self._write(
            g / "Data" / "Core" / "Defs" / "ThingDefs_Weapons.xml",
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<Defs>\n"
            '  <ThingDef Name="BaseMeleeWeapon" Abstract="True">\n'
            "    <label>melee weapon</label>\n"
            "    <statBases>\n"
            "      <MoveSpeed>5</MoveSpeed>\n"
            "    </statBases>\n"
            "  </ThingDef>\n"
            '  <ThingDef ParentName="BaseMeleeWeapon">\n'
            "    <defName>MeleeWeapon_Knife</defName>\n"
            "    <label>knife</label>\n"
            "    <statBases>\n"
            "      <MoveSpeed>5</MoveSpeed>\n"
            "    </statBases>\n"
            "  </ThingDef>\n"
            '  <ThingDef ParentName="BaseMeleeWeapon">\n'
            "    <defName>MeleeWeapon_Sword</defName>\n"
            "    <label>sword</label>\n"
            "    <statBases>\n"
            "      <MoveSpeed>4</MoveSpeed>\n"
            "    </statBases>\n"
            "  </ThingDef>\n"
            "</Defs>\n",
        )
        # 游戏内容包 Core 的补丁：一个 defName 级（xpath 含 defName="MeleeWeapon_Knife" 谓词）
        # + 一个类型级（Defs/ThingDef，无 defName 谓词）。
        self._write(
            g / "Data" / "Core" / "Patches" / "CorePatch.xml",
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<Patch>\n"
            '  <Operation Class="PatchOperationAdd">\n'
            '    <xpath>/Defs/ThingDef[defName="MeleeWeapon_Knife"]/statBases</xpath>\n'
            "    <value>\n"
            "      <MeleeWeaponCooldownTime>1.1</MeleeWeaponCooldownTime>\n"
            "    </value>\n"
            "  </Operation>\n"
            '  <Operation Class="PatchOperationAdd">\n'
            "    <xpath>/Defs/ThingDef</xpath>\n"
            "    <value>\n"
            "      <description>patched by core</description>\n"
            "    </value>\n"
            "  </Operation>\n"
            "</Patch>\n",
        )
        # 本地 mod ModA 的 Defs 覆盖：同名 defName "MeleeWeapon_Knife"（label "knife mk2"）。
        # 说明：ModsConfig 加载顺序中 Author.A 在 ludeon.rimworld 之后（或本机真实 ModsConfig
        # 未列出 Author.A 时作为未激活 mod 追加到队尾），loadOrder 均大于 Core → ModA 覆盖 Core。
        self._write(
            g / "Mods" / "ModA" / "Defs" / "Override.xml",
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<Defs>\n"
            '  <ThingDef ParentName="BaseMeleeWeapon">\n'
            "    <defName>MeleeWeapon_Knife</defName>\n"
            "    <label>knife mk2</label>\n"
            "  </ThingDef>\n"
            "</Defs>\n",
        )
        # 创意工坊 mod（带 PublishedFileId.txt 与版本目录程序集）。
        w = self.workshop_dir / "730936602"
        self._write(w / "About" / "About.xml", self._about("Achtung!", "brrainz.achtung"))
        self._write(w / "About" / "PublishedFileId.txt", "730936602")
        self._write(w / "1.5" / "Assemblies" / "Achtung.dll", b"")


def start_server(
    exe_path: Path,
    game_dir: Path,
    workshop_dir: Path,
    cache_dir: Path | None = None,
    user_data_dir: Path | None = None,
) -> tuple[subprocess.Popen, list[str]]:
    cmd = [
        str(exe_path),
        "--game-dir", str(game_dir),
        "--workshop-dir", str(workshop_dir),
    ]
    if user_data_dir is not None:
        # 指向不存在的用户数据目录：使伪造游戏目录的 Config/ModsConfig.xml 成为唯一
        # 激活配置来源（否则真实用户数据目录的 ModsConfig 会覆盖，导致伪造 mod 全部未激活）。
        cmd += ["--user-data-dir", str(user_data_dir)]
    if cache_dir is not None:
        # 隔离 Def 数据库缓存，避免污染真实 %LOCALAPPDATA%\RimworldDataServer\DefDbCache。
        cmd += ["--def-db-cache-dir", str(cache_dir)]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    stderr_lines: list[str] = []

    def drain_stderr() -> None:
        for line in proc.stderr:
            stderr_lines.append(line.decode("utf-8", "replace").rstrip())

    threading.Thread(target=drain_stderr, daemon=True).start()
    return proc, stderr_lines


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


def run_smoke(client: McpClient, mock: MockRimworld) -> None:
    # --- MCP 握手 -------------------------------------------------------
    result = client.request(
        "initialize",
        {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {},
            "clientInfo": {"name": "rimworld-data-smoke", "version": "1.0.0"},
        },
    )
    check(result.get("capabilities", {}).get("tools") is not None, "initialize 应声明 tools 能力")
    check(bool(result.get("serverInfo", {}).get("name")), "initialize 应返回 serverInfo.name")
    client.notify("notifications/initialized")

    result = client.request("tools/list")
    tools = {t.get("name"): t for t in result.get("tools", [])}
    for name in EXPECTED_TOOLS:
        check(name in tools, f"tools/list 缺少工具: {name}")
    print(f"[ok] MCP 握手完成，tools/list 返回 {len(tools)} 个工具")

    # --- get_game_info --------------------------------------------------
    data = call_tool(client, "get_game_info")["data"]
    check(same_path(data["gameDir"], str(mock.game_dir)), "gameDir 应等于伪造的游戏目录")
    check(data["assemblyFile"] == "Assembly-CSharp.dll", "assemblyFile 应为 Assembly-CSharp.dll")
    check(same_path(data["managedDir"], str(mock.game_dir / "RimWorldWin64_Data" / "Managed")), "managedDir 路径不正确")
    check(same_path(data["workshopDir"], str(mock.workshop_dir)), "workshopDir 应等于伪造的创意工坊目录")
    check(data["detectionSource"] == "command-line-arg", "detectionSource 应为 command-line-arg")
    gv = data["gameVersion"]
    check(gv["versionString"] == "1.5.4104", "gameVersion.versionString 应为 1.5.4104")
    check(gv["versionStringWithoutBuild"] == "1.5", "gameVersion.versionStringWithoutBuild 应为 1.5")
    check(gv["major"] == 1 and gv["minor"] == 5, "gameVersion.major/minor 不正确")
    print("[ok] get_game_info")

    # --- get_user_data_dir ----------------------------------------------
    payload = call_tool(client, "get_user_data_dir")
    check(payload["status"] == "ok", "get_user_data_dir 应成功")
    data = payload["data"]
    check(data["userDataDir"], "userDataDir 不应为空")
    check(data["configDir"], "configDir 不应为空")
    check(data["modsConfigPath"], "modsConfigPath 不应为空")
    check(isinstance(data["userDataExists"], bool) and isinstance(data["modsConfigExists"], bool), "存在标记应为布尔值")
    print("[ok] get_user_data_dir")

    # --- list_mods -------------------------------------------------------
    payload = call_tool(client, "list_mods")
    check(payload["status"] == "ok", "list_mods 应成功")
    data = payload["data"]
    check(isinstance(data["mods"], list) and data["count"] == len(data["mods"]), "list_mods count 应与 mods 长度一致")
    check(isinstance(data["activeModsKnown"], bool) and isinstance(data["activeOnly"], bool), "activeModsKnown/activeOnly 应为布尔值")
    print("[ok] list_mods（默认，仅结构断言）")

    payload = call_tool(client, "list_mods", {"includeInactive": True})
    data = payload["data"]
    check(data["mods"] == EXPECTED_ALL_MODS, f"includeInactive 应返回全部伪造 mod: {data['mods']}")
    check(data["count"] == len(EXPECTED_ALL_MODS), "includeInactive count 应等于全部伪造 mod 数")
    print("[ok] list_mods（includeInactive=true，精确匹配伪造 mod）")

    payload = call_tool(client, "list_mods", {"includeInactive": True, "verbose": True})
    data = payload["data"]
    first = data["mods"][0]
    for key in ("packageId", "name", "directoryName", "source", "path", "isActive"):
        check(key in first, f"verbose 输出缺少字段 {key}")
    check(isinstance(first["isActive"], bool), "isActive 应为布尔值")
    check(same_path(data["gameDir"], str(mock.game_dir)), "verbose 输出 gameDir 不正确")
    check(isinstance(data["duplicates"], list), "duplicates 应为列表")
    print("[ok] list_mods（verbose=true）")

    # --- search_mods -----------------------------------------------------
    payload = call_tool(client, "search_mods", {"query": "achtung"})
    data = payload["data"]
    check(data["totalMatches"] == 1, "搜索 achtung 应命中 1 个 mod")
    check(data["mods"][0]["packageId"] == "brrainz.achtung", "命中项应为 brrainz.achtung")
    check(data["mods"][0]["matchScore"] == 60, "包含匹配得分应为 60")
    check(data["mods"][0]["workshopId"] == "730936602", "workshopId 应取自 PublishedFileId.txt")
    print("[ok] search_mods（普通文本）")

    payload = call_tool(client, "search_mods", {"query": "author"})
    data = payload["data"]
    check(data["totalMatches"] == 2, "搜索 author 应命中 2 个 mod")
    check([m["packageId"] for m in data["mods"]] == ["Author.A", "Author.B"], "同分应按目录名排序")
    print("[ok] search_mods（排序）")

    payload = call_tool(client, "search_mods", {"query": "[", "regex": True})
    check(payload["status"] == "error", "无效正则应返回 error")
    check(payload["error"]["code"] == "invalid_regex", "错误码应为 invalid_regex")
    print("[ok] search_mods（invalid_regex 错误路径）")

    # --- get_mod_assemblies ----------------------------------------------
    payload = call_tool(client, "get_mod_assemblies", {"mod": "ModA"})
    data = payload["data"]
    check(data["mod"]["directoryName"] == "ModA", "应按目录名解析 ModA")
    check(data["requestedVersion"] == "current", "默认应使用当前游戏版本")
    check(data["resolvedVersion"] == "1.6", "无 ≤1.5 的版本目录时应兜底取最小版本目录 1.6")
    check(data["gameVersion"]["versionString"] == "1.5.4104", "应返回当前游戏版本信息")
    check(data["count"] == 2, "ModA 当前版本应发现 2 个程序集")
    names = {Path(a).name for a in data["assemblies"]}
    check(names == {"ModA.dll", "ModA.Core.dll"}, f"程序集集合不正确: {names}")
    check(all(Path(a).is_absolute() for a in data["assemblies"]), "程序集路径应为绝对路径")
    print("[ok] get_mod_assemblies（默认按当前版本解析）")

    payload = call_tool(client, "get_mod_assemblies", {"mod": "ModA", "groupByVersion": True})
    data = payload["data"]
    groups = [g["folder"] for g in data["groups"]]
    check(groups == ["1.6", "root"], f"分组顺序应为 [1.6, root]，实际: {groups}")
    check(data["count"] == sum(g["count"] for g in data["groups"]), "分组 count 之和应等于总 count")
    print("[ok] get_mod_assemblies（groupByVersion=true 分组）")

    payload = call_tool(client, "get_mod_assemblies", {"mod": "ModA", "version": "1.6"})
    data = payload["data"]
    check(data["requestedVersion"] == "1.6" and data["resolvedVersion"] == "1.6", "显式 version=1.6 应解析为 1.6")
    print("[ok] get_mod_assemblies（version 参数指定版本）")

    payload = call_tool(client, "get_mod_assemblies", {"mod": "ModLF", "groupByVersion": True})
    data = payload["data"]
    check(data["resolvedVersion"] == "1.5", "ModLF 的 loadFolders 应命中 1.5 分组")
    groups = [g["folder"] for g in data["groups"]]
    check(groups == ["Shared", "Fifteens"], f"loadFolders 分组应按优先级反向排列: {groups}")
    check(data["count"] == 2, "ModLF 应加载 2 个配置目录的程序集")
    names = {Path(a).name for a in data["assemblies"]}
    check(names == {"LF15.dll", "LFShared.dll"}, f"ModLF 程序集集合不正确: {names}")
    print("[ok] get_mod_assemblies（LoadFolders.xml 配置覆盖自动解析）")

    payload = call_tool(client, "get_mod_assemblies", {"mod": "does_not_exist"})
    check(payload["status"] == "error", "不存在的 mod 应返回 error")
    check(payload["error"]["code"] == "mod_not_found", "错误码应为 mod_not_found")
    print("[ok] get_mod_assemblies（mod_not_found 错误路径）")


def mcp_handshake(client: McpClient) -> None:
    """MCP initialize + initialized 通知（tools/list 已由 run_smoke 覆盖断言）。"""
    result = client.request(
        "initialize",
        {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {},
            "clientInfo": {"name": "rimworld-data-smoke", "version": "1.0.0"},
        },
    )
    check(result.get("capabilities", {}).get("tools") is not None, "initialize 应声明 tools 能力")
    client.notify("notifications/initialized")


def run_def_db_smoke(client: McpClient) -> None:
    """阶段二：Def 数据数据库 5 个新工具的冒烟断言。

    服务以 --user-data-dir 指向不存在的目录启动，伪造游戏目录的 Config/ModsConfig.xml
    （ludeon.rimworld + Author.A）成为唯一激活配置来源，Author.A 确定为激活 mod；
    因此阶段二按默认（仅激活内容）初始化与查询，验证「后加载覆盖前加载」与
    「查询默认只查已激活内容」的语义。
    """
    print("--- 阶段二：Def 数据数据库 ---")

    # initialize_def_database：首次 full → 再次 cache-hit。
    # verbose=true 输出完整详情（cachePath/activeModsKnown 等仅 verbose 返回）。
    payload = call_tool(client, "initialize_def_database", {"verbose": True})
    check(payload["status"] == "ok", "initialize_def_database 应成功")
    data = payload["data"]
    check(data["updateMode"] == "full", f"首次初始化应为 full，实际: {data['updateMode']}")
    check(data["contentPackCounts"]["game"] >= 1, f"contentPackCounts.game 应 >= 1，实际: {data['contentPackCounts']}")
    check(data["defCount"] > 0, f"defCount 应 > 0，实际: {data['defCount']}")
    check(bool(data["cachePath"]), "cachePath 不应为空")
    check(isinstance(data["activeModsKnown"], bool), "activeModsKnown 应为布尔值")
    check("timings" in data and "buildDurationMs" in data, "verbose 输出应含 timings 与 buildDurationMs")
    print("[ok] initialize_def_database（首次 full，verbose=true）")

    # 默认输出契约：不带 verbose 时仅返回 LLM 关心的摘要（含 defCount，不含 cachePath 等详情）。
    payload = call_tool(client, "initialize_def_database")
    data = payload["data"]
    check(data["updateMode"] == "cache-hit", f"再次初始化应为 cache-hit，实际: {data['updateMode']}")
    check(data["defCount"] > 0, "默认摘要应含 defCount")
    for key in ("cachePath", "activeModsKnown", "buildDurationMs", "timings", "typeCount"):
        check(key not in data, f"默认摘要不应含 verbose 字段 {key}")
    print("[ok] initialize_def_database（再次 cache-hit，默认仅输出 LLM 摘要）")

    # get_def_data(defName)：ModA 覆盖 Core → label "knife mk2"，父链/深度/来源/补丁数，
    # xml 含从模板继承的 statBases（继承合并）与 ModA 的 label。
    payload = call_tool(client, "get_def_data", {"defName": "MeleeWeapon_Knife"})
    check(payload["status"] == "ok", "get_def_data(defName) 应成功")
    data = payload["data"]
    check(data["label"] == "knife mk2", f"label 应为 ModA 覆盖后的 'knife mk2'，实际: {data['label']!r}")
    check(data["parentName"] == "BaseMeleeWeapon", f"parentName 应为 BaseMeleeWeapon，实际: {data['parentName']!r}")
    check("BaseMeleeWeapon" in data["parentChain"], f"parentChain 应含 BaseMeleeWeapon，实际: {data['parentChain']}")
    check(data["inheritanceDepth"] >= 1, f"inheritanceDepth 应 >= 1，实际: {data['inheritanceDepth']}")
    check(data["mod"]["packageId"] == "Author.A", f"来源 packageId 应为 Author.A，实际: {data['mod']['packageId']}")
    check(data["patchCount"] >= 1, f"patchCount 应 >= 1，实际: {data['patchCount']}")
    xml = data["xml"] or ""
    check("MeleeWeapon_Knife" in xml, "xml 应含 MeleeWeapon_Knife")
    check("MoveSpeed" in xml, "xml 应含从模板继承的 statBases/MoveSpeed（继承合并）")
    check("knife mk2" in xml, "xml 应含 ModA 覆盖后的 label")
    print("[ok] get_def_data(defName=MeleeWeapon_Knife)（继承合并 + ModA 覆盖）")

    # get_def_data(name)：模板原始（未继承）XML。
    payload = call_tool(client, "get_def_data", {"name": "BaseMeleeWeapon"})
    check(payload["status"] == "ok", "get_def_data(name) 应成功")
    data = payload["data"]
    check(data["count"] >= 1, f"模板 count 应 >= 1，实际: {data['count']}")
    t = data["templates"][0]
    check("BaseMeleeWeapon" in (t["xml"] or ""), "模板 xml 应为原始（未继承）XML")
    print("[ok] get_def_data(name=BaseMeleeWeapon)（模板原始 XML）")

    # get_def_data 错误路径。
    payload = call_tool(client, "get_def_data", {"defName": "Nope_Nope"})
    check(payload["status"] == "error", "不存在的 defName 应返回 error")
    check(payload["error"]["code"] == "def_not_found", f"错误码应为 def_not_found，实际: {payload['error']['code']}")
    print("[ok] get_def_data（def_not_found 错误路径）")

    # get_def_patches：defName 级命中在前；includeTypeLevel=true 时含类型级补丁。
    payload = call_tool(client, "get_def_patches", {"defName": "MeleeWeapon_Knife"})
    check(payload["status"] == "ok", "get_def_patches 应成功")
    data = payload["data"]
    check(data["total"] >= 1, f"total 应 >= 1，实际: {data['total']}")
    check(data["patches"][0]["matchLevel"] == "defName", f"patches[0].matchLevel 应为 defName，实际: {data['patches'][0]['matchLevel']}")
    print("[ok] get_def_patches（defName 级）")

    payload = call_tool(client, "get_def_patches", {"defName": "MeleeWeapon_Knife", "includeTypeLevel": True})
    data = payload["data"]
    check(data["typeLevelCount"] >= 1, f"includeTypeLevel=true 时 typeLevelCount 应 >= 1，实际: {data['typeLevelCount']}")
    print("[ok] get_def_patches（includeTypeLevel=true）")

    # search_defs：命中 MeleeWeapon_Knife；无效正则 → invalid_regex。
    payload = call_tool(client, "search_defs", {"query": "knife"})
    check(payload["status"] == "ok", "search_defs 应成功")
    data = payload["data"]
    check(data["totalMatches"] >= 1, f"搜索 knife 应命中 >= 1，实际: {data['totalMatches']}")
    knife = next((r for r in data["results"] if r["defName"] == "MeleeWeapon_Knife"), None)
    check(knife is not None, "results 应包含 MeleeWeapon_Knife")
    check(knife["matchScore"] >= 30, f"matchScore 应合理（>=30），实际: {knife['matchScore']}")
    print("[ok] search_defs(query=knife)")

    payload = call_tool(client, "search_defs", {"query": "[", "regex": True})
    check(payload["status"] == "error", "无效正则应返回 error")
    check(payload["error"]["code"] == "invalid_regex", f"错误码应为 invalid_regex，实际: {payload['error']['code']}")
    print("[ok] search_defs（invalid_regex 错误路径）")

    # list_defs_by_type：ThingDef 含 MeleeWeapon_Knife。
    payload = call_tool(client, "list_defs_by_type", {"type": "ThingDef"})
    check(payload["status"] == "ok", "list_defs_by_type 应成功")
    data = payload["data"]
    check(data["total"] >= 1, f"ThingDef total 应 >= 1，实际: {data['total']}")
    check("MeleeWeapon_Knife" in data["defNames"], f"defNames 应包含 MeleeWeapon_Knife，实际: {data['defNames']}")
    print("[ok] list_defs_by_type(type=ThingDef)")


def run_incremental_smoke(exe: Path, mock: MockRimworld, cache_dir: Path, user_data_dir: Path) -> None:
    """阶段二增量冒烟：修改 ModA 的 Override.xml 后重启服务（复用同一缓存目录），
    initialize_def_database 应报告 updateMode=incremental 且 changedFiles 含 Override.xml。"""
    print("--- 阶段二：增量冒烟 ---")
    override = mock.game_dir / "Mods" / "ModA" / "Defs" / "Override.xml"
    old_text = override.read_text(encoding="utf-8")
    # 改内容（label），文件长度与 mtime 变化 → 触发文件级指纹 diff。
    override.write_text(old_text.replace("knife mk2", "knife mk3"), encoding="utf-8")

    proc = None
    stderr_lines: list[str] = []
    try:
        proc, stderr_lines = start_server(exe, mock.game_dir, mock.workshop_dir, cache_dir, user_data_dir)
        client = McpClient(proc)
        mcp_handshake(client)

        payload = call_tool(client, "initialize_def_database")
        check(payload["status"] == "ok", "增量初始化应成功")
        data = payload["data"]
        check(data["updateMode"] == "incremental", f"修改 XML 后应为 incremental，实际: {data['updateMode']}")
        check(
            data["changedFiles"] and any(f.endswith("Override.xml") for f in data["changedFiles"]),
            f"changedFiles 应含 Override.xml 相对路径，实际: {data['changedFiles']}",
        )
        print(f"[ok] initialize_def_database（incremental，changedFiles={data['changedFiles']}）")

        # 增量确实生效：有效 Def 的 label 更新为 knife mk3。
        payload = call_tool(client, "get_def_data", {"defName": "MeleeWeapon_Knife"})
        data = payload["data"]
        check(data["label"] == "knife mk3", f"增量后 label 应为 knife mk3，实际: {data['label']!r}")
        print("[ok] 增量更新已生效（get_def_data label=knife mk3）")

        # 增量后指纹应已更新：再次初始化应为 cache-hit。
        payload = call_tool(client, "initialize_def_database")
        data = payload["data"]
        check(data["updateMode"] == "cache-hit", f"增量后指纹应已更新，再次初始化应为 cache-hit，实际: {data['updateMode']}")
        print("[ok] 增量后指纹更新（再次 initialize=cache-hit）")
    except CheckFailed:
        if stderr_lines:
            print("--- 增量冒烟服务器 stderr ---", file=sys.stderr)
            print("\n".join(stderr_lines[-20:]), file=sys.stderr)
        raise
    finally:
        if proc is not None:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()


def main() -> int:
    parser = argparse.ArgumentParser(description="RimworldDataServer 冒烟测试")
    parser.add_argument("--exe", help="RimworldDataServer.exe 路径（默认取 Release 构建产物）")
    parser.add_argument("--build", action="store_true", help="先执行 dotnet build -c Release")
    parser.add_argument("--keep", action="store_true", help="失败时保留临时伪造目录")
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

    keep = args.keep
    base = Path(tempfile.mkdtemp(prefix="rimworld-smoke-"))
    cache_dir = base / "cache"  # 隔离 Def 数据库缓存（--def-db-cache-dir），避免污染真实 %LOCALAPPDATA%
    # 指向不存在的用户数据目录：使伪造游戏目录的 Config/ModsConfig.xml 成为唯一激活配置来源，
    # 保证阶段一/二的激活状态断言与本机真实用户数据目录无关（确定性）。
    user_data_dir = base / "no-user-data"
    proc = None
    stderr_lines: list[str] = []
    try:
        mock = MockRimworld(base)
        proc, stderr_lines = start_server(exe, mock.game_dir, mock.workshop_dir, cache_dir, user_data_dir)
        client = McpClient(proc)
        run_smoke(client, mock)          # 阶段一（既有断言不变）
        run_def_db_smoke(client)         # 阶段二：5 个新工具
        proc.terminate()
        proc.wait(timeout=10)
        proc = None
        run_incremental_smoke(exe, mock, cache_dir, user_data_dir)  # 阶段二：增量冒烟（改 XML + 重启服务，复用缓存目录）
        print("\n冒烟测试全部通过 ✓")
        return 0
    except CheckFailed as ex:
        print(f"\n冒烟测试失败 ✗: {ex}", file=sys.stderr)
        if stderr_lines:
            print("--- 服务器 stderr ---", file=sys.stderr)
            print("\n".join(stderr_lines[-20:]), file=sys.stderr)
        if keep:
            print(f"临时目录已保留: {base}", file=sys.stderr)
        return 1
    except Exception as ex:  # 网络/IO 等意外错误
        print(f"冒烟测试异常 ✗: {ex!r}", file=sys.stderr)
        if keep:
            print(f"临时目录已保留: {base}", file=sys.stderr)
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


if __name__ == "__main__":
    sys.exit(main())
