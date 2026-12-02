# AGENTS.md

Rules for AI agents (and humans) changing this repo. The health baseline here is good — entry validation with `throw`, a real test suite — and the point of this file is to keep it that way instead of drifting into catch-everything.

## A failed read is never a clean answer

- If a catalog build, def index or patch scan cannot read or parse an input, the result must carry that fact. Record it as a warning entry or an explicit failure in the returned object — never as an empty list that reads like "nothing found".
- A `catch` must do one of three things: record the failure in the result, rethrow, or be a documented best-effort helper with a one-line comment saying why ignoring it is safe.
- `catch { }` and `catch { return new List<T>(); }` on a query path are bugs.

## Validate at the entry, trust inside

- `throw new ArgumentException(..., nameof(x))` belongs at the service boundary — once. Keep the existing pattern.
- Internal helpers receive validated data and do not repeat the same `IsNullOrWhiteSpace` check three frames down the call chain.
- No `ArgumentNullException` walls on private methods; if a value can really be null, fix the caller.

## Do not write code for situations that have not happened

- No defensive branch for hypothetical input unless a real case produced it. If you believe a guard is needed but cannot show the case, say so first — risk and cost — and let the maintainer decide.
- No abstraction until there are at least three real call sites.
- Do not add a retry/sleep/fallback loop to paper over a race that has not been observed.

## Where the rules do not apply

- MCP tool methods: never throw at the protocol layer. Catch, return `ok = false` with a readable message, keep the server alive. That is protocol survival, not padding.
- Reading third-party mod XML: per-file `catch { continue; }` is correct, but the skipped count must appear in the output.

## Review checklist before committing

- [ ] Every new `catch` matches one of the three allowed shapes.
- [ ] Any new "could not read X" path adds a visible warning, not an empty list.
- [ ] No duplicated null/empty checks across layers.
- [ ] `dotnet test` passes; `scripts/smoke_test.py` still runs against the local install.
- [ ] New tool → row in `README.md` and `README.zh-CN.md`.

---

## 中文摘要

- 读不到、解析不了不能表现成"没找到"：要在结果里留一条警告或显式失败，不能返回空列表。
- `catch` 只允许三种形态：写进结果、重新抛出、有注释说明的尽力而为。查询路径上的空 `catch { }` 视为 bug。
- 校验只在服务边界做一次（沿用现有 `throw new ArgumentException(..., nameof(x))`），内部函数信任调用方，不逐层重复判空。
- 不为没发生过的场景预写防御分支；要加先说清风险和代价，由维护者拍板。不足三个真实调用点不做抽象。
- 例外：MCP 工具方法不能把异常抛到协议层，转成 `ok = false` + 可读信息；读别人模组文件允许逐文件跳过，但跳过数量要出现在输出里。
