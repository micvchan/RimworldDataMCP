---
name: rimworld-data
description: Use when working with the RimworldDataServer MCP server to locate the RimWorld game and mods, resolve the assemblies a mod would actually load, query Def data (valid Defs, templates, patch relevance), and look up localization (Keyed / DefInjected). Prefer this skill over shell-scanning the game directory.
---

# RimworldDataServer MCP

Primary source of truth for RimWorld game/mod layout, Def data, and localization. Hand the assembly paths it resolves to DecompilerServer's `load_assembly`.

Tools by capability:
- **Discovery**: `get_game_info` (install/version/user data), `list_mods`, `search_mods`, `get_mod_info` (actual loaded `*.dll` paths).
- **Def database**: `initialize_def_database`, `search_defs`, `get_def_data`, `get_def_patches`, `get_def_template`, `search_def_templates`, `list_defs_by_type`, `list_def_types`.
- **Localization**: `list_languages`, `find_translation`.

## Default Workflow

1. `get_game_info` — confirm install, game version, user data dir.
2. `search_mods` / `list_mods` to locate a mod → `get_mod_info` for its loaded `*.dll` paths → DecompilerServer `load_assembly`.
3. `initialize_def_database` to build/confirm the cache (query tools lazy-build on first use; call it explicitly for `includeInactive=true`).
4. Query Defs: `search_defs` → `get_def_data` → `get_def_patches`; `get_def_template` / `search_def_templates` for raw pre-inheritance nodes; `list_def_types` / `list_defs_by_type` to enumerate.
5. `list_languages` / `find_translation` for localization.

## Core Concepts

- A defName is unique only within its Def type; cross-type duplicates exist (BiomeDef and FeatureDef both `TemperateForest`). When ambiguous, pass `type`.
- Valid Def (post-inheritance, complete) vs raw template (pre-inheritance, unmerged): valid tools = `get_def_data` / `search_defs` / `list_defs_by_type` / `list_def_types` / `get_def_patches`; raw tools = `get_def_template` / `search_def_templates`. If the XML you got looks incomplete, you got the raw form.
- Queries default to active content only, version `"current"` (the game's `major.minor`); pass `includeInactive=true` / explicit `version` when needed.

## Recovery Rules

- `def_not_found` / `name_not_found` / `type_not_found` / `mod_not_found` / `language_not_found`: enumerate with the matching search tool (`search_defs` / `search_def_templates` / `list_def_types` / `search_mods` / `list_languages`).
- `def_ambiguous` / `ambiguous_mod`: pass `type` / switch to the directory name.
- `invalid_version` / `game_version_unknown`: pass an explicit `major.minor` version (e.g. `"1.6"`).
- `invalid_xpath`: XPath runs over the **raw (pre-inheritance)** Defs document — template-inherited fields (e.g. `category`) don't exist there; match raw fields (`@ParentName`, `@Name`, `defName`, `label`, `statBases`) or use `get_def_data` for merged XML.
- `invalid_regex`: fix the pattern or set `regex=false`.

## Tool Choice Bias

- `get_mod_info` beats guessing load directories (LoadFolders.xml / version dirs / Common / root resolution, priority dedup).
- `get_def_patches` beats manual greps — game-style XPath relevance (defName-level vs type-level) without applying patches.
- `search_defs` / `search_def_templates` beat shell greps for unknown defNames / templates.
- `get_def_data(injectTranslation=true)` beats separate translation lookups for a complete readable Def.
- `find_translation` beats raw file greps for locating a translation file by string.
- Shell tools are a last resort, not for ordinary Def/mod discovery.
