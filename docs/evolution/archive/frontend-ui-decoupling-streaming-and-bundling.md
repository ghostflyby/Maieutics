# Frontend Library Decoupling, Streaming UI Performance, and Bundle Optimization

> **Archived status**: Completed on `perf/frontend-ui`. Implemented acyclic frontend package dependencies (`maieutics-frontend` owning `commTransport.ts`, `renderProtocol.ts`, and `conversationTypes.ts`), shared `mountPresenterComponent` (`presenter.ts`) and unified SVG/HTML sanitization (`sanitize.ts`), shared `renderMarkdown` and `contextUsageIndicator` helpers, removal of thin VS Code compatibility shims, decoupled Web `BrowserAppModel` updates with microtask coalescing and cached `conversationHistory.host`, `O(1)` incremental `TextCache.append` with lazy pin evaluation, background `BrowserSession` LRU eviction, debounced Find with `.shiki` `getComputedStyle` bypass, restored Vue PatchFlag and `v-model` listener reuse in `componentWorker.ts`, structural `withinCommandLimit` and `TreeWalker` guard in `protectedComponent.ts`, VS Code multi-entry shared chunks and cached/live-only `component-worker.js`, and Web `defineAsyncComponent` dialogs, lazy Chinese shared catalogs, and test-mode `components.js` isolation. Follow-ups intentionally deferred: retiring remaining `renderer.js` passive markup helpers into Vue and sharing additional Web/VS Code conversation subcomponents in `maieutics-ui/vue/`.

## Context and Scope

The browser shell (`deno/maieutics-web/`), VS Code extension (`deno/maieutics-vscode/`), shared UI library (`deno/maieutics-ui/`), output client (`deno/maieutics-output-client/`), and host-neutral frontend contracts (`deno/maieutics-frontend/`) share the streaming conversation rendering and management surface.

Audit of these packages uncovered severe streaming UI main-thread bottlenecks, a three-package circular dependency, duplicated rendering and host adapters, and redundant multi-copy bundle outputs:

- **Three-package circular dependency**: `maieutics-frontend/frontendProtocol.ts` imports from `maieutics-output-client`, `maieutics-output-client/conversation.ts` imports from `maieutics-ui`, and `maieutics-ui` imports from `maieutics-frontend`—contradicting `deno/AGENTS.md`'s rule that `maieutics-frontend` is host-neutral and DOM-free.
- **Dual tool/turn rendering & host duplication**: `maieutics-output-client/renderer.js` (1,455 untyped lines) duplicates `maieutics-ui/vue/OutputBlockHost.vue` (tool blocks, usage/cost formatting, diff truncation, inline CSS); SVG allowlist sanitization is duplicated between `conversation.ts` and `protectedComponent.ts`; `mountPresenterComponent` and `renderMarkdown` are copy-pasted between `maieutics-web` and `maieutics-vscode`; `maieutics-web/application.ts` re-implements `contextUsageIndicator` from `maieutics-frontend/usageDetails.ts`; and `ConversationApp.vue` (1,682 lines) duplicates Web's queue/pending-input/prompt-arg/usage/model panels.
- **Per-token full Vue tree rebuild in Web**: Every `view.change` token delta in `maieutics-web/session.ts` (`observeView`) and every `EventFrame` in `observeEvents` unconditionally calls `this.changed()`, synchronously running the 600-line `buildViewModel()` and creating a brand-new `conversationHistory.host` object literal—forcing Vue to re-render the entire app shell and all mounted `OutputBlockHost` rows twice per token.
- **`O(N^2)` main-thread UTF-8 encoding per token in `ConversationRuntime` / `TextCache`**: Every `append` delta calls `TextCache.put`, which allocates a new `TextEncoder()` and encodes the entire accumulated string (up to 200 KB) plus `JSON.stringify(presentation)` on every token (~200 MB of transient allocations per 10k-token reply).
- **In-conversation Find layout thrashing & `componentWorker` deoptimization**: `onFindInput` has no debounce, and `find.ts` (`collectText`) calls `getComputedStyle(element)` on every Shiki syntax-highlight `<span>` across shadow roots on every scroll/resize/commit; `componentWorker.ts` forces `patchFlag = -2` on all components (even non-progressive ones) and re-emits `listen` RPCs on every `v-model` update; `protectedComponent.ts` runs `JSON.stringify(commands).length` after binary-graph decoding.
- **Bundle duplication & eager loading**:
  - `maieutics-vscode/vite.config.ts` bundles **5 separate copies** of Vue 3 + `actor-runtime` (`conversation.js`, `sessions.js`, `providers.js`, `pluginSettings.js`, `component-worker.js`), and `conversationPanels.ts` re-reads and inlines 152 KB `component-worker.js` into every webview HTML even for read-only snapshots.
  - `maieutics-web` eagerly bundles all settings/management/file-review dialogs, all 6 `en`/`zh-CN` localization catalogs, and test-only `components.js` into the embedded production assets, and never LRU-evicts inactive `BrowserSession`s (throwing `view_capacity` after 8 visited sessions instead of evicting idle background observers).

### Exclusive Ownership Domain

- `deno/maieutics-frontend/`
- `deno/maieutics-ui/`
- `deno/maieutics-output-client/` (all files **except** `renderDom.ts`, owned by [Output Renderer MathML Migration and Code Splitting](output-renderer-mathml-and-code-splitting.md))
- `deno/maieutics-web/`
- `deno/maieutics-vscode/`
- `Maieutics/Frontend/BrowserFrontend.cs` (only if asset list / chunk serving needs adjustment for lazy Web chunks)

### Soft Dependencies

- Builds cleanly after [Output Renderer MathML Migration and Code Splitting](output-renderer-mathml-and-code-splitting.md) settles `renderDom.ts` and native MathML styling.

---

## Design and Implementation Specifications

### 1. Break the Three-Package Circular Dependency and Consolidate Shared Renderers/Helpers

- **Targets**:
  - `deno/maieutics-frontend/frontendProtocol.ts`, `usage.ts`, `usageDetails.ts`, `turnView.ts`
  - `deno/maieutics-output-client/renderProtocol.ts`, `commTransport.ts`, `conversation.ts`, `protectedComponent.ts`, `renderer.js`
  - `deno/maieutics-ui/core/types.ts`, `deno/maieutics-ui/mod.ts`, `deno/maieutics-ui/vue/OutputBlockHost.vue`
  - `deno/maieutics-web/presentation.ts`, `transport.ts`, `application.ts`
  - `deno/maieutics-vscode/webview/conversation.ts`, `client.ts`, `outputRendering.ts`, `uiBridge.ts`, `webview/presentation.ts`
- **Target design**:
  - **Strict acyclic dependency DAG** (`maieutics-frontend` → `maieutics-output-client` → `maieutics-ui` → hosts `maieutics-web` / `maieutics-vscode`):
    - Move pure wire-protocol modules (`renderProtocol.ts`, `commTransport.ts`) and host-neutral data interfaces (`ConversationEntry`, `TextContent`, `ConversationBlockSurface`, `ConversationLocalizer`) into `deno/maieutics-frontend/` (keeping `maieutics-frontend/` 100% DOM-free).
    - Re-export from their prior locations only if external imports require transitional compatibility, with zero cyclic imports between the three packages.
  - **Retire duplicated rendering code in `renderer.js` & unify SVG sanitization**:
    - Audit all remaining callers of `deno/maieutics-output-client/renderer.js` (including passive/offline snapshot rendering in `maieutics-web/presentation.ts` and tests).
    - Replace duplicated `usageMeta`/`formatTokens`/`formatCost` and `diffBodyLines` in `renderer.js` with imports from `maieutics-frontend/usage.ts` and `turnView.ts`; converge live/passive tool presentation rendering onto one shared implementation (`OutputBlockHost.vue` or a slim typed presentation module without the 1,455-line imperative HTML string builder and duplicated inline CSS `STYLE`).
    - Unify `sanitizeSvg` (`conversation.ts`) and the SVG/HTML allowlist sanitizer (`protectedComponent.ts`) into one shared `sanitize.ts` module inside `maieutics-output-client/`.
    - In `renderer.js` (or its replacement) `hydrate` path: stop running throwaway `renderMarkdown(blocks[index], fallback)` DOM rendering and `JSON.stringify([blocks[index], ...])` on every streaming delta when SSR rendering is already active.
  - **Eliminate Web vs VS Code host duplication**:
    - Extract one shared `mountPresenterComponent(options, transportCallbacks)` into `maieutics-output-client/` consumed by both `maieutics-web/presentation.ts` and `maieutics-vscode/webview/conversation.ts`.
    - Extract one shared `renderMarkdownWithStyles(...)` helper into `maieutics-output-client/` (or `maieutics-frontend/`) consumed by both `BrowserConnection.renderMarkdown` and `FrontendClient.renderMarkdown`.
    - Replace `contextHeader` in `maieutics-web/application.ts` with `contextUsageIndicator` from `maieutics-frontend/usageDetails.ts`.
    - Remove dead 2–7 line compatibility re-export shims (`maieutics-vscode/outputRendering.ts`, `uiBridge.ts`, `webview/presentation.ts`) after updating internal imports.
    - Where practical without breaking VS Code-specific UX, extract shared Vue subcomponents (`QueuePanel`, `PendingRequestList`, `RequestForm`, `ModelProfileSelect`) into `maieutics-ui/vue/` and reuse them in both `BrowserApp.vue` and `maieutics-vscode/webview/ConversationApp.vue`.

### 2. Decouple Web `BrowserAppModel` Rebuilds from Token Deltas and Fix `TextCache` `O(N^2)` Encoding

- **Targets**:
  - `deno/maieutics-web/session.ts` (`observeView`, `observeEvents`, `onCommit`)
  - `deno/maieutics-web/application.ts` (`changed`, `buildViewModel`, `this.sessions`)
  - `deno/maieutics-web/components/BrowserApp.vue`
  - `deno/maieutics-ui/core/runtime.ts` (`#applyAppend`, `#contentPins`, `apply`)
  - `deno/maieutics-ui/core/cache.ts` (`TextCache.put`)
  - `deno/maieutics-ui/core/types.ts` (`textBytes`)
- **Target design**:
  - **Eliminate per-token full Vue tree re-renders in `maieutics-web`**:
    - In `observeView`, when a `view.change` contains only content appends/updates handled internally by `ConversationRuntime`, do **not** call `this.changed()` (call `this.changed()` only when shell-level state changes, such as `activeRunId` transitioning).
    - In `observeEvents`, skip `this.changed()` on pure `text.delta` / `reasoning.delta` frames that do not mutate shell run state, tool list, requests, title, or usage.
    - Stabilize `conversationHistory.host` and action callback object references (caching per active session / updating only when session identity or capability flags change) and coalesce remaining shell `changed()` notifications via a single microtask/animation-frame scheduler instead of synchronous rebuilds per frame.
  - **`O(1)` incremental byte accounting in `TextCache` & `ConversationRuntime`**:
    - Hoist a module-level `const utf8Encoder = new TextEncoder()` in `maieutics-ui/core/types.ts`.
    - Add `TextCache.append(key, deltaText, pinned)` (or pass `deltaBytes` + cached `presentationBytes` on the cache entry) so `#applyAppend` computes `entry.bytes + textBytes(operation.text)` in `O(delta.length)` instead of encoding the entire accumulated 200 KB text and `JSON.stringify(presentation)` on every token.
    - Avoid rebuilding two fresh `Set`s inside `#contentPins()` when no eviction is triggered (pass a lazy getter `() => this.#contentPins()` into `TextCache.put`/`append`, only evaluating pins when `required > this.capacity`).
  - **LRU eviction for background `BrowserSession`s**:
    - In `maieutics-web/application.ts`, when opening a new session would exceed the 8-session cap, LRU-evict the oldest inactive background session that has no unsent draft and no in-flight run (closing its WebSockets and disposing its `ConversationRuntime` / `PresentationResources`), throwing `view_capacity` only if all 8 sessions are actively pinned by drafts or running turns.

### 3. Fix In-Conversation Find Layout Thrashing and Protected Component Worker Overhead

- **Targets**:
  - `deno/maieutics-ui/core/find.ts` (`collectText`)
  - `deno/maieutics-ui/vue/ConversationHistorySurface.vue` (`onFindInput`, `rebuildFindHighlights`)
  - `deno/maieutics-output-client/componentWorker.ts` (`patchFlag`, `textModel`/`selectModel`/`checkModel`/`radioModel`)
  - `deno/maieutics-output-client/protectedComponent.ts` (command batch size check, `TreeWalker`, heartbeat)
- **Target design**:
  - **Find debounce & avoid `getComputedStyle` on syntax-highlight spans**:
    - Debounce `onFindInput` (e.g., 100–150 ms; immediate on Enter) and coalesce `rebuildFindHighlights` per animation frame.
    - In `collectText`, fast-skip `getComputedStyle(element)` for inline syntax-highlight `<span>` elements (e.g., inside `.shiki` / `code` without inline `style` or `hidden` attribute) while preserving exact visibility skipping for `hidden`, closed `<details>`, and elements with visibility/display rules (`find_conformance.ts`).
  - **Restore Vue PatchFlag optimization & fix `v-model` RPC churn in `componentWorker.ts`**:
    - Apply `patchFlag = -2` deoptimization **only** when `progressive` rendering is active (matching `vueIslands.ts`), leaving static/non-progressive presenter components on Vue's optimized PatchFlag diff path.
    - Remove redundant `created()` -> `el.addEventListener()` calls from `textModel.beforeUpdate`, `selectModel.updated`, `checkModel.updated`, and `radioModel.updated` (listeners are already attached in `created()`), eliminating duplicate `"listen"` RPC messages on every reactive update.
  - **Avoid `JSON.stringify` after binary decode in `protectedComponent.ts`**:
    - Measure or enforce the 512 KB command-batch payload cap on the raw Actor binary-graph frame size (or via lightweight structural counting) rather than calling `JSON.stringify(commands).length` after deserialization.
    - Skip creating a `document.createTreeWalker` for plain text/comment nodes or elements without child nodes.

### 4. Eliminate Multi-Copy Bundles in `maieutics-vscode` and Lazy-Load Heavy Surfaces in `maieutics-web`

- **Targets**:
  - `deno/maieutics-vscode/vite.config.ts`
  - `deno/maieutics-vscode/conversationPanels.ts` & `webview/conversation.ts`
  - `deno/maieutics-web/vite.config.ts`, `components/BrowserApp.vue`, `localize.ts`
  - `deno/pack_assets.ts`, `Maieutics/Frontend/BrowserFrontend.cs`
- **Target design**:
  - **VS Code shared webview chunks + cached/lazy `component-worker.js`**:
    - Build `conversation.ts`, `sessions.ts`, `providers.ts`, and `pluginSettings.ts` as multi-entry ES module inputs in a single Vite build with shared chunk splitting (keeping `component-worker.js` standalone since it runs in an isolated blob Worker). Verify `<script type="module" nonce="...">` works cleanly with VS Code webview CSP and `webview.asWebviewUri(...)`.
    - Cache `dist/webview/component-worker.js` in memory in `conversationPanels.ts` (reading once instead of on every panel open), **omit** `<script id="component-source">` entirely for read-only snapshot panels (`!this.isLive`), and optionally fetch the worker script lazily via Actor RPC only on the first `ProtectedComponents.mount()`.
  - **`maieutics-web` lazy panels, on-demand locale catalogs, and test-entry isolation**:
    - Convert rarely opened surfaces in `BrowserApp.vue` (`ApiManagementView`, `ManagementPanel`, `FileReviewDialog`, `HistorySearchDialog`, `BranchActionDialog`, `InspectorDrawer`, `TerminalDrawer`, `SnapshotReader`) to `defineAsyncComponent(() => import(...))`.
    - Load only the active locale's catalogs dynamically (`import("./locales/zh-CN.json")` vs `en.json`) instead of bundling all 6 locale JSON files into the initial chunk.
    - Move test-only `components.js` (`mod.ts`) to a dedicated `build:test` mode so production `dist/embedded` omits it and Rolldown can split lazy chunks cleanly.
    - Update `deno/pack_assets.ts` and `Maieutics/Frontend/BrowserFrontend.cs` if needed so all emitted Vite JS chunks (`^[\w-]+\.js$`) are gzipped, content-hashed, and served with immutable cache headers through `/ui/`.

---

## Invariants and Guardrails

- **Source-only frontend libraries**: `maieutics-frontend/`, `maieutics-ui/`, and `maieutics-output-client/` remain source-only workspace libraries compiled directly by hosts and never emit standalone `dist/` directories (`deno/AGENTS.md`).
- **Security & isolation**: Preserve Shadow DOM isolation, untrusted HTML/SVG allowlist sanitization (CodeQL clean), `srcdoc` `<iframe>` CSP drop in `maieutics-vscode/webview/componentChannel.ts`, component byte/node/listener ceilings, and watchdog responsiveness enforcement.
- **No process globals**: Keep all session/workspace state strictly per-instance (never store state in module globals).
- **Zero-sleep browser tests**: All real browser conformance tests (`test:browser`) must continue to pass deterministically with zero fixed sleeps, and VS Code packaging (`deno task --config maieutics-vscode/deno.json package` / `check:publish`) must succeed cleanly.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`deno/maieutics-ui` & `deno/maieutics-frontend` & `deno/maieutics-output-client`**:
   - Dependency direction check asserting `maieutics-frontend` has zero imports from `maieutics-output-client` or `maieutics-ui`, and `maieutics-output-client` has zero imports from `maieutics-ui`.
   - `TextCache` incremental `append` test verifying exact byte count parity with full UTF-8 encoding and `O(1)` eviction trigger behavior.
   - `find_conformance.ts` verifying hidden/closed-`<details>`/Shiki match behavior remains exact.
   - `componentWorker` test verifying static presenter components retain PatchFlag optimization and `v-model` updates do not emit duplicate `"listen"` commands.
2. **`deno/maieutics-web`**:
   - Test verifying `text.delta` / content-only `view.change` frames update `ConversationRuntime` without triggering `buildViewModel()` or replacing `conversationHistory.host` identity.
   - Background `BrowserSession` LRU eviction test: visiting > 8 idle sessions transparently evicts the oldest idle session instead of throwing `view_capacity`, while preserving sessions with drafts or active runs.
   - `deno task --config maieutics-web/deno.json test:browser` passing end-to-end with lazy chunks and on-demand locales.
3. **`deno/maieutics-vscode`**:
   - Multi-entry build verification confirming shared Vue chunk emission, reduced VSIX size, CSP compatibility, and read-only snapshot HTML omitting `<script id="component-source">`.

### Verification Commands

```bash
cd deno && deno task build && deno task check && deno task fmt && deno task lint && deno task test
cd deno && deno task --config maieutics-web/deno.json test:browser
cd deno && deno task --config maieutics-vscode/deno.json check:webview && deno task --config maieutics-vscode/deno.json test:host
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~BrowserFrontend"
```
