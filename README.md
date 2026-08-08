# RimworldDataServer

RimworldDataServer 是一个面向《Rimworld》的 MCP（Model Context Protocol）服务器，负责定位游戏与 mod 数据，供 [DecompilerServer](../DecompilerServer/README.md) 的 `load_assembly` 使用。

它自动完成三件事：

1. 自动定位 Rimworld 主目录与 Steam 创意工坊目录；
2. 自动扫描本地 `Mods` 目录与创意工坊中的所有 mod（解析 `About/About.xml` 的包名、读取激活状态、识别重复包名）；
3. 把结果整理成可直接喂给 `load_assembly` 的路径信息。

典型工作流：`get_game_info` / `get_user_data_dir` / `list_mods` / `search_mods` 定位目标 → `get_mod_assemblies` 拿到程序集路径 → DecompilerServer `load_assembly` 反编译分析。

> 当前为阶段一：辅助功能与框架。Def 数据搜索、本地化数据搜索将在后续阶段实现。

---

## 特性

- **自动定位**：通过 Steam 注册表（`HKCU\Software\Valve\Steam`）与 `steamapps\libraryfolders.vdf` 多库扫描，自动找到游戏目录（`steamapps\common\RimWorld`）与创意工坊目录（`steamapps\workshop\content\294100`）。
- **显式覆盖**：支持 MCP 启动参数 `--game-dir` / `--workshop-dir` 显式指定，显式路径优先于自动定位。
- **用户数据目录**：自动定位 Rimworld 用户数据目录（存档/配置/日志），如 Windows 下 `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`。
- **全量 mod 扫描**：扫描本地与创意工坊中所有含 `About/About.xml` 的 mod，解析 `packageId`、`name`，并读取 `About/PublishedFileId.txt` 得到创意工坊 id。
- **去重规则**：同一包名同时存在于本地与创意工坊时，**本地优先**；去重后仍重复的包名会被报告，查询时返回 `ambiguous_mod` 并建议改用目录名。
- **激活状态**：读取用户数据目录 `Config/ModsConfig.xml` 的 `activeMods`（无用户数据目录时回退游戏目录 `Config/ModsConfig.xml`），`list_mods` 默认只显示已激活 mod。
- **程序集发现**：递归查找 mod 内所有 `Assemblies` 目录（含 `1.4`、`1.5`、`1.6` 等版本目录）下的 `*.dll`。

## 快速开始

### 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（构建与运行）

### 构建

```bash
cd RimworldDataServer
dotnet build RimworldDataServer.slnx -c Release
```

### 配置 MCP 客户端

把 RimworldDataServer 加入 MCP 客户端配置（示例为 Claude Desktop `claude_desktop_config.json` / VS Code `.vscode/mcp.json` 等标准 JSON 配置）：

```json
{
  "mcpServers": {
    "rimworld-data": {
      "command": "D:\\tools\\rimworld-mcp\\RimworldDataServer\\bin\\Release\\net10.0\\RimworldDataServer.exe"
    }
  }
}
```

如需显式指定目录（可选），追加参数：

```json
{
  "mcpServers": {
    "rimworld-data": {
      "command": "D:\\tools\\rimworld-mcp\\RimworldDataServer\\bin\\Release\\net10.0\\RimworldDataServer.exe",
      "args": [
        "--game-dir", "D:\\SteamLibrary\\steamapps\\common\\RimWorld",
        "--workshop-dir", "D:\\SteamLibrary\\steamapps\\workshop\\content\\294100"
      ]
    }
  }
}
```

### 启动参数

| 参数 | 说明 |
|---|---|
| `--game-dir <path>` | 显式指定游戏目录，优先于自动定位 |
| `--workshop-dir <path>` | 显式指定创意工坊目录，优先于自动定位 |
| `--steam-root <path>` | 显式指定 Steam 根目录（用于库/创意工坊发现） |

只指定其中一个时，另一个目录仍走自动定位。显式路径无效会返回结构化错误，不会静默回退。

## 工具参考

### `list_mods`

列出 mod。默认只显示**已激活** mod 的包名（packageId）。

```json
// list_mods()
{ "status": "ok", "data": { "mods": ["ludeon.rimworld", "brrainz.achtung", ...], "count": 12, "activeOnly": true, "activeModsKnown": true } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `includeInactive` | `false` | 额外包含未激活的 mod |
| `verbose` | `false` | 显示完整数据（name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir、modsConfigPath） |

> 若激活状态无法判断（`Config/ModsConfig.xml` 在用户数据目录与游戏目录均不存在），默认退化为列出全部 mod，并标记 `activeModsKnown=false`。

### `search_mods`

按名称（包名 / 目录名）或正则表达式搜索 mod，按匹配程度排序，默认返回前 5 个。

```json
// search_mods({ "query": "achtung" })
{ "status": "ok", "data": {
  "query": "achtung", "regex": false,
  "mods": [{ "packageId": "brrainz.achtung", "name": "Achtung!", "directoryName": "730936602",
             "source": "Workshop", "path": "D:\\...\\730936602", "workshopId": "730936602",
             "isActive": true, "matchScore": 60 }],
  "count": 1, "totalMatches": 1 } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填） |
| `regex` | `false` | `true` 时把 `query` 当作正则表达式 |
| `limit` | `5` | 返回条数上限（1–50） |

匹配度：精确 = 100，前缀 = 80，包含 = 60。正则无效时返回错误 `invalid_regex`。

### `get_game_info`

返回游戏目录与 assemblyFile 等，可直接传给 DecompilerServer `load_assembly(gameDir, assemblyFile)`。

```json
{ "status": "ok", "data": {
  "gameDir": "D:\\SteamLibrary\\steamapps\\common\\RimWorld",
  "assemblyFile": "Assembly-CSharp.dll",
  "managedDir": "D:\\SteamLibrary\\steamapps\\common\\RimWorld\\RimWorldWin64_Data\\Managed",
  "workshopDir": "D:\\SteamLibrary\\steamapps\\workshop\\content\\294100",
  "detectionSource": "steam-registry" } }
```

`detectionSource` 取值：`command-line-arg`、`steam-root-override`、`steam-registry`、`default-path`。

### `get_user_data_dir`

返回 Rimworld 用户数据目录（存档/配置/日志）与 `Config/ModsConfig.xml` 的路径。

```json
{ "status": "ok", "data": {
  "userDataDir": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios",
  "configDir": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios\\Config",
  "modsConfigPath": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios\\Config\\ModsConfig.xml",
  "userDataExists": true, "modsConfigExists": true } }
```

按平台自动定位：Windows `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`，macOS `~/Library/Application Support/unity.Ludeon Studios.RimWorld by Ludeon Studios`，Linux `~/.config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios`。

### `get_mod_assemblies`

按 mod 的包名（packageId）或目录名解析 mod，返回其中所有程序集的绝对路径，可直接传给 `load_assembly(assemblyPath=...)`。

```json
// get_mod_assemblies({ "mod": "brrainz.achtung" })
{ "status": "ok", "data": {
  "mod": { "packageId": "brrainz.achtung", "name": "Achtung!", "directoryName": "730936602",
           "source": "Workshop", "path": "D:\\...\\730936602" },
  "assemblies": ["D:\\...\\730936602\\1.6\\Assemblies\\Achtung.dll", "..."],
  "count": 19 } }
```

错误码：

| 错误码 | 场景 |
|---|---|
| `mod_not_found` | 包名/目录名均无匹配（hints 给出相近候选） |
| `ambiguous_mod` | 传入的包名存在重复，details 列出冲突 mod 并建议改用目录名 |
| `rimworld_not_found` | 无法定位游戏目录 |

## 行为说明

- **目录定位顺序**：显式参数 → Steam 注册表 + `libraryfolders.vdf` 各库 → 常见默认路径兜底（`C:\Program Files (x86)\Steam\...` 等）。
- **用户数据目录**：按平台自动定位（Windows `AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios` 等）；激活 mod 列表读取其中 `Config/ModsConfig.xml`，该文件不存在时回退游戏目录 `Config/ModsConfig.xml`，仍不存在则激活状态未知。
- **去重键**：`packageId ?? 目录名`（忽略大小写）。同一键本地条目覆盖创意工坊条目；去重后仍有重复的键记入 `duplicates`，按该包名查询返回 `ambiguous_mod`。
- **WorkshopId**：取自 mod 的 `About/PublishedFileId.txt` 中的数字；文件缺失或内容非数字时为 `null`。
- **程序集发现**：递归枚举 mod 下所有名为 `Assemblies` 的目录（根级、`1.x` 版本目录、`Common` 等）并收集 `*.dll`，去重排序返回绝对路径。

## 开发

```bash
dotnet build RimworldDataServer.slnx -c Release
dotnet test RimworldDataServer.slnx -c Release
```

测试覆盖：目录定位（含显式参数优先）、本地优先去重、重复检测、包名/目录名解析、激活集合读取、搜索排序、程序集发现、工具层 JSON 输出。

## 后续规划

- Def 数据搜索（mod 的 `Defs` 目录）
- 本地化数据搜索（mod 的 `Languages` 目录）
