# Performance, Dependencies & Documentation Platform

This document covers three foundational engineering tracks: resolving concrete runtime and startup performance bottlenecks, maintaining disciplined NativeAOT NuGet dependencies, and establishing a unified VitePress documentation platform that doubles as the LLM's built-in skill source of truth.

---

## 1. Performance Remediation Plan

### 1.1 Streaming Conversation Hot Path (Highest Impact)
- **Root cause**: `FrontendConversationView` concatenates full strings on every `text.delta` / `reasoning.delta` (`O(N^2)` allocations under `_gate`), allocates fresh operation/subscriber arrays, and emits `upsert` instead of `append`. The frontend (`deno/maieutics-ui/core/runtime.ts`) already supports `append`, so receiving `upsert` forces an HTTP `GET /view/content` refetch and full projection slot re-sort on every streamed delta.
- **Target**:
  - Switch `FrontendConversationView` to `StringBuilder`-backed block accumulation and emit true incremental `append` operations for open streaming blocks.
  - Optimize `deno/maieutics-ui/core/projection.ts` so `append` updates the target row in place without cloning/re-sorting the entire `#slots` map.

### 1.2 Startup Latency & Deno Process Fan-Out
- **Root causes**:
  - `PluginHostModule` and `DenoReplModule` extract overlapping embedded `.ts` trees into fresh random GUID temp directories on every boot, invalidating Deno's `file://` module and V8 bytecode caches (`DenoReplModule` also leaks its temp dir).
  - `PluginHostManager.StartAsync` blocks host startup on sequential `deno info --json` discovery and spawns the Deno plugin host unconditionally even when 0 plugins are installed.
  - `DenoModuleGraphWarmer` concurrently runs `deno cache` at boot; `MaieuticsHost` enables global 4 s polling file watching (`DOTNET_USE_POLLING_FILE_WATCHER=1`) and uses `WebApplication.CreateBuilder` instead of `CreateSlimBuilder`.
- **Target**:
  - Extract embedded Deno packages once into a **content-addressed** cache directory (`<CacheRoot>/runtime/<sha256>/`) shared between `PluginHost` and `DenoRepl` so Deno's bytecode cache hits across restarts.
  - Make `PluginHost` lazy when zero plugins exist; run `deno info` in parallel with bounded concurrency only when manifests/lockfiles change.
  - Switch `MaieuticsHost` to `WebApplication.CreateSlimBuilder` and use OS native file watchers by default (falling back to polling only when explicitly configured or on unsupported mounts).

### 1.3 Output Renderer (`service.js`) & Frontend Bundle Optimization
- **Root causes**:
  - `deno/maieutics-output-renderer/dist/runtime/service.js` is **7.6 MB uncompressed** (eagerly bundling all 24 Shiki grammars, `mathjax-full`, `beautiful-mermaid`, `@vue/compiler-sfc`, and a 123 KB stringified worker source), copied into a fresh GUID dir with an empty `DENO_DIR` on every launch, serialized behind `SemaphoreSlim(1, 1)`.
  - Every render JSON response repeats the full 30 KB `_css`; plain Markdown runs `renderToString(createSSRApp(...))`; every Vue SSR call creates and destroys a new `Worker(data:...)`.
  - `/ui/*` static assets are served uncompressed with `Cache-Control: no-store`, and `Maieutics.csproj` embeds ~8.6 MB of uncompressed JS/CSS inside the NativeAOT binary.
- **Target**:
  - Lazy-load Shiki language grammars on demand and persist `DENO_DIR` across restarts under `<CacheRoot>/renderer/`.
  - Serve renderer CSS once via a versioned stylesheet endpoint rather than duplicating 30 KB in every JSON render payload.
  - Bypass `createSSRApp` for plain Markdown; pool warm Vue SSR workers instead of spawning a fresh `data:` worker per render; allow bounded concurrency on independent render requests.
  - Gzip embedded static assets in `Maieutics.csproj` (cutting ~6 MB from the NativeAOT binary) and serve hashed `/ui/*` assets with `Cache-Control: immutable` + `Content-Encoding: gzip`.
  - Set `__VUE_OPTIONS_API__: false` and enable shared chunk splitting in `deno/vite.ts`.

### 1.4 REPL Policy & SQLite Persistence Optimization
- **REPL policy**: Cache the resolved `esbuild.wasm` path in memory and reuse the computed `DenoReplPolicy` inside `DenoReplProcess.StartAsync` instead of running `DenoReplPolicyBuilder.BuildAsync` (spawning `deno eval` + walking up to 10,000 workspace entries) 2–3 times per REPL launch.
- **SQLite connections & history paging**:
  - A session manager opens up to eight family databases at once. Idle connections are evicted in least-recently-used order. A branch refresh reads only its family.
  - Transcript and history reads share committed run positions with branch lookups. History pages contain up to 32 turns and count up to 6 MiB of encoded turn data. Each turn is encoded once. Durable cursors retain the original prefix across new commits.
- **Search globs**: Cache compiled `Regex` instances in `Maieutics/Execution/SearchGlobs.cs` instead of recompiling per visited file.

---

## 2. NativeAOT-First NuGet Dependency Policy

Maieutics maintains a lean, zero-trimming-warning NativeAOT runtime dependency set (currently 7 runtime NuGet packages). Changes should follow strict AOT and security criteria:

### Recommended Additions / Replacements
1. **BCL `System.Net.ServerSentEvents.SseParser`** (built into `net10.0`, zero external package): Replace the manual SSE line parser in `AnthropicMessagesChatClient` and share it with the upcoming Gemini provider.
2. **`Microsoft.ML.Tokenizers`** (`TiktokenTokenizer`, NativeAOT-compatible): Adopt when implementing local pre-flight token budgeting and context compaction rather than hand-rolling BPE tokenization.

### Keep Hand-Rolled (Do Not Replace With Heavy Libraries)
- **Diff / Patch (`UnifiedDiff`, `ApplyPatchParser`, `GitDiffParser`)**: Security-bounded Myers diff with explicit byte/line/file caps and OpenAI V4A format support not matched by AOT-clean NuGets.
- **Permission & Frontmatter Parsers (`PermissionMatching`, `SkillFrontmatter`)**: Deliberately restricted, reflection-free security subsets; full YAML libraries add reflection/AOT friction and alias/anchor attack surface.
- **SQLite Access (`Microsoft.Data.Sqlite.Core` direct ADO.NET)**: Minimal overhead and full NativeAOT predictability compared to ORMs.
- **OS Sandboxing & PTY Key Encoding**: Platform-specific Seatbelt / Bubblewrap / seccomp BPF / peer-credential P/Invokes and terminal input DSL atop `Ghostflyby.Pty` + `XTerm.NET`.
- **Flat CLI Options & `SearchGlobs`**: Tiny footprints (<100 LOC); simply add Regex caching to `SearchGlobs`.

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
