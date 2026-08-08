#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""RimworldDataServer 冒烟测试（MCP stdio 客户端）。

通过 stdio 启动 RimworldDataServer，用一个临时伪造的 Rimworld 目录作为
--game-dir / --workshop-dir，完成 MCP 握手（initialize -> notifications/initialized
-> tools/list），并逐一调用全部工具，验证返回 JSON 的结构与关键字段。

特点：
- 不依赖真实游戏安装，可离线运行；目录定位走 command-line-arg（显式路径优先）。
- mod 目录、激活配置、程序集均为脚本构造，断言结果确定。
- 说明：激活状态（isActive / 默认 list_mods 只显示激活）会受本机真实的
  用户数据目录（AppData\\LocalLow\\...\\Config\\ModsConfig.xml）影响，因此
  只做结构断言；mod 全量扫描则用 includeInactive=true 做精确断言。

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
        # 创意工坊 mod（带 PublishedFileId.txt 与版本目录程序集）。
        w = self.workshop_dir / "730936602"
        self._write(w / "About" / "About.xml", self._about("Achtung!", "brrainz.achtung"))
        self._write(w / "About" / "PublishedFileId.txt", "730936602")
        self._write(w / "1.5" / "Assemblies" / "Achtung.dll", b"")


def start_server(exe_path: Path, game_dir: Path, workshop_dir: Path) -> tuple[subprocess.Popen, list[str]]:
    cmd = [
        str(exe_path),
        "--game-dir", str(game_dir),
        "--workshop-dir", str(workshop_dir),
    ]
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
    check(gv["versionStringWithRev"] == "1.5.4104", "gameVersion.versionStringWithRev 不正确")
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
    proc = None
    try:
        mock = MockRimworld(base)
        proc, stderr_lines = start_server(exe, mock.game_dir, mock.workshop_dir)
        client = McpClient(proc)
        run_smoke(client, mock)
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
