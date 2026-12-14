# Performance, Dependencies & Documentation Platform

This document covers three foundational engineering tracks: resolving concrete runtime and startup performance bottlenecks, maintaining disciplined NativeAOT NuGet dependencies, and establishing a unified VitePress documentation platform that doubles as the LLM's built-in skill source of truth.

---

## 1. Performance Remediation Plan

### 1.1 Streaming conversation updates

Open text and reasoning rows accumulate deltas in a bounded buffer. Each append identifies the row and its base and resulting revisions. The preview stays stable after its first 240 characters. A replacement, seal or truncation publishes an upsert. A subscriber that exhausts its buffer reconnects from an atomic snapshot.

The frontend validates every append in a change before updating the target slots. Ordinals and catalog order stay fixed. An existing content baseline consumes matching appends directly. Missing baselines and replacement revisions use an addressed content read.

### 1.2 Startup and Deno processes

- The slim ASP.NET Core host loads framework configuration and watches the active application configuration with native file notifications. Set `DOTNET_USE_POLLING_FILE_WATCHER=1` or `true` to select content-aware polling. Unsupported watchers fall back to polling.
- The REPL and plugin host share a content-addressed runtime tree across launches. A complete tree becomes visible atomically. A changed package gets a distinct tree. Host import maps and writable REPL locks are isolated from the shared sources.
- Plugin discovery and file watching stay active without a Deno plugin host. The first worker starts a host and removing the final worker retires it. Declarative contributions remain available independently.
- Registry discovery runs up to four independent queries concurrently and applies results in manifest order. Unchanged imports reuse available package locations across host restarts. A changed lock or missing cached location triggers fresh resolution.
- REPL graph warming runs in the background and stops with the host.

### 1.3 Output renderer and browser assets

Plain Markdown renders directly into an escaped, document-scoped wrapper. The offline highlighter loads with the first fenced block and registers grammars on demand. The renderer uses a stable Deno cache under the platform cache root.

The kernel admits eight outstanding requests and dispatches up to four concurrently. Vue SSR uses two worker slots. Each slot supplies a fresh permissionless realm, discards it after evaluation and warms its replacement. Cancellation terminates the affected evaluation. A renderer process exit invalidates that generation.

Web and editor clients request external styles and retrieve the common stylesheet by SHA-256 through the authenticated rendering API. Each response carries only its component styles and stylesheet version. Inline responses remain available to existing clients.

The executable embeds gzip assets. The browser host negotiates gzip and identity encodings, varies by Accept-Encoding and caches only verified versioned assets and hashed chunks as immutable. Application entry pages always revalidate through a fresh request. Vite shares application and component dependencies and disables the Vue Options API in the browser bundles.

### 1.4 REPL Policy & SQLite Persistence Optimization
- **REPL policy**: Reuse the resolved `esbuild.wasm` path for matching toolchain, directory and dependency inputs. Capture the workspace and authorization snapshot for each REPL generation and use the same effective policy for host and kernel launch paths.
- **SQLite connections & history paging**:
  - A session manager opens up to eight family databases at once. Idle connections are evicted in least-recently-used order. A branch refresh reads only its family.
  - Transcript and history reads share committed run positions with branch lookups. History pages contain up to 32 turns and count up to 6 MiB of encoded turn data. Each turn is encoded once. Durable cursors retain the original prefix across new commits.
- **Search globs** reuse each compiled pattern across the files visited by a search.

---

## 2. NativeAOT dependency policy

Runtime dependencies must support NativeAOT without trimming warnings. The executable uses the following boundaries to keep resource limits and permissions explicit.

- **Provider streams.** Anthropic and Gemini use the BCL `System.Net.ServerSentEvents.SseParser` through `SseStreams`. The shared adapter delivers the final event even when a response ends without a blank line. Provider clients reuse HTTP handlers across requests.
- **Context budgeting.** The [context estimate](context-compaction-and-memory.md) rounds UTF-8 JSON bytes divided by four up to the next integer. Compaction and the context indicator use this estimate. Provider usage determines billing estimates.
- **Patches.** `UnifiedDiff`, `ApplyPatchParser` and `GitDiffParser` enforce byte, line and file limits while supporting bounded Myers diffs and V4A patches.
- **Permissions and skills.** Permission matching and skill frontmatter use restricted grammars. Bundled guides carry a compact index and separate read-only Markdown resources.
- **Persistence.** Direct ADO.NET access through `Microsoft.Data.Sqlite.Core` keeps transactions, schema migration and connection lifetimes explicit.
- **Process isolation and terminals.** Native platform interfaces provide sandboxing and peer identity checks. Terminal input uses the key encoding supported by `Ghostflyby.Pty` and `XTerm.NET`.
- **CLI and workspace search.** Flat command options and search patterns use the runtime's built-in parsing and regular expression APIs.

---

## 3. Unified Documentation Platform (VitePress + Built-In Skills + `llms.txt`)

Establish **`docs/` as the single documentation root** serving human readers, external AI coding tools, and Maieutics's own running LLM from one source of truth.

### 3.1 Tooling & Vite 8 Alignment
- Use **`vitepress@2.0.0-alpha.21`** (`vite: ^8.3.4`, `@vitejs/plugin-vue: ^6.0.9`, `shiki: ^4.5.0`), aligning the documentation toolchain with the Vite 8 / Rolldown stack already used across `deno/`.
- Keep `docs/package.json` and `docs/.vitepress/` independent from `deno/deno.json`'s workspace members (with `srcExclude: ['archive/**']` in VitePress config so historical docs remain archived without entering the built site).
- Generate `@maieutics/plugin-sdk` API reference pages automatically across all 13 public export subpaths via **Deno's native `deno doc --json`** (handling `.ts`, `jsr:`, and `npm:` imports cleanly without TypeDoc/tsconfig shims). Gate JSDoc hygiene progressively with `deno doc --lint` (starting by fixing exported private type references such as re-exporting `McpAdjustServer` from `entry.ts`).

### 3.2 Frontmatter-Driven Built-In Skills (Single Source of Truth for the LLM)
Instead of maintaining hardcoded, contradictory instructions inside tool descriptions (`DenoReplFunctions.cs` vs `system-prompt.json`) or inventing a separate `doc://` protocol, reuse Maieutics's existing `SkillCatalog` + `SkillPromptComposer` + `read_text("skill://...")` pipeline:

- Any Markdown page under `docs/` that carries `maieutics.skill` frontmatter is automatically compiled into an embedded read-only built-in skill at build time:

```yaml
---
title: Deno REPL Runtime API
description: Use globalThis.maieutics tools, resources, subagents, and Deno.jupyter inside repl_execute.
maieutics:
  skill: maieutics-repl
  appliesTo:
    tools: ["repl_execute"]
---
```

- **How it works at runtime**:
  1. A `BuiltInSkillSource` registers embedded skills into `SkillCatalog` at lowest precedence (so workspace or user skills with the same name can override them).
  2. `SkillPromptComposer` filters built-in skills using `appliesTo` (matching active tools/capabilities/output target) and emits only their compact `name: description (skill://{name})` index entries into `## Skills`.
  3. The model loads full guides on demand via `read_text("skill://{name}")`, and users can also reference them explicitly via `$` / `/` composer completions.
- **Recommended page split**:
  - **Tagged as built-in Skills** (high-value runtime playbooks for the active agent):
    - `maieutics-repl` — `globalThis.maieutics.*` (`tools`, `resources`, `model`, `tasks`, `terminal`, `comm`, `ui.form`), URI `fetch`, `Deno.jupyter`, sandboxed `Deno.Command`.
    - `maieutics-rendering` — Vue-in-Markdown, Mermaid, KaTeX, and progressive streaming output rules (replacing the bloated, outdated 2.1 KB description in `DenoReplFunctions.cs` and unconditional 3.2 KB `system-prompt.json` injection).
    - `maieutics-workspace` — `workspace://local/`, mounted `projects/<name>`, `objects://{sha256}`, `task://`, and `AGENTS.md` write-protection semantics.
    - `maieutics-commands` — `%model`, `%plugin`, `%permissions`, `%workspace`, `%session`, `%mcp`, `%status` reference so the agent can guide users accurately.
    - `maieutics-plugin-authoring` — concise guide for authoring Maieutics plugins on demand.
  - **Web Docs + `llms.txt` only** (human setup & bulk API references):
    - Installation, `maieutics.json` full configuration reference, permissions/sandbox internals, architecture roadmap, and the full 13-subpath `@maieutics/plugin-sdk` API reference.
- Clean up stale tool descriptions in `IdeFunctions.cs` (`ide_hover`, `ide_navigate`, `ide_fs_list`) and trim `DenoReplFunctions.cs` once `maieutics-repl` and `maieutics-rendering` built-in skills are active.

### 3.3 Dual Web & `llms.txt` Publishing
- Configure a VitePress `buildEnd` hook (and dedicated `.github/workflows/docs.yml` GitHub Pages workflow) to emit:
  - Full HTML documentation site (`docs/.vitepress/dist/`).
  - Clean raw `.md` mirrors alongside every route.
  - `/llms.txt` curated site index and `/llms-plugin-sdk.txt` single-file SDK bundle so external LLMs authoring Maieutics plugins can fetch the entire SDK contract in one request.
