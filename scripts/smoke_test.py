#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""RimworldDataServer 冒烟测试（MCP stdio 客户端）：整合离线增量冒烟 + 真实环境冒烟。

本脚本整合原先两个冒烟脚本（离线伪造目录 smoke_test.py / 真实环境 smoke_test_real.py）：

1. 离线伪造目录冒烟（仅保留「需要修改文件」的测试）：
   构造临时伪造 Rimworld 目录（--user-data-dir 指向不存在的目录，使伪造游戏目录的
   Config/ModsConfig.xml 成为唯一激活配置来源），执行三类文件级增量冒烟——
   ①数据变动：修改 ModA/Defs/Override.xml 的 label；
   ②增加数据：新增 ModA/Defs/NewWeapon.xml（新 def MeleeWeapon_Machete）；
   ③减少数据：删除 NewWeapon.xml、再从 Core 的 ThingDefs_Weapons.xml 移除一个 def。
   每次修改后重启服务（复用同一缓存目录），验证 initialize_def_database 报告
   updateMode=incremental 且 changedFiles/addedFiles/removedFiles 分类正确、defCount 正确
   变化，并验证各查询工具（get_def_data / search_defs 文本与 xpath / list_defs_by_type /
   list_def_types）确实反映增量结果。其余无需修改文件的测试（get_game_info / list_mods / search_mods /
   get_mod_info / Def 数据库只读查询等）已由真实环境冒烟覆盖，故不再于离线伪造目录中重复。

2. 真实环境冒烟 + 性能检测（只读，不修改任何真实游戏/mod/配置文件）：
   启动 RimworldDataServer 时不传 --game-dir/--workshop-dir，由服务器自动探测本机真实的
   Rimworld 安装（Steam 注册表/libraryfolders.vdf/默认候选路径），先用 get_game_info 验证自动探测是否生效（detectionSource 应为自动探测来源），再以真实游戏数据（Data/ + 本地
   Mods/ + 创意工坊 + 真实 ModsConfig.xml 激活顺序）验证全部工具返回合理结果，并检测初始化
   （forceRefresh vs cache-hit）、查询、搜索与 XPath 查询性能。另验证惰性加载：本地化仅
   「默认语言 + 激活语言」预载入内存索引并落库，非预载语言首次查询按需合并（同进程用保留
   贡献；重启后经 ReparseLanguage 按需重解析），并检测其耗时。
   SQLite 缓存写入临时目录（--def-db-cache-dir），可用 --keep-cache 保留以便复跑。
   未激活 mod 测试默认关闭（--test-inactive）：本机常见大量订阅未启用的创意工坊 mod，
   含未激活内容的全量构建与模式切换可能耗时数十秒，仅在显式开启时执行。

用法：
    python scripts/smoke_test.py                          # 离线增量冒烟 + 真实环境冒烟
    python scripts/smoke_test.py --offline-only           # 仅离线增量冒烟（不依赖游戏安装）
    python scripts/smoke_test.py --real-only              # 仅真实环境冒烟
    python scripts/smoke_test.py --build                  # 先 dotnet build -c Release
    python scripts/smoke_test.py --exe <path>             # 指定 RimworldDataServer.exe
    python scripts/smoke_test.py --cache-dir <path>       # 真实环境缓存目录（默认 scripts 下临时目录）
    python scripts/smoke_test.py --tmp-dir <path>         # 临时目录父目录（默认 scripts 目录）
    python scripts/smoke_test.py --keep-cache             # 真实环境结束时保留缓存目录
    python scripts/smoke_test.py --test-inactive          # 真实环境额外测含未激活内容（耗时高）
    python scripts/smoke_test.py --keep                   # 离线冒烟失败时保留临时伪造目录

临时目录（离线伪造目录 / 真实环境缓存）默认创建在 scripts 目录下（可用 --tmp-dir 指定其他
父目录）；终端输出同时写入 scripts/smoke_test.log（每次运行覆盖）。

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
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
SCRIPTS_DIR = Path(__file__).resolve().parent
DEFAULT_EXE = REPO_ROOT / "bin" / "Release" / "net10.0" / "RimworldDataServer.exe"

PROTOCOL_VERSION = "2025-06-18"

# 真实 Core 中确定存在的示例 def（用于真实环境 get_def_data / get_def_patches / search 冒烟）。
KNOWN_DEF = "MeleeWeapon_Knife"

class CheckFailed(Exception):
    """断言失败。"""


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


class Tee:
    """将输出同时写入终端与日志文件（stdout/stderr 替换用）。"""

    def __init__(self, terminal, log):
        self.terminal = terminal
        self.log = log

    def write(self, data: str) -> None:
        self.terminal.write(data)
        self.log.write(data)
        self.log.flush()

    def flush(self) -> None:
        self.terminal.flush()
        self.log.flush()


def call_tool(client: McpClient, name: str, arguments: dict | None = None, timeout: int = 30) -> dict:
    """调用工具并解析 content[0].text 中的 JSON 负载。"""
    result = client.request("tools/call", {"name": name, "arguments": arguments or {}}, timeout=timeout)
    content = result.get("content") or []
    texts = [c.get("text", "") for c in content if c.get("type") == "text"]
    if not texts:
        raise CheckFailed(f"工具 {name} 没有返回 text 内容: {json.dumps(result, ensure_ascii=False)[:300]}")
    try:
        return json.loads(texts[-1])
    except ValueError:
        raise CheckFailed(f"工具 {name} 的返回文本不是有效 JSON: {texts[-1][:300]}")


# =====================================================================================
# 离线伪造目录冒烟（仅保留需修改文件的测试：增量冒烟）
# =====================================================================================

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


def mcp_handshake(client: McpClient) -> None:
    """MCP initialize + initialized 通知。"""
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


def run_incremental_smoke(exe: Path, mock: MockRimworld, cache_dir: Path, user_data_dir: Path) -> None:
    """离线增量冒烟（需修改文件的测试：数据变动 / 增加数据 / 减少数据）。

    真实环境冒烟为只读、不修改任何真实游戏/mod/配置文件，无法覆盖增量路径；此处用伪造
    目录完成「首次 full 构建 → 依次做 数据变动（改 label）/ 增加数据（新增 def 文件）/
    减少数据（删除 def 文件、改动文件移除 def）→ 每次修改后重启服务（复用缓存目录）→
    incremental」的完整流程，验证 initialize_def_database 报告 updateMode=incremental、
    changedFiles/addedFiles/removedFiles 分类正确、defCount 正确变化，且 get_def_data /
    search_defs（文本与 xpath）/ list_defs_by_type / list_def_types 确实反映增量结果；最后再次
    initialize=cache-hit 验证增量后指纹已更新。
    """
    print("--- 离线增量冒烟（需修改文件的测试：数据变动 / 增加数据 / 减少数据）---")
    override = mock.game_dir / "Mods" / "ModA" / "Defs" / "Override.xml"
    new_weapon = mock.game_dir / "Mods" / "ModA" / "Defs" / "NewWeapon.xml"
    core_weapons = mock.game_dir / "Data" / "Core" / "Defs" / "ThingDefs_Weapons.xml"
    old_override_text = override.read_text(encoding="utf-8")
    core_weapons_text = core_weapons.read_text(encoding="utf-8")
    sword_block = (
        '  <ThingDef ParentName="BaseMeleeWeapon">\n'
        '    <defName>MeleeWeapon_Sword</defName>\n'
        "    <label>sword</label>\n"
        "    <statBases>\n"
        "      <MoveSpeed>4</MoveSpeed>\n"
        "    </statBases>\n"
        "  </ThingDef>\n"
    )
    new_weapon_xml = (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        "<Defs>\n"
        '  <ThingDef ParentName="BaseMeleeWeapon">\n'
        "    <defName>MeleeWeapon_Machete</defName>\n"
        "    <label>machete</label>\n"
        "  </ThingDef>\n"
        "</Defs>\n"
    )
    KNIFE = "MeleeWeapon_Knife"
    SWORD = "MeleeWeapon_Sword"
    MACHETE = "MeleeWeapon_Machete"

    def start() -> tuple[subprocess.Popen, list[str]]:
        return start_server(exe, mock.game_dir, mock.workshop_dir, cache_dir, user_data_dir)

    proc = None
    stderr_lines: list[str] = []

    def with_session(actions) -> dict:
        """启动服务器 → 握手 → 执行 actions(client)；会话结束终止进程并返回 actions 结果。"""
        nonlocal proc, stderr_lines
        proc, stderr_lines = start()
        client = McpClient(proc)
        mcp_handshake(client)
        try:
            return actions(client)
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
            proc = None

    try:
        # 1) 基线：首次全量构建（full），写入缓存指纹（后续增量 diff 的基线）。
        def baseline(client) -> int:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "基线初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "full", f"首次初始化应为 full，实际: {data['updateMode']}")
            check(data["defCount"] > 0, "基线 defCount 应大于 0")
            print(f"[ok] 基线全量构建（full）defCount={data['defCount']} "
                  f"db={format_bytes(data.get('databaseSizeBytes'))}")
            return data["defCount"]

        base_def_count = with_session(baseline)

        # 2) 数据变动（Changed）：修改 ModA/Defs/Override.xml 的 label。
        # 文件长度不变（knife mk2 → knife mk3 同为 9 字符），仅 mtime 变化 → 触发文件级指纹 diff。
        override.write_text(old_override_text.replace("knife mk2", "knife mk3"), encoding="utf-8")

        def changed(client) -> None:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "增量初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "incremental",
                  f"修改 XML 后应为 incremental，实际: {data['updateMode']}")
            check(any(f.endswith("Override.xml") for f in data["changedFiles"] or []),
                  f"changedFiles 应含 Override.xml 相对路径，实际: {data['changedFiles']}")
            check(not data.get("addedFiles") and not data.get("removedFiles"),
                  f"纯修改不应有 added/removedFiles，实际 added={data.get('addedFiles')} removed={data.get('removedFiles')}")
            check(data["defCount"] == base_def_count,
                  f"纯 label 修改不应改变 defCount（基线 {base_def_count} vs {data['defCount']}）")
            print(f"[ok] 数据变动（Changed）：updateMode=incremental changedFiles={data['changedFiles']} "
                  f"defCount={data['defCount']}（与基线一致）")

            # 增量生效：get_def_data / search_defs（文本 + xpath）均反映新 label。
            d = call_tool(client, "get_def_data", {"defName": KNIFE})["data"]
            check(d["label"] == "knife mk3", f"增量后 label 应为 knife mk3，实际: {d['label']!r}")
            s = call_tool(client, "search_defs", {"query": "knife mk3"})["data"]
            check(s["totalMatches"] >= 1 and any(r["defName"] == KNIFE for r in s["results"]),
                  f"search_defs 应命中新 label（knife mk3），实际 total={s['totalMatches']}")
            x = call_tool(client, "search_defs",
                          {"query": f'Defs/ThingDef[defName="{KNIFE}"]', "xpath": True})["data"]
            check(x["totalMatches"] == 1 and x["results"][0]["label"] == "knife mk3",
                  f"xpath 应命中 1 个且 label=knife mk3，实际 total={x['totalMatches']} "
                  f"label={x['results'][0]['label']!r}")
            print("[ok] 数据变动已生效：get_def_data / search_defs（文本+xpath）均返回 knife mk3")

        with_session(changed)

        # 3) 增加数据（Added）：新增 ModA/Defs/NewWeapon.xml（新 def MeleeWeapon_Machete）。
        new_weapon.write_text(new_weapon_xml, encoding="utf-8")

        def added(client) -> None:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "增量初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "incremental",
                  f"新增文件后应为 incremental，实际: {data['updateMode']}")
            check(any(f.endswith("NewWeapon.xml") for f in data["addedFiles"] or []),
                  f"addedFiles 应含 NewWeapon.xml，实际: {data['addedFiles']}")
            check(not data.get("changedFiles") and not data.get("removedFiles"),
                  f"纯新增不应有 changed/removedFiles，实际 changed={data.get('changedFiles')} removed={data.get('removedFiles')}")
            check(data["defCount"] == base_def_count + 1,
                  f"新增 1 个 def 后 defCount 应为 {base_def_count + 1}，实际: {data['defCount']}")
            print(f"[ok] 增加数据（Added）：updateMode=incremental addedFiles={data['addedFiles']} "
                  f"defCount={data['defCount']}（基线 +1）")

            # 新 def 可查询：get_def_data（含继承合并）/ search_defs / xpath / list_defs_by_type。
            d = call_tool(client, "get_def_data", {"defName": MACHETE})["data"]
            check(d["type"] == "ThingDef" and d["label"] == "machete"
                  and d["parentName"] == "BaseMeleeWeapon" and d["inheritanceDepth"] == 1,
                  f"新 def 应完整解析（ThingDef/machete/BaseMeleeWeapon/depth=1），实际: "
                  f"type={d['type']} label={d['label']!r} parent={d['parentName']} depth={d['inheritanceDepth']}")
            check(d["mod"] == "Author.A (Local)", f"新 def 应来自 ModA，实际: {d['mod']}")
            s = call_tool(client, "search_defs", {"query": "machete"})["data"]
            check(any(r["defName"] == MACHETE for r in s["results"]),
                  f"search_defs 应命中新 def，实际 total={s['totalMatches']}")
            x = call_tool(client, "search_defs",
                          {"query": f'Defs/ThingDef[defName="{MACHETE}"]', "xpath": True})["data"]
            check(x["totalMatches"] == 1, f"xpath 应命中新 def 1 个，实际: {x['totalMatches']}")
            l = call_tool(client, "list_defs_by_type", {"type": "ThingDef", "limit": 0})["data"]
            check(MACHETE in l["defNames"],
                  "list_defs_by_type(ThingDef) 应含新 def MeleeWeapon_Machete")
            # list_def_types：类型列表应包含 ThingDef（新 def 仍为该类型）。
            t = call_tool(client, "list_def_types")["data"]
            check("ThingDef" in t["types"] and t["total"] >= 1,
                  f"list_def_types 应包含 ThingDef，实际: {t['types']}")
            # mod 过滤：仅保留存在该来源有效 Def 的类型（ModA 只提供 ThingDef）。
            t_mod = call_tool(client, "list_def_types", {"mod": "Author.A"})["data"]
            check(t_mod["types"] == ["ThingDef"],
                  f"list_def_types(mod=Author.A) 应为 [ThingDef]，实际: {t_mod['types']}")
            print("[ok] 增加数据已生效：get_def_data / search_defs / xpath / list_defs_by_type / "
                  "list_def_types 均可见新 def")

        with_session(added)

        # 4) 减少数据（Removed 文件）：删除新增的 NewWeapon.xml。
        new_weapon.unlink()

        def removed_file(client) -> None:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "增量初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "incremental",
                  f"删除文件后应为 incremental，实际: {data['updateMode']}")
            check(any(f.endswith("NewWeapon.xml") for f in data["removedFiles"] or []),
                  f"removedFiles 应含 NewWeapon.xml，实际: {data['removedFiles']}")
            check(not data.get("changedFiles") and not data.get("addedFiles"),
                  f"纯删除不应有 changed/addedFiles，实际 changed={data.get('changedFiles')} added={data.get('addedFiles')}")
            check(data["defCount"] == base_def_count,
                  f"删除 1 个 def 后 defCount 应回到基线 {base_def_count}，实际: {data['defCount']}")
            print(f"[ok] 减少数据（Removed 文件）：updateMode=incremental removedFiles={data['removedFiles']} "
                  f"defCount={data['defCount']}（回到基线）")

            # 被删 def 应不可查询：get_def_data → def_not_found；search_defs / xpath 0 命中；既有 def 不受影响。
            e = call_tool(client, "get_def_data", {"defName": MACHETE})
            check(e["status"] == "error" and e["error"]["code"] == "def_not_found",
                  f"删除后 get_def_data 应返回 def_not_found，实际: {e.get('error', {}).get('code')}")
            s = call_tool(client, "search_defs", {"query": "machete"})["data"]
            check(s["totalMatches"] == 0, f"删除后 search_defs(machete) 应 0 命中，实际: {s['totalMatches']}")
            x = call_tool(client, "search_defs",
                          {"query": f'Defs/ThingDef[defName="{MACHETE}"]', "xpath": True})["data"]
            check(x["totalMatches"] == 0, f"删除后 xpath 应 0 命中，实际: {x['totalMatches']}")
            d = call_tool(client, "get_def_data", {"defName": KNIFE})["data"]
            check(d["label"] == "knife mk3", f"删除后 Knife 应保持 knife mk3，实际: {d['label']!r}")
            print("[ok] 减少数据已生效：get_def_data → def_not_found、search_defs/xpath 0 命中、既有 def 不受影响")

        with_session(removed_file)

        # 5) 减少数据（Changed 文件移除 def）：重写 Core 的 ThingDefs_Weapons.xml，移除 MeleeWeapon_Sword。
        core_weapons.write_text(core_weapons_text.replace(sword_block, ""), encoding="utf-8")

        def removed_within_file(client) -> None:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "增量初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "incremental",
                  f"改动文件移除 def 后应为 incremental，实际: {data['updateMode']}")
            check(any(f.endswith("ThingDefs_Weapons.xml") for f in data["changedFiles"] or []),
                  f"changedFiles 应含 ThingDefs_Weapons.xml，实际: {data['changedFiles']}")
            check(data["defCount"] == base_def_count - 1,
                  f"移除 1 个 def 后 defCount 应为 {base_def_count - 1}，实际: {data['defCount']}")
            print(f"[ok] 减少数据（Changed 文件移除 def）：updateMode=incremental "
                  f"changedFiles={data['changedFiles']} defCount={data['defCount']}（基线 -1）")

            e = call_tool(client, "get_def_data", {"defName": SWORD})
            check(e["status"] == "error" and e["error"]["code"] == "def_not_found",
                  f"移除后 get_def_data(Sword) 应返回 def_not_found，实际: {e.get('error', {}).get('code')}")
            d = call_tool(client, "get_def_data", {"defName": KNIFE})["data"]
            check(d["label"] == "knife mk3", f"移除 Sword 后 Knife 应保持 knife mk3，实际: {d['label']!r}")
            print("[ok] 文件内移除 def 已生效：Sword → def_not_found、Knife 不受影响")

        with_session(removed_within_file)

        # 6) 全部增量后指纹应已更新：再次初始化应为 cache-hit。
        def cache_hit(client) -> None:
            payload = call_tool(client, "initialize_def_database")
            check(payload["status"] == "ok", "再次初始化应成功")
            data = payload["data"]
            check(data["updateMode"] == "cache-hit",
                  f"增量后指纹应已更新，再次初始化应为 cache-hit，实际: {data['updateMode']}")
            check(data["defCount"] == base_def_count - 1,
                  f"cache-hit 后 defCount 应与步骤 5 一致（{base_def_count - 1}），实际: {data['defCount']}")
            print(f"[ok] 增量后指纹更新（再次 initialize=cache-hit）defCount={data['defCount']} "
                  f"db={format_bytes(data.get('databaseSizeBytes'))}")

        with_session(cache_hit)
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


# =====================================================================================
# 真实环境冒烟 + 性能检测（只读）
# =====================================================================================

def start_real_server(exe_path: Path, cache_dir: Path):
    # 不传 --game-dir/--workshop-dir：由服务器自动探测（Steam 注册表/libraryfolders.vdf/默认候选路径），
    # 自动探测是否生效在握手后通过 get_game_info 验证。
    cmd = [str(exe_path), "--def-db-cache-dir", str(cache_dir)]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    stderr_lines: list[str] = []

    def drain_stderr() -> None:
        for line in proc.stderr:
            stderr_lines.append(line.decode("utf-8", "replace").rstrip())

    threading.Thread(target=drain_stderr, daemon=True).start()
    return proc, stderr_lines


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


def measure(label: str, perf: list[tuple[str, float]], fn):
    """执行 fn 并记录耗时（ms），返回 (结果, 耗时ms)。"""
    t0 = time.perf_counter()
    result = fn()
    ms = (time.perf_counter() - t0) * 1000
    perf.append((label, ms))
    return result, ms


def ok(payload: dict, name: str) -> dict:
    check(payload["status"] == "ok", f"{name} 应成功")
    check(isinstance(payload.get("durationMs"), (int, float)) and payload["durationMs"] >= 0,
          f"{name} 应返回消耗毫秒数 durationMs")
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


def format_bytes(n: int) -> str:
    """把字节数格式化为人类可读（B/KB/MB/GB）；非法输入回退 '?'。"""
    try:
        size = float(n)
    except (TypeError, ValueError):
        return "?"
    if size < 0:
        return "?"
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if size < 1024 or unit == "TB":
            return f"{size:.1f}{unit}" if unit != "B" else f"{int(size)}B"
        size /= 1024
    return "?"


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
          f"matchedTemplateCount={r1['matchedTemplateCount']} 耗时={ms_first:.0f}ms（含首次统一文档构建）")

    # 2) 类型级宽查询：Defs/ThingDef 扫描全部原始节点（含 Name-only 模板/同名覆盖）。
    (r2, ms_wide) = measure('search_defs(query="Defs/ThingDef") 类型级(warm)', perf,
                            lambda: ok(call_tool(client, "search_defs", {"query": "Defs/ThingDef", "xpath": True, "limit": 50}),
                                       "search_defs(xpath 类型级)"))
    check(r2["totalMatches"] >= 100, f"Defs/ThingDef 有效 Def 数应 >= 100，实际: {r2['totalMatches']}")
    check(1 <= r2["matchedTemplateCount"] <= r2["totalMatches"],
          f"类型级查询应命中模板数在 1..有效 Def 数之间（模板不计入 results），"
          f"实际: 模板={r2['matchedTemplateCount']} total={r2['totalMatches']}")
    check(r2["count"] == 50 and len(r2["results"]) == 50, "limit=50 应返回 50 条")
    print(f"[ok] search_defs(query=Defs/ThingDef) total={r2['totalMatches']} "
          f"matchedTemplateCount={r2['matchedTemplateCount']} 耗时={ms_wide:.0f}ms")

    # 3) 条件谓词（数字比较）；匹配数取决于真实数据，仅断言非空。
    (r3, ms_cond) = measure('search_defs(query="Defs/ThingDef[statBases/MoveSpeed > 5]") 条件', perf,
                            lambda: ok(call_tool(client, "search_defs",
                                                 {"query": "Defs/ThingDef[statBases/MoveSpeed > 5]", "xpath": True}),
                                       "search_defs(xpath 条件)"))
    check(r3["totalMatches"] >= 1, f'statBases/MoveSpeed > 5 应至少 1 个匹配，实际: {r3["totalMatches"]}')
    print(f"[ok] search_defs(query=Defs/ThingDef[statBases/MoveSpeed > 5]) total={r3['totalMatches']} "
          f"matchedTemplateCount={r3['matchedTemplateCount']} 耗时={ms_cond:.0f}ms")

    # 4) 多 Def：or 谓词一次命中两个已知 defName（Core 真实数据）。
    (r4, ms_or) = measure('search_defs(query="[defName=Knife or defName=Club]") 多Def', perf,
                          lambda: ok(call_tool(client, "search_defs",
                                               {"query": 'Defs/ThingDef[defName="MeleeWeapon_Knife" or defName="MeleeWeapon_Club"]', "xpath": True}),
                                     "search_defs(xpath or)"))
    names4 = {x["defName"] for x in r4["results"]}
    check(r4["totalMatches"] >= 2 and {"MeleeWeapon_Knife", "MeleeWeapon_Club"} <= names4,
          f'or 谓词应同时命中 Knife/Club，实际 total={r4["totalMatches"]} names={names4}')
    print(f"[ok] search_defs(query=or 双 def) total={r4['totalMatches']} "
          f"matchedTemplateCount={r4['matchedTemplateCount']} 耗时={ms_or:.0f}ms")

    # 5) contains 字符串谓词（真实 knife 描述含 "sharp"，XPath 字符串比较大小写敏感）。
    (r5, ms_cont) = measure("search_defs(query=[contains(description,'sharp')])", perf,
                            lambda: ok(call_tool(client, "search_defs",
                                                 {"query": "Defs/ThingDef[contains(description, 'sharp')]", "xpath": True}),
                                       "search_defs(xpath contains)"))
    check(r5["totalMatches"] >= 1, f'contains(description,"sharp") 应至少 1 个，实际: {r5["totalMatches"]}')
    print(f"[ok] search_defs(query=contains(description,'sharp')) total={r5['totalMatches']} "
          f"matchedTemplateCount={r5['matchedTemplateCount']} 耗时={ms_cont:.0f}ms")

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

    test_inactive=true 时额外执行「未激活 mod 测试」（耗时高，默认关闭）：整个流程仅保留一次
    includeInactive=true forceRefresh 全量构建（本机含约 1000 个 mod，单次数十秒），配合
    查询隔离验证与激活/未激活 defCount 拆分；为满足 60s 总耗时约束，不再做含未激活 cache-hit
    复核与「写回仅激活缓存 + 会话二」（懒加载 cache-hit 场景由默认模式与会话一 data2 覆盖）。
    """
    # --- 初始化：全量构建（仅激活，forceRefresh 保证确定性；warm）---
    # verbose=true：断言 typeCount/cachePath，并显示各阶段耗时（discover/parse/index/cacheRead/cacheWrite/diff）。
    (data, ms_full) = measure("forceRefresh 仅激活(warm) 全量构建", perf,
                              lambda: ok(call_tool(client, "initialize_def_database",
                                                   {"forceRefresh": True, "verbose": True}),
                                         "initialize_def_database(forceRefresh=true)"))
    check(data["updateMode"] == "full", f"forceRefresh 后应为 full，实际: {data['updateMode']}")
    check(data["defCount"] > 0, "真实数据 defCount 应大于 0")
    check(data["loadedContentPackCounts"]["game"] >= 1, "游戏内容包数应 >= 1")
    check(data["typeCount"] > 0, "typeCount 应大于 0")
    check(str(data["cachePath"]).endswith("defdb.db"), "cachePath 应指向 defdb.db")
    print(f"[ok] initialize_def_database(forceRefresh=true) updateMode={data['updateMode']} "
          f"defCount={data['defCount']} db={format_bytes(data.get('databaseSizeBytes'))} "
          f"服务端buildDurationMs={data['buildDurationMs']} "
          f"阶段[{format_timings(data)}] 墙钟={ms_full:.0f}ms")

    # --- 初始化：缓存命中（同一进程内再次调用；verbose=true 显示服务端各阶段耗时）---
    (data2, ms_hit) = measure("initialize() 缓存命中(cache-hit)", perf,
                              lambda: ok(call_tool(client, "initialize_def_database", {"verbose": True}),
                                         "initialize_def_database"))
    check(data2["updateMode"] == "cache-hit", f"二次初始化应为 cache-hit，实际: {data2['updateMode']}")
    check(ms_hit < ms_full, f"cache-hit 应快于 full（full={ms_full:.0f}ms, hit={ms_hit:.0f}ms）")
    print(f"[ok] initialize_def_database（cache-hit）服务端buildDurationMs={data2['buildDurationMs']} "
          f"db={format_bytes(data2.get('databaseSizeBytes'))} "
          f"阶段[{format_timings(data2)}] 墙钟={ms_hit:.0f}ms，加速比={ms_full / ms_hit:.1f}x")

    # --- 原版内容包（source=Game）冒烟：search_mods / list_mods / get_mod_info ---
    # 原版 Core 与官方 DLC 与 mod 形式相同，三者均应按名称解析到游戏本体内容包。
    (sm, ms_sm) = measure('search_mods(query="core", limit=20) 含原版内容包', perf,
                          lambda: ok(call_tool(client, "search_mods",
                                               {"query": "core", "limit": 20}), "search_mods"))
    core_hit = next((r for r in (sm.get("mods") or [])
                     if r.get("source") == "Game" and r.get("directoryName") == "Core"), None)
    check(core_hit is not None, "search_mods(core) 应命中原版 Core（source=Game）")
    check(str(core_hit.get("packageId")).lower() == "ludeon.rimworld",
          f"Core 的 packageId 应为 ludeon.rimworld（忽略大小写），实际: {core_hit.get('packageId')}")
    check(core_hit.get("matchScore") == 100, f"目录名精确匹配 Core 得分应为 100，实际: {core_hit.get('matchScore')}")
    print(f"[ok] search_mods(query=core) 命中原版 Core（source=Game, packageId={core_hit['packageId']}）耗时={ms_sm:.0f}ms")

    (lm, ms_lm) = measure("list_mods(includeInactive, verbose) 含原版内容包", perf,
                          lambda: ok(call_tool(client, "list_mods",
                                               {"includeInactive": True, "verbose": True}), "list_mods"))
    game_packs = [m for m in (lm.get("mods") or []) if m.get("source") == "Game"]
    check(any(str(m.get("packageId")).lower() == "ludeon.rimworld" for m in game_packs),
          "list_mods 应包含原版 Core（ludeon.rimworld, source=Game）")
    check(game_packs and all(m.get("directoryName") and m.get("path") for m in game_packs),
          "list_mods 的游戏内容包条目应含 directoryName 与 path")
    print(f"[ok] list_mods 含 {len(game_packs)} 个游戏本体内容包（source=Game），耗时={ms_lm:.0f}ms")

    (am, ms_am) = measure('get_mod_info(mod="Core") 原版特殊响应', perf,
                          lambda: ok(call_tool(client, "get_mod_info", {"mod": "Core"}),
                                     "get_mod_info"))
    check(am.get("kind") == "game_content_pack",
          f"get_mod_info(Core) 应返回 kind=game_content_pack，实际: {am.get('kind')}")
    check(am.get("mod", {}).get("source") == "Game", "特殊响应的 mod.source 应为 Game")
    check(am.get("managedDir") and os.path.isdir(am["managedDir"]),
          f"特殊响应应含存在的 managedDir，实际: {am.get('managedDir')}")
    check(am.get("assemblyFile") == "Assembly-CSharp.dll",
          f"特殊响应 assemblyFile 应为 Assembly-CSharp.dll，实际: {am.get('assemblyFile')}")
    asm_paths = am.get("assemblies") or []
    check(any(Path(p).name == "Assembly-CSharp.dll" for p in asm_paths),
          f"特殊响应 assemblies 应含 Assembly-CSharp.dll，实际: {asm_paths[:5]}")
    check(am.get("count") == len(asm_paths), "特殊响应 count 应与 assemblies 长度一致")
    print(f"[ok] get_mod_info(Core) kind=game_content_pack managedDir={am['managedDir']} "
          f"assemblies={am['count']} 个 耗时={ms_am:.0f}ms")

    if test_inactive:
        # --- 含未激活内容测试（性能优化：整个流程仅保留一次含未激活构建）---
        # 注：includeInactive↔仅激活 相互切换均为全量/文件级增量重建（指纹不同），无法重复做
        # warm 对比而不超时；此处从「仅激活」缓存增量加入未激活文件（一次重构建），随后验证
        # 查询隔离与含未激活状态缓存命中。
        (d_inc_mode, ms_iso) = (None, 0.0)
        act_l = act_w = inact_l = inact_w = 0

        # --- 激活/未激活 mod 拆分（list_mods 快照，供观察与隔离断言基准）---
        # 注：无 packageId 的 mod 在 list_mods 中 isActive=false，但 Def 数据库按游戏语义视为激活，
        # 因此下方拆解数仅供观察。
        mods_payload = ok(call_tool(client, "list_mods", {"includeInactive": True, "verbose": True}), "list_mods")
        mods = mods_payload.get("mods") or []
        act_l = sum(1 for m in mods if m.get("isActive") and m.get("source") == "Local")
        act_w = sum(1 for m in mods if m.get("isActive") and m.get("source") == "Workshop")
        inact_l = sum(1 for m in mods if not m.get("isActive") and m.get("source") == "Local")
        inact_w = sum(1 for m in mods if not m.get("isActive") and m.get("source") == "Workshop")

        # --- 含未激活构建（forceRefresh 全量，单次约 30-40s；已验证全量路径可靠）---
        # 注：不采用「从仅激活缓存做文件级增量」——本机未激活 mod 文件达 3 万+，增量重建
        # （逐文件删/插 + 重算索引）当前耗时远超全量构建，故此处直接 forceRefresh 全量构建。
        # 构建后 SQLite 缓存即含未激活内容；随后查询仍应只返回已激活内容（隔离验证）。
        # 超时 90s：C# 侧性能测试同样以 90s 为看门狗；挂起时服务端 [perf] 阶段日志定位具体阶段。
        (inc, ms_inc) = measure("includeInactive 构建（含未激活）", perf,
                                lambda: ok(call_tool(client, "initialize_def_database",
                                                     {"includeInactive": True, "forceRefresh": True,
                                                      "verbose": True}, timeout=90),
                                           "initialize_def_database(includeInactive=true)"))
        inc_count = inc["defCount"]
        # 默认查询路径应仍只返回已激活内容（不泄漏未激活 mod）；显式 includeInactive=true 才读取含未激活库。
        (d_inc_mode, ms_iso) = measure(f"默认查询隔离 get_def_data(defName={KNOWN_DEF})", perf,
                                       lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                                  "get_def_data(includeInactive 后查询)"))

        # --- includeInactive=true 查询验证（复用刚构建的含未激活库，成本低）---
        (d_qt, ms_qt_def) = measure("默认查询 list_def_types", perf,
                                    lambda: ok(call_tool(client, "list_def_types", {}),
                                               "list_def_types(默认)"))
        (d_inc_qt, ms_qt_inc) = measure("查询 includeInactive=true list_def_types", perf,
                                        lambda: ok(call_tool(client, "list_def_types",
                                                             {"includeInactive": True}),
                                                   "list_def_types(includeInactive=true)"))
        check(d_inc_qt.get("total", 0) >= d_qt.get("total", 0),
              f"includeInactive=true 类型数({d_inc_qt.get('total')}) 应 >= 默认({d_qt.get('total')})")
        d_inc_knife = ok(call_tool(client, "get_def_data",
                                   {"defName": KNOWN_DEF, "includeInactive": True}),
                         "get_def_data(includeInactive=true)")
        check(d_inc_knife.get("label") == d_inc_mode.get("label"),
              "includeInactive=true 查询激活 def 结果应与默认一致")
        print(f"[ok] includeInactive=true 查询：类型 {d_qt.get('total')} → {d_inc_qt.get('total')} "
              f"（耗时={ms_qt_def:.0f}ms/{ms_qt_inc:.0f}ms）")
        print(f"[ok] includeInactive 构建 updateMode={inc['updateMode']} defCount={inc_count} "
              f"db={format_bytes(inc.get('databaseSizeBytes'))} "
              f"服务端buildDurationMs={inc['buildDurationMs']} 阶段[{format_timings(inc)}] 墙钟={ms_inc:.0f}ms")

        # --- 激活/未激活拆分对比（仅激活 full vs 含未激活，各一次构建）---
        # 仅激活的 defCount 应不超过含未激活的 defCount（存在未激活内容时严格更小）。
        check(data["defCount"] <= inc_count,
              f"仅激活 defCount({data['defCount']}) 应 <= 含未激活({inc_count})")
        print(f"[ok] mod 拆分：激活 local={act_l} workshop={act_w}，未激活 local={inact_l} workshop={inact_w}")
        for tag, st, ms in (("仅激活", data, ms_full), ("含未激活", inc, ms_inc)):
            print(f"     {tag}: def={st['defCount']} tpl={st['templateCount']} patch={st['patchOperationCount']} "
                  f"patchFile={st['patchFileCount']} type={st['typeCount']} packs={st['loadedContentPackCounts']} "
                  f"db={format_bytes(st.get('databaseSizeBytes'))} "
                  f"构建={ms:.0f}ms(服务端{st['buildDurationMs']}ms)")
        d_def = inc_count - data["defCount"]
        d_tpl = inc["templateCount"] - data["templateCount"]
        d_patch = inc["patchOperationCount"] - data["patchOperationCount"]
        d_type = inc["typeCount"] - data["typeCount"]
        d_ms = ms_inc - ms_full
        print(f"     未激活增量: def+{d_def} tpl+{d_tpl} patch+{d_patch} type+{d_type} 构建+{d_ms:.0f}ms"
              + (f"（+{d_ms / ms_full * 100:.0f}%）" if ms_full > 0 else ""))
        if data["defCount"] < inc_count:
            print(f"[ok] includeInactive 差异：仅激活 {data['defCount']} < 含未激活 {inc_count}（本机存在未激活内容）")

        # 查询隔离对比：includeInactive=true 前后默认查询同一 def，结果必须完全一致（默认查询仅激活）。
        (d_act, ms_cmp) = measure(f"查询隔离对比 get_def_data(defName={KNOWN_DEF})", perf,
                                  lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}),
                                             "get_def_data(仅激活后查询)"))
        check(d_act.get("label") == d_inc_mode.get("label")
              and d_act.get("parentName") == d_inc_mode.get("parentName")
              and d_act.get("mod") == d_inc_mode.get("mod"),
              "includeInactive=true 后默认查询结果应与仅激活一致（默认查询只查已激活内容）")
        print(f"[ok] 查询隔离：includeInactive=true 初始化后，默认查询仍只返回已激活内容（耗时={ms_iso:.0f}ms/{ms_cmp:.0f}ms）")
    else:
        print("[info] 未激活 mod 测试已跳过（默认关闭，仅测已激活内容）。"
              "如需含未激活的全量构建与性能拆分，请显式传入 --test-inactive（耗时高）。")

    # --- get_def_data（defName 模式）---
    (d, ms) = measure(f"get_def_data(defName={KNOWN_DEF})", perf,
                      lambda: ok(call_tool(client, "get_def_data", {"defName": KNOWN_DEF}), "get_def_data(defName)"))
    check(d["type"] == "ThingDef", f"类型应为 ThingDef，实际: {d.get('type')}")
    check(d.get("parentName"), "应解析出 parentName")
    check(isinstance(d.get("parentChain"), list) and len(d["parentChain"]) > 0, "parentChain 应非空")
    check(isinstance(d.get("inheritanceDepth"), int), "inheritanceDepth 应为整数")
    check(d.get("mod"), "应返回来源 mod（包名 (Source)）")
    check(d.get("filePath"), "应返回 filePath")
    check(isinstance(d.get("patchCount"), int) and isinstance(d.get("typeLevelPatchCount"), int), "patchCount 应为整数")
    check(d.get("xml") and "<ThingDef" in d["xml"], "xml 应为合并后的完整 Def XML")
    print(f"[ok] get_def_data(defName={KNOWN_DEF}) parentName={d['parentName']} "
          f"depth={d['inheritanceDepth']} label={d.get('label')} patchCount={d['patchCount']} "
          f"typeLevel={d['typeLevelPatchCount']} 耗时={ms:.0f}ms")

    # --- get_def_template（用 defName 的父节点名动态推导，保证真实数据可用）---
    parent_name = d["parentName"]
    (t, ms) = measure(f"get_def_template(name={parent_name})", perf,
                      lambda: ok(call_tool(client, "get_def_template", {"name": parent_name}), "get_def_template(name)"))
    check(t["count"] >= 1, f"模板 {parent_name} 应至少 1 个")
    check(t["templates"][0]["name"] == parent_name, "模板 name 应匹配")
    check(t["templates"][0].get("xml"), "模板 xml 应为未继承原始 XML")
    print(f"[ok] get_def_template(name={parent_name}) count={t['count']} 耗时={ms:.0f}ms")

    # --- get_def_data 错误路径 ---
    (e, _) = measure("get_def_data(defName=不存在) 错误路径", perf,
                     lambda: call_tool(client, "get_def_data", {"defName": "NoSuchDef_ShouldNotExist"}))
    check(e["status"] == "error" and e["error"]["code"] == "def_not_found",
          f"不存在 defName 应返回 def_not_found，实际: {e.get('error', {}).get('code')}")
    print("[ok] get_def_data（def_not_found 错误路径）")

    # --- get_def_patches ---
    (p, ms) = measure(f"get_def_patches(defName={KNOWN_DEF})", perf,
                      lambda: ok(call_tool(client, "get_def_patches",
                                           {"defName": KNOWN_DEF}),
                                 "get_def_patches"))
    check(isinstance(p["total"], int) and p["total"] >= 0, "total 应为非负整数")
    check(isinstance(p["typeLevelCount"], int), "typeLevelCount 应为整数")
    for item in p["patches"]:
        check(item.get("operation"), "补丁应含 operation")
        check(isinstance(item.get("xpaths"), list), "补丁应含 xpaths 列表")
        check(item.get("matchLevel") in ("defName", "type"), "matchLevel 应为 defName/type")
        check(item.get("xml"), "补丁应含 xml")
    print(f"[ok] get_def_patches(defName={KNOWN_DEF}) total={p['total']} "
          f"defName级={p['defNameLevelCount']} type级={p['typeLevelCount']} "
          f"remaining={p.get('remaining')} 耗时={ms:.0f}ms")

    # --- search_defs：非正则（统一内存线性扫描路径）---
    (s, ms_sql) = measure('search_defs(query="knife") 非正则/内存', perf,
                          lambda: ok(call_tool(client, "search_defs", {"query": "knife"}), "search_defs"))
    check(s["totalMatches"] >= 1, f"搜索 knife 应至少 1 个匹配，实际: {s['totalMatches']}")
    check(any(r["defName"] == KNOWN_DEF for r in s["results"]), f"结果应含 {KNOWN_DEF}")
    check(isinstance(s.get("remaining"), int) and 0 <= s["remaining"] <= s["totalMatches"],
          f"search_defs remaining 应为 [0, totalMatches] 的整数，实际: {s.get('remaining')}")
    print(f"[ok] search_defs(query=knife) totalMatches={s['totalMatches']} remaining={s['remaining']} 耗时={ms_sql:.0f}ms")

    # --- search_defs：正则（内存路径，与普通文本模式对比）---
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
    xpath_perf_queries(client, perf, d["mod"].split(" (", 1)[0])

    # --- search_def_templates：轻量冒烟（Name 文本搜索）---
    (st, ms_st) = measure('search_def_templates(query="Base")', perf,
                          lambda: ok(call_tool(client, "search_def_templates", {"query": "Base"}),
                                     "search_def_templates"))
    check(isinstance(st.get("count"), int) and st.get("count", 0) >= 0,
          "search_def_templates count 应为非负整数")
    check(isinstance(st.get("totalMatches"), int) and st.get("totalMatches", 0) >= 0,
          "search_def_templates totalMatches 应为非负整数")
    print(f"[ok] search_def_templates(query=Base) count={st.get('count')} "
          f"totalMatches={st.get('totalMatches')} 耗时={ms_st:.0f}ms")

    # --- list_defs_by_type ---
    (l, ms) = measure('list_defs_by_type(type=ThingDef, limit=5)', perf,
                      lambda: ok(call_tool(client, "list_defs_by_type",
                                           {"type": "ThingDef", "limit": 5}), "list_defs_by_type"))
    check(l["total"] > 0, "ThingDef 类型 total 应大于 0")
    check(l["count"] == 5 and len(l["defNames"]) == 5, "limit=5 应返回 5 个 defName")
    check(all(isinstance(n, str) and n for n in l["defNames"]), "defNames 应为非空字符串列表")
    print(f"[ok] list_defs_by_type(type=ThingDef, limit=5) total={l['total']} 耗时={ms:.0f}ms")

    # --- list_def_types ---
    (lt, ms_lt) = measure("list_def_types", perf,
                          lambda: ok(call_tool(client, "list_def_types"), "list_def_types"))
    check(isinstance(lt.get("types"), list) and len(lt["types"]) >= 1,
          "list_def_types 应返回至少 1 个 Def 类型")
    check(lt["total"] == len(lt["types"]) and lt["count"] == len(lt["types"]),
          "list_def_types 未分页时 count/total 应等于 types 长度")
    check(all(isinstance(t, str) and t for t in lt["types"]), "types 应为非空字符串列表")
    check("ThingDef" in lt["types"], f"list_def_types 应包含 ThingDef，实际: {lt['types']}")
    # mod 过滤：仅保留存在该来源有效 Def 的类型（Core 至少含 ThingDef）。
    (lt_mod, ms_ltm) = measure('list_def_types(mod="ludeon.rimworld")', perf,
                               lambda: ok(call_tool(client, "list_def_types",
                                                    {"mod": "ludeon.rimworld"}), "list_def_types(mod)"))
    check("ThingDef" in lt_mod["types"] and lt_mod["total"] <= lt["total"],
          f"list_def_types(mod=Core) 应包含 ThingDef 且 total<=全部，实际: {lt_mod['types']}")
    print(f"[ok] list_def_types types={lt['types']} total={lt['total']} 耗时={ms_lt:.0f}ms "
          f"(mod=Core total={lt_mod['total']} 耗时={ms_ltm:.0f}ms)")

    # --- 阶段三：本地化（语言）冒烟 ---
    (langs, ms) = measure("list_languages", perf,
                          lambda: ok(call_tool(client, "list_languages"), "list_languages"))
    check(isinstance(langs.get("languages"), list) and len(langs["languages"]) >= 1,
          "list_languages 应返回至少 1 个语言")
    check(langs.get("activeLanguage"), "list_languages 应返回激活语言")
    check(any(l == "English" for l in langs["languages"]), "已加载语言应包含 English（默认语言）")
    # 1.5+ 官方语言为 Languages/*.tar（语言目录内归档）；friendlyNameEnglish 来自归档内 LanguageInfo.xml。
    check(langs.get("count", 0) >= 10, "已加载语言应含 10+ 个（含 tar 官方语言包）")
    check(any(l == "Simplified Chinese" for l in langs["languages"]),
          "已加载语言应包含官方简体中文（tar 语言包，friendlyNameEnglish=Simplified Chinese）")
    print(f"[ok] list_languages languages={langs['languages']} active={langs['activeLanguage']} 耗时={ms:.0f}ms")

    # list_languages 的 mod 过滤：Core（ludeon.rimworld）应至少含 English（仅保留含该来源语言目录的语言）。
    (langs_core, ms_core) = measure('list_languages(mod="ludeon.rimworld")', perf,
                                    lambda: ok(call_tool(client, "list_languages",
                                                         {"mod": "ludeon.rimworld"}), "list_languages(mod)"))
    check(isinstance(langs_core.get("languages"), list) and len(langs_core["languages"]) >= 1,
          "list_languages(mod=Core) 应返回至少 1 个语言")
    check("English" in langs_core["languages"],
          f"list_languages(mod=Core) 应包含 English，实际: {langs_core['languages']}")
    check(langs_core["count"] <= langs["count"],
          f"list_languages(mod=Core) count 应 <= 全部（{langs['count']}），实际: {langs_core['count']}")
    check(langs_core.get("activeLanguage") == langs.get("activeLanguage"),
          "list_languages(mod=Core) 激活语言应与未过滤一致")
    # 无效 mod → mod_not_found。
    e_ll = call_tool(client, "list_languages", {"mod": "NoSuchPack"})
    check(e_ll["status"] == "error" and e_ll["error"]["code"] == "mod_not_found",
          f"list_languages(未知 mod) 应返回 mod_not_found，实际: {e_ll.get('error', {}).get('code')}")
    print(f"[ok] list_languages(mod=Core) count={langs_core['count']} 耗时={ms_core:.0f}ms "
          f"(mod_not_found 错误路径通过)")

    # find_translation：Core English Keyed 的常见键 "OK"（默认 Keyed）。
    (k, ms) = measure('find_translation(query="OK", language="English")', perf,
                      lambda: ok(call_tool(client, "find_translation",
                                           {"query": "OK", "language": "English"}), "find_translation(keyed)"))
    check(k["totalMatches"] >= 1, "English Keyed 中应能匹配到 OK")
    km = k["matches"][0]
    check(km.get("key") and km.get("filePath") and km.get("mod"),
          "find_translation 条目应含 key/filePath/mod")
    print(f"[ok] find_translation(OK) kind={k.get('kind')} totalMatches={k['totalMatches']} 首条 key={km['key']} "
          f"filePath={km['filePath']} 耗时={ms:.0f}ms")

    # find_translation：DefInjected 注入翻译（defInjected=true；用激活语言。部分安装的默认语言可能只有
    # 少量 DefInjected，故命中数不强制 >=1，仅在有匹配时校验字段）。
    (di2, ms) = measure('find_translation(query="description", defInjected=true)', perf,
                        lambda: ok(call_tool(client, "find_translation",
                                             {"query": "description", "defInjected": True}),
                                   "find_translation(defInjected)"))
    check(di2.get("kind") == "defInjected" and "matches" in di2,
          "find_translation(defInjected) 应返回 kind=defInjected 与 matches")
    if di2["totalMatches"] >= 1:
        dm = di2["matches"][0]
        check(dm.get("defName") and dm.get("defType") and dm.get("field") and dm.get("value"),
              "find_translation(defInjected) 条目应含 defName/defType/field/value")
    print(f"[ok] find_translation(defInjected) kind={di2.get('kind')} totalMatches={di2['totalMatches']} "
          f"耗时={ms:.0f}ms")

    # find_translation：游戏本体 tar 语言包（1.5+ 官方语言为 Languages/*.tar）应可命中。
    # 简体中文官方包 Keyed/Alerts.xml 的 ClickToJumpToProblem 值为 "转至事件发生地点"。
    (tar_k, ms_tar) = measure('find_translation(query="转至事件发生地点", language="Simplified Chinese")', perf,
                              lambda: ok(call_tool(client, "find_translation",
                                                   {"query": "转至事件发生地点", "language": "Simplified Chinese"}),
                                         "find_translation(tar keyed)"))
    check(tar_k["totalMatches"] >= 1, "tar 官方语言 Keyed 应能匹配到转至事件发生地点")
    tkm = tar_k["matches"][0]
    check(tkm.get("filePath") and ".tar!/" in tkm["filePath"],
          "tar 语言条目 filePath 应包含 .tar!/ 虚拟路径标记")
    print(f"[ok] find_translation(转至事件发生地点, Simplified Chinese) total={tar_k['totalMatches']} "
          f"filePath={tkm.get('filePath')} 耗时={ms_tar:.0f}ms")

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

    # --- 惰性加载：非默认(English)/非激活语言按需加载 ---
    # 惰性加载后仅「默认语言 + 激活语言（Prefs）」在构建时预载入内存索引并落库；其余语言
    # 首次查询时合并（同进程用保留贡献，零 I/O）。此处选一个既非 English 也非激活语言的语言验证。
    active_name = langs["activeLanguage"]
    lazy_candidates = [l for l in langs["languages"] if l != "English" and l != active_name]
    lazy_lang = lazy_candidates[0] if lazy_candidates else None
    if lazy_lang is None:
        print("[info] 语言集合仅含默认/激活语言，跳过惰性加载冒烟（无第三语言）")
    else:
        (ll, ms_ll) = measure(f'find_translation(query="OK", language={lazy_lang}) 惰性加载(同进程)', perf,
                              lambda: ok(call_tool(client, "find_translation",
                                                   {"query": "OK", "language": lazy_lang}),
                                         "find_translation(惰性语言)"))
        check(ll["totalMatches"] >= 1,
              f"惰性语言 {lazy_lang} 应能查询到 OK，实际 total={ll['totalMatches']}")
        check(ll["matches"][0].get("filePath"), f"惰性语言 {lazy_lang} 条目应含 filePath")
        print(f"[ok] 惰性加载（同进程）：{lazy_lang}（非默认/非激活）首次查询 "
              f"total={ll['totalMatches']} 耗时={ms_ll:.0f}ms")
        (_, ms_ll2) = measure(f'find_translation(query="OK", language={lazy_lang}) 再次(内存命中)', perf,
                              lambda: ok(call_tool(client, "find_translation",
                                                   {"query": "OK", "language": lazy_lang}),
                                         "find_translation(惰性语言再次)"))
        print(f"[ok] 惰性语言 {lazy_lang} 二次查询 耗时={ms_ll2:.0f}ms（应内存命中）")

    if test_inactive:
        # 60s 总耗时约束：含未激活测试不再写回仅激活缓存（写回需删除数十万行，约 10s+），
        # 会话二一并跳过（懒加载 cache-hit 场景由默认模式覆盖）。含未激活隔离语义已由上文覆盖。
        print("[info] --test-inactive 下为满足 60s 总耗时，跳过会话二（懒加载 cache-hit 由默认模式覆盖）")

    return d, lazy_lang  # 供会话二对比（d = def 数据；lazy_lang = 惰性加载语言名）


def session_restart_lazy_load(exe_path: Path, cache_dir: Path, prev_parent_name: str, test_inactive: bool,
                              lazy_lang: str | None = None) -> list[tuple[str, float]]:
    """会话二：重启新进程，不经 initialize 直接查询（懒加载，应走缓存命中）。

    test_inactive=true 时会话一结束时已写回「仅激活」缓存（60s 总耗时约束下避免
    「缓存含未激活 → 懒加载仅激活」的二次重构建；该隔离语义由会话一查询隔离覆盖），
    懒加载为纯 cache-hit；关闭时同为纯 cache-hit。
    lazy_lang 非空时额外验证「重启后惰性加载」：缓存仅落默认+激活两语言，非预载语言
    首次查询走按需重解析（ReparseLanguage 路径）。返回会话二耗时表。"""
    print("\n--- 会话二：重启后懒加载（缓存命中 + 查询一次到位）---")
    proc, stderr_lines = start_real_server(exe_path, cache_dir)
    t_start = time.perf_counter()
    client = McpClient(proc)
    handshake(client)
    startup_ms = (time.perf_counter() - t_start) * 1000
    try:
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 14, f"tools/list 应返回 14 个工具，实际 {len(tools)}")

        # 预热：首个 tools/call 会吸收进程一次性开销（DI 解析/反射/原生库加载等），单独测量以便隔离。
        perf: list[tuple[str, float]] = []
        (_, ms_warm) = measure("首请求预热 get_game_info", perf,
                               lambda: ok(call_tool(client, "get_game_info"), "get_game_info"))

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

        # 惰性加载（重启后）：缓存仅落默认+激活语言，非预载语言首次查询走按需重解析。
        if lazy_lang:
            (ll, ms_lazy) = measure(f"重启后惰性 find_translation(query=OK, language={lazy_lang})", perf,
                                    lambda: ok(call_tool(client, "find_translation",
                                                         {"query": "OK", "language": lazy_lang}),
                                               "find_translation(重启后惰性语言)"))
            check(ll["totalMatches"] >= 1,
                  f"重启后惰性语言 {lazy_lang} 应能查询到 OK，实际 total={ll['totalMatches']}")
            check(ll["matches"][0].get("filePath"), f"重启后惰性语言 {lazy_lang} 条目应含 filePath")
            print(f"[ok] 重启后惰性加载 {lazy_lang} total={ll['totalMatches']} 耗时={ms_lazy:.0f}ms"
                  f"（ReparseLanguage：缓存仅预载默认+激活，其余按需重解析）")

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
    total = sum(ms for _, ms in perf)
    print(f"  {'-' * min(width, 40)}")
    print(f"  {'明细项耗时合计（近似）':<{width}}  {total:8.0f} ms")
    # 关键对比项。
    by = dict(perf)
    full = by.get("forceRefresh 仅激活(warm) 全量构建")
    all_w = by.get("forceRefresh 含未激活(warm) 全量构建") or by.get("includeInactive 构建（含未激活）")
    hit = by.get("initialize() 缓存命中(cache-hit)")
    if full and hit:
        print(f"  -> 缓存命中加速比: {full / hit:.1f}x（full {full:.0f}ms → cache-hit {hit:.0f}ms）")
    if full and all_w:
        print(f"  -> 含未激活构建增量: +{all_w - full:.0f}ms（{all_w:.0f}ms vs 仅激活 {full:.0f}ms）")
    sql = by.get('search_defs(query="knife") 非正则/内存')
    re_ = by.get('search_defs(query="^Melee", regex=true) 正则/内存')
    if sql and re_:
        print(f"  -> 搜索对比（不同查询，仅供参考）: 普通文本 {sql:.0f}ms vs 正则 {re_:.0f}ms")
    print("=" * 40)


def run_real_smoke(exe: Path, cache_dir_arg: str | None, keep_cache: bool, test_inactive: bool, tmp_root: Path) -> int:
    """真实环境冒烟 + 性能检测。返回退出码（0 成功 / 1 失败）。"""
    print("=== 真实环境冒烟（只读 + 性能检测）===")
    if test_inactive:
        # 耗时高提示：显式开启未激活测试时提醒，避免随意运行。
        print("⚠ 已开启 --test-inactive：将构建含未激活 mod 的数据库（本机可能存在成百上千个"
              "订阅未启用的创意工坊 mod），全量构建与模式切换耗时可达数十秒。")
    else:
        print("[info] 未激活 mod 测试默认关闭，仅测已激活内容；如需含未激活的性能拆分，"
              "请显式传入 --test-inactive（耗时高）。")
    # 游戏目录/创意工坊目录不在此处解析：由服务器自动探测，握手后通过 get_game_info 验证。

    base = Path(tempfile.mkdtemp(prefix="rimworld-real-smoke-", dir=tmp_root))
    cache_dir = Path(cache_dir_arg).resolve() if cache_dir_arg else base / "cache"
    cache_dir.mkdir(parents=True, exist_ok=True)
    print(f"SQLite 缓存目录: {cache_dir}（{'保留' if keep_cache else '结束后删除'}）\n")

    proc = None
    stderr_lines: list[str] = []
    perf: list[tuple[str, float]] = []
    t_run = time.perf_counter()  # 真实环境冒烟总耗时计时起点（含两个会话）
    try:
        # 会话一：全量构建 → 缓存命中 → 查询。
        t_sess1 = t_run
        proc, stderr_lines = start_real_server(exe, cache_dir)
        client = McpClient(proc)
        handshake(client)
        tools = client.request("tools/list").get("tools", [])
        check(len(tools) == 14, f"tools/list 应返回 14 个工具，实际 {len(tools)}")
        print(f"[ok] MCP 握手完成，tools/list 返回 {len(tools)} 个工具")

        # 自动探测验证：未传 --game-dir/--workshop-dir，get_game_info 应定位到有效游戏目录，
        # 且 detectionSource 为自动探测来源（非 command-line-arg）。
        gi = ok(call_tool(client, "get_game_info"), "get_game_info")
        auto_sources = {"steam-registry", "steam-root-override", "default-path"}
        check(gi.get("gameDir") and os.path.isdir(gi["gameDir"]),
              f"自动探测应定位到存在的游戏目录，实际: {gi.get('gameDir')!r}")
        check(gi.get("detectionSource") in auto_sources,
              f"detectionSource 应为自动探测来源 {sorted(auto_sources)}，实际: {gi.get('detectionSource')!r}")
        check(gi.get("userData") and gi["userData"].get("userDataDir"),
              f"get_game_info 应返回用户数据目录 userData.userDataDir，实际: {gi.get('userData')!r}")
        workshop_dir = gi.get("workshopDir")
        if workshop_dir:
            check(os.path.isdir(workshop_dir), f"自动探测的 workshopDir 应存在: {workshop_dir}")
        print(f"[ok] 自动探测生效：detectionSource={gi.get('detectionSource')}")
        print(f"使用游戏目录: {gi['gameDir']}")
        print(f"使用创意工坊: {workshop_dir or '（未找到，跳过）'}")

        print("\n--- 会话一：初始化与查询 ---")
        prev, lazy_lang = session_initialize_and_queries(client, perf, test_inactive)
        t_sess1_end = time.perf_counter()

        # 结束会话一。
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
        proc = None

        # 会话二：重启后懒加载（缓存命中）。
        if test_inactive:
            # 60s 总耗时约束：--test-inactive 时跳过会话二（需先写回仅激活缓存约 10s+；
            # 懒加载 cache-hit 场景已由默认模式与会话一 data2 cache-hit 覆盖）。
            print("\n--- 会话二：跳过（--test-inactive 下为满足 60s 总耗时）---")
            t_sess2 = time.perf_counter()
            perf2 = []
            t_sess2_end = time.perf_counter()
        else:
            t_sess2 = time.perf_counter()
            perf2 = session_restart_lazy_load(exe, cache_dir, prev["parentName"], test_inactive, lazy_lang)
            perf.extend(perf2)
            t_sess2_end = time.perf_counter()

        sess1_ms = (t_sess1_end - t_sess1) * 1000
        sess2_ms = (t_sess2_end - t_sess2) * 1000
        total_ms = (t_sess2_end - t_run) * 1000
        print("\n===== 总耗时（真实环境冒烟）=====")
        print(f"  会话一（初始化与查询）: {sess1_ms / 1000:6.1f}s（{sess1_ms:6.0f}ms）")
        print(f"  会话二（重启后懒加载）: {sess2_ms / 1000:6.1f}s（{sess2_ms:6.0f}ms）")
        print(f"  合计:                  {total_ms / 1000:6.1f}s（{total_ms:6.0f}ms）")
        print_perf(perf)
        print("\n真实环境冒烟测试全部通过 ✓")
        return 0
    except CheckFailed as ex:
        print(f"\n真实环境冒烟测试失败 ✗: {ex}", file=sys.stderr)
        if stderr_lines:
            print("--- 服务器 stderr [perf] 阶段日志（挂起/超时时定位耗时阶段）---", file=sys.stderr)
            print("\n".join(l for l in stderr_lines if "[perf]" in l) or "（无 [perf] 日志）", file=sys.stderr)
            print("--- 服务器 stderr（最近 20 行）---", file=sys.stderr)
            print("\n".join(stderr_lines[-20:]), file=sys.stderr)
        return 1
    except Exception as ex:
        print(f"\n真实环境冒烟测试异常 ✗: {ex!r}", file=sys.stderr)
        if stderr_lines:
            print("--- 服务器 stderr [perf] 阶段日志（挂起/超时时定位耗时阶段）---", file=sys.stderr)
            print("\n".join(l for l in stderr_lines if "[perf]" in l) or "（无 [perf] 日志）", file=sys.stderr)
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
        if not keep_cache:
            shutil.rmtree(base, ignore_errors=True)
        else:
            print(f"缓存目录已保留: {cache_dir}")


def run_offline_smoke(exe: Path, keep: bool, tmp_root: Path) -> None:
    """离线伪造目录冒烟：仅执行需要修改文件的测试（增量冒烟），失败时抛 CheckFailed。"""
    print("=== 离线冒烟（伪造目录：仅需修改文件的增量测试）===")
    base = Path(tempfile.mkdtemp(prefix="rimworld-smoke-", dir=tmp_root))
    cache_dir = base / "cache"          # 隔离 Def 数据库缓存（--def-db-cache-dir），避免污染真实 %LOCALAPPDATA%
    # 指向不存在的用户数据目录：使伪造游戏目录的 Config/ModsConfig.xml 成为唯一激活配置来源。
    user_data_dir = base / "no-user-data"
    try:
        mock = MockRimworld(base)
        run_incremental_smoke(exe, mock, cache_dir, user_data_dir)
        print("离线增量冒烟通过 ✓")
    except CheckFailed:
        if keep:
            print(f"离线冒烟临时目录已保留: {base}", file=sys.stderr)
        raise
    finally:
        if not keep:
            shutil.rmtree(base, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser(description="RimworldDataServer 冒烟测试（离线增量冒烟 + 真实环境冒烟）")
    parser.add_argument("--exe", help="RimworldDataServer.exe 路径（默认取 Release 构建产物）")
    parser.add_argument("--build", action="store_true", help="先执行 dotnet build -c Release")
    parser.add_argument("--offline-only", action="store_true",
                        help="仅执行离线增量冒烟（需修改文件的测试，不依赖游戏安装）")
    parser.add_argument("--real-only", action="store_true", help="仅执行真实环境冒烟（默认与离线增量冒烟一起执行）")
    parser.add_argument("--keep", action="store_true", help="离线冒烟失败时保留临时伪造目录")
    parser.add_argument("--cache-dir", help="真实环境 SQLite 缓存目录（默认 scripts 下临时目录）")
    parser.add_argument("--keep-cache", action="store_true", help="真实环境结束时保留缓存目录（复跑可观察 cache-hit）")
    parser.add_argument("--tmp-dir", help="临时目录父目录（离线伪造目录 / 真实环境缓存默认置于 scripts 目录）")
    parser.add_argument("--test-inactive", action="store_true",
                        help="真实环境启用未激活 mod 测试：includeInactive=true 全量构建 + 激活/未激活性能拆分对比"
                             "+ 查询隔离（默认关闭；含大量未激活 mod 时耗时可达数十秒）")
    args = parser.parse_args()

    # 临时目录父目录：默认 scripts 目录，可用 --tmp-dir 覆盖。
    tmp_root = Path(args.tmp_dir).resolve() if args.tmp_dir else SCRIPTS_DIR
    tmp_root.mkdir(parents=True, exist_ok=True)

    # 终端输出同时写入 scripts/smoke_test.log（每次运行覆盖）。
    log_path = SCRIPTS_DIR / "smoke_test.log"
    log_file = open(log_path, "w", encoding="utf-8")
    _orig_out, _orig_err = sys.stdout, sys.stderr
    sys.stdout = Tee(_orig_out, log_file)
    sys.stderr = Tee(_orig_err, log_file)
    print(f"终端输出已同时写入日志: {log_path}")
    print(f"临时目录父目录: {tmp_root}")
    t_main = time.perf_counter()  # 脚本总耗时计时起点
    try:
        if args.build:
            print("正在构建 RimworldDataServer...")
            result = subprocess.run(["dotnet", "build", "RimworldDataServer.slnx", "-c", "Release"],
                                    cwd=REPO_ROOT, check=True, capture_output=True, text=True)
            if result.stdout:
                print(result.stdout, end="")
            if result.stderr:
                print(result.stderr, end="", file=sys.stderr)

        exe = Path(args.exe).resolve() if args.exe else DEFAULT_EXE.resolve()
        if not exe.exists():
            print(f"错误: 未找到 {exe}。请先构建（--build 或 dotnet build RimworldDataServer.slnx -c Release）。",
                  file=sys.stderr)
            return 1

        if not args.real_only:
            run_offline_smoke(exe, args.keep, tmp_root)
        if not args.offline_only:
            rc = run_real_smoke(exe, args.cache_dir, args.keep_cache, args.test_inactive, tmp_root)
            if rc != 0:
                return rc
        print(f"\n冒烟测试全部通过 ✓（脚本总耗时 {time.perf_counter() - t_main:.1f}s）")
        return 0
    except CheckFailed as ex:
        print(f"\n冒烟测试失败 ✗: {ex}（脚本总耗时 {time.perf_counter() - t_main:.1f}s）", file=sys.stderr)
        return 1
    except Exception as ex:
        print(f"\n冒烟测试异常 ✗: {ex!r}（脚本总耗时 {time.perf_counter() - t_main:.1f}s）", file=sys.stderr)
        return 1
    finally:
        # 先还原 stdout/stderr 再关闭日志，避免解释器退出时 flush 已关闭的文件。
        sys.stdout = _orig_out
        sys.stderr = _orig_err
        log_file.close()


if __name__ == "__main__":
    sys.exit(main())
