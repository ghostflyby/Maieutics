# Output renderer

Executable-owned rendering primitives for the
[streaming output design](../../docs/evolution/archive/streaming-output-rendering-design.md). The
renderer provides complete passive Markdown, explicit data-only templates and live Vue component
snapshots through Markdown-it, the `@mdit-vue` heading plugin, Shiki, and Vue SSR. The executable
embeds `dist/embedded/service.js.gz` and starts the rendering child on the first authenticated
`POST /v1/render/markdown` request. No user REPL or plugin host is needed. The
[Notebook demo](../maieutics-vscode/demo/README.md) exercises this service through the production
extension bridge with native Markdown fallback.

```ts
import { createOutputRenderer } from "./mod.ts";

using renderer = await createOutputRenderer();
const output = await renderer.render("message1", "# Result\n\n**Ready**", signal);
// output.html is derived passive HTML; output.headings describes scoped heading anchors.
```

The caller owns the renderer and its highlighter. Creation is asynchronous; disposal is idempotent.
Each render creates fresh Markdown environment state, so headings and reference definitions do not
leak between calls or documents. Render results are deterministic for identical source and document
identity. Source is capped at 200,000 UTF-16 code units and generated HTML at 4,000,000 code units.
Cancellation or disposal during SSR prevents the result from being returned. Parsing and
highlighting are synchronous within one bounded request; prompt cancellation of CPU work will
require the supervised service boundary.

## Content subset

Supported content includes headings, document-local anchor links, reference-style links, tables,
emphasis, code blocks, and `tip`, `info`, `warning`, `danger`, and `details` containers. `[[toc]]`
uses `@mdit-vue/plugin-toc` (top-level level-2/3 headings); custom anchors use `markdown-it-attrs`
with only `id` allowed and a heading-only adapter. IDs are document-prefixed; explicit IDs must
match `[\p{L}_][\p{L}\p{N}_.:-]{0,127}`. Invalid IDs fall back to the generated slug. Duplicates and
code-control collisions receive deterministic numeric suffixes in source order, so duplicate
explicit IDs cannot fail a streaming snapshot. Headings, TOC links, and header metadata share the
resulting ID; later headings update an earlier TOC on full-source re-render.

Ordinary containers and GitHub Alerts reuse extracted VitePress v1.6.4 source. Container titles
support inline Markdown, local links, and reference definitions, and details defaults to `Details`.
Quoted `[!TIP]`, `[!NOTE]`, `[!INFO]`, `[!IMPORTANT]`, `[!WARNING]`, `[!CAUTION]`, and `[!DANGER]`
markers use upstream recognition with escaped literal titles. Unknown markers remain blockquotes.
The [VitePress submodule](upstream/vitepress/) pins the upstream commit.
[build_vitepress.ts](build_vitepress.ts) extracts and adapts these features into ignored
`dist/build/vitepress.js`; the MIT license is retained upstream and in the shipped bundle. Raw/v-pre
containers are excluded. VS Code handles local-fragment scrolling/focus inside the output's shadow
root and removes these handlers on replacement/disposal; other Shadow DOM hosts need an equivalent
frontend adapter.

TypeScript, JavaScript, JSON, Python, Bash, C#, C/C++, Java, Go, Rust, SQL, YAML, TOML, HTML, CSS,
Markdown, diff, Dockerfile, XML, PowerShell, Ruby, Swift and Kotlin grammars and both GitHub light
and dark themes are bundled offline. The first fenced block loads the highlighter. Each requested
language registers its grammar on demand. Unknown languages use escaped plain text without
dynamically loading packages or starting workers. `dist/runtime/styles.css` is generated from the
pinned VitePress 1.6.4 default-theme content CSS, with output scoping and VS Code host-variable
adapters; see the default-theme section below.

Fences accept literal filename titles (`ts [report.ts]`), line numbers (`ts:line-numbers`,
`ts:line-numbers=7`, `ts:no-line-numbers`), and highlighted line lists or ranges (`ts{1,3-5}`).
These modifiers combine without disabling the selected grammar. Line-number starts must be positive
integers no greater than one billion; invalid starts use 1. Highlight ranges are stored as
intervals, never expanded into arrays based on the supplied endpoints.

Shiki's pinned `@shikijs/transformers` 2.5.0 implements VitePress 1.6.4's comment notations:
`[!code ++]`, `[!code --]`, `[!code focus]`, `[!code highlight]`, `[!code error]`, and
`[!code warning]`. Recognized comments become presentation classes, with host-scoped styles.

````md
::: code-group

```ts:line-numbers {1} [report.ts]
const total = 42;
```

```json [report.json]
{ "total": 42 }
```

:::
````

Code groups use deterministic, document-scoped native radio controls and CSS, with an accessible
fieldset legend and labels. They need no JavaScript, Vue hydration, network, or additional runtime
permissions. Only direct fenced code children become tabs; empty, nested, or mixed-content groups
retain their ordinary visible Markdown instead of hiding non-code content. Unclosed groups accept
later source through the existing complete-snapshot path. VS Code remembers up to 128 non-default
tab choices per output across snapshots when group ordinal, tab ordinal, and literal title still
match (titles longer than 512 characters are not retained). Structural reconciliation remains later
work. Other frontends can use the same HTML/CSS without this optional choice retention.

HTML, scripts, styles, Vue expressions, and directives in Markdown remain text. Executable link
schemes such as `command:` and `javascript:` are inactive. Filesystem snippet imports and include
directives are never installed. Product resource schemes are retained for a future frontend adapter;
resource retrieval and rewriting are not implemented here.

This is a selected VitePress-compatible content subset, not complete VitePress page semantics.
Automatic late-binding subscriptions, HTML patches and host resource delivery remain later work.
Frontmatter data exposure is implemented below. Complete Vue components use the separate explicit
lane below. Re-rendering with a later link definition corrects earlier references in a complete
snapshot; stable incremental nodes require the document runtime.

## Explicit data templates

`renderer.renderTemplate(documentId, source, {version:1, bindings, sourceSealed}, signal)` evaluates
`{{ expression }}` against an independently captured snapshot. The ordinary `render` method remains
passive. The kernel exposes this lane at `POST /v1/render/template`; it advertises
`rendering.templateVersion: 1`.
[Protocol details](../../docs/contracts/web-frontend-protocol.md#explicit-template-rendering-v1)
define the JSON shape, bounds, error states and corresponding rich-display MIME.

```ts
const result = await renderer.renderTemplate("report1", "Total {{ report.total.toFixed(2) }}", {
  version: 1,
  bindings: [{ name: "report", state: "ready", value: { total: 42 } }],
  sourceSealed: true,
});
```

Bindings distinguish pending, ready, failed and cancelled; ready undefined uses `undefined:true`
without `value`. Vue formats undefined/null as empty text, while pending shows an ellipsis. Missing
names are pending until sealing, when they fail as unresolved; explicitly pending bindings can
remain pending. Short-circuit evaluation reads only selected branches. Results include expression
state and actual dependencies. Subsequent complete snapshots re-render existing values without
re-executing a producer, including when only bindings changed.

The interpreter reuses Acorn for parsing and Vue for value formatting. It implements literal data,
record/array own-property reads, string length, optional chaining, arithmetic, comparison/strict
equality, unary `!`, `+`, `-`, `typeof`, logical/nullish operators, ternaries, and numeric
`toFixed`. It exposes no eval, assignment, functions, imports, host globals, prototype paths or
arbitrary calls. Code spans/fences and escapes stay literal; values are escaped text, never
reinterpreted as markup. Headings, TOCs and ordinary container titles share the captured values.
Incomplete syntax remains escaped source and reconciles on later snapshots; local errors leave other
content visible.

Limits: 128 bindings, 8,192 data values, 16 data nesting levels, 64,000 aggregate UTF-16 key/string
units, 256 interpolations, 2,048 units per expression, 256 interpreter steps and 32 traversal
levels. Non-JSON values, accessors, prototype keys and duplicate binding names are rejected. The
renderer retains no document or producer. Automatic producer subscriptions, cancellation settlement,
automatic SFC producer registration and document patches remain later work. Producers can publish
snapshots through the existing authorized REPL display API;
[the demo](../maieutics-vscode/demo/README.md) shows the pattern.

## Explicit live Vue components

`renderer.renderVue(documentId, source, "markdown" | "sfc", signal)` compiles complete
Vue-in-Markdown or a Vue SFC, executes SSR in a fresh permissionless worker, and returns initial
HTML plus a compiled component factory and scoped styles. Public mdit-vue component/SFC plugins,
Vue's official SFC/template/style compilers and Sucrase TypeScript erasure are reused. Code spans
and fences remain literal. Only static `vue` imports are supported; external imports/blocks and
style preprocessors are rejected. Ordinary `render` and data templates do not execute scripts.

The executable exposes `/v1/render/vue` with `rendering.vueVersion:1`. The live rich MIME is
`application/vnd.maieutics.vue+json`, `{version:1,format:"markdown"|"sfc",source}`. The frontend
hydrates using the browser-target factory and bundled Vue runtime, then unmounts on replacement or
disposal. Setup runs twice (SSR and hydration); initial state must be deterministic, and producers
belong in the authorized REPL. Async setup/Suspense and resource hydration remain unsupported or
unverified; synchronous ClientOnly is supported below. Live source is removed on notebook saving and
reading; supply a text fallback. See the
[protocol](../../docs/contracts/web-frontend-protocol.md#explicit-live-vue-rendering-v1) and
[runnable demo](../maieutics-vscode/demo/README.md#live-vue-counter).

## Default completed live assistant output

`renderer.renderAssistant(documentId, source, signal)` and `/v1/render/assistant` recognize complete
Vue-in-Markdown with authored top-level script blocks and return optional compiled Vue metadata.
Plain content stays passive. Code fences, inline/escaped/quoted examples and metadata never select
execution. Frontmatter uses the public `@mdit-vue/plugin-frontmatter` 2.1.3 adapter with explicit
uncached engines: bounded YAML/YML/JSON data supplies `$frontmatter`. Dot/bracket path interpolation
works in passive Markdown and headings; other passive expressions stay literal. Vue Markdown
receives identical readonly data in SSR and hydration. Values cannot inject markup or Vue syntax.
`useData()` is not implemented. Site generation, site layouts/navigation and host document `head`
management are intentionally out of scope; frontmatter remains output-local data; JS/CoffeeScript
engines are rejected. Common VitePress content color variables map to host colors.

The live controller selects this lane for trusted streaming output on progressive-capable kernels
and successful terminal snapshots. Failed/cancelled output returns to passive rendering.
Saving/reopening removes live provenance and retains source. The
[protocol](../../docs/contracts/web-frontend-protocol.md#completed-live-assistant-rendering-v1)
defines the additive capability, endpoint and local MIME. Standalone SFCs keep their explicit format
selector. This enables default direct assistant components without running incomplete scripts or
producers.

## Why compose the underlying packages

The prototype verified `vitepress@1.6.4` rendering in Deno 2.9.8, but importing its public entry
also loads site-build dependencies. A direct `deno bundle` encountered Vite's optional
`lightningcss` dependency. Its Markdown renderer also caches one parser and highlighter globally.
The standalone implementation composes public ecosystem packages with independent ownership and
static grammar imports, plus the small licensed upstream container/alert extraction described above.
It does not suppress bundler diagnostics or add unused native build dependencies.

## Verification

The [rendering guide](../../docs/guides/rendering.md) describes model-facing output syntax. The
kernel exposes it on demand through `skill://maieutics-rendering`.

Initialize the submodule from the repository root (`git submodule update --init`), then run from
this directory after installing the workspace's locked dependencies:

```sh
deno task check
deno task test
deno task build
deno task test:offline
```

The build first extracts the selected upstream TypeScript directly from the checked-out VitePress
submodule. It then produces an ignored `dist/test/smoke.js` bundle containing the rendering engine,
bundled grammars, and a representative fixture. The smoke command disables npm and remote-module
resolution and denies network, child-process, filesystem read, and filesystem write access. It
validates SSR, containers, TOC/custom anchors, alerts, highlighting, reference links, and inert
document code. The generated bundle is an integration probe, not a shipped executable resource. The
build also first builds a browser-ESM worker using the separate Vite's `worker` mode
(`vite.config.ts`), embeds its JavaScript source into generated `dist/build/vue_worker_source.js`,
and regenerates the generated `dist/runtime/service.js` embedded by the executable. The separate
worker lock prevents its standalone bundle graph from pruning workspace dependencies. Offline smoke
also executes real Vue SSR. MSBuild regenerates these ignored outputs when source or dependencies
change; CI runs the offline behavior checks using Deno 2.9.6.

## Deno permissions

Source tests allow reads of `NODE_ENV` (Vue) and `VSCODE_TEXTMATE_DEBUG` (TextMate) from the
environment. The bundled smoke requires only `VSCODE_TEXTMATE_DEBUG`; Deno's bundler substitutes
`NODE_ENV` during the build. Neither command grants runtime network, process launch, or filesystem
access. Data-template interpretation uses the same permissions and executes no producer code. Vue
SSR adds `--unstable-worker-options` and creates a worker with `deno.permissions:"none"`; it adds no
parent grants. A private MessagePort carries the result, with a five-second deadline and
deterministic termination on cancellation/disposal. The trusted prebundled worker source is a
JavaScript module data URL, not a filesystem module or remote import. Browser execution follows ADR
0038/0047 live-output trust; the worker restriction is not a browser sandbox. Dependency
installation and bundling require package-cache access and, on a cold cache, registry access; the
build reads upstream TypeScript, CSS and its license under `upstream/vitepress/` and writes only
`dist/`. Source tests additionally read the upstream CSS/license and `styles.host.css`; these are
build/test grants, not renderer runtime grants.

The supervised service additionally reads `MAIEUTICS_RENDERER_CALLBACK`, `MAIEUTICS_RENDERER_TOKEN`,
and `MAIEUTICS_RENDERER_NONCE`. Its built-in policy permits listening on `127.0.0.1:0` and calling
the kernel's concrete loopback frontend port. The kernel overlays app and workspace permission
layers, renders that captured effective policy before launch, and clears the inherited environment.
It provides only renderer variables, a renderer-specific `DENO_DIR`, and Windows `SYSTEMROOT` when
needed. Readiness and internal render requests use authenticated HTTP. No binary data or
conversation state travels through stdout. The child belongs to the executable's presentation scope
independently of Agent runs and frontend subscribers. The private service directory under
`.rendering` is removed on disposal. The platform cache root retains `output-renderer/deno` across
launches. The asset packer reads `dist/runtime/` and writes gzip resources to `dist/embedded/`.

Markdown uses the parser's passive HTML directly. Requests with `externalStyles: true` receive a
`styleVersion` digest and only document-specific CSS. Web and editor clients fetch shared styles
through authenticated `GET /v1/render/styles/{version}` and cache the result by version. The service
admits eight outstanding requests and dispatches up to four concurrently. The two-slot Vue pool
prepares replacement workers ahead of later renders. A worker that has run authored code is
discarded so globals and outstanding tasks cannot cross documents.

## Process control and recovery

Permissionless workers isolate I/O, not every process-control effect. Deno 2.9.6/2.9.8 worker exit
ends the worker, but `Deno.kill(Deno.pid, "SIGKILL")` can end the entire renderer as a permitted
self-signal. This is a known runtime constraint, not a claim of a complete untrusted-code sandbox.
Real child-process regressions pin worker exit behavior, self-signal recovery and rejection of a
signal to a separately owned kernel PID. OS-process isolation below the renderer remains future
work.

The executable observes each generation continuously, warns on unexpected death, invalidates its
port/readiness and fails the affected request with typed unavailable. A later request lazily starts
a new generation with fresh nonce/readiness, without replaying the failed render or a producer.
Transient launch failures do not latch rendering off. Retirement and host shutdown join owned
observers/processes, drain admitted requests and remove staging state. API and notebook versions
remain unchanged. See the design for cancellation and concurrency semantics.

## Progressive assistant templates

`renderAssistant(id, source, signal, {compileOnly:false})` admits complete prefixes with a single
synchronous setup module. Compiled results carry `setupKey`, `renderCode` and `renderedSource`. The
client mounts the initial SSR once; `{compileOnly:true}` compiles subsequent templates without
executing setup/SSR and returns empty HTML/full factory code. Refs/computed/closures belong to the
retained client instance. Async setup and undeclared template context names are rejected; at most 16
blank-line prefix candidates are attempted. Existing source, worker and output limits apply. The
renderer retains no producer or JS document VM. See the protocol for capability negotiation.

## Mermaid diagrams

Closed `mermaid` fences render flowcharts, sequence diagrams, state diagrams, class diagrams,
entity–relationship diagrams and XY charts. The kernel bundles Beautiful Mermaid and its layout
engine for offline rendering. Each SVG is embedded as an image with a light/dark palette and local
fonts. Expand the **Mermaid** disclosure to see and copy the source.

Open fences remain code while streaming. Empty diagrams and source the renderer rejects or cannot
render within its limits also keep the ordinary copyable code block. The limits are eight render
attempts per snapshot, 8,192 source units and 128 line/semicolon separators per diagram, 128,000
encoded image units per diagram, and 192,000 encoded image units per snapshot. Mermaid images use
the same Markdown snapshots as other content, including Markdown compiled into live Vue. A saved
Notebook needs an attached renderer to display the derived diagram.

## Math, copy controls and diagnostics

Inline `$...$` and block `$$...$$` formulas render as offline SVG using MathJax 3.2.2. The dollar
syntax rules are extracted from the MIT-licensed `markdown-it-mathjax3` 4.3.2 used by the VitePress
ecosystem; its dependency on Juice and its global handler registration are not shipped. Each formula
owns a fresh document and TeX macro state. Only base, AMS and local newcommand packages are enabled;
resource loading, HTML/link commands, autoload and require are unavailable. SVG uses inline paths,
without font or script downloads. Limits are 128 formulas per snapshot, 4,096 code units per
formula, 1,000 macro substitutions, and 200,000 SVG characters per formula. Failed or excessive
formulas remain escaped source with bounded diagnostics; incomplete block math waits for its closing
delimiter. Code/escaped dollars remain literal. Formula output is `v-pre` in live Vue templates.

Code fences expose an accessible copy button. VS Code delegates explicit clicks to its clipboard
API; it copies original fenced code (including original comments and trailing newline), without
generated line numbers or diff decorations. There is no clipboard read, automatic copy or text in
logs. A failed write has local feedback. Other frontend adapters may bind these controls to their
own clipboard API.

Responses may contain up to 32 `diagnostics`: fixed `code` plus one-based `line`/`column`. Codes are
`unclosed_code_fence`, `component_compile_failed`, `math_invalid`, and `math_limit`. Fence positions
include frontmatter lines; inline math identifies its containing source paragraph, block math its
opening line. Component errors identify the authored component/script start, not a full template
source map. Errors contain no original code or compiler exception messages. Warnings do not change
Markdown parsing or silently repair delimiters. VS Code shows diagnostics after sealing, outside
Vue-owned DOM, and preserves the previous valid interactive presentation on update failure. The same
optional field crosses the internal child API and the public rendering API, including typed 400
component failures. Older clients ignore it. No extra Deno permissions are needed.

## Upstream default content theme

`build_styles.ts` reads `base.css`, `vars.css`, `components/vp-doc.css`, and
`components/custom-block.css` directly from the pinned submodule's
`src/client/theme-default/styles/`. There is no second committed CSS copy or file-hash manifest. It
reuses Vue's public style compiler/PostCSS tree to select content resets, collect the transitively
required variables, scope every selector to `.maieutics-output`, and produce the generated
`dist/runtime/styles.css`. The MIT notice ships in that artifact. No VitePress site app, global
html/body rules, navigation, font downloads, form-control resets or team layout is imported.
Heading/list/paragraph/quote/table, inline code, rounded custom blocks and code presentation use
upstream declarations.

`styles.host.css` keeps only host/markup adapters: native radio code groups, text copy controls,
inline `data-line` numbers, local anchors, data-template states, and math. Diff symbols move to
`::after` because line numbers own `::before`. Code margins stay inside output boundaries rather
than using VitePress's mobile full-bleed layout. Scoping uses `:where` so authored scoped component
styles retain precedence. Host fonts/text/background/link colors wrap upstream variable defaults;
standalone output falls back to VitePress palettes. `.dark` on the output or an ancestor selects
dark mode. Shadow DOM hosts recognize `.vscode-dark`, `.vscode-high-contrast` and `.dark` through
`:host-context`, including both upstream palettes and Shiki tokens. High-contrast-light remains on
the light path. The only image URL is upstream's embedded SVG external-link icon.

The baseline CSS is bounded to 48,000 characters; component CSS remains bounded separately to
48,000. New VS Code receivers admit their combined 96,000-character response. Older 64k receivers
can still display normal output but may fall back for unusually large authored component CSS. There
is no request or notebook format change. `deno task build:styles` regenerates CSS; the normal build
includes it. MSBuild tracks sources and generated outputs; source tests check scoping,
self-containment and the CSS budget, and CI runs the offline SSR smoke. No new runtime permissions
or dependencies are required.

Live components may also import `importActor` from `@maieutics/output-client`. When the render
carries a host-issued actor scope (plugin SSR fragments), the returned typed proxy sends each method
call through the renderer service to the host actor route; the host resolves identity and
permissions from the fragment's plugin principal. Without that scope every actor call rejects with
`actor_access_unavailable`. Actor arguments and results cross the host route as bounded binary graph
values on native binary frames. The frame has a small JSON metadata header for routing and
correlation only; values never cross JSON and have no Base64 representation. The SSR worker encodes
its arguments before the private MessagePort hop and decodes the result only after that hop.

## Reply-scoped SSR hooks

Live assistant components may import `onReplyServerOnce` from `@maieutics/output-client`. Calling it
from setup with a stable key and callback registers an SSR-only reply effect. The host supplies the
canonical reply identity and the keys already completed for that reply; the first SSR pass that has
not completed a key awaits the callback before rendering, and each completed key is reported to the
host incrementally, including when rendering later fails or times out. Explicit request cancellation
or a worker exit before a completion is reported can repeat that callback on retry. Completion keys
are scoped per assistant reply and per plugin principal. Later SSR passes with that key completed
skip the callback, and client setup receives a no-op registration. The host owns the once record;
the renderer service keeps no reply state between requests. The record lives for the host process
lifetime and is not persisted across restarts. A missing reply context makes the hook fail instead
of silently running unowned. The effect is not a way to recreate hydration state: client setup
cannot observe a server-only callback or its result.

An approved fragment render receives Actor access only through a short-lived kernel-issued grant.
The binary graph preserves `Uint8Array`, `ArrayBuffer` and typed views, `Map`, `Set`, `Date`,
`RegExp`, errors, `BigInt`, cycles and shared references. An omitted result resolves to `undefined`
while an explicit `null` is preserved. The supervisor creates one AbortController per evaluation,
linked to caller cancellation, pool disposal and the five-second worker deadline, and passes its
signal to every host fetch. Timeout aborts outgoing Actor calls and preserves reply-hook completions
already reported. Explicit cancellation or a worker exit before a completion is reported can repeat
an Actor mutation on retry; use a business-level idempotency key for persistent effects.

## Client-only regions and SSR target flag

`<ClientOnly>` (also `client-only`) is a locally registered component in each compiled live output.
Its mount-gated default slot reuses VitePress 1.6.4 semantics: SSR and initial hydration emit an
empty placeholder; after the browser mounts, Vue activates the slot. Browser-only child setup and
slot expressions do not run in the SSR worker. The compiler includes this component even before a
late streaming template first uses it. Template-only updates reuse the existing local component type
and child instances; successful sealing retains state, while unmount runs normal Vue cleanup hooks.
There is no built-in fallback slot, async loader or external component import in this increment.

`import.meta.env.SSR` in script code compiles to literal `true` for SSR and `false` for the browser.
Only this static flag is exposed, not an environment object, secrets, URLs or other Vite variables.
The compiler uses Acorn syntax nodes rather than textual substitution, so strings/comments remain
literal and malformed writes fail compilation. If needed in a template, declare a script binding,
for example `const server = import.meta.env.SSR`, then use `server` (normally inside ClientOnly).
The pinned Vue compiler does not accept raw import.meta in template expressions.

A private SSR factory stays inside the Deno subsystem; the public response contains only the browser
factory and browser render-function updates. Identical targets share one factory. No frontend/wire
version change or additional Deno permission is needed. New generated code works with the existing
Vue client runtime. The setup identity includes the built-in gate contract as well as script/data.
Presentation setup still runs on both sides. ClientOnly does not defer its parent's setup: put DOM
work in a child, onMounted, or a guarded browser branch. Keep initial hydrated state deterministic;
the SSR flag does not automatically transfer arbitrary state between processes. Passive Markdown and
fenced examples do not gain execution authority. Dynamic imports, defineClientComponent and external
resources still await the authorized resource/module design. No producers are started.

Native Deno build/check/test tasks prepare their upstream extraction and worker dependencies
directly; full builds also produce the stylesheet. `maieutics-output-renderer.proj` imports the
common `build/Deno.Build.targets` and tracks module inputs for .NET builds; the executable embeds
the resulting service and CSS automatically. MSBuild defaults to generation when Deno is available;
`BuildFrontend=false` skips it for C# analysis, and `true` requires Deno. Deno tasks require Deno
alone. Generated resources are never committed; runtime grants and offline execution are unchanged.

## Updating VitePress

The repository gitlink is the version authority; the initial pin is v1.6.4, commit
`1fc537b78cda287fa23c1129a815ad9455fd8106`. Dependabot checks `gitsubmodule` weekly and proposes
commit updates from the upstream `v1` maintenance branch declared in `.gitmodules`. The renderer
extracts VitePress 1.x internals; moving to 2.x requires a separate adapter migration rather than an
automatic submodule bump. Updates still require review of upstream changes and the renderer
regressions; there is no automatic merge. CI jobs that build or test Deno initialize submodules.
C#-only analysis with `BuildFrontend=false` does not need them.

`build_vitepress.ts` extracts ordinary `createContainer` registrations, their rendering helper, the
GitHub Alert parser, and the ClientOnly mount gate. It carries document/template identity into
inline titles and preserves existing class order. `contentPlugins.ts` escapes Alert titles;
`build_styles.ts` owns CSS selection/scoping and host theme mapping. Raw/v-pre containers and
upstream code groups remain excluded. The ClientOnly factory binds upstream Vue imports to the
supplied runtime instead of importing a second Vue instance. Extraction fails if required upstream
symbols or the title adaptation point disappear, so an upstream change cannot silently leave an old
copied implementation in use. Generated JavaScript stays in `dist/` and is never committed.
