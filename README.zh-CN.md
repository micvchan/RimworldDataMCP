# RimworldDataServer

> **中文** | [English](./README.md)

> **Fork 说明** — 本仓库 fork 自 [afbqwer/RimworldDataMCP](https://github.com/afbqwer/RimworldDataMCP)。原始代码为 MIT 许可，版权归 afbqwer（2025），`LICENSE` 文件保持不变。本 fork 的改动（MCP 互操作层与 `set_interop`、扫描失败不再伪装成“干净”、构建产物不入库）由 [micvchan](https://github.com/micvchan) 完成，均可从 git 历史中查到；上游更新可通过 `upstream` 远端拉取。

RimworldDataServer 是一个面向《Rimworld》的 MCP（Model Context Protocol）服务器，提供三类能力：

1. **游戏与 mod 定位**：自动定位游戏与创意工坊目录，扫描本地与创意工坊中的全部 mod（解析包名、激活状态、重复检测），游戏本体内容包与 mod 统一纳入；并给出 mod 在指定版本下实际加载的程序集路径，供 [DecompilerServer](https://github.com/pardeike/DecompilerServer/blob/main/README.md) 的 `load_assembly` 使用。
2. **Def 数据数据库**：覆盖游戏与全部 mod 的 Def（XML），按游戏语义处理 XML 继承与补丁相关性，持久化为 SQLite 缓存（`defdb.db`）并支持增量更新。
3. **本地化数据**：覆盖全部加载内容包的 `Languages` 目录（**DefInjected** 与 **Keyed**），随 `defdb.db` 一起持久化与增量更新。

典型工作流：`get_game_info` / `list_mods` / `search_mods` 定位目标 → `get_mod_info` 拿到程序集路径 → DecompilerServer `load_assembly` 反编译分析；`initialize_def_database` 构建 Def 数据库后，`get_def_data` / `get_def_template` / `get_def_patches` / `search_defs` / `search_def_templates` / `list_defs_by_type` / `list_def_types` / `list_languages` / `find_translation` 检索 Def 与翻译数据。

---

## 快速开始

### 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（构建与运行）

### 构建

```bash
cd RimworldDataServer
dotnet build RimworldDataServer.slnx -c Release
```

**单文件发布**（可选）：打包为单个可执行文件，便于分发：

```bash
dotnet publish RimworldDataServer.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out/publish/win-x64
```

- `--self-contained false`：框架依赖模式，目标机器需安装 [.NET 10 运行时](https://dotnet.microsoft.com/download/dotnet/10.0)（体积小）；如需免运行时分发，改为 `--self-contained true`（体积更大）。
- 产物位于 `out/publish/win-x64/RimworldDataServer.exe`。

### 配置 MCP 客户端

把 RimworldDataServer 加入 MCP 客户端配置（示例为 Claude Desktop `claude_desktop_config.json` / VS Code `.vscode/mcp.json` 等标准 JSON 配置）：

```json
{
  "mcpServers": {
    "rimworld-data": {
      "command": "X:\\path\\to\\RimworldDataServer.exe"
    }
  }
}
```

如需显式指定目录（可选），追加参数：

```json
{
  "mcpServers": {
    "rimworld-data": {
      "command": "X:\\path\\to\\RimworldDataServer.exe",
      "args": [
        "--game-dir", "C:\\path\\to\\RimWorld",
        "--workshop-dir", "C:\\path\\to\\workshop\\content\\294100"
      ]
    }
  }
}
```

### 内置 Skill

服务器自带 Skill 文件 `skills/rimworld-data/SKILL.md`，涵盖工具总览、核心概念、典型工作流、错误恢复与工具选择建议。在 MCP 客户端中配置好本服务器后即可直接使用，无需额外设置。

### 启动参数

| 参数 | 说明 |
|---|---|
| `--game-dir <path>` | 显式指定游戏目录，优先于自动定位 |
| `--workshop-dir <path>` | 显式指定创意工坊目录，优先于自动定位 |
| `--steam-root <path>` | 显式指定 Steam 根目录（用于库/创意工坊发现） |
| `--user-data-dir <path>` | 显式指定 Rimworld 用户数据目录（激活配置 `Config/ModsConfig.xml` 与语言设置 `Config/Prefs.xml` 的读取来源；默认按平台自动定位） |
| `--def-db-cache-dir <path>` | 指定 Def 数据库缓存目录。默认与服务器同目录（程序集基目录），缓存文件为其中的 `defdb.db` |

所有参数均支持 `--param value` 与 `--param=value` 两种形式，并接受 camelCase 别名：`--gameDir`、`--workshopDir`、`--steamRoot`、`--userDataDir`、`--defDbCacheDir`。

只指定 `--game-dir` / `--workshop-dir` 中一个时，另一个目录仍走自动定位。显式路径无效会返回结构化错误，不会静默回退。

## 工具参考

### 游戏与 mod 定位

#### `get_game_info`

返回游戏目录、assemblyFile 与当前游戏版本（解析自游戏目录 `Version.txt`）等，可直接传给 DecompilerServer `load_assembly(gameDir, assemblyFile)`。同时返回 Rimworld 用户数据目录信息 `userData`（存档/配置/日志，以及激活 mod 列表所在 `Config/ModsConfig.xml`）。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `gameDir` | string | 游戏目录绝对路径 |
| `assemblyFile` | string | 主程序集文件名（`Assembly-CSharp.dll`） |
| `managedDir` | string | 托管程序集目录绝对路径 |
| `workshopDir` | string | 创意工坊目录绝对路径 |
| `detectionSource` | string | 探测来源（见下） |
| `gameVersion` | object | 游戏版本信息（见下；解析失败时省略） |
| `userData` | object | 用户数据目录信息（见下；无法定位时省略） |

`gameVersion` 字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `versionString` | string | 完整版本号（如 `1.6.4871`） |
| `versionStringWithoutBuild` | string | 不含 build 的版本号（如 `1.6`） |
| `major` | int | 主版本号 |
| `minor` | int | 次版本号 |
| `build` | int | build 号（缺失时省略） |
| `sourceFile` | string | 版本来源文件绝对路径（`Version.txt`） |

`userData` 字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `userDataDir` | string | 用户数据目录（存档/配置/日志） |
| `configDir` | string | 用户数据目录的 `Config` 子目录 |
| `modsConfigPath` | string | 激活 mod 列表所在 `Config/ModsConfig.xml` |
| `userDataExists` | boolean | 用户数据目录是否存在 |
| `modsConfigExists` | boolean | `ModsConfig.xml` 是否存在 |

`detectionSource` 取值：`command-line-arg`、`steam-root-override`、`steam-registry`、`default-path`。
`gameVersion` 来自 `Version.txt`（格式 `major.minor[.build]`）；文件缺失或无法解析时整个 `gameVersion` 省略。

`userData` 按平台自动定位：Windows `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`，macOS `~/Library/Application Support/unity.Ludeon Studios.RimWorld by Ludeon Studios`，Linux `~/.config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios`。启动参数 `--user-data-dir` 可显式覆盖；当前平台不支持自动定位且未显式指定时整个 `userData` 省略（`get_game_info` 本身不报错）。

#### `list_mods`

列出 mod 及游戏本体内容包（原版 Core 与官方 DLC，`source=Game`）。默认只显示**已激活**条目的包名（packageId）。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `mods` | string[] | 包名（packageId）列表；`verbose=true` 时为 object[]，见下 |
| `count` | int | 条目数量 |
| `activeOnly` | boolean | 是否仅返回已激活条目 |
| `activeModsKnown` | boolean | 激活状态是否已知（`ModsConfig.xml` 缺失时为 `false`） |

`verbose=true` 时：`mods` 元素为 object，含 `packageId`、`name`、`directoryName`、`source`（`Local`/`Workshop`/`Game`）、`path`、`workshopId`（均 string）与 `isActive`（boolean）；额外返回 `duplicates`（object[]，重复包名：`key` string + `mods` object[]）、`modsConfigPath`（string）、`gameDir`（string）、`workshopDir`（string）。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `includeInactive` | `false` | 额外包含未激活的条目 |
| `verbose` | `false` | 显示完整数据（name、directoryName、source、path、workshopId、isActive、duplicates、gameDir、workshopDir、modsConfigPath） |

> 若激活状态无法判断（`Config/ModsConfig.xml` 在用户数据目录与游戏目录均不存在），默认退化为列出全部条目，并标记 `activeModsKnown=false`。

> 游戏本体内容包与 mod 形式相同统一列出：Core 包名为 `ludeon.rimworld`，DLC 为官方包名（如 `ludeon.rimworld.royalty`）；`source=Game`，`path` 指向 `<游戏目录>/Data/<目录名>`，激活状态按 `ModsConfig.xml` 判断（Core 通常始终激活，DLC 仅在启用时激活）。

#### `search_mods`

按名称（包名 / 目录名）或正则表达式搜索 mod 及游戏本体内容包（原版 Core 与官方 DLC，`source=Game`），按匹配程度排序，默认返回前 5 个。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `mods` | object[] | 匹配的条目列表（见下） |
| `count` | int | 本页条数 |
| `totalMatches` | int | 总匹配数 |
| `remaining` | int | 剩余可翻页条数（`totalMatches - count`，最小 0） |

`mods` 元素字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `packageId` | string | 包名 |
| `name` | string | 名称 |
| `directoryName` | string | 目录名 |
| `source` | string | 来源（`Local` / `Workshop` / `Game`） |
| `path` | string | 条目目录绝对路径 |
| `workshopId` | string | 创意工坊 ID（无则 null） |
| `isActive` | boolean | 是否激活 |
| `matchScore` | int | 匹配度（100 精确 / 80 前缀 / 60 包含） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填） |
| `regex` | `false` | `true` 时把 `query` 当作正则表达式 |
| `limit` | `5` | 返回条数上限（1–50） |

匹配度：精确 = 100，前缀 = 80，包含 = 60。正则无效时返回错误 `invalid_regex`。

> 游戏本体内容包与 mod 形式相同纳入统一搜索（`source=Game`）：如搜索 `core`、`ludeon.rimworld`、`royalty` 可命中原版 Core 与官方 DLC，`path` 指向 `<游戏目录>/Data/<目录名>`。

#### `get_mod_info`

按 mod 的包名（packageId）或目录名解析 mod，返回该 mod 在指定游戏版本下**实际会加载**的程序集（`*.dll`）绝对路径，可直接传给 `load_assembly(assemblyPath=...)`。默认按当前游戏版本（`Version.txt`）解析；`version` 可指定其他版本，`groupByVersion=true` 可按加载目录分组。

> **原版内容包特殊响应**：解析到游戏本体内容包（原版 Core / 官方 DLC，`source=Game`，如 `Core`、`ludeon.rimworld`）时，不再按 mod 加载目录解析，直接返回 `kind="game_content_pack"` 的特殊响应：含 `mod`（`source=Game`）、`gameVersion`、`note`（说明文案）、`managedDir`（游戏托管程序集目录，如 `<游戏目录>/RimWorldWin64_Data/Managed`）、`assemblyFile`（主程序集 `Assembly-CSharp.dll`）、`assemblies`（Managed 目录下全部 `*.dll` 绝对路径，排序）与 `count`；不返回 `resolvedVersion`/`groups`（内容包不通过 mod 加载目录加载程序集，游戏本体代码位于 `managedDir`）。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `mod` | object | 命中的 mod 信息（`packageId`/`name`/`directoryName`/`source`/`path`，均 string） |
| `gameVersion` | object | 游戏版本信息（同 `get_game_info` 的 `gameVersion`） |
| `resolvedVersion` | string | 实际解析的加载版本（如 `1.6`）；原版特殊响应省略 |
| `assemblies` | string[] | 将加载的程序集（`*.dll`）绝对路径列表 |
| `count` | int | 程序集数量 |
| `groups` | object[] | `groupByVersion=true` 时返回（默认省略），见下 |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `mod` | — | mod 的包名（packageId）或目录名（必填） |
| `version` | `current` | 解析目标版本，如 `"1.6"`、`"1.5"`；省略或 `"current"` 时使用游戏当前版本（`Version.txt`） |
| `groupByVersion` | `false` | `true` 时额外返回 `groups`：按加载目录分组（每组 `folder`、`path`、`assemblies`、`count`），顺序为优先级从高到低 |

`groups` 元素字段（`folder` 取值为版本目录名 / `Common` / `root`）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `folder` | string | 加载目录名 |
| `path` | string | 加载目录绝对路径 |
| `assemblies` | string[] | 该目录下的程序集绝对路径 |
| `count` | int | 该目录程序集数量 |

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

### Def 数据库

#### `initialize_def_database`

按目标版本构建 Def 数据库并缓存到 SQLite，返回数据库状态。默认按游戏当前版本（`Version.txt` 的 `major.minor`，如 `1.6`）构建；重复调用直接返回缓存状态（`updateMode="cache-hit"`）。查询工具在未显式初始化时也会自动构建（懒加载）。

返回字段（`data` 内，默认 `verbose=false`）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `version` | string | 构建版本（如 `1.6`） |
| `updateMode` | string | `cache-hit` / `incremental` / `full` |
| `loadedContentPackCounts` | object | 内容包数分项：`game`/`local`/`workshop`（int） |
| `defCount` | int | 有效 Def 数量（按「(类型, defName)」计数：不同类型 Def 可重名，跨类型同名各计 1 个） |
| `templateCount` | int | 模板数量 |
| `patchOperationCount` | int | 补丁操作数量 |
| `languageCount` | int | 语言数量 |
| `databaseSizeBytes` | int | 缓存文件字节数 |
| `changedFiles` / `addedFiles` / `removedFiles` | string[] | 增量更新时的文件变动列表（无变化时省略） |

`verbose=true` 时额外返回：`patchFileCount`、`typeCount`、`keyedCount`、`defInjectedCount`、`buildDurationMs`（均 int）、`timings`（object：`discoverMs`/`parseMs`/`indexMs`/`cacheReadMs`/`cacheWriteMs`/`diffMs`，均 int）、`cachePath`（string）、`activeModsKnown`（boolean）。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `version` | `current` | 构建目标版本（如 `"1.6"`、`"1.5"`）；省略或 `"current"` 使用游戏当前版本 |
| `includeInactive` | `false` | 是否额外包含未激活的 mod |
| `forceRefresh` | `false` | `true` 时忽略缓存（内存与文件），重新扫描构建并重写缓存 |
| `verbose` | `false` | `true` 时输出完整详情：额外的 `patchFileCount`、`typeCount`、`keyedCount`、`defInjectedCount`、`buildDurationMs`、各阶段 `timings`、`cachePath`、`activeModsKnown` |

错误码：`invalid_version`（`version` 不是 `major.minor` 形式）、`game_version_unknown`（默认版本且无法解析游戏当前版本）。

#### `get_def_data`

按 `defName` 查询单个 Def 的**继承合并后**完整 XML（必填参数 `defName`）。RimWorld 中 defName 仅在同一类型内唯一、**不同类型可重名**（如 BiomeDef 与 FeatureDef 同为 `TemperateForest`），同名横跨多个类型时必须传 `type` 精确指定，否则抛 `def_ambiguous`。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `defName` | string | Def 名称 |
| `type` | string | Def 类型（如 `ThingDef`） |
| `label` | string | 原始 label |
| `isAbstract` | boolean | 是否抽象 |
| `parentName` | string | 直接父模板 Name |
| `parentChain` | string[] | 祖先链（最根祖先在前） |
| `inheritanceDepth` | int | ParentName 跳数 |
| `mod` | string | 来源 mod，格式为 `包名 (Source)`（如 `ludeon.rimworld (Game)`、`brrainz.harmony (Local)`）；完整信息（name/directoryName/path 等）用 `get_mod_info` 查询 |
| `filePath` | string | 文件绝对路径 |
| `patchCount` | int | 实际影响该 Def 的补丁操作总数（defName 级 + 类型级） |
| `definingSources` | object[] | 同一 defName 多于一个来源时列出（每项含 `mod`（`包名 (Source)`）、`filePath`、`loadOrder` int）；否则省略 |
| `translationLanguage` | string | `injectTranslation=true` 时实际注入所用语言（缺翻译回退默认语言 English） |
| `xml` | string | 继承合并后的完整 XML；`injectTranslation=true` 时为注入翻译后的结果 |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（必填） |
| `type` | `null` | 可选的 Def 类型（忽略大小写）：跨类型同名的 defName 用它精确指定要查询的类型；与命中项类型不匹配时视为未找到 |
| `version` | `current` | 目标版本 |
| `injectTranslation` | `false` | `true` 时返回注入翻译后的 XML（DefInjected 标量字段覆盖，缺失元素补齐） |
| `language` | `active` | 注入所用语言（friendlyNameEnglish）；省略或 `"active"` 使用激活语言 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`def_not_found`（无匹配，hints 指向 `search_defs`）、`def_ambiguous`（未传 `type` 且同名 Def 横跨多个类型，需传 `type` 精确指定）、`invalid_version`、`game_version_unknown`。

查询模板请用 [`get_def_template`](#get_def_template)；模板搜索用 [`search_def_templates`](#search_def_templates)。

#### `get_def_template`

按模板 `Name` 或 Def 的 `defName` 查询**继承前（未继承）**的原始 XML（二选一，互斥必填）。继承前的具体 Def 与模板一样数据不完整（未合并父节点），故统一视为「模板」数据集。

- `name` 模式：按模板 `Name` 查询（模板为带 `Name` 属性的节点；同名模板跨 mod 可重复，游戏允许）。
- `defName` 模式：按 `defName` 查询，返回全部同名 Def 的继承前原始 XML（同一 defName 有多个来源时全部返回，按 loadOrder 升序）。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `count` | int | 返回条数 |
| `templates` | object[] | 匹配结果列表（见下） |

`templates` 元素字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `name` | string | 模板 Name（无则省略） |
| `defName` | string | Def 名称（无则省略） |
| `type` | string | 类型 |
| `isAbstract` | boolean | 是否抽象 |
| `mod` | string | 来源 mod，格式为 `包名 (Source)`（如 `ludeon.rimworld (Game)`）；完整信息用 `get_mod_info` 查询 |
| `filePath` | string | 文件绝对路径 |
| `xml` | string | 继承前原始 XML |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `name` | — | 模板 `Name`（与 `defName` 二选一） |
| `defName` | — | Def 的 `defName`（与 `name` 二选一；返回继承前原始 XML） |
| `type` | `null` | 可选的 Def 类型（与模板/Def 类型不匹配时视为未找到） |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`invalid_argument`（`name` 与 `defName` 均未传或同时传入）、`name_not_found`（name 模式无匹配，hints 指向 `search_def_templates`）、`def_not_found`（defName 模式无匹配，hints 指向 `search_defs`）、`invalid_version`、`game_version_unknown`。

#### `search_def_templates`

按 `defName`/模板 `Name`/`ParentName` 字符串搜索原始节点（模板 + 继承前 Def，`regex=true` 时按正则匹配 defName/Name/ParentName），可加 `type`（Def 类型）与 `mod`（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。**不匹配 label**：模板不一定有 label，且翻译注入发生在模板继承之后，故 label 与语言无意义。搜索为内存实现。

可选 `xpath=true`：把 `query` 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（游戏式 `SelectNodes`，大小写敏感，可基于任意 XML 元素/谓词命中单个或多个，如 `query="Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]"`、`query="Defs/ThingDef[defName=\"Knife\"]"`、`query="Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]"`）。命中按 defName/Name 解析到全部同标识符的原始记录（全来源）。`xpath=true` 时忽略 `regex`/`type`，`mod` 仍生效（对命中结果后置过滤来源）；响应附 `matchedDefCount`（xpath 命中的有效 Def 标识符数，去重；命中 Def 的继承前原始节点同样在 results 返回）。xpath 模式结果不含 `matchScore`（普通文本/正则搜索才有），按标识符（defName/Name）排序。

匹配度：defName/Name/ParentName 精确 100 > 前缀 80 > 包含 60。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `count` | int | 本页条数 |
| `totalMatches` | int | 总匹配数 |
| `remaining` | int | 剩余可翻页条数（`totalMatches - offset - count`，最小 0） |
| `matchedDefCount` | int | `xpath=true` 时命中的有效 Def 标识符数（去重，忽略大小写；文本/正则模式省略） |
| `results` | object[] | 匹配结果列表（见下） |

`results` 元素字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `defName` | string | Def 名称（无则省略） |
| `name` | string | 模板 Name（无则省略） |
| `parentName` | string | 父模板 Name |
| `type` | string | 类型 |
| `label` | string | 原始 label |
| `packageId` | string | 来源包名 |
| `matchScore` | int | 匹配度（100 精确 / 80 前缀 / 60 包含；xpath 模式省略） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填）：`regex=true` 时为正则表达式；`xpath=true` 时为 XPath 1.0 表达式 |
| `regex` | `false` | 是否把 `query` 当作正则表达式（`xpath=true` 时忽略） |
| `xpath` | `false` | 是否把 `query` 作为 XPath 1.0 表达式检索原始节点（true 时忽略 regex/type） |
| `type` | `null` | Def 类型过滤（`xpath=true` 时忽略） |
| `mod` | `null` | 来源过滤（包名 packageId 或目录名 directoryName；`xpath=true` 时仍生效，后置过滤） |
| `limit` | `10` | 返回条数上限（0=全部，实际最大 50） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`invalid_regex`（正则无效）、`invalid_xpath`（xpath 无效）、`mod_not_found`（`mod` 无匹配）、`invalid_version`、`game_version_unknown`。

#### `get_def_patches`

按 `defName` 返回**实际影响**该 Def 的补丁 XML，默认前 5 个。用游戏同款 XPath 求值判断相关性（不执行补丁），支持任意 XPath 1.0（大小写敏感）；跨类型同名的 defName 用 `type` 精确指定目标 Def：

- defName 级（xpath 命中该 Def 自身或其下任意节点）：精确命中，优先级最高，`matchLevel="defName"`；
- 类型级（无 defName 谓词）：仅保留实际作用到该 Def 的补丁——xpath 命中该 Def，或命中其继承链上的模板（`@Name` 命中且在 `parentChain` 中），无关补丁被滤除，`matchLevel="type"`。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `defName` | string | 查询的 Def 名称 |
| `type` | string | Def 类型 |
| `total` | int | 匹配补丁总数 |
| `defNameLevelCount` | int | defName 级补丁数 |
| `typeLevelCount` | int | 类型级补丁数 |
| `remaining` | int | 剩余可翻页条数（`total - offset - count`，最小 0） |
| `patches` | object[] | 补丁列表（见下） |

`patches` 元素字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `operation` | string | 操作类名（如 `PatchOperationAdd`） |
| `xpaths` | string[] | 该操作含有的全部 xPath（含 Sequence/Conditional 嵌套） |
| `matchLevel` | string | `defName` / `type` |
| `mod` | string | 来源 mod，格式为 `包名 (Source)`（如 `ludeon.rimworld (Game)`）；完整信息用 `get_mod_info` 查询 |
| `filePath` | string | 文件绝对路径 |
| `xml` | string | 完整操作 XML |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（必填） |
| `type` | `null` | 可选的 Def 类型（忽略大小写）：跨类型同名的 defName 用它精确指定要查询的类型 |
| `limit` | `5` | 返回条数上限（最大 50） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`def_not_found`（数据库无该 defName）、`def_ambiguous`（未传 `type` 且同名 Def 横跨多个类型）、`invalid_version`、`game_version_unknown`。

#### `search_defs`

按 defName、翻译后 label 或 description 字符串搜索**有效** Def（`regex=true` 时按正则），可加 `type`（Def 类型）与 `mod`（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。label/description 使用翻译文本（`language` 指定，默认激活语言；缺翻译回退默认语言 English 再回退原始值）。统一内存线性扫描（搜索频率低，初始化优先，无 SQLite/FTS 加速）。

可选 `xpath=true`：把 `query` 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def（游戏式 `SelectNodes`，大小写敏感，可命中单个或多个 Def，如 `query="Defs/ThingDef[statBases/MoveSpeed > 5]"`、`query="Defs/ThingDef[defName=\"A\" or defName=\"B\"]"`）。`xpath=true` 时忽略 `regex`/`type`/`language`，`mod` 仍生效（对 xpath 命中结果后置过滤来源）；响应附 `matchedTemplateCount`（xpath 命中的模板标识符数，去重；有效 Def 在 results 返回，仅命中模板时 results 为空，可据此确认）。xpath 模式结果不含 `matchScore`（普通文本/正则搜索才有），按 defName 排序。命中结果按「(类型, defName)」解析为对应类型的有效 Def——跨类型同名时各归其类型（如 `Defs/BiomeDef[defName="TemperateForest"]` 返回 BiomeDef，`Defs/FeatureDef[...]` 返回 FeatureDef），不再漂移。

> **重要**：统一 Defs 文档由**继承前（原始）XML** 节点构成，与游戏补丁 xPath 语义一致。从模板继承的字段（如 `category` 继承自 `BuildingBase`）在原始 XML 中**不存在**，无法被匹配；应查询原始 XML 中真实存在的字段（如 `@ParentName`、`@Name`、`defName`、`label`、`description`、`statBases` 等），例如 `Defs/ThingDef[@ParentName=\"BuildingBase\" and contains(defName, \"Factory\")]`。需要按继承合并后的字段过滤时，请改用 `get_def_data` 查看合并 XML。

匹配度：defName 精确 100 > defName 前缀 80 > defName 包含 60 > label 精确 50 > label 前缀 40 > label 包含 30 > description 精确 25 > description 前缀 20 > description 包含 15。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `count` | int | 本页条数 |
| `totalMatches` | int | 总匹配数 |
| `remaining` | int | 剩余可翻页条数（`totalMatches - offset - count`，最小 0） |
| `matchedTemplateCount` | int | `xpath=true` 时命中的模板标识符数（去重，忽略大小写；文本/正则模式省略） |
| `results` | object[] | 匹配结果列表（见下） |

`results` 元素字段：

| 字段 | 类型 | 说明 |
|---|---|---|
| `defName` | string | Def 名称 |
| `type` | string | Def 类型 |
| `label` | string | 翻译后 label |
| `packageId` | string | 来源包名 |
| `matchScore` | int | 匹配度（见上；xpath 模式省略） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填）：`regex=true` 时为正则表达式；`xpath=true` 时为 XPath 1.0 表达式 |
| `regex` | `false` | 是否把 `query` 当作正则表达式（`xpath=true` 时忽略） |
| `xpath` | `false` | 是否把 `query` 作为 XPath 1.0 表达式检索 Def（true 时忽略 regex/type/language） |
| `type` | `null` | Def 类型过滤（`xpath=true` 时忽略） |
| `mod` | `null` | 来源过滤（包名 packageId 或目录名 directoryName；`xpath=true` 时仍生效，后置过滤） |
| `limit` | `10` | 返回条数上限（0=全部，实际最大 50） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |
| `language` | `active` | 搜索所用语言（friendlyNameEnglish；`xpath=true` 时忽略） |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`invalid_regex`（正则无效）、`invalid_xpath`（xpath 无效）、`mod_not_found`（`mod` 无匹配）、`invalid_version`、`game_version_unknown`。

#### `list_defs_by_type`

按 Def 类型（元素名，忽略大小写）列出全部有效 defName（忽略大小写排序），可加 `mod` 过滤来源，支持 `limit`（0=全部，默认 0）与 `offset` 分页。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `count` | int | 本页条数 |
| `total` | int | 匹配总数 |
| `remaining` | int | 剩余可翻页条数（`total - offset - count`，最小 0） |
| `defNames` | string[] | defName 列表（忽略大小写排序） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `type` | — | Def 类型（必填，忽略大小写） |
| `mod` | `null` | 来源过滤（包名或目录名） |
| `limit` | `0` | 返回条数上限（0=全部，最大 10000） |
| `offset` | `0` | 跳过条数 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`type_not_found`（数据库不存在该类型的任何 Def）、`mod_not_found`、`invalid_version`、`game_version_unknown`。

#### `list_def_types`

列出数据库中全部已知 Def 类型（根元素名，忽略大小写去重并排序），可加 `mod` 过滤来源，支持 `limit`（0=全部，默认 0）与 `offset` 分页。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `count` | int | 本页条数 |
| `total` | int | 类型总数 |
| `remaining` | int | 剩余可翻页条数（`total - offset - count`，最小 0） |
| `types` | string[] | Def 类型列表（忽略大小写去重并排序） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `mod` | `null` | 来源过滤（包名或目录名）；仅保留存在该来源有效 Def 的类型 |
| `limit` | `0` | 返回条数上限（0=全部，最大 10000） |
| `offset` | `0` | 跳过条数 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`mod_not_found`、`invalid_version`、`game_version_unknown`。

### 本地化数据

#### `list_languages`

列出目前所有可用语言（来自加载中的内容包，纳入范围与 Def 数据库一致）。返回全部已加载语言的友好名 friendlyNameEnglish（按 folderName 排序，同名去重）与当前激活语言（friendlyNameEnglish；读取用户数据目录 `Config/Prefs.xml` 的 `langFolderName`，缺失/无效或未命中时回退默认语言 English）。可选 `mod`（包名/目录名）过滤来源：仅保留含该来源语言目录的语言。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `languages` | string[] | 全部已加载语言（friendlyNameEnglish，按 folderName 排序、同名去重） |
| `count` | int | 语言数量 |
| `activeLanguage` | string | 当前激活语言（friendlyNameEnglish） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `mod` | `null` | 来源过滤（包名或目录名）；仅保留含该来源语言目录的语言 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`mod_not_found`、`invalid_version`、`game_version_unknown`。

#### `find_translation`

按字符串查询翻译所在文件：在指定语言（默认激活语言）中，按 `defInjected` 开关搜索 **Keyed 键值对翻译**（`defInjected=false`，默认）或 **DefInjected 注入翻译**（`defInjected=true`），支持正则（`regex=true`）。

- Keyed：匹配 `key`（精确 100 / 前缀 80 / 包含 60）或 `value`（包含 40）。
- DefInjected：匹配 `defName`（精确 100 / 前缀 80 / 包含 60）、`field`（精确 50 / 前缀 40 / 包含 30）或 `value`（包含 25）。
- `regex=true` 时把 `query` 作为正则表达式（忽略大小写）匹配，命中即得分：Keyed 的 key 50 / value 25；DefInjected 的 defName 50 / field 50 / value 25。

按分数降序返回前 `limit` 条。

返回字段（`data` 内）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `resolvedLanguage` | string | 实际使用的语言（friendlyNameEnglish） |
| `kind` | string | 实际搜索类型（`keyed` / `defInjected`） |
| `count` | int | 本页条数 |
| `totalMatches` | int | 总匹配数 |
| `remaining` | int | 剩余可翻页条数（`totalMatches - offset - count`，最小 0） |
| `matches` | object[] | 匹配条目（见下） |

`matches` 元素字段（`keyed` 含 `key`；`defInjected` 含 `defName`/`defType`/`field`，其余字段两种类型共有）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `kind` | string | 条目类型（`keyed` / `defInjected`） |
| `key` | string | 翻译键（仅 `keyed`） |
| `defName` | string | 注入目标 Def 名（仅 `defInjected`） |
| `defType` | string | 注入目标 Def 类型，如 ThingDef（仅 `defInjected`） |
| `field` | string | 注入字段名，如 label/description（仅 `defInjected`） |
| `value` | string | 翻译值 |
| `language` | string | 语言（friendlyNameEnglish） |
| `isPlaceholder` | boolean | 是否为占位符 |
| `line` | int | 所在文件行号 |
| `filePath` | string | 文件绝对路径 |
| `mod` | string | 来源 mod，格式为 `包名 (Source)`（如 `ludeon.rimworld (Game)`）；完整信息用 `get_mod_info` 查询 |
| `matchScore` | int | 匹配度（见上文评分规则） |

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `query` | — | 搜索词（必填）：Keyed 匹配 key/value，DefInjected（`defInjected=true`）匹配 defName/field/value（大小写不敏感）；`regex=true` 时为正则表达式 |
| `defInjected` | `false` | 是否搜索 DefInjected 注入翻译：`true` 匹配 defName/field/value；`false`（默认）搜索 Keyed 键值对翻译（key/value） |
| `regex` | `false` | 是否将 `query` 作为正则表达式匹配 |
| `language` | `active` | 目标语言（friendlyNameEnglish）；默认激活语言 |
| `limit` | `5` | 返回条数上限（0=全部，最大 10000） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |
| `includeInactive` | `false` | 是否额外纳入未激活的 mod。默认 false：仅查询已激活内容 |

错误码：`invalid_regex`（正则无效）、`language_not_found`（language 无效）、`invalid_version`、`game_version_unknown`。

### 互操作

#### `set_interop`

维护 `<root>\_State\mcp-interop.json`：当机器上另一个 MCP（例如 RimArcho）把本服务的某个工具做得更齐全时，把本服务那个工具**从 `tools/list` 里摘掉**，agent 就不会在同一件事上看到两套口径。只影响可见性，不改任何行为；删掉记录即恢复。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `action` | — | `list`（查看现状）、`add`（新增或覆盖一条）、`remove`（删除一条）、`clear`（清空全部） |
| `tool` | — | 要屏蔽的本服务工具名，例如 `search_defs`。`add` / `remove` 必填，并按已注册工具名校验 |
| `by` | — | 谁接管了这个能力，例如 `ToumanLin/RimArcho`。`add` 必填，会写进配置并在启动日志里打印 |
| `reason` | — | 为什么让出去，例如"排序规则更全，含 1.7 图鉴"。可选 |
| `force` | `false` | `remove`：允许删除 `by` 与本次调用不一致的条目；`clear`：必须为 `true` |

写入是增量的：`add` 只动指定工具那一条，其他条目原样保留。工具名写错会直接报 `invalid_argument`（而不是静默写进一个屏蔽不到任何东西的记录）；`remove` 一个不存在的条目返回 `changed: false`，不算失败。

改动在**下次启动服务**后生效——运行中的进程 `tools/list` 已固定，所以响应里带 `restartRequired`。

## 数据构建与语义

### Def 数据库

- **构建范围**：游戏数据（`Data/Core` 与 DLC）+ 已激活的本地/创意工坊 mod（`includeInactive=true` 追加未激活 mod 到加载顺序队尾）的全部 `Defs` 与 `Patches` XML，以及各内容包 `Languages` 目录（DefInjected 与 Keyed）。
- **defName 唯一性**：RimWorld 中 defName 仅在同一 Def 类型内唯一、不同类型可重名（如 BiomeDef 与 FeatureDef 同为 `TemperateForest`）。「有效 Def」按「(类型, defName)」复合键区分：同类型内 loadOrder 最大者生效，跨类型同名各自独立；`defCount` 也按此计数。
- **查询范围**：全部查询工具（`list_def_types` / `list_defs_by_type` / `search_defs` / `get_def_data` / `get_def_patches` / `get_def_template` / `search_def_templates` / `list_languages` / `find_translation`）默认仅查询已激活内容；传入 `includeInactive=true` 可查询含未激活 mod 的数据库（两种范围分开缓存，查询未激活内容前建议先 `initialize_def_database(includeInactive=true)` 预构建）。
- **缓存与增量更新**：持久化到 `defdb.db`。XML 文件变化（mtime/长度或增减）仅重新解析受影响文件并部分更新（`updateMode="incremental"`，报告 `changedFiles`/`addedFiles`/`removedFiles`）；文件无变化直接加载缓存（`cache-hit`）；`forceRefresh=true` 才全量重建。
- **搜索**：统一内存线性扫描（初始化优先：不建 SQLite/FTS 搜索索引，搜索频率低，不值得为写入付出索引开销）。

### XML 继承

复刻游戏 `Verse.XmlInheritance`：全局按 ModsConfig 顺序分配的 `loadOrder` 选择父节点，`Inherit="False"` 整体替换、标量覆盖、`li` 追加、同名递归合并。

### 补丁相关性

复刻 `LoadedModManager.CombineIntoUnifiedXML`：把全部原始 Def/模板节点合并成统一 `<Defs>` 文档，对每个补丁 `<xPath>` 执行游戏同款 `SelectNodes` 求值判断是否命中（**不执行补丁**），支持任意 XPath 1.0 表达式与单/多 Def 命中。

### 本地化

- **语言发现**：按游戏优先顺序扫描（内容包加载顺序 × 加载目录优先级，同 mod 同语言目录名去重）。同一语言可对应多种目录名——目录名或其去括号名与既有语言的任一名称双向一致即并入，`list_languages` 按 friendlyNameEnglish 去重。
- **合并覆盖**：Keyed/DefInjected 按遍历顺序合并，后加载 mod 覆盖（复刻 `SetOrAdd`）。
- **对外标识**：语言统一使用 friendlyNameEnglish（`LanguageInfo.xml` 缺失时由 folderName 派生）；激活语言读取用户数据目录 `Config/Prefs.xml` 的 `langFolderName`，翻译缺省回退默认语言 English 再回退原始值。
- **翻译注入**：`get_def_data`（`injectTranslation=true`）与 `search_defs` 的 label/description 翻译搜索均只支持 DefInjected 标量字段（label/description 等），全列表与索引注入不应用；`find_translation` 返回的 `filePath` 为该条翻译所在文件（Keyed 为键值对文件，DefInjected 为注入文件）。

## 开发

```bash
dotnet build RimworldDataServer.slnx -c Release
dotnet test RimworldDataServer.slnx -c Release
```

测试覆盖：目录定位（含显式参数优先）、游戏版本解析（Version.txt 多种格式/缺失）、本地优先去重、重复检测、包名/目录名解析、激活集合读取、搜索排序、ModContentResolver（loadFolders 解析/匹配顺序/激活条件过滤/自动目录选择/兜底/优先级去重/分组/版本覆盖/错误码）、Def 数据库（XML 继承合并、增量更新、缓存、XPath 补丁相关性、工具层 JSON 输出）、本地化（语言发现与合并、激活语言解析、Keyed/DefInjected 翻译搜索与正则、翻译注入）。

## 冒烟测试

`scripts/smoke_test.py` 是一个独立的 MCP stdio 客户端冒烟测试脚本（按行分隔的 JSON-RPC 2.0），整合两类测试：

1. **离线增量冒烟**（不依赖游戏安装，仅保留「需要修改文件」的测试）：构造临时伪造 Rimworld 目录（`--user-data-dir` 指向不存在的目录，使伪造游戏目录的 `Config/ModsConfig.xml` 成为唯一激活配置来源），执行三类文件级增量冒烟：
   - **数据变动**：修改 `ModA/Defs/Override.xml` 的 label；
   - **增加数据**：新增 `ModA/Defs/NewWeapon.xml`（新 def `MeleeWeapon_Machete`）；
   - **减少数据**：删除 `NewWeapon.xml`、再从 Core 的 `ThingDefs_Weapons.xml` 移除一个 def。

   每次修改后重启服务（复用同一缓存目录），验证 `initialize_def_database` 报告 `updateMode=incremental` 且 `changedFiles`/`addedFiles`/`removedFiles` 分类正确、`defCount` 正确变化，并验证各查询工具（`get_def_data` / `search_defs` 文本与 xpath / `list_defs_by_type` / `list_def_types`）确实反映增量结果。其余只读测试由真实环境冒烟覆盖，不在此重复。
2. **真实环境冒烟 + 性能检测**（只读，不修改任何真实游戏/mod/配置文件）：启动服务器时不传 `--game-dir`/`--workshop-dir`，由服务器自动探测本机真实的 Rimworld 安装（Steam 注册表 / libraryfolders.vdf / 默认候选路径），先用 `get_game_info` 验证自动探测是否生效（`detectionSource` 应为自动探测来源），再以真实游戏数据（`Data/` + 本地 `Mods/` + 创意工坊 + 真实 `ModsConfig.xml` 激活顺序）验证全部工具返回合理结果，并检测初始化（`forceRefresh` vs `cache-hit`）、查询、搜索与 XPath 查询性能（含首次统一 Defs 文档构建 / 表达式缓存复用的耗时对比）。

### 运行

```bash
python scripts/smoke_test.py                          # 离线增量冒烟 + 真实环境冒烟
python scripts/smoke_test.py --offline-only           # 仅离线增量冒烟（不依赖游戏安装）
python scripts/smoke_test.py --real-only              # 仅真实环境冒烟
python scripts/smoke_test.py --build                  # 先 dotnet build -c Release
```

### 参数

| 参数 | 说明 |
|---|---|
| `--exe <path>` | 指定 RimworldDataServer.exe（默认取 Release 构建产物） |
| `--build` | 先执行 `dotnet build RimworldDataServer.slnx -c Release` |
| `--offline-only` | 仅执行离线增量冒烟 |
| `--real-only` | 仅执行真实环境冒烟 |
| `--cache-dir <path>` | 真实环境 SQLite 缓存目录（默认 scripts 下临时目录） |
| `--keep-cache` | 真实环境结束时保留缓存目录（复跑可观察 cache-hit） |
| `--test-inactive` | 真实环境额外测含未激活内容（`includeInactive=true` 全量构建 + 激活/未激活性能拆分对比 + 查询隔离；本机含大量订阅未启用 mod 时耗时可达数十秒，默认关闭） |
| `--tmp-dir <path>` | 临时目录父目录（离线伪造目录 / 真实环境缓存默认置于 scripts 目录） |
| `--keep` | 离线冒烟失败时保留临时伪造目录 |

临时目录（离线伪造目录 / 真实环境缓存）默认创建在 `scripts` 目录下（可用 `--tmp-dir` 指定其他父目录）；终端输出同时写入 `scripts/smoke_test.log`（每次运行覆盖）。退出码：全部通过为 `0`，否则为 `1`。
