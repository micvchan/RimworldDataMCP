# RimworldDataServer

RimworldDataServer 是一个面向《Rimworld》的 MCP（Model Context Protocol）服务器，提供三类能力：

1. **游戏与 mod 定位**：自动定位 Rimworld 主目录与 Steam 创意工坊目录，扫描本地 `Mods` 目录与创意工坊中的所有 mod（解析 `About/About.xml` 的包名、读取激活状态、识别重复包名），并给出 mod 在指定游戏版本下实际会加载的程序集路径，供 [DecompilerServer](../DecompilerServer/README.md) 的 `load_assembly` 使用。
2. **Def 数据数据库**：覆盖「游戏数据 + 本地 mod + 创意工坊 mod」的全部 Def（XML），按游戏 `Verse.XmlInheritance` 语义处理 XML 继承，以游戏同款 XPath 求值判断补丁相关性（不执行补丁），构建后持久化为单个 SQLite 缓存文件（`defdb.db`），支持以 XML 文件为单位的增量更新。搜索统一走内存路径（初始化优先，搜索频率低，不建 SQLite/FTS 索引）。
3. **本地化数据**：覆盖全部加载内容包的 `Languages` 目录——**DefInjected**（按 defName 注入的 Def 字段翻译）与 **Keyed**（键值对翻译），复刻游戏 `LanguageDatabase` / `LoadedLanguage` / `DefInjectionPackage` 语义，随 `defdb.db` 一起持久化与增量更新。

典型工作流：`get_game_info` / `get_user_data_dir` / `list_mods` / `search_mods` 定位目标 → `get_mod_assemblies` 拿到程序集路径 → DecompilerServer `load_assembly` 反编译分析；`initialize_def_database` 构建 Def 数据库后，`get_def_data` / `get_def_template` / `get_def_patches` / `search_defs` / `search_def_templates` / `list_defs_by_type` / `find_keyed_translation` 检索 Def 与翻译数据。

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
| `--def-db-cache-dir <path>` | 指定 Def 数据库缓存目录（别名 `--defDbCacheDir`，也支持 `--def-db-cache-dir=path` 形式）。默认 `%LOCALAPPDATA%\RimworldDataServer\DefDbCache`（非 Windows 平台用对应 LocalApplicationData，不可用为空时回退临时目录），缓存文件为其中的 `defdb.db` |

只指定 `--game-dir` / `--workshop-dir` 中一个时，另一个目录仍走自动定位。显式路径无效会返回结构化错误，不会静默回退。

## 工具参考

### 游戏与 mod 定位

#### `get_game_info`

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

#### `get_user_data_dir`

返回 Rimworld 用户数据目录（存档/配置/日志）与 `Config/ModsConfig.xml` 的路径。

```json
{ "status": "ok", "data": {
  "userDataDir": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios",
  "configDir": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios\\Config",
  "modsConfigPath": "C:\\Users\\assss\\AppData\\LocalLow\\Ludeon Studios\\RimWorld by Ludeon Studios\\Config\\ModsConfig.xml",
  "userDataExists": true, "modsConfigExists": true } }
```

按平台自动定位：Windows `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`，macOS `~/Library/Application Support/unity.Ludeon Studios.RimWorld by Ludeon Studios`，Linux `~/.config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios`。

#### `list_mods`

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

#### `search_mods`

按名称（包名 / 目录名）或正则表达式搜索 mod，按匹配程度排序，默认返回前 5 个。

```json
// search_mods({ "query": "achtung" })
{ "status": "ok", "data": {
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

#### `get_mod_assemblies`

按 mod 的包名（packageId）或目录名解析 mod，返回该 mod 在指定游戏版本下**实际会加载**的程序集（`*.dll`）绝对路径，可直接传给 `load_assembly(assemblyPath=...)`。默认按当前游戏版本（`Version.txt`）解析；`version` 可指定其他版本，`groupByVersion=true` 可按加载目录分组。

```json
// get_mod_assemblies({ "mod": "brrainz.achtung" })
{ "status": "ok", "data": {
  "mod": { "packageId": "brrainz.achtung", "name": "Achtung!", "directoryName": "730936602",
           "source": "Workshop", "path": "D:\\...\\730936602" },
  "gameVersion": { "versionString": "1.6.4871",
                   "versionStringWithoutBuild": "1.6", "major": 1, "minor": 6, "build": 4871 },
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

### Def 数据库

#### `initialize_def_database`

按目标版本构建 Def 数据库并缓存到 SQLite，返回数据库状态。默认按游戏当前版本（`Version.txt` 的 `major.minor`，如 `1.6`）构建；重复调用直接返回缓存状态（`updateMode="cache-hit"`）。查询工具在未显式初始化时也会自动构建（懒加载）。

```json
// initialize_def_database()
{ "status": "ok", "data": {
  "version": "1.6", "updateMode": "full",
  "contentPackCounts": { "game": 2, "local": 3, "workshop": 10 },
  "defCount": 12000, "templateCount": 800, "patchOperationCount": 900, "languageCount": 2,
  "changedFiles": null, "addedFiles": null, "removedFiles": null } }
```

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `version` | `current` | 构建目标版本（如 `"1.6"`、`"1.5"`）；省略或 `"current"` 使用游戏当前版本 |
| `includeInactive` | `false` | 是否额外包含未激活的 mod |
| `forceRefresh` | `false` | `true` 时忽略缓存（内存与文件），重新扫描构建并重写缓存 |
| `verbose` | `false` | `true` 时输出完整详情：额外的 `patchFileCount`、`typeCount`、`keyedCount`、`defInjectedCount`、`buildDurationMs`、各阶段 `timings`、`cachePath`、`activeModsKnown` |

默认（`verbose=false`）响应字段：`version`（构建版本）、`updateMode`（`cache-hit`/`incremental`/`full`）、`contentPackCounts`（`game`/`local`/`workshop` 内容包数分项）、`defCount`/`templateCount`/`patchOperationCount`/`languageCount`、增量更新时的 `changedFiles`/`addedFiles`/`removedFiles`（无变化时为 `null`）。

错误码：`invalid_version`（`version` 不是 `major.minor` 形式）、`game_version_unknown`（默认版本且无法解析游戏当前版本）。

#### `get_def_data`

按 `defName` 查询单个 Def 的**继承合并后**完整 XML（必填参数 `defName`）。

- `defName` 模式：返回**已继承**（按 `ParentName` 合并父节点后）的完整 Def XML，以及 `parentName`、`parentChain`（最根祖先在前）、`inheritanceDepth`（ParentName 跳数）、`type`、来源 mod（packageId/name/directoryName/source/path）、文件（相对 `file` 与绝对 `filePath`）、`label`、`isAbstract`、`patchCount`（defName 精确命中的补丁操作数）、`typeLevelPatchCount`（类型级命中数）、`definingSources`（多于一个来源时列出）、`xml`（继承后的完整 XML）。`injectTranslation=true` 时 `xml` 为注入翻译后的结果（按 `language` 指定语言，默认激活语言，缺翻译回退默认语言 English，响应附 `translationLanguage`）。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（必填） |
| `type` | `null` | 可选的 Def 类型（defName 模式消歧，与命中项类型不匹配时视为未找到） |
| `version` | `current` | 目标版本 |
| `injectTranslation` | `false` | `true` 时返回注入翻译后的 XML（DefInjected 标量字段覆盖，缺失元素补齐） |
| `language` | `active` | 注入所用语言（friendlyNameEnglish）；省略或 `"active"` 使用激活语言 |

错误码：`def_not_found`（无匹配，hints 指向 `search_defs`）、`invalid_version`、`game_version_unknown`。

查询模板请用 [`get_def_template`](#get_def_template)；模板搜索用 [`search_def_templates`](#search_def_templates)。

#### `get_def_template`

按模板 `Name` 或 Def 的 `defName` 查询**继承前（未继承）**的原始 XML（二选一，互斥必填）。继承前的具体 Def 与模板一样数据不完整（未合并父节点），故统一视为「模板」数据集。

- `name` 模式：按模板 `Name` 查询（模板为带 `Name` 属性的节点；同名模板跨 mod 可重复，游戏允许）。
- `defName` 模式：按 `defName` 查询，返回全部同名 Def 的继承前原始 XML（同一 defName 有多个来源时全部返回，按 loadOrder 升序）。

两种模式响应统一为 `templates` 数组（每个含 `name`、`defName`（缺则省略）、`type`、`isAbstract`、来源 mod（packageId/name/directoryName/source/path）、`file`/`filePath`、`xml` 原始未继承 XML）与 `count`。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `name` | — | 模板 `Name`（与 `defName` 二选一） |
| `defName` | — | Def 的 `defName`（与 `name` 二选一；返回继承前原始 XML） |
| `type` | `null` | 可选的 Def 类型（与模板/Def 类型不匹配时视为未找到） |
| `version` | `current` | 目标版本 |

错误码：`name_not_found`（name 模式无匹配，hints 指向 `search_def_templates`）、`def_not_found`（defName 模式无匹配，hints 指向 `search_defs`）、`invalid_version`、`game_version_unknown`。

#### `search_def_templates`

按 `defName`/模板 `Name`/`ParentName` 字符串搜索原始节点（模板 + 继承前 Def，`regex=true` 时按正则匹配 defName/Name/ParentName），可加 `type`（Def 类型）与 `mod`（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。**不匹配 label**：模板不一定有 label，且翻译注入发生在模板继承之后，故 label 与语言无意义。搜索为内存实现。

可选 `xpath=true`：把 `query` 作为 XPath 1.0 表达式在统一 Defs 文档上检索原始节点（游戏式 `SelectNodes`，大小写敏感，可基于任意 XML 元素/谓词命中单个或多个，如 `query="Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]"`、`query="Defs/ThingDef[defName=\"Knife\"]"`、`query="Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]"`）。命中按 defName/Name 解析到全部同标识符的原始记录（全来源）。`xpath=true` 时忽略 `regex`/`type`，`mod` 仍生效（对命中结果后置过滤来源）；响应附 `matchedNodeCount`（xpath 原始匹配节点数）。

匹配度：defName/Name/ParentName 精确 100 > 前缀 80 > 包含 60。

```json
{ "status": "ok", "data": {
  "count": 1, "totalMatches": 1,
  "results": [{ "defName": "MeleeWeapon_Knife", "name": null, "parentName": "BaseMeleeWeapon",
                "type": "ThingDef", "label": "mod knife", "packageId": "Author.ModA", "matchScore": 100 }] } }
```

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

错误码：`invalid_regex`（正则无效）、`invalid_xpath`（xpath 无效）、`mod_not_found`（`mod` 无匹配）、`invalid_version`、`game_version_unknown`。

#### `get_def_patches`

按 `defName` 返回可能影响该 Def 的补丁 XML，默认前 5 个。相关性用**游戏同款 XPath 求值**判断（**不执行补丁**）：把全部原始 Def/模板节点合并成统一 `<Defs>` 文档（复刻 `LoadedModManager.CombineIntoUnifiedXML`），对每个补丁 `<xPath>` 执行 `SelectNodes`（复刻 `PatchOperation.ApplyWorker`），支持命中**单个或多个 Def**（`or`/`and`、`contains()`、数值比较等任意 XPath 1.0，大小写敏感）：

- defName 级（xpath 含 `defName="..."` 谓词或条件命中子集）：精确命中，优先级最高，`matchLevel="defName"`；
- 类型级（`includeTypeLevel=true` 时返回，无 defName 谓词且命中该类型全部 Def，如 `Defs/<类型>`）：命中该类型全部 Def，`matchLevel="type"`。

每个补丁条目返回：`operation`（操作类名，如 `PatchOperationAdd`）、`xpaths`（该操作含有的全部 xPath，含 Sequence/Conditional 嵌套）、`matchLevel`、来源 mod、`file`/`filePath`、`xml`（完整操作 XML）。响应另含 `defName`、`type`、`total`、`defNameLevelCount`、`typeLevelCount`。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `defName` | — | Def 名称（必填） |
| `limit` | `5` | 返回条数上限（0=全部，实际最大 50） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `includeTypeLevel` | `false` | 是否额外返回类型级补丁 |
| `version` | `current` | 目标版本 |

错误码：`def_not_found`（数据库无该 defName）、`invalid_version`、`game_version_unknown`。

#### `search_defs`

按 defName、翻译后 label 或 description 字符串搜索**有效** Def（`regex=true` 时按正则），可加 `type`（Def 类型）与 `mod`（包名/目录名）过滤，按匹配程度排序，默认返回前 10 个。label/description 使用翻译文本（`language` 指定，默认激活语言；缺翻译回退默认语言 English 再回退原始值）。统一内存线性扫描（搜索频率低，初始化优先，无 SQLite/FTS 加速）。

可选 `xpath=true`：把 `query` 作为 XPath 1.0 表达式在统一 Defs 文档上检索 Def（游戏式 `SelectNodes`，大小写敏感，可命中单个或多个 Def，如 `query="Defs/ThingDef[statBases/MoveSpeed > 5]"`、`query="Defs/ThingDef[defName=\"A\" or defName=\"B\"]"`）。`xpath=true` 时忽略 `regex`/`type`/`language`，`mod` 仍生效（对 xpath 命中结果后置过滤来源）；响应附 `matchedNodeCount`（xpath 原始匹配节点数）。

匹配度：defName 精确 100 > defName 前缀 80 > defName 包含 60 > label 精确 50 > label 前缀 40 > label 包含 30 > description 精确 25 > description 前缀 20 > description 包含 15。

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
| `xpath` | `false` | 是否把 `query` 作为 XPath 1.0 表达式检索 Def（true 时忽略 regex/type/language） |
| `type` | `null` | Def 类型过滤（`xpath=true` 时忽略） |
| `mod` | `null` | 来源过滤（包名 packageId 或目录名 directoryName；`xpath=true` 时仍生效，后置过滤） |
| `limit` | `10` | 返回条数上限（0=全部，实际最大 50） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |
| `language` | `active` | 搜索所用语言（friendlyNameEnglish；`xpath=true` 时忽略） |

错误码：`invalid_regex`（正则无效）、`invalid_xpath`（xpath 无效）、`mod_not_found`（`mod` 无匹配）、`invalid_version`、`game_version_unknown`。

#### `list_defs_by_type`

按 Def 类型（元素名，忽略大小写）列出全部有效 defName，可加 `mod` 过滤来源，支持 `limit`（0=全部，默认 0）与 `offset` 分页。

参数：

| 参数 | 默认 | 说明 |
|---|---|---|
| `type` | — | Def 类型（必填，忽略大小写） |
| `mod` | `null` | 来源过滤（包名或目录名） |
| `limit` | `0` | 返回条数上限（0=全部，最大 10000） |
| `offset` | `0` | 跳过条数 |
| `version` | `current` | 目标版本 |

错误码：`type_not_found`（数据库不存在该类型的任何 Def）、`mod_not_found`、`invalid_version`、`game_version_unknown`。

### 本地化数据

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
  "resolvedLanguage": "ChineseSimplified",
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
| `limit` | `5` | 返回条数上限（0=全部，最大 10000） |
| `offset` | `0` | 分页偏移：跳过前 `offset` 条匹配后再返回 |
| `version` | `current` | 目标版本 |

错误码：`language_not_found`（language 无效）、`invalid_version`、`game_version_unknown`。

## 数据构建与语义

### Def 数据库

- **构建范围**：游戏数据（`Data/Core` 与 DLC）+ 已激活的本地/创意工坊 mod（`includeInactive=true` 追加未激活 mod 到加载顺序队尾）的全部 `Defs` 与 `Patches` XML，以及各内容包 `Languages` 目录（DefInjected 与 Keyed）。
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
- **翻译注入**：`get_def_data`（`injectTranslation=true`）与 `search_defs` 的 label/description 翻译搜索均只支持 DefInjected 标量字段（label/description 等），全列表与索引注入不应用；`find_keyed_translation` 返回的 `file`/`filePath` 为该键值对翻译所在文件。

## 开发

```bash
dotnet build RimworldDataServer.slnx -c Release
dotnet test RimworldDataServer.slnx -c Release
```

测试覆盖：目录定位（含显式参数优先）、游戏版本解析（Version.txt 多种格式/缺失）、本地优先去重、重复检测、包名/目录名解析、激活集合读取、搜索排序、ModContentResolver（loadFolders 解析/匹配顺序/激活条件过滤/自动目录选择/兜底/优先级去重/分组/版本覆盖/错误码）、Def 数据库（XML 继承合并、增量更新、缓存、XPath 补丁相关性、工具层 JSON 输出）、本地化（语言发现与合并、激活语言解析、Keyed 搜索、翻译注入）。
