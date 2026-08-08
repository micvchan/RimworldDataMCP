# RimworldDataServer

RimworldDataServer 是一个面向《Rimworld》的 MCP（Model Context Protocol）服务器，负责定位游戏与 mod 数据，供 [DecompilerServer](../DecompilerServer/README.md) 的 `load_assembly` 使用。

它自动完成三件事：

1. 自动定位 Rimworld 主目录与 Steam 创意工坊目录；
2. 自动扫描本地 `Mods` 目录与创意工坊中的所有 mod（解析 `About/About.xml` 的包名、读取激活状态、识别重复包名）；
3. 把结果整理成可直接喂给 `load_assembly` 的路径信息。

典型工作流：`get_game_info` / `get_user_data_dir` / `list_mods` / `search_mods` 定位目标 → `get_mod_assemblies` 拿到程序集路径 → DecompilerServer `load_assembly` 反编译分析。

> 当前为阶段一：辅助功能与框架。Def 数据搜索、本地化数据搜索将在后续阶段实现。

---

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

返回游戏目录、assemblyFile 与当前游戏版本（解析自游戏目录 `Version.txt`）等，可直接传给 DecompilerServer `load_assembly(gameDir, assemblyFile)`。

```json
{ "status": "ok", "data": {
  "gameDir": "D:\\SteamLibrary\\steamapps\\common\\RimWorld",
  "assemblyFile": "Assembly-CSharp.dll",
  "managedDir": "D:\\SteamLibrary\\steamapps\\common\\RimWorld\\RimWorldWin64_Data\\Managed",
  "workshopDir": "D:\\SteamLibrary\\steamapps\\workshop\\content\\294100",
  "detectionSource": "steam-registry",
  "gameVersion": {
    "versionString": "1.6.4871",
    "versionStringWithoutBuild": "1.6",
    "major": 1, "minor": 6, "build": 4871,
    "sourceFile": "D:\\SteamLibrary\\steamapps\\common\\RimWorld\\Version.txt" } } }
```

`detectionSource` 取值：`command-line-arg`、`steam-root-override`、`steam-registry`、`default-path`。
`gameVersion` 来自 `Version.txt`（格式 `major.minor[.build]`）；`build` 缺失时为 `null`，文件缺失或无法解析时整个 `gameVersion` 为 `null`。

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

按 mod 的包名（packageId）或目录名解析 mod，返回该 mod 在指定游戏版本下**实际会加载**的程序集（`*.dll`）绝对路径，可直接传给 `load_assembly(assemblyPath=...)`。默认按当前游戏版本（`Version.txt`）解析；`version` 可指定其他版本，`groupByVersion=true` 可按加载目录分组。

```json
// get_mod_assemblies({ "mod": "brrainz.achtung" })
{ "status": "ok", "data": {
  "mod": { "packageId": "brrainz.achtung", "name": "Achtung!", "directoryName": "730936602",
           "source": "Workshop", "path": "D:\\...\\730936602" },
  "gameVersion": { "versionString": "1.6.4871",
                   "versionStringWithoutBuild": "1.6", "major": 1, "minor": 6, "build": 4871 },
  "requestedVersion": "current",
  "resolvedVersion": "1.6",
  "assemblies": ["D:\\...\\730936602\\1.6\\Assemblies\\Achtung.dll", "..."],
  "count": 19 } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `mod` | — | mod 的包名（packageId）或目录名（必填） |
| `version` | `current` | 解析目标版本，如 `"1.6"`、`"1.5"`；省略或 `"current"` 时使用游戏当前版本（`Version.txt`） |
| `groupByVersion` | `false` | `true` 时额外返回 `groups`：按加载目录分组（每组 `folder`、`path`、`assemblies`、`count`），顺序为优先级从高到低 |

`groups` 示例（`groupByVersion=true` 时返回，`folder` 取值为版本目录名 / `Common` / `root`）：

```json
"groups": [
  { "folder": "1.6", "path": "D:\\...\\730936602\\1.6", "assemblies": ["D:\\...\\1.6\\Assemblies\\Achtung.dll"], "count": 1 },
  { "folder": "Common", "path": "D:\\...\\730936602\\Common", "assemblies": [], "count": 0 },
  { "folder": "root", "path": "D:\\...\\730936602", "assemblies": ["D:\\...\\Assemblies\\Other.dll"], "count": 1 }
]
```

**加载目录解析规则**（复刻游戏 `ModContentPack.InitLoadFolders` / `ModAssemblyHandler.ReloadAll`）：

1. **loadFolders 配置**（`<mod根>/LoadFolders.xml`，部分旧 mod 在 `About/` 下）：命中版本组时只加载配置目录，不再自动补 Common/根目录。匹配顺序：精确版本键（如 `1.6.4871`，v 前缀忽略、组名小写）→ 最高且 ≤ 目标版本的已定义版本（按字符串降序）→ `default` 组。每条 `<li>` 支持 `IfModActive` / `IfModActiveAll` / `IfModNotActive` 激活条件（逗号分隔包名，匹配忽略 `@版本` 后缀），`/` 表示根目录；列表**反向**排序（最后的 `<li>` 优先级最高）。
2. **版本目录**（无 loadFolders 配置时）：优先 `<mod根>/<major>.<minor>`（如 `1.6`）精确匹配；不存在时扫描所有 `major.minor` 形式的子目录，选**最高且 ≤ 目标版本**者；全部高于目标版本时取最小（游戏兜底行为）。
3. `Common` 共享目录：存在则加载。
4. 根目录：始终加载（优先级最低）。
5. 程序集取自各加载目录的 `Assemblies` 子目录（递归），同名相对路径**高优先级目录优先**（与游戏一致）。

加载逻辑由独立组件 `ModContentResolver`（`Services/ModContentResolver.cs`）提供，输入任意根目录 + 目标版本即可复用。

错误码：

| 错误码 | 场景 |
|---|---|
| `mod_not_found` | 包名/目录名均无匹配（hints 给出相近候选） |
| `ambiguous_mod` | 传入的包名存在重复，details 列出冲突 mod 并建议改用目录名 |
| `invalid_version` | `version` 参数不是 `major.minor` 形式 |
| `game_version_unknown` | 未传 `version` 且无法解析游戏当前版本（`Version.txt` 缺失/无效） |
| `rimworld_not_found` | 无法定位游戏目录 |

## 行为说明

- **目录定位顺序**：显式参数 → Steam 注册表 + `libraryfolders.vdf` 各库 → 常见默认路径兜底（`C:\Program Files (x86)\Steam\...` 等）。
- **用户数据目录**：按平台自动定位（Windows `AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios` 等）；激活 mod 列表读取其中 `Config/ModsConfig.xml`，该文件不存在时回退游戏目录 `Config/ModsConfig.xml`，仍不存在则激活状态未知。
- **去重键**：`packageId ?? 目录名`（忽略大小写）。同一键本地条目覆盖创意工坊条目；去重后仍有重复的键记入 `duplicates`，按该包名查询返回 `ambiguous_mod`。
- **WorkshopId**：取自 mod 的 `About/PublishedFileId.txt` 中的数字；文件缺失或内容非数字时为 `null`。
- **游戏版本**：解析 `<游戏目录>/Version.txt` 的首个非空行（格式 `major.minor[.build]`，如 `1.6.4871`），得到 `versionString` / `versionStringWithoutBuild`（即版本目录名 `major.minor`）。文件缺失或无法解析时 `gameVersion` 为 `null`。
- **按版本解析程序集**：`get_mod_assemblies` 复刻游戏加载逻辑——加载目录由 `ModContentResolver` 解析：`LoadFolders.xml` 配置优先（精确版本 → 最高 ≤ 目标 → `default`，`IfMod*` 激活条件过滤），否则按「版本目录 > Common > 根目录」自动选择；程序集取自各加载目录的 `Assemblies` 子目录（递归），同名相对路径高优先级目录优先。
- **loadFolders 配置**：读取 `<mod根>/LoadFolders.xml`（兜底 `About/LoadFolders.xml`），解析版本组与 `IfModActive`/`IfModActiveAll`/`IfModNotActive` 条件；ModsConfig.xml 无法读取（激活状态未知）时所有条件视为可加载。

## 开发

```bash
dotnet build RimworldDataServer.slnx -c Release
dotnet test RimworldDataServer.slnx -c Release
```

测试覆盖：目录定位（含显式参数优先）、游戏版本解析（Version.txt 多种格式/缺失）、本地优先去重、重复检测、包名/目录名解析、激活集合读取、搜索排序、ModContentResolver（loadFolders 解析/匹配顺序/激活条件过滤/自动目录选择/兜底/优先级去重/分组/版本覆盖/错误码）、工具层 JSON 输出。

## 后续规划

- Def 数据搜索（mod 的 `Defs` 目录）
- 本地化数据搜索（mod 的 `Languages` 目录）

---

## 阶段二：Def 数据数据库

阶段二在阶段一基础上新增 Def 数据数据库：覆盖「游戏数据 + 本地 mod + 创意工坊 mod」的全部 Def（XML），按游戏 `Verse.XmlInheritance` 语义处理 XML 继承，构建后持久化为单个 SQLite 缓存文件（`defdb.db`），支持以 XML 文件为单位的增量更新与 FTS5 搜索加速。

### 新增启动参数

| 参数 | 说明 |
|---|---|
| `--def-db-cache-dir <path>` | 指定 Def 数据库缓存目录（别名 `--defDbCacheDir`，也支持 `--def-db-cache-dir=path` 形式）。默认 `%LOCALAPPDATA%\RimworldDataServer\DefDbCache`（非 Windows 平台用对应 LocalApplicationData，不可用为空时回退临时目录），缓存文件为其中的 `defdb.db` |

### 工具参考

#### `initialize_def_database`

按目标版本构建 Def 数据库并缓存到 SQLite，返回数据库状态。默认按游戏当前版本（`Version.txt` 的 `major.minor`，如 `1.6`）构建；重复调用直接返回缓存状态（`updateMode="cache-hit"`）。查询工具在未显式初始化时也会自动构建（懒加载）。

```json
{ "status": "ok", "data": {
  "version": "1.6", "gameVersion": { "versionStringWithoutBuild": "1.6", "major": 1, "minor": 6 },
  "gamePackCount": 2, "localPackCount": 3, "workshopPackCount": 10,
  "defCount": 12000, "templateCount": 800, "patchOperationCount": 900, "patchFileCount": 60, "typeCount": 120,
  "buildDurationMs": 1200, "updateMode": "full",
  "cachePath": "C:\\Users\\...\\AppData\\Local\\RimworldDataServer\\DefDbCache\\defdb.db",
  "activeModsKnown": true } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `version` | `current` | 构建目标版本（如 `"1.6"`、`"1.5"`）；省略或 `"current"` 使用游戏当前版本 |
| `includeInactive` | `false` | 是否额外包含未激活的 mod |
| `forceRefresh` | `false` | `true` 时忽略缓存（内存与文件），重新扫描构建并重写缓存 |

响应关键字段：`version`（构建版本）、`gamePackCount`/`localPackCount`/`workshopPackCount`（内容包数分项）、`defCount`/`templateCount`/`patchOperationCount`/`patchFileCount`/`typeCount`、`buildDurationMs`（构建/加载耗时）、`updateMode`（`cache-hit`/`incremental`/`full`）、`changedFiles`/`addedFiles`/`removedFiles`（增量更新时）、`cachePath`、`activeModsKnown`（ModsConfig 顺序是否可知）。

错误码：`invalid_version`（`version` 不是 `major.minor` 形式）、`game_version_unknown`（默认版本且无法解析游戏当前版本）。

#### `get_def_data`

按 `defName` 或模板 `Name` 查询 Def（二选一，互斥必填）。

- `defName` 模式：返回**已继承**（按 `ParentName` 合并父节点后）的完整 Def XML，以及 `parentName`、`parentChain`（最根祖先在前）、`inheritanceDepth`（ParentName 跳数）、来源 mod（packageId/name/directoryName/source/path）、文件（相对 `file` 与绝对 `filePath`）、`label`、`isAbstract`、`patchCount`（defName 精确命中的补丁操作数）、`typeLevelPatchCount`（类型级命中数）、`definingSources`（多于一个来源时列出）、`xml`（继承后的完整 XML）。
- `name` 模式：按模板 `Name` 查询，返回**未继承**的原始 XML（模板自身若有 ParentName 只在元数据中给出，不合并）。同名模板跨 mod 可重复（游戏允许），返回 `templates` 数组（每个含 name、type、来源 mod、file/filePath、isAbstract、xml）与 `count`。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（与 `name` 二选一） |
| `name` | — | 模板 `Name`（与 `defName` 二选一） |
| `type` | `null` | 可选的 Def 类型（defName 模式消歧） |
| `version` | `current` | 目标版本 |

错误码：`def_not_found`（defName 模式无匹配，hints 指向 `search_defs`）、`name_not_found`（name 模式无匹配）、`invalid_version`、`game_version_unknown`。

#### `get_def_patches`

按 `defName` 返回可能影响该 Def 的补丁 XML，默认前 5 个。相关性用**游戏同款 XPath 求值**判断（**不执行补丁**）：把全部原始 Def/模板节点合并成统一 `<Defs>` 文档（复刻 `LoadedModManager.CombineIntoUnifiedXML`），对每个补丁 `<xPath>` 执行 `SelectNodes`（复刻 `PatchOperation.ApplyWorker`），支持命中**单个或多个 Def**（`or`/`and`、`contains()`、数值比较等任意 XPath 1.0，大小写敏感）：

- defName 级（xpath 含 `defName="..."` 谓词或条件命中子集）：精确命中，优先级最高，`matchLevel="defName"`；
- 类型级（`includeTypeLevel=true` 时返回，无 defName 谓词且命中该类型全部 Def，如 `Defs/<类型>`）：命中该类型全部 Def，`matchLevel="type"`。

每个补丁条目返回：`operation`（操作类名，如 `PatchOperationAdd`）、`xpath`（该操作含有的全部 xPath，含 Sequence/Conditional 嵌套）、`matchLevel`、来源 mod、`file`/`filePath`、`xml`（完整操作 XML）。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（必填） |
| `limit` | `5` | 返回条数上限（1–50） |
| `includeTypeLevel` | `false` | 是否额外返回类型级补丁 |
| `version` | `current` | 目标版本 |

错误码：`def_not_found`（数据库无该 defName）、`invalid_version`、`game_version_unknown`。

#### `search_defs`

按 defName 或 label 字符串搜索**有效** Def（`regex=true` 时按正则），可加 `type`（Def 类型）与 `mod`（包名/目录名）过滤，按匹配程度排序，默认返回前 5 个。非正则模式候选获取走 SQLite 索引与 FTS5 加速，正则模式回退内存线性扫描。

可选 `xpath=true`：把 `query` 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def（游戏式 `SelectNodes`，大小写敏感，可命中单个或多个 Def，如 `query="Defs/ThingDef[statBases/MoveSpeed > 5]"`、`query="Defs/ThingDef[defName=\"A\" or defName=\"B\"]"`）。`xpath=true` 时忽略 `regex`/`type`/`language`，`mod` 仍生效（对 xpath 命中结果后置过滤来源）；响应附 `matchedNodeCount`（xpath 原始匹配节点数）。

匹配度：defName 精确 100 > defName 前缀 80 > defName 包含 60 > label 精确 50 > label 前缀 40 > label 包含 30。

```json
{ "status": "ok", "data": {
  "count": 1, "totalMatches": 1,
  "results": [{ "defName": "MeleeWeapon_Knife", "type": "ThingDef", "label": "knife",
                "packageId": "ludeon.rimworld", "matchScore": 100 }] } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填）：`regex=true` 时为正则表达式；`xpath=true` 时为 XPath 1.0 表达式 |
| `regex` | `false` | 是否把 `query` 当作正则表达式（`xpath=true` 时忽略） |
| `type` | `null` | Def 类型过滤（`xpath=true` 时忽略） |
| `mod` | `null` | 来源过滤（包名 packageId 或目录名 directoryName；`xpath=true` 时仍生效，后置过滤） |
| `limit` | `5` | 返回条数上限（1–50） |
| `version` | `current` | 目标版本 |
| `language` | `active` | 搜索所用语言（`xpath=true` 时忽略） |
| `xpath` | `false` | 是否把 `query` 作为 XPath 1.0 表达式检索 Def（true 时忽略 regex/type/language） |

错误码：`invalid_regex`（正则无效）、`invalid_xpath`（xpath 无效）、`mod_not_found`（`mod` 无匹配）、`invalid_version`、`game_version_unknown`。

#### `list_defs_by_type`

按 Def 类型（元素名，忽略大小写）列出全部有效 defName，可加 `mod` 过滤来源，支持 `limit`（0=全部，默认 0）与 `offset` 分页。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `type` | — | Def 类型（必填，忽略大小写） |
| `mod` | `null` | 来源过滤（包名或目录名） |
| `limit` | `0` | 返回条数上限（0=全部） |
| `offset` | `0` | 跳过条数 |
| `version` | `current` | 目标版本 |

错误码：`type_not_found`（数据库不存在该类型的任何 Def）、`mod_not_found`、`invalid_version`、`game_version_unknown`。

### 行为说明

- **统一加载顺序**：游戏内容包（Core 与 DLC）与 mod 属于同一内容包系统，全部按 ModsConfig.xml `<activeMods>` 的 `<li>` 顺序（packageId 匹配，Core 为 `ludeon.rimworld`、DLC 为 `ludeon.rimworld.royalty` 等）分配递增 loadOrder（0..n），即游戏 RunningMods 顺序。该顺序同时用于 Def 覆盖（后加载覆盖前加载）与继承父节点选择。未列入列表的内容包（未激活 mod、未被列入的 DLC）追加队尾：游戏包按官方顺序（Core → Royalty → Ideology → Biotech → Anomaly → Odyssey）、mod 按目录名排序（`includeInactive=true` 时同规则纳入）。ModsConfig 缺失时（`activeModsKnown=false`）兜底顺序：游戏包（Core → 官方 DLC 顺序）→ 本地 mod（目录名）→ 创意工坊 mod（目录名）。
- **XML 继承机制**（复刻游戏 `Verse.XmlInheritance`）：凡带 `Name`/`ParentName` 属性的节点均注册进全局继承表；`MayRequire` 未满足的节点不注册；同内容包内 `Name` 重复保留先注册者。父节点在全部注册的同名节点中选 `loadOrder <= 子节点.loadOrder` 且 loadOrder 最大者。合并算法：`Inherit="False"`（忽略大小写）整体替换（清空父对应元素子节点、追加子元素内容、复制子元素属性）；否则清空并复制属性，子元素含直接文本时标量覆盖，子元素无元素子节点时父含元素则不变否则清空；`<li>` 与 `[XmlInheritanceAllowDuplicateNodes]` 字段（`descriptionHyperlinks`/`forcedTraits`/`disallowedTraitsWithDegree`/`agreeableTraits`/`disagreeableTraits`/`nullifyingTraitDegrees`，共 6 个）直接追加，同名元素递归合并。继承为全局解析（跨 mod、跨文件，仅受 loadOrder 约束），环检测并跳过错误节点。
- **补丁相关性判断**：`get_def_patches` 用**游戏同款 XPath 求值**判断——在统一 Defs 文档（全部原始 def/模板节点合并，复刻 `CombineIntoUnifiedXML`）上对每个补丁 `<xPath>` 执行 `SelectNodes`（复刻 `PatchOperation.ApplyWorker`），支持命中单个或多个 Def；defName 级（xpath 含 `defName` 谓词或命中子集）与 type 级（无谓词且命中该类型全部 Def）两级分类；**不执行补丁**，`PatchOperationFindMod` 等门控条件不参与判定。`search_defs` 的 `xpath` 参数复用同一套求值做直接检索。
- **SQLite 持久化与缓存指纹**：构建结果持久化为单个 SQLite 文件 `defdb.db`（默认 `%LOCALAPPDATA%\RimworldDataServer\DefDbCache`，可 `--def-db-cache-dir` 覆盖，测试可注入）。缓存指纹 = 版本 + 内容包（集合与顺序）+ ModsConfig 激活顺序 + 每个实际生效 XML 文件的（内容包内相对路径、文件长度、最后修改时间）。指纹完全一致时 `updateMode="cache-hit"`（直接读行重建内存索引，不解析任何 Defs/Patches XML）；XML 文件内容变化（长度/mtime）或增减（含生效文件切换=删旧+增新）时以 **XML 文件为单位**增量更新（`updateMode="incremental"`，报告 `changedFiles`/`addedFiles`/`removedFiles`）；内容包集合/顺序或 ModsConfig 顺序变化走索引级更新（不解析 XML）；仅 `forceRefresh=true` 全量重建（`updateMode="full"`）。缓存文件缺失/损坏/schema 不兼容视为未命中，自动全量构建并写入，不报错。
- **搜索加速**：非正则模式 defName 前缀/包含走 SQLite LIKE（前缀走索引）、label 子串走 FTS5 全文索引（优先 trigram 分词，SQLite < 3.34 或不可用时回退 LIKE），`type`/`mod` 过滤下推 SQL WHERE；候选集返回后按匹配度评分排序截断。正则模式（`regex=true`）回退内存线性扫描（正则无法走索引）。
- **性能设计**：文件发现与 XML 解析并行（受 CPU 数约束），单遍注册；初始化**不做**全量继承合并——继承解析在查询时按需执行并记忆化（memoize），父链与继承深度在初始化时一次成型；`defName → Def`、`type → defNames`、`Name → 模板` 均预建内存字典；补丁相关性索引（`defName → 补丁列表`/`type → 补丁列表`）在初始化时建好，`patchCount` 为 O(1)；增量更新只重解析受影响文件并重算「受影响子图」（有效 Def、受影响继承后代的 label/父链/深度、同名候选的父节点选择）。
- **已知限制**（记录，非本期需求）：
  - 不执行补丁：补丁相关性仅为 xpath 启发式判断（`defName` 谓词/类型路径），`PatchOperationFindMod` 等门控条件不参与判定。
  - `MayRequire` 在继承注册时评估（与游戏一致），但 Def 级别的 `MayRequire` 仅记录，不做生效过滤。
  - 继承合并对 `[XmlInheritanceAllowDuplicateNodes]` 字段名采用游戏 1.6 的固定集合（共 6 个字段）。
  - label 索引采用「最近祖先优先」标量语义，与完整继承在标量上等价，但复杂容器内的 label 计算不保证完全一致。
  - 缓存指纹基于「相对路径 + 文件长度 + 最后修改时间」的 stat 校验，不读取文件内容；极端情况下（内容变化但长度与 mtime 均不变）可能误判命中。
  - 增量更新的重算范围以「受影响文件 + 其继承后代 + 同名候选（父节点选择）」为界；理论上越界的间接影响（极罕见）可能未被覆盖，此时可用 `forceRefresh=true` 全量重建保证一致。
  - FTS5 trigram 分词依赖捆绑的 SQLite 版本（3.34+）；不可用时 label 子串搜索回退 `LIKE '%q%'`（无索引，可配合 `type`/`mod` 过滤缩小范围）。

---

## 阶段三：本地化数据（语言）

阶段三在阶段二基础上把本地化数据纳入 Def 数据库：覆盖全部加载内容包的 `Languages` 目录——**DefInjected**（按 defName 注入的 Def 字段翻译）与 **Keyed**（键值对翻译），复刻游戏 `LanguageDatabase` / `LoadedLanguage` / `DefInjectionPackage` 语义，随 `defdb.db` 一起持久化与增量更新。

### 工具变更

| 工具 | 变更 |
|---|---|
| `initialize_def_database` | 响应新增 `languageCount` / `keyedCount` / `defInjectedCount` |
| `list_languages`（新） | 列出目前所有可用语言：`languages`（全部已加载语言的 friendlyNameEnglish，按 folderName 排序）+ `count` + `activeLanguage`（激活语言的 friendlyNameEnglish） |
| `find_keyed_translation`（新） | 按字符串查询键值对翻译所在文件（见下） |
| `search_defs` | 新增 `language` 参数；默认搜索翻译后 label 与 description；响应 `label` 为翻译后、新增 `description` |
| `get_def_data` | 新增 `injectTranslation`（默认 `false`）与 `language` 参数；`true` 时 `xml` 为注入翻译后的结果并返回 `translationLanguage` |

### 新增工具参考

#### `list_languages`

列出目前所有可用语言（来自加载中的内容包，`includeInactive` 纳入规则同 Def 构建）。仅返回友好名（friendlyNameEnglish）。

```json
{ "status": "ok", "data": { "languages": ["ChineseSimplified", "English"], "count": 2, "activeLanguage": "ChineseSimplified" } }
```

参数：`version`（可选，默认当前版本）。错误码：`invalid_version`、`game_version_unknown`。

#### `find_keyed_translation`

按字符串查询键值对翻译所在文件：在指定语言（默认激活语言）中匹配 `key`（精确 100 / 前缀 80 / 包含 60）或 `value`（包含 40），按分数降序返回前 `limit` 条。

```json
// find_keyed_translation({ "query": "已停产", "language": "ChineseSimplified" })
{ "status": "ok", "data": {
  "query": "已停产", "language": "active", "resolvedLanguage": "ChineseSimplified",
  "matches": [{ "key": "SomeKey", "value": "该物品已停产。", "language": "ChineseSimplified",
                "isPlaceholder": false, "line": 12,
                "file": "Languages/ChineseSimplified/Keyed/UI.xml",
                "filePath": "D:\\...\\Languages\\ChineseSimplified\\Keyed\\UI.xml",
                "mod": { "packageId": "...", "name": "...", "directoryName": "...", "source": "Workshop", "path": "D:\\..." },
                "matchScore": 40 }],
  "count": 1, "totalMatches": 1 } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填）：key 或 value 的子串/前缀/精确（大小写不敏感） |
| `language` | `active` | 目标语言（friendlyNameEnglish）；默认激活语言 |
| `limit` | `5` | 返回条数上限（1–50） |
| `version` | `current` | 目标版本 |

错误码：`language_not_found`（language 无效）、`invalid_version`、`game_version_unknown`。

### 现有工具变更

- **`search_defs`**：新增 `language` 参数（friendlyNameEnglish，默认激活语言）。匹配字段：`defName`（原始，始终匹配）+ 翻译后 `label` + 翻译后 `description`（默认启用）；翻译文本按回退链计算（激活语言注入 → 默认语言注入 → 原始值）。评分：defName 精确 100/前缀 80/包含 60，label 精确 50/前缀 40/包含 30，**description 低于 label**（精确 25/前缀 20/包含 15）。响应 `results` 的 `label` 为翻译后文本，新增 `description`（翻译后，无则省略）。非正则候选走 SQLite（defName LIKE + 原始 label FTS5 + 原始 description LIKE + `def_injected` 表 label/description LIKE），正则回退内存线性扫描。
- **`get_def_data`**：新增 `injectTranslation`（默认 `false`）与 `language` 参数。defName 模式 `injectTranslation=true` 时：`xml` 为继承合并后 XML 再注入翻译的结果——按回退链取该 defName 的标量字段（`label`、`description` 等）注入值，覆盖对应元素文本、缺失元素补齐；响应新增 `translationLanguage`（实际用于注入的语言 friendlyNameEnglish）。name 模板模式不注入。

### 行为说明

- **语言目录选择遵循游戏优先顺序**（复刻 `LanguageDatabase.InitAllMetadata`）：对每个内容包按加载目录（`foldersToLoadDescendingOrder`，优先级从高到低）扫描 `Languages/*`；遍历顺序 = 内容包 loadOrder 升序 × 加载目录优先级从高到低；同 mod 内同语言目录名只处理一次。**同一语言可对应多种目录名称**（如 `ChineseSimplified` 与 `ChineseSimplified (简体中文)`）：目录名或其去括号名（legacyFolderName，folderName 含 `(` 时取括号前部分）与既有语言的任一名称**双向**一致即并入同一语言（如先发现 `ChineseSimplified`、后遇到 `ChineseSimplified (简体中文)` 也并入，反之亦然）；`list_languages` 按 friendlyNameEnglish 去重，不出现同名条目。
- **语言键字典覆盖遵循 mod 加载顺序**（复刻 `SetOrAdd`）：Keyed 与 DefInjected 按遍历顺序合并，后遍历者覆盖；生效条目记录来源（包、加载目录、file/filePath、Keyed 行号、isPlaceholder）。
- **两类翻译**：Keyed（`Keyed/**/*.xml`，根元素直接子元素键值对；同文件重复键首个生效；`TODO` 标记占位）与 DefInjected（`DefInjected/<类型>/<defName>.xml`，标量路径 `defName.field`；全列表 `<li>` 与索引路径跳过）。
- **默认语言与自动翻译**：默认语言 = `English`（无则列表首个，复刻游戏兜底）；激活语言读取用户数据目录 `Config/Prefs.xml` 的 `<langFolderName>`（按 folderName 匹配；缺失/无效回退默认语言）。翻译回退链「激活语言注入 → 默认语言注入 → 原始值」，搜索与注入均自动回退。
- **对外标识**：语言统一以 `friendlyNameEnglish`（`LanguageInfo.xml` 的 `friendlyNameEnglish`，缺失时由 folderName 派生）对外标识——工具 `language` 参数与所有响应语言字段均使用它；内部合并仍以 folderName 为键。激活语言在查询时解析（不进缓存指纹；数据库索引全部语言，切换语言无需重建）。
- **持久化与增量**：语言文件（`Languages/**/*.xml`）进入缓存指纹（`cache_files` 增 `kind` 列）；贡献行存 `keyed_raw`/`def_injected_raw`，生效条目存 `keyed`/`def_injected`，增量时按「内容包 loadOrder → 加载目录优先级 → 文件 → 行号」重放合并重算（内容包顺序变化走索引级重算，不解析 XML）。开发阶段不维护数据库版本：schema 不兼容（缺表/缺列）视为缓存未命中，自动全量重建。
- **已知限制**（记录，非本期需求）：
  - 全列表（`<li>`）与索引路径（`defName.list.0`）注入不应用；`get_def_data` 注入与 `search_defs` 翻译搜索仅覆盖标量字段。
  - `search_defs` 的原始 description 匹配使用 Def 自身 `<description>` 元素（不含继承描述）。
  - `find_keyed_translation` 仅返回合并后的生效条目（被覆盖的旧值不索引）。
  - 语言元数据只解析 `friendlyNameEnglish`（`canBeTiny`/`languageWorkerClass` 等不保留）。
