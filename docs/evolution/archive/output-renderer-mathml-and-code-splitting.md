# Output Renderer Native MathML Migration, Code Splitting, and DOM Reconciliation Optimization

> **Archived status**: Completed on `perf/renderer-mathml` (with enduring staging and guide details synced into [storage-layout.md](../../contracts/storage-layout.md) and [rendering.md](../../guides/rendering.md)). Implemented native MathJax `TeX -> MathML` via `SerializedMmlVisitor` (dropping `mathjax-full/js/output/svg.js` and its 1.06 MB font paths), shared bounded LRU `RenderCache`s for math/Shiki/Mermaid across ordinary and Vue Markdown, Vite ES code splitting with lazy per-language Shiki grammar loading (including `[title]`-prefixed fences), multi-chunk staging in `FrontendOutputRenderer` for Embedded and External packaging modes, idle renderer retirement outside `_stateGate`, progressive Vue failed-prefix memoization, and wrapper-aware `renderDom.ts` reconciliation while retaining the `upstream/vitepress` submodule. Follow-ups intentionally deferred: replacing `liteAdaptor`/`HTMLDocument` in `mathCompiler.ts` with direct `MmlFactory` construction and externalizing `vue_worker.js` from `data:` URLs.

## Context and Scope

`deno/maieutics-output-renderer/` builds the offline Markdown, syntax-highlighting, math, Mermaid, and Vue SSR child service packaged into the NativeAOT `maieutics` executable (`Deno/maieutics-output-renderer/`) and supervised by `Maieutics/Frontend/FrontendOutputRenderer.cs`. Rendered HTML is patched into the browser/VS Code DOM by `deno/maieutics-output-client/renderDom.ts`.

**Design constraints explicitly preserved**:
- **Retain `mathjax-full`** as the TeX parser (preserving full `base` / `ams` / `newcommand` coverage and `maxBuffer` / `maxMacros` safety limits), switching its output to **native HTML5 MathML (`<math>`)** rather than SVG.
- **Retain the `deno/maieutics-output-renderer/upstream/vitepress` git submodule** untouched (it is build-time only, adds zero runtime or binary footprint, and preserves MIT provenance and upstream extraction scripts).
- Output CSS must remain strictly self-contained (`<= 48 KB`, zero `@import`, zero `@font-face`, zero external URLs per `build_styles.ts`).
- Rendered child execution must remain 100% offline (`--no-remote --no-npm --cached-only --deny-net`) with permissionless Vue SSR worker isolation (`deno: { permissions: "none" }`).

Audit of the current implementation revealed three major footprint and performance bottlenecks:

- **7.7 MB raw (2.0 MB gzipped) monolithic `service.js`**: `deno/maieutics-output-renderer/vite.config.ts` sets `codeSplitting: false`, defeating `renderer.ts`'s `await import("./highlight.ts")` lazy load and forcing Deno to parse/compile all 7.7 MB on child startup—including:
  - `mathjax-full/js/output/svg.js` + `svg/fonts/tex` (**1.8 MB** in `node_modules`, **1.06 MB** of SVG glyph paths in `service.js` alone) + `liteAdaptor` (**220 KB**),
  - `elk.bundled.js` (**1.57 MB**) + `beautiful-mermaid` (**328 KB**) = **1.90 MB**,
  - `@vue/compiler-sfc` (**1.72 MB**),
  - 24 statically imported `@shikijs/langs/*` grammars (**1.64 MB**; `cpp` alone is 463 KB),
  - inlined `vue_worker_source.js` (**150 KB** string, expanded again via `encodeURIComponent` into a `data:` URL per worker spawn).
- **Per-formula MathJax reconstruction on every render**: `deno/maieutics-output-renderer/math.ts` instantiates a brand-new `liteAdaptor()`, `new TeX(...)`, `new SVG({ fontCache: "none" })`, and `new HTMLDocument(...)` for **every formula on every streamed render**, with no caching across streaming updates.
- **`O(N^2)` DOM reconciliation on streamed updates**: Because `renderer.ts` wraps the entire document in a single `<div class="maieutics-output vp-doc">`, `deno/maieutics-output-client/renderDom.ts` (`reconcileChildren`) calls `previous[0].isEqualNode(next[0])` **twice** (prefix loop and suffix loop) across the entire DOM tree on every streaming chunk before recursing into `patchNode` and running `isEqualNode` across every unchanged leading block.

### Exclusive Ownership Domain

- `deno/maieutics-output-renderer/`
- `Maieutics/Frontend/FrontendOutputRenderer.cs`
- `deno/pack_assets.ts` (renderer chunk packing hygiene)
- `deno/maieutics-output-client/renderDom.ts`

---

## Design and Implementation Specifications

### 1. Migrate `math.ts` from MathJax SVG to Native MathJax MathML + Formula LRU Cache

- **Targets**:
  - `deno/maieutics-output-renderer/math.ts`
  - `deno/maieutics-output-renderer/deno.json` (imports)
  - `deno/maieutics-output-renderer/styles.host.css`
  - `deno/maieutics-output-renderer/renderer_test.ts` (and any math snapshot tests)
- **Current behavior**:
  - Imports `TeX`, `SVG`, `liteAdaptor`, and `HTMLDocument` from `mathjax-full`.
  - Re-creates all four objects for every formula on every render and serializes large `<mjx-container><svg>...</svg></mjx-container>` path trees.
- **Target design**:
  - **Direct `TeX → MmlTree → SerializedMmlVisitor` pipeline**:
    - Replace `mathjax-full/js/output/svg.js`, `liteAdaptor.js`, and `HTMLDocument.js` imports with `mathjax-full/js/core/MmlTree/SerializedMmlVisitor.js` (8.5 KB) and `mathjax-full/js/core/MmlTree/MmlFactory.js` (plus `TeX` and `base`/`ams`/`newcommand` configurations, and a lightweight `MathItem`/compile call or `MathDocument` with `STATE.CONVERT` and no `OutputJax`).
    - Compile each formula into an `MmlNode` tree with fresh per-formula TeX macro state (preserving strict macro isolation so `\newcommand` in one formula can never leak into another formula), check `parseOptions.error` / `<merror>` / `data-mjx-error=` for error fallback, and serialize via a reusable stateless `SerializedMmlVisitor.visitTree(root)` to emit standard HTML5 `<math xmlns="http://www.w3.org/1998/Math/MathML" ...>...</math>` (setting `display="block"` for block formulas).
    - Strip internal `data-mjx-*` diagnostic attributes if not needed (or keep only safe standard MathML attributes) while enforcing the existing `maxBuffer: 4096`, `maxMacros: 1000`, `env.mathCount <= 128`, `token.content.length <= 4096`, and output length ceiling (`<= 200_000`).
  - **Bounded formula LRU cache**:
    - Cache rendered results by key `display ? "B:" + source : "I:" + source` in a bounded LRU map (e.g., max 512 entries / max 2 MiB total cached HTML string bytes). Because each formula owns isolated macro state and deterministic inputs, caching is 100% pure and turns streaming re-renders of earlier formulas into `O(1)` map lookups.
  - **Update styles & contracts**:
    - Replace `mjx-container` / `mjx-container svg` rules in `styles.host.css` with native `<math>` rules scoped to `:where(.maieutics-output) .math-block math` / `.math-inline math` (preserving `overflow-x: auto`, `max-width: 100%`, and inheriting host text color/font scale cleanly with zero `@font-face`).
    - Update `deno/maieutics-output-renderer/deno.json` imports to remove unused `output/svg.js`, `liteAdaptor.js`, and `HTMLDocument.js`.
    - Check whether any browser/client sanitizer allowlist touches renderer SSR output (`renderDom.ts` inserts trusted SSR HTML directly into Shadow DOM; verify `renderer_test.ts` and `test:browser` conformance suites).

### 2. Enable Vite Code Splitting and Multi-Chunk Staging in `FrontendOutputRenderer`

- **Targets**:
  - `deno/maieutics-output-renderer/vite.config.ts`
  - `deno/maieutics-output-renderer/renderer.ts`, `highlight.ts`, `mermaid.ts`, `math.ts`, `vueComponent.ts`, `vueSsr.ts`
  - `deno/pack_assets.ts`
  - `Maieutics/Frontend/FrontendOutputRenderer.cs` (`StartAsync`, resource staging)
- **Current behavior**:
  - `vite.config.ts` sets `codeSplitting: false`, bundling Shiki (24 languages), Mermaid/ELK, MathJax, and `@vue/compiler-sfc` into one 7.7 MB `service.js`.
  - `FrontendOutputRenderer.cs` L522–523 extracts only `"service.js"` into `_directory`.
  - `deno/pack_assets.ts` writes `*.gz` into `dist/embedded` without clearing stale chunks from prior builds.
- **Target design**:
  - **Enable ES module code splitting in `vite.config.ts`**:
    - Set `codeSplitting: true` (remove `codeSplitting: false`) on the `service` build with clean deterministic chunk filenames matching `pack_assets.ts`'s regex (`chunkFileNames: "chunk-[name]-[hash].js"` or `[name]-[hash].js`, ensuring `emptyOutDir: true` for `dist/runtime` or cleaning `dist/runtime/*.js` before build and cleaning stale `dist/embedded/*.gz` in `pack_assets.ts` before packing).
    - Convert heavy feature imports in `renderer.ts` to dynamic `await import(...)` boundaries so each is loaded **only on first document that actually uses it**:
      - `highlight.ts` (and inside `highlight.ts`, load individual `@shikijs/langs/*` grammar modules dynamically on demand per requested fence language instead of statically importing all 24 grammars up front!),
      - `math.ts` (only loaded when `$`/`$$` math delimiters are present),
      - `mermaid.ts` (only loaded when a ` ```mermaid ` fence is present),
      - `vueComponent.ts` + `vueSsr.ts` (`@vue/compiler-sfc`, only loaded when Vue script/template features are detected in Markdown).
    - Note for `dist/test/smoke.js` (`test:offline`): verify `smoke.ts` builds and runs cleanly under `--no-remote --no-npm --cached-only --deny-net --deny-read` (or with `--allow-read=<dist/runtime>` if chunk imports read sibling files; check `deno/maieutics-output-renderer/deno.json` `test:offline` flags and keep offline guarantees strict!).
  - **Multi-chunk staging in `FrontendOutputRenderer.cs`**:
    - Enumerate `assets.List("Deno/maieutics-output-renderer/")` and decompress every `*.js.gz` (skipping `styles.css.gz`, which is served over HTTP) into `_directory` with path-confinement validation (single-segment filename check matching `^[\w-]+\.js$`).
    - Ensure the Deno child's `--allow-read` list already covers `_directory` (so ES dynamic `import("./chunk-....js")` succeeds offline with zero network access).
    - For `vue_worker.js`: keep `data:` URL only if Deno's `permissions: "none"` worker disallows `file:` module loading from `_directory`; otherwise load `vue_worker.js` as a staged sibling file so it is neither string-escaped inside `service.js` nor re-`encodeURIComponent`-copied on every worker spawn. Verify empirically under `deno test` / `test:offline`.
  - **Optional idle retirement of `FrontendOutputRenderer` child process**:
    - Track last-request timestamp and active request count on `FrontendOutputRenderer`. If idle for an extended window (e.g., 5 minutes with zero active/queued requests), gracefully shut down the Deno child process to reclaim its V8 RSS; the next render request transparently restarts it (now fast thanks to code splitting, parsing only the small core `service.js`).

### 3. Optimize Streaming Render Overhead and `renderDom.ts` Reconciliation

- **Targets**:
  - `deno/maieutics-output-client/renderDom.ts` (`reconcileChildren`, `patchNode`)
  - `deno/maieutics-output-renderer/renderer.ts` (`render`, `renderAssistant`)
- **Current behavior**:
  - `reconcileChildren` checks `previous[i].isEqualNode(next[i])` in a prefix loop, then checks `previous[prevEnd].isEqualNode(next[nextEnd])` in a suffix loop. When there is 1 root wrapper `<div class="maieutics-output vp-doc">` whose last child changed, `isEqualNode` traverses the **entire** DOM subtree twice, fails twice, then recurses into `patchNode` and re-traverses every unchanged child block with `isEqualNode`.
  - During progressive Vue Markdown streaming, `renderAssistant` retries `prepareVueMarkdown` + `compileVueComponent` up to 16 times walking backward by `\n\n`, spawning and destroying a fresh Worker isolate on every partial retry.
- **Target design**:
  - **Fast-path wrapper descent & eliminate double `isEqualNode` in `renderDom.ts`**:
    - In `reconcileChildren`, when `previous.length === 1 && next.length === 1` and both are same-tag wrapper elements (`maieutics-output`), descend directly into `patchNode` without running whole-document `isEqualNode` twice!
    - Avoid checking the same node index in both the prefix loop and the suffix loop when `prevStart === prevEnd` or `nextStart === nextEnd` (`while (prevStart < prevEnd && nextStart < nextEnd)` / skip redundant suffix `isEqualNode` on nodes already tested by prefix).
    - Preserve `<details>` open state, `<input>` checked state (code-group tabs), and focus/selection stability across patches.
  - **Block-level memoization / reduced retries in `renderer.ts`**:
    - Cache rendered Mermaid SVGs by diagram source (bounded LRU, e.g., 64 entries) and highlighted code fence HTML by `(language, code, meta)` (bounded LRU, e.g., 256 entries) inside the renderer process so streaming updates to the tail of a long reply do not re-run Shiki or ELK layout on every preceding code fence and Mermaid diagram.
    - In `renderAssistant` progressive Vue fallback, avoid redundant backward compilation probes when the script/template block has not structurally closed yet (or memoize the last failed prefix offset per document revision).

---

## Invariants and Guardrails

- **Offline & sandboxed**: Zero runtime package downloads; `--no-remote --no-npm --cached-only --deny-net` remains enforced on the renderer child and `test:offline`; Vue SSR worker stays strictly `permissions: "none"` and fresh-realm-per-evaluation (never reuse a Worker realm that evaluated authored code).
- **Self-contained styles**: `dist/runtime/styles.css` remains `<= 48 KB` with no `@import`, `@font-face`, or non-data-SVG `url(...)`.
- **Math isolation & safety**: `\newcommand` / TeX macros defined in one formula must never leak to another formula; `maxBuffer`, `maxMacros`, formula count (`128`), and output size limits remain enforced.
- **License compliance**: Update `deno/maieutics-output-renderer/bundle_output.ts` to preserve all third-party MIT/Apache-2.0/EPL-2.0/BSD-2-Clause notices in the emitted bundle even after code splitting.
- **External vs Embedded asset packaging**: `AssetPackagingMode=Embedded` and `AssetPackagingMode=External` (`share/maieutics/`) must both package and load all generated `Deno/maieutics-output-renderer/*.js.gz` chunks identically through `IBundledAssets`.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`deno/maieutics-output-renderer`**:
   - MathML output tests: inline `$x^2$` and display `$$\frac{a}{b}$$` emit valid `<math>` elements with `display="block"` on block math, handle `\newcommand` isolation across two formulas, and fall back to escaped source on syntax errors / `maxMacros` / `maxBuffer` / length limits.
   - Cache hit tests for math, Shiki code fences, and Mermaid diagrams confirming deterministic output and bounded LRU eviction.
   - Bundle/chunk size check verifying `service.js` core entry no longer statically contains `elk.bundled.js`, `@vue/compiler-sfc`, `mathjax-full`, or all 24 Shiki grammars, and confirming `mathjax-full/js/output/svg` is absent from all built chunks.
   - `deno task test:offline` passes with zero network/remote fetches.
2. **`deno/maieutics-output-client`**:
   - `renderDom` tests verifying single-wrapper streaming patches preserve `<details open>` and code-group radio state while avoiding duplicate whole-tree `isEqualNode` passes.
3. **`Maieutics.Product.Tests`**:
   - `FrontendOutputRenderer` staging tests under both `Embedded` and `External` asset paths verifying multi-chunk extraction, lazy math/highlight/mermaid rendering end-to-end, and clean restart after idle retirement.

### Verification Commands

```bash
cd deno && deno task --config maieutics-output-renderer/deno.json build:dist && deno task --config maieutics-output-renderer/deno.json test && deno task --config maieutics-output-renderer/deno.json test:offline
cd deno && deno task check && deno task fmt && deno task lint
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~OutputRenderer|FullyQualifiedName~Render"
```
