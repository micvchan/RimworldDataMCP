# RimworldDataServer

> **English** | [中文](./README.zh-CN.md)

> **Fork notice** — This repository is a fork of [afbqwer/RimworldDataMCP](https://github.com/afbqwer/RimworldDataMCP). The original code is MIT licensed, © 2025 afbqwer; the `LICENSE` file is unchanged. Changes made in this fork (MCP interop layer with `set_interop`, scan failures reported instead of silently passing as "clean", build artifacts kept out of git) are by [micvchan](https://github.com/micvchan) and are visible in the git history. Upstream changes can be pulled from the `upstream` remote.

RimworldDataServer is an MCP (Model Context Protocol) server for *RimWorld* that provides three categories of capabilities:

1. **Game and mod discovery**: Locates the game and Workshop directories, scans all local and Workshop mods (package IDs, activation state, duplicate detection). Game content packs are included uniformly with mods. Also returns the assembly paths a mod would actually load for a given game version, for use with `load_assembly` in [DecompilerServer](https://github.com/pardeike/DecompilerServer/blob/main/README.md).
2. **Def data database**: Covers all Defs (XML) from the game and all mods, processing XML inheritance and patch relevance per game semantics, persisted as a SQLite cache (`defdb.db`) with incremental updates.
3. **Localization data**: Covers the `Languages` directories of all loaded content packs (**DefInjected** and **Keyed**), persisted and incrementally updated together with `defdb.db`.

Typical workflow: `get_game_info` / `list_mods` / `search_mods` to locate targets → `get_mod_info` to get assembly paths → DecompilerServer `load_assembly` for decompilation analysis; after `initialize_def_database` builds the Def database, `get_def_data` / `get_def_template` / `get_def_patches` / `search_defs` / `search_def_templates` / `list_defs_by_type` / `list_def_types` / `list_languages` / `find_translation` retrieve Def and translation data.

---

## Quick Start

### Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (to build and run)

### Build

```bash
cd RimworldDataServer
dotnet build RimworldDataServer.slnx -c Release
```

**Single-file publish** (optional): bundle into a single executable for easy distribution:

```bash
dotnet publish RimworldDataServer.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out/publish/win-x64
```

- `--self-contained false`: framework-dependent — the target machine needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed (small size); switch to `--self-contained true` for a runtime-independent build (larger).
- Output: `out/publish/win-x64/RimworldDataServer.exe`.

### Configure an MCP Client

Add RimworldDataServer to your MCP client configuration (examples are standard JSON configs such as Claude Desktop `claude_desktop_config.json` / VS Code `.vscode/mcp.json`):

```json
{
  "mcpServers": {
    "rimworld-data": {
      "command": "X:\\path\\to\\RimworldDataServer.exe"
    }
  }
}
```

To explicitly specify directories (optional), append arguments:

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

### Built-in Skill

The server ships with a skill file at `skills/rimworld-data/SKILL.md` covering the tool map, core concepts, typical workflows, error recovery, and tool-choice guidance. It becomes available to the agent as soon as the MCP server is configured in your client — no extra setup required.

### Startup Arguments

| Argument | Description |
|---|---|
| `--game-dir <path>` | Explicitly set the game directory; takes precedence over auto-detection |
| `--workshop-dir <path>` | Explicitly set the Workshop directory; takes precedence over auto-detection |
| `--steam-root <path>` | Explicitly set the Steam root directory (used for library/Workshop discovery) |
| `--user-data-dir <path>` | Explicitly set the RimWorld user data directory (source for the active-mod config `Config/ModsConfig.xml` and language setting `Config/Prefs.xml`; otherwise located per-platform automatically) |
| `--def-db-cache-dir <path>` | Specify the Def database cache directory. Defaults to the same directory as the server (assembly base directory), with the cache file `defdb.db` inside it |

All arguments support both `--param value` and `--param=value` forms, and accept camelCase aliases: `--gameDir`, `--workshopDir`, `--steamRoot`, `--userDataDir`, `--defDbCacheDir`.

If only one of `--game-dir` / `--workshop-dir` is specified, the other directory still uses auto-detection. An invalid explicit path returns a structured error; it never silently falls back.

## Tool Reference

### Game and Mod Discovery

#### `get_game_info`

Returns the game directory, `assemblyFile`, and the current game version (parsed from the game directory's `Version.txt`), etc., which can be passed directly to DecompilerServer `load_assembly(gameDir, assemblyFile)`. Also returns the RimWorld user data directory info `userData` (saves/config/logs, and the `Config/ModsConfig.xml` containing the active mod list).

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `gameDir` | string | Absolute path of the game directory |
| `assemblyFile` | string | Main assembly file name (`Assembly-CSharp.dll`) |
| `managedDir` | string | Absolute path of the managed assemblies directory |
| `workshopDir` | string | Absolute path of the Workshop directory |
| `detectionSource` | string | Detection source (see below) |
| `gameVersion` | object | Game version info (see below; omitted if parsing fails) |
| `userData` | object | User data directory info (see below; omitted if it cannot be located) |

`gameVersion` fields:

| Field | Type | Description |
|---|---|---|
| `versionString` | string | Full version string (e.g. `1.6.4871`) |
| `versionStringWithoutBuild` | string | Version string without build (e.g. `1.6`) |
| `major` | int | Major version number |
| `minor` | int | Minor version number |
| `build` | int | Build number (omitted if absent) |
| `sourceFile` | string | Absolute path of the version source file (`Version.txt`) |

`userData` fields:

| Field | Type | Description |
|---|---|---|
| `userDataDir` | string | User data directory (saves/config/logs) |
| `configDir` | string | The `Config` subdirectory of the user data directory |
| `modsConfigPath` | string | The `Config/ModsConfig.xml` containing the active mod list |
| `userDataExists` | boolean | Whether the user data directory exists |
| `modsConfigExists` | boolean | Whether `ModsConfig.xml` exists |

`detectionSource` values: `command-line-arg`, `steam-root-override`, `steam-registry`, `default-path`.
`gameVersion` comes from `Version.txt` (format `major.minor[.build]`); if the file is missing or cannot be parsed, the entire `gameVersion` is omitted.

`userData` is auto-located per-platform: Windows `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`, macOS `~/Library/Application Support/unity.Ludeon Studios.RimWorld by Ludeon Studios`, Linux `~/.config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios`. The `--user-data-dir` startup argument can override it explicitly; if auto-detection is unsupported on the current platform and it was not explicitly specified, the entire `userData` is omitted (`get_game_info` itself does not error).

#### `list_mods`

Lists mods and game content packs (vanilla Core and official DLCs, `source=Game`). By default it only shows the package IDs of **active** entries.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `mods` | string[] | List of package IDs; `object[]` when `verbose=true` (see below) |
| `count` | int | Number of entries |
| `activeOnly` | boolean | Whether only active entries are returned |
| `activeModsKnown` | boolean | Whether activation state is known (`false` when `ModsConfig.xml` is missing) |

When `verbose=true`: each `mods` element is an object containing `packageId`, `name`, `directoryName`, `source` (`Local`/`Workshop`/`Game`), `path`, `workshopId` (all string) and `isActive` (boolean); additionally returns `duplicates` (object[], duplicate package IDs: `key` string + `mods` object[]), `modsConfigPath` (string), `gameDir` (string), `workshopDir` (string).

Arguments:

| Argument | Default | Description |
|---|---|---|
| `includeInactive` | `false` | Additionally include inactive entries |
| `verbose` | `false` | Show full data (name, directoryName, source, path, workshopId, isActive, duplicates, gameDir, workshopDir, modsConfigPath) |

> If activation state cannot be determined (`Config/ModsConfig.xml` exists in neither the user data directory nor the game directory), it falls back to listing all entries and marks `activeModsKnown=false`.

> Game content packs are listed uniformly with the same form as mods: Core's package ID is `ludeon.rimworld`, DLCs use official package IDs (e.g. `ludeon.rimworld.royalty`); `source=Game`, `path` points to `<game dir>/Data/<directory name>`, and activation state is determined by `ModsConfig.xml` (Core is usually always active, DLCs are active only when enabled).

#### `search_mods`

Searches mods and game content packs (vanilla Core and official DLCs, `source=Game`) by name (package ID / directory name) or regular expression, sorted by match quality, returning the top 5 by default.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `mods` | object[] | List of matched entries (see below) |
| `count` | int | Number of entries on this page |
| `totalMatches` | int | Total number of matches |
| `remaining` | int | Number of remaining results (`totalMatches - count`, min 0) |

`mods` element fields:

| Field | Type | Description |
|---|---|---|
| `packageId` | string | Package ID |
| `name` | string | Name |
| `directoryName` | string | Directory name |
| `source` | string | Source (`Local` / `Workshop` / `Game`) |
| `path` | string | Absolute path of the entry's directory |
| `workshopId` | string | Workshop ID (null if none) |
| `isActive` | boolean | Whether it is active |
| `matchScore` | int | Match score (100 exact / 80 prefix / 60 contains) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `query` | — | Search term (required) |
| `regex` | `false` | When `true`, treat `query` as a regular expression |
| `limit` | `5` | Maximum number of results (1–50) |

Match scores: exact = 100, prefix = 80, contains = 60. An invalid regex returns the `invalid_regex` error.

> Game content packs are included in the unified search with the same form as mods (`source=Game`): e.g. searching `core`, `ludeon.rimworld`, or `royalty` matches vanilla Core and official DLCs, with `path` pointing to `<game dir>/Data/<directory name>`.

#### `get_mod_info`

Resolves a mod by its package ID or directory name and returns the absolute paths of the assemblies (`*.dll`) the mod would **actually load** for a given game version, which can be passed directly to `load_assembly(assemblyPath=...)`. By default it resolves against the current game version (`Version.txt`); `version` can specify another version, and `groupByVersion=true` groups by load directory.

> **Special response for vanilla content packs**: When resolving a game content pack (vanilla Core / official DLC, `source=Game`, e.g. `Core`, `ludeon.rimworld`), it does not resolve via mod load directories; instead it directly returns a special response with `kind="game_content_pack"`, containing: `mod` (`source=Game`), `gameVersion`, `note` (explanatory text), `managedDir` (the game's managed assemblies directory, e.g. `<game dir>/RimWorldWin64_Data/Managed`), `assemblyFile` (main assembly `Assembly-CSharp.dll`), `assemblies` (absolute paths of all `*.dll` in the Managed directory, sorted) and `count`; it does not return `resolvedVersion`/`groups` (content packs do not load assemblies through mod load directories; the game's own code lives in `managedDir`).

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `mod` | object | Matched mod info (`packageId`/`name`/`directoryName`/`source`/`path`, all string) |
| `gameVersion` | object | Game version info (same as `gameVersion` in `get_game_info`) |
| `resolvedVersion` | string | The actually resolved load version (e.g. `1.6`); omitted in the vanilla special response |
| `assemblies` | string[] | Absolute paths of the assemblies (`*.dll`) that would be loaded |
| `count` | int | Number of assemblies |
| `groups` | object[] | Returned when `groupByVersion=true` (omitted by default), see below |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `mod` | — | The mod's package ID or directory name (required) |
| `version` | `current` | Target version to resolve, e.g. `"1.6"`, `"1.5"`; when omitted or `"current"`, uses the game's current version (`Version.txt`) |
| `groupByVersion` | `false` | When `true`, additionally returns `groups`: grouped by load directory (each group has `folder`, `path`, `assemblies`, `count`), ordered from highest to lowest priority |

`groups` element fields (`folder` value is a version directory name / `Common` / `root`):

| Field | Type | Description |
|---|---|---|
| `folder` | string | Load directory name |
| `path` | string | Absolute path of the load directory |
| `assemblies` | string[] | Absolute paths of the assemblies in that directory |
| `count` | int | Number of assemblies in that directory |

**Load directory resolution rules** (replicating the game's `ModContentPack.InitLoadFolders` / `ModAssemblyHandler.ReloadAll`):

1. **loadFolders config** (`<mod root>/LoadFolders.xml`; some old mods put it under `About/`): when a version group matches, only the configured directories are loaded, with no automatic fallback to Common/root. Match order: exact version key (e.g. `1.6.4871`, `v` prefix ignored, group names lowercased) → the highest defined version that is ≤ the target version (in descending string order) → the `default` group. Each `<li>` supports the activation conditions `IfModActive` / `IfModActiveAll` / `IfModNotActive` (comma-separated package IDs; matching ignores the `@version` suffix), and `/` means the root directory; the list is sorted **in reverse** (the last `<li>` has the highest priority).
2. **Version directories** (when there is no loadFolders config): `<mod root>/<major>.<minor>` (e.g. `1.6`) is preferred for an exact match; if it does not exist, all `major.minor` subdirectories are scanned and the **highest one ≤ the target version** is chosen; if all are above the target version, the smallest is taken (the game's fallback behavior).
3. `Common` shared directory: loaded if present.
4. Root directory: always loaded (lowest priority).
5. Assemblies are taken from each load directory's `Assemblies` subdirectory (recursively); for the same relative path, the **higher-priority directory wins** (consistent with the game).

The loading logic is provided by the standalone component `ModContentResolver` (`Services/ModContentResolver.cs`); any root directory + target version can be passed in for reuse.

Error codes:

| Error code | Scenario |
|---|---|
| `mod_not_found` | No match by package ID or directory name (hints give similar candidates) |
| `ambiguous_mod` | The given package ID is duplicated; details list the conflicting mods and suggest using the directory name instead |
| `invalid_version` | The `version` argument is not in `major.minor` form |
| `game_version_unknown` | No `version` was passed and the game's current version cannot be parsed (`Version.txt` missing/invalid) |
| `rimworld_not_found` | The game directory cannot be located |

### Def Database

#### `initialize_def_database`

Builds the Def database for the target version and caches it to SQLite, returning the database state. By default it builds for the game's current version (`major.minor` from `Version.txt`, e.g. `1.6`); repeated calls directly return the cached state (`updateMode="cache-hit"`). Query tools also build it automatically (lazy loading) if it was not explicitly initialized.

Returned fields (inside `data`, default `verbose=false`):

| Field | Type | Description |
|---|---|---|
| `version` | string | Build version (e.g. `1.6`) |
| `updateMode` | string | `cache-hit` / `incremental` / `full` |
| `loadedContentPackCounts` | object | Content pack counts breakdown: `game`/`local`/`workshop` (int) |
| `defCount` | int | Number of effective Defs (counted by the `(type, defName)` composite: different types may share a defName, and each cross-type same-name def counts separately) |
| `templateCount` | int | Number of templates |
| `patchOperationCount` | int | Number of patch operations |
| `languageCount` | int | Number of languages |
| `databaseSizeBytes` | int | Cache file size in bytes |
| `changedFiles` / `addedFiles` / `removedFiles` | string[] | File change lists for incremental updates (omitted when there are no changes) |

With `verbose=true` it additionally returns: `patchFileCount`, `typeCount`, `keyedCount`, `defInjectedCount`, `buildDurationMs` (all int), `timings` (object: `discoverMs`/`parseMs`/`indexMs`/`cacheReadMs`/`cacheWriteMs`/`diffMs`, all int), `cachePath` (string), `activeModsKnown` (boolean).

Arguments:

| Argument | Default | Description |
|---|---|---|
| `version` | `current` | Target version to build (e.g. `"1.6"`, `"1.5"`); when omitted or `"current"`, uses the game's current version |
| `includeInactive` | `false` | Whether to additionally include inactive mods |
| `forceRefresh` | `false` | When `true`, ignores the cache (memory and file), rescans, rebuilds, and rewrites the cache |
| `verbose` | `false` | When `true`, outputs full details: additional `patchFileCount`, `typeCount`, `keyedCount`, `defInjectedCount`, `buildDurationMs`, per-phase `timings`, `cachePath`, `activeModsKnown` |

Error codes: `invalid_version` (`version` is not in `major.minor` form), `game_version_unknown` (default version and the game's current version cannot be parsed).

#### `get_def_data`

Queries a single Def's **post-inheritance-merge** complete XML by `defName` (required argument `defName`). In RimWorld a defName is unique only within its Def type — **different types may share the same defName** (e.g. BiomeDef and FeatureDef both named `TemperateForest`). When the same defName spans multiple types, pass `type` to disambiguate, otherwise `def_ambiguous` is raised.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `defName` | string | Def name |
| `type` | string | Def type (e.g. `ThingDef`) |
| `label` | string | Raw label |
| `isAbstract` | boolean | Whether it is abstract |
| `parentName` | string | Direct parent template Name |
| `parentChain` | string[] | Ancestor chain (root-most ancestor first) |
| `inheritanceDepth` | int | Number of ParentName hops |
| `mod` | string | Source mod, formatted as `packageId (Source)` (e.g. `ludeon.rimworld (Game)`, `brrainz.harmony (Local)`); use `get_mod_info` for full info (name/directoryName/path etc.) |
| `filePath` | string | Absolute path of the file |
| `patchCount` | int | Total number of patch operations actually affecting the Def (defName-level + type-level) |
| `definingSources` | object[] | Listed when the same defName has more than one source (each item contains `mod` (`packageId (Source)`), `filePath`, `loadOrder` int); otherwise omitted |
| `translationLanguage` | string | The language actually used for injection when `injectTranslation=true` (falls back to the default language English when a translation is missing) |
| `xml` | string | Complete XML after inheritance merge; the post-injection result when `injectTranslation=true` |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `defName` | — | Def name (required) |
| `type` | `null` | Optional Def type (case-insensitive): pins down the type when the same defName spans multiple types; treated as not found if it does not match the hit's type |
| `version` | `current` | Target version |
| `injectTranslation` | `false` | When `true`, returns the XML with translations injected (DefInjected scalar fields overridden, missing elements filled in) |
| `language` | `active` | Language used for injection (friendlyNameEnglish); when omitted or `"active"`, uses the active language |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `def_not_found` (no match; hints point to `search_defs`), `def_ambiguous` (no `type` given and the same defName spans multiple types; pass `type` to pin it down), `invalid_version`, `game_version_unknown`.

Use [`get_def_template`](#get_def_template) for templates; use [`search_def_templates`](#search_def_templates) for template search.

#### `get_def_template`

Queries the **pre-inheritance (uninherited)** raw XML by a template `Name` or a Def's `defName` (mutually exclusive, one required). Concrete Defs before inheritance are as incomplete as templates (parent nodes not merged), so they are uniformly treated as the "template" dataset.

- `name` mode: queries by template `Name` (templates are nodes with a `Name` attribute; same-named templates may repeat across mods, which the game allows).
- `defName` mode: queries by `defName`, returning the pre-inheritance raw XML of all Defs with that name (when the same defName has multiple sources, all are returned, sorted by loadOrder ascending).

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `count` | int | Number of returned entries |
| `templates` | object[] | List of matched results (see below) |

`templates` element fields:

| Field | Type | Description |
|---|---|---|
| `name` | string | Template Name (omitted if none) |
| `defName` | string | Def name (omitted if none) |
| `type` | string | Type |
| `isAbstract` | boolean | Whether it is abstract |
| `mod` | string | Source mod, formatted as `packageId (Source)` (e.g. `ludeon.rimworld (Game)`); use `get_mod_info` for full info |
| `filePath` | string | Absolute path of the file |
| `xml` | string | Raw XML before inheritance |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `name` | — | Template `Name` (mutually exclusive with `defName`) |
| `defName` | — | A Def's `defName` (mutually exclusive with `name`; returns raw XML before inheritance) |
| `type` | `null` | Optional Def type (treated as not found if it does not match the template/Def type) |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `invalid_argument` (neither or both of `name` and `defName` passed), `name_not_found` (no match in name mode; hints point to `search_def_templates`), `def_not_found` (no match in defName mode; hints point to `search_defs`), `invalid_version`, `game_version_unknown`.

#### `search_def_templates`

Searches raw nodes (templates + pre-inheritance Defs) by `defName`/template `Name`/`ParentName` string (with `regex=true`, matches defName/Name/ParentName by regex), optionally filtered by `type` (Def type) and `mod` (package ID/directory name), sorted by match quality, returning the top 10 by default. **Does not match labels**: templates don't necessarily have a label, and translation injection happens after template inheritance, so labels and languages are meaningless here. Search is implemented in memory.

Optional `xpath=true`: treats `query` as an XPath 1.0 expression to retrieve raw nodes over the unified Defs document (game-style `SelectNodes`, case-sensitive, can hit single or multiple nodes based on any XML element/predicate, e.g. `query="Defs/ThingDef[@Name=\"BaseMeleeWeapon\"]"`, `query="Defs/ThingDef[defName=\"Knife\"]"`, `query="Defs/ThingDef[@ParentName=\"BaseMeleeWeapon\"]"`). Hits are resolved by defName/Name to all raw records with the same identifier (all sources). With `xpath=true`, `regex`/`type` are ignored while `mod` still applies (post-filters sources of the hit results); the response also includes `matchedDefCount` (number of distinct valid Def identifiers hit by xpath, deduplicated; the pre-inheritance raw nodes of hit Defs are also returned in results). xpath-mode results do not include `matchScore` (only plain-text/regex searches have it) and are sorted by identifier (defName/Name).

Match scores: defName/Name/ParentName exact 100 > prefix 80 > contains 60.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `count` | int | Number of entries on this page |
| `totalMatches` | int | Total number of matches |
| `remaining` | int | Number of remaining results (`totalMatches - offset - count`, min 0) |
| `matchedDefCount` | int | Number of distinct valid Def identifiers hit when `xpath=true` (deduplicated, case-insensitive; omitted in text/regex modes) |
| `results` | object[] | List of matched results (see below) |

`results` element fields:

| Field | Type | Description |
|---|---|---|
| `defName` | string | Def name (omitted if none) |
| `name` | string | Template Name (omitted if none) |
| `parentName` | string | Parent template Name |
| `type` | string | Type |
| `label` | string | Raw label |
| `packageId` | string | Source package ID |
| `matchScore` | int | Match score (100 exact / 80 prefix / 60 contains; omitted in xpath mode) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `query` | — | Search term (required): a regular expression when `regex=true`; an XPath 1.0 expression when `xpath=true` |
| `regex` | `false` | Whether to treat `query` as a regular expression (ignored when `xpath=true`) |
| `xpath` | `false` | Whether to treat `query` as an XPath 1.0 expression to retrieve raw nodes (when true, regex/type are ignored) |
| `type` | `null` | Def type filter (ignored when `xpath=true`) |
| `mod` | `null` | Source filter (package ID or directory name; still applies when `xpath=true`, as a post-filter) |
| `limit` | `10` | Maximum number of results (0=all, actually capped at 50) |
| `offset` | `0` | Pagination offset: skip the first `offset` matches before returning |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `invalid_regex` (invalid regex), `invalid_xpath` (invalid xpath), `mod_not_found` (no match for `mod`), `invalid_version`, `game_version_unknown`.

#### `get_def_patches`

Returns the patch XML that **actually affects** a Def by `defName`, top 5 by default. Relevance is determined with the same game-style XPath evaluation (patches are **not applied**), supporting arbitrary XPath 1.0 (case-sensitive); for same-defName cross-type defs, use `type` to pin down the target Def:

- defName-level (xpath hits the Def itself or any node under it): exact hit, highest priority, `matchLevel="defName"`;
- type-level (xpath without a defName predicate): only patches that actually apply to the Def are kept — the xpath hits the Def, or hits a template on its inheritance chain (`@Name` match present in `parentChain`); unrelated patches are filtered out, `matchLevel="type"`.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `defName` | string | Queried Def name |
| `type` | string | Def type |
| `total` | int | Total number of matching patches |
| `defNameLevelCount` | int | Number of defName-level patches |
| `typeLevelCount` | int | Number of type-level patches |
| `remaining` | int | Number of remaining results (`total - offset - count`, min 0) |
| `patches` | object[] | Patch list (see below) |

`patches` element fields:

| Field | Type | Description |
|---|---|---|
| `operation` | string | Operation class name (e.g. `PatchOperationAdd`) |
| `xpaths` | string[] | All xPaths in that operation (including Sequence/Conditional nesting) |
| `matchLevel` | string | `defName` / `type` |
| `mod` | string | Source mod, formatted as `packageId (Source)` (e.g. `ludeon.rimworld (Game)`); use `get_mod_info` for full info |
| `filePath` | string | Absolute path of the file |
| `xml` | string | Complete operation XML |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `defName` | — | Def name (required) |
| `type` | `null` | Optional Def type (case-insensitive): pins down the type when the same defName spans multiple types |
| `limit` | `5` | Maximum number of results (capped at 50) |
| `offset` | `0` | Pagination offset: skip the first `offset` matches before returning |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `def_not_found` (the database has no such defName), `def_ambiguous` (no `type` given and the same defName spans multiple types), `invalid_version`, `game_version_unknown`.

#### `search_defs`

Searches **valid** Defs by defName, translated label, or description string (by regex when `regex=true`), optionally filtered by `type` (Def type) and `mod` (package ID/directory name), sorted by match quality, returning the top 10 by default. label/description use translated text (specified by `language`, default the active language; falls back to the default language English, then to the raw value, when a translation is missing). Unified in-memory linear scan (search frequency is low; initialization first, no SQLite/FTS acceleration).

Optional `xpath=true`: treats `query` as an XPath 1.0 expression to retrieve Defs over the unified Defs document (game-style `SelectNodes`, case-sensitive, can hit single or multiple Defs, e.g. `query="Defs/ThingDef[statBases/MoveSpeed > 5]"`, `query="Defs/ThingDef[defName=\"A\" or defName=\"B\"]"`). With `xpath=true`, `regex`/`type`/`language` are ignored while `mod` still applies (post-filters sources of the xpath hit results); the response also includes `matchedTemplateCount` (number of distinct template identifiers hit by xpath, deduplicated; valid Defs are returned in results, and when only templates are hit `results` is empty, which can be used to confirm). xpath-mode results do not include `matchScore` (only plain-text/regex searches have it) and are sorted by defName. Hit results are resolved to the effective Def of the matched **(type, defName)** pair — cross-type same-name defs each resolve to their own type (e.g. `Defs/BiomeDef[defName="TemperateForest"]` returns the BiomeDef, `Defs/FeatureDef[...]` returns the FeatureDef), no longer drifting to the wrong type.

> **Important**: the unified Defs document is built from **raw (pre-inheritance) XML** nodes — the same semantics as the game's patch `xPath`. Fields inherited from templates (e.g. `category` inherited from `BuildingBase`) do **not** exist in the raw XML and cannot be matched. Query fields that actually exist in the raw XML — such as `@ParentName`, `@Name`, `defName`, `label`, `description`, `statBases` — e.g. `Defs/ThingDef[@ParentName=\"BuildingBase\" and contains(defName, \"Factory\")]`. To filter by post-inheritance fields, use `get_def_data` on the merged XML instead.

Match scores: defName exact 100 > defName prefix 80 > defName contains 60 > label exact 50 > label prefix 40 > label contains 30 > description exact 25 > description prefix 20 > description contains 15.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `count` | int | Number of entries on this page |
| `totalMatches` | int | Total number of matches |
| `remaining` | int | Number of remaining results (`totalMatches - offset - count`, min 0) |
| `matchedTemplateCount` | int | Number of distinct template identifiers hit when `xpath=true` (deduplicated, case-insensitive; omitted in text/regex modes) |
| `results` | object[] | List of matched results (see below) |

`results` element fields:

| Field | Type | Description |
|---|---|---|
| `defName` | string | Def name |
| `type` | string | Def type |
| `label` | string | Translated label |
| `packageId` | string | Source package ID |
| `matchScore` | int | Match score (see above; omitted in xpath mode) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `query` | — | Search term (required): a regular expression when `regex=true`; an XPath 1.0 expression when `xpath=true` |
| `regex` | `false` | Whether to treat `query` as a regular expression (ignored when `xpath=true`) |
| `xpath` | `false` | Whether to treat `query` as an XPath 1.0 expression to retrieve Defs (when true, regex/type/language are ignored) |
| `type` | `null` | Def type filter (ignored when `xpath=true`) |
| `mod` | `null` | Source filter (package ID or directory name; still applies when `xpath=true`, as a post-filter) |
| `limit` | `10` | Maximum number of results (0=all, actually capped at 50) |
| `offset` | `0` | Pagination offset: skip the first `offset` matches before returning |
| `version` | `current` | Target version |
| `language` | `active` | Language used for search (friendlyNameEnglish; ignored when `xpath=true`) |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `invalid_regex` (invalid regex), `invalid_xpath` (invalid xpath), `mod_not_found` (no match for `mod`), `invalid_version`, `game_version_unknown`.

#### `list_defs_by_type`

Lists all valid defNames by Def type (element name, case-insensitive), sorted case-insensitively, optionally filtered by source with `mod`, with `limit` (0=all, default 0) and `offset` pagination.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `count` | int | Number of entries on this page |
| `total` | int | Total number of matches |
| `remaining` | int | Number of remaining results (`total - offset - count`, min 0) |
| `defNames` | string[] | defName list (sorted case-insensitively) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `type` | — | Def type (required, case-insensitive) |
| `mod` | `null` | Source filter (package ID or directory name) |
| `limit` | `0` | Maximum number of results (0=all, max 10000) |
| `offset` | `0` | Number of entries to skip |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `type_not_found` (the database has no Defs of that type), `mod_not_found`, `invalid_version`, `game_version_unknown`.

#### `list_def_types`

Lists all known Def types (root element names) present in the database, deduplicated case-insensitively and sorted case-insensitively, optionally filtered by source with `mod`, with `limit` (0=all, default 0) and `offset` pagination.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `count` | int | Number of entries on this page |
| `total` | int | Total number of types |
| `remaining` | int | Number of remaining results (`total - offset - count`, min 0) |
| `types` | string[] | Def type list (deduplicated and sorted case-insensitively) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `mod` | `null` | Source filter (package ID or directory name); keeps only types that have at least one valid Def from that source |
| `limit` | `0` | Maximum number of results (0=all, max 10000) |
| `offset` | `0` | Number of entries to skip |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `mod_not_found`, `invalid_version`, `game_version_unknown`.

### Localization Data

#### `list_languages`

Lists all currently available languages (from loaded content packs; scope matches the Def database). Returns the friendly names friendlyNameEnglish of all loaded languages (sorted by folderName, deduplicated by name) and the current active language (friendlyNameEnglish; read from `langFolderName` in the user data directory's `Config/Prefs.xml`, falling back to the default language English when missing/invalid or unmatched). Optionally filter by source with `mod`: keeps only languages that have at least one language directory from that content pack.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `languages` | string[] | All loaded languages (friendlyNameEnglish, sorted by folderName, deduplicated by name) |
| `count` | int | Number of languages |
| `activeLanguage` | string | Current active language (friendlyNameEnglish) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `mod` | `null` | Source filter (package ID or directory name); keeps only languages that have at least one language directory from that source |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `mod_not_found`, `invalid_version`, `game_version_unknown`.

#### `find_translation`

Queries the file containing a translation by string: in the specified language (default the active language), searches **Keyed key-value translations** (`defInjected=false`, default) or **DefInjected injected translations** (`defInjected=true`) according to the `defInjected` switch, with regex support (`regex=true`).

- Keyed: matches `key` (exact 100 / prefix 80 / contains 60) or `value` (contains 40).
- DefInjected: matches `defName` (exact 100 / prefix 80 / contains 60), `field` (exact 50 / prefix 40 / contains 30), or `value` (contains 25).
- With `regex=true`, `query` is matched as a regular expression (case-insensitive); any hit scores: Keyed key 50 / value 25; DefInjected defName 50 / field 50 / value 25.

Returns the top `limit` entries sorted by score descending.

Returned fields (inside `data`):

| Field | Type | Description |
|---|---|---|
| `resolvedLanguage` | string | Language actually used (friendlyNameEnglish) |
| `kind` | string | Search type actually used (`keyed` / `defInjected`) |
| `count` | int | Number of entries on this page |
| `totalMatches` | int | Total number of matches |
| `remaining` | int | Number of remaining results (`totalMatches - offset - count`, min 0) |
| `matches` | object[] | Matched entries (see below) |

`matches` element fields (`keyed` entries contain `key`; `defInjected` entries contain `defName`/`defType`/`field`; the remaining fields are shared by both kinds):

| Field | Type | Description |
|---|---|---|
| `kind` | string | Entry kind (`keyed` / `defInjected`) |
| `key` | string | Translation key (only `keyed`) |
| `defName` | string | Injected target Def name (only `defInjected`) |
| `defType` | string | Injected target Def type, e.g. ThingDef (only `defInjected`) |
| `field` | string | Injected field name, e.g. label/description (only `defInjected`) |
| `value` | string | Translation value |
| `language` | string | Language (friendlyNameEnglish) |
| `isPlaceholder` | boolean | Whether it is a placeholder |
| `line` | int | Line number in the file |
| `filePath` | string | Absolute path of the file |
| `mod` | string | Source mod, formatted as `packageId (Source)` (e.g. `ludeon.rimworld (Game)`); use `get_mod_info` for full info |
| `matchScore` | int | Match score (see the scoring rules above) |

Arguments:

| Argument | Default | Description |
|---|---|---|
| `query` | — | Search term (required): Keyed matches key/value; DefInjected (with `defInjected=true`) matches defName/field/value (case-insensitive); a regular expression when `regex=true` |
| `defInjected` | `false` | Whether to search DefInjected injected translations: `true` matches defName/field/value; `false` (default) searches Keyed key-value translations (key/value) |
| `regex` | `false` | Whether to match `query` as a regular expression |
| `language` | `active` | Target language (friendlyNameEnglish); default the active language |
| `limit` | `5` | Maximum number of results (0=all, max 10000) |
| `offset` | `0` | Pagination offset: skip the first `offset` matches before returning |
| `version` | `current` | Target version |
| `includeInactive` | `false` | Whether to additionally include inactive mods (default: active content only) |

Error codes: `invalid_regex` (invalid regex), `language_not_found` (invalid language), `invalid_version`, `game_version_unknown`.

### Interop

#### `set_interop`

Maintains `<root>\_State\mcp-interop.json`: when another MCP on the same machine (e.g. RimArcho) covers one of this server's tools better, that tool is **removed from `tools/list`** so an agent never sees two answers to the same question. Visibility only — no behavior is changed, and deleting the entry brings the tool back.

Arguments:

| Argument | Default | Description |
|---|---|---|
| `action` | — | `list` (show current shadows), `add` (insert or overwrite one entry), `remove` (delete one entry), `clear` (delete all) |
| `tool` | — | Name of this server's tool to shadow, e.g. `search_defs`. Required for `add` / `remove`; validated against the registered tool names |
| `by` | — | Who takes over the capability, e.g. `ToumanLin/RimArcho`. Required for `add`; recorded and printed in the startup log |
| `reason` | — | Why it was handed over, e.g. "richer sorting rules, covers 1.7". Optional |
| `force` | `false` | `remove`: allow deleting an entry whose `by` differs from this call's `by`. `clear`: must be `true` |

Writes are incremental: `add` touches only the named tool and leaves other entries intact. An unknown tool name is an error (`invalid_argument`) rather than a silent no-op, and removing something that is not there returns `changed: false` instead of failing.

Changes apply on the **next server start** — `tools/list` is fixed for a running process, so responses carry `restartRequired`.

## Data Building and Semantics

### Def Database

- **Build scope**: All `Defs` and `Patches` XML from game data (`Data/Core` and DLCs) + active local/Workshop mods (with `includeInactive=true`, inactive mods are appended to the end of the load order), plus each content pack's `Languages` directory (DefInjected and Keyed).
- **defName uniqueness**: In RimWorld a defName is unique only within one Def type; different types may share the same defName (e.g. BiomeDef and FeatureDef both named `TemperateForest`). "Effective Defs" are keyed by the **(type, defName)** composite: within the same type the last-loaded (highest loadOrder) wins, while cross-type same-name defs each stay independent; `defCount` is counted the same way.
- **Query scope**: All query tools (`list_def_types` / `list_defs_by_type` / `search_defs` / `get_def_data` / `get_def_patches` / `get_def_template` / `search_def_templates` / `list_languages` / `find_translation`) default to active content only; pass `includeInactive=true` to query the database that also contains inactive mods (the two scopes are cached separately, so a prior `initialize_def_database(includeInactive=true)` is recommended before querying inactive content).
- **Caching and incremental updates**: Persisted to `defdb.db`. When XML files change (mtime/length or added/removed), only the affected files are re-parsed and partially updated (`updateMode="incremental"`, reporting `changedFiles`/`addedFiles`/`removedFiles`); if no files changed, the cache is loaded directly (`cache-hit`); a full rebuild only happens with `forceRefresh=true`.
- **Search**: Unified in-memory linear scan (initialization-first: no SQLite/FTS search index is built because search frequency is low and the indexing cost for writes is not worth it).

### XML Inheritance

Replicates the game's `Verse.XmlInheritance`: parent nodes are selected globally by the `loadOrder` assigned per ModsConfig order; `Inherit="False"` replaces wholesale, scalars override, `li` items append, and same-named nodes merge recursively.

### Patch Relevance

Replicates `LoadedModManager.CombineIntoUnifiedXML`: all raw Def/template nodes are merged into a unified `<Defs>` document, and each patch `<xPath>` is evaluated with the game's `SelectNodes` to determine whether it hits (**without applying patches**), supporting any XPath 1.0 expression and single/multiple Def hits.

### Localization

- **Language discovery**: Scanned in the game's priority order (content pack load order × load directory priority, deduplicating same-mod same-language directory names). One language can correspond to multiple directory names — a directory name (or its name with parentheses stripped) that matches any name of an existing language in either direction is merged in; `list_languages` deduplicates by friendlyNameEnglish.
- **Merge and override**: Keyed/DefInjected are merged in traversal order; later-loaded mods override (replicating `SetOrAdd`).
- **External identifiers**: Languages uniformly use friendlyNameEnglish (derived from folderName when `LanguageInfo.xml` is missing); the active language is read from `langFolderName` in the user data directory's `Config/Prefs.xml`, and missing translations fall back to the default language English, then to the raw value.
- **Translation injection**: Both `get_def_data` (`injectTranslation=true`) and `search_defs` label/description translation search only support DefInjected scalar fields (label/description etc.); full-list and index injection are not applied; `filePath` returned by `find_translation` is the file containing that translation (the key-value file for Keyed, the injection file for DefInjected).

## Development

```bash
dotnet build RimworldDataServer.slnx -c Release
dotnet test RimworldDataServer.slnx -c Release
```

Test coverage: directory detection (including explicit-argument priority), game version parsing (multiple `Version.txt` formats / missing), local-first deduplication, duplicate detection, package ID/directory name resolution, active-set reading, search sorting, ModContentResolver (loadFolders parsing / match order / activation condition filtering / automatic directory selection / fallback / priority deduplication / grouping / version override / error codes), Def database (XML inheritance merging, incremental updates, caching, XPath patch relevance, tool-layer JSON output), localization (language discovery and merging, active language resolution, Keyed/DefInjected translation search with regex, translation injection).

## Smoke Tests

`scripts/smoke_test.py` is a standalone MCP stdio client smoke test script (line-delimited JSON-RPC 2.0) that integrates two kinds of tests:

1. **Offline incremental smoke** (does not depend on a game install; keeps only the tests that "need to modify files"): constructs a temporary fake RimWorld directory (`--user-data-dir` points to a nonexistent directory so the fake game directory's `Config/ModsConfig.xml` becomes the only source of active config), and runs three kinds of file-level incremental smoke tests:
   - **Data change**: modify the label in `ModA/Defs/Override.xml`;
   - **Data addition**: add `ModA/Defs/NewWeapon.xml` (new def `MeleeWeapon_Machete`);
   - **Data removal**: delete `NewWeapon.xml`, then remove a def from Core's `ThingDefs_Weapons.xml`.

   After each modification, restart the server (reusing the same cache directory) and verify that `initialize_def_database` reports `updateMode=incremental` with `changedFiles`/`addedFiles`/`removedFiles` correctly categorized, that `defCount` changes correctly, and that the query tools (`get_def_data` / `search_defs` text and xpath / `list_defs_by_type` / `list_def_types`) actually reflect the incremental results. The other read-only tests are covered by the real-environment smoke test and are not repeated here.
2. **Real-environment smoke + performance checks** (read-only; does not modify any real game/mod/config files): start the server without `--game-dir`/`--workshop-dir` so it auto-detects the machine's real RimWorld install (Steam registry / libraryfolders.vdf / default candidate paths); first use `get_game_info` to verify auto-detection works (`detectionSource` should be an auto-detection source), then use real game data (`Data/` + local `Mods/` + Workshop + the real `ModsConfig.xml` active order) to verify all tools return reasonable results, and measure initialization (`forceRefresh` vs `cache-hit`), query, search, and XPath query performance (including the time comparison of first-time unified Defs document building / expression cache reuse).

### Running

```bash
python scripts/smoke_test.py                          # Offline incremental + real-environment smoke
python scripts/smoke_test.py --offline-only           # Offline incremental smoke only (no game install required)
python scripts/smoke_test.py --real-only              # Real-environment smoke only
python scripts/smoke_test.py --build                  # dotnet build -c Release first
```

### Arguments

| Argument | Description |
|---|---|
| `--exe <path>` | Specify RimworldDataServer.exe (defaults to the Release build output) |
| `--build` | Run `dotnet build RimworldDataServer.slnx -c Release` first |
| `--offline-only` | Run only the offline incremental smoke |
| `--real-only` | Run only the real-environment smoke |
| `--cache-dir <path>` | Real-environment SQLite cache directory (default: a temp directory under scripts) |
| `--keep-cache` | Keep the cache directory after the real-environment run (re-running can observe cache-hit) |
| `--test-inactive` | In the real environment, additionally test with inactive content (`includeInactive=true` full build + active/inactive performance split comparison + query isolation; can take tens of seconds on machines with many subscribed-but-disabled mods, off by default) |
| `--tmp-dir <path>` | Parent directory for temp directories (offline fake directory / real-environment cache default to the scripts directory) |
| `--keep` | Keep the temporary fake directory if the offline smoke fails |

Temp directories (offline fake directory / real-environment cache) are created under the `scripts` directory by default (use `--tmp-dir` to specify another parent); terminal output is also written to `scripts/smoke_test.log` (overwritten on each run). Exit code: `0` if all pass, `1` otherwise.
