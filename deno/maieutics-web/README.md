# Local browser frontend

Run `maieutics --web --workspace <existing-directory>` with the normal model configuration. Open the
terminal's five-minute, one-use link. No VS Code or separate UI server is needed: `dist/` ships
inside the executable. The CLI prints the owner-only discovery file path separately. After refresh
or expiry, explicitly select that same-process file on the authorization page. Credentials stay in
tab memory; closing a tab does not stop accepted runs or the executable.

See [ADR 0058](../../docs/architecture/decisions/0058-local-browser-frontend.md) and the
[shell design](../../docs/browser-ui-shell-design.md).

## Independent components

`mod.ts` exports session navigation, header, run controls/details, connection notice, authorization,
request list/form, queue, artifact list/preview, settings sections, composer actions, shell and
snapshot reader. History and composer are the existing shared components. Each region has its own
source file. The shell places named slots directly into a grid, without per-slot wrappers.

Bindings contain explicit models/callbacks, not credentials, routers or sibling element IDs. Use
source components in the same Vue runtime or plain mount bindings from `dist/components.js`:

```ts
import { mountComponent, QueuePanel } from "/ui/components.js";
const handle = mountComponent(element, QueuePanel, {
  queue: snapshot,
  onRemove(id) {/* Address the owning session's server adapter. */},
  onClear() {/* Clear waiting items only. */},
});
handle.update(nextBinding);
handle.unmount(); // Caller-owned execution and business state remain alive.
```

Model-bound regions use the default `model` prop. Direct-prop components such as `SnapshotReader`
use `mountComponent(element, component, binding, {props:true})`. Existing history/composer mounts
are also exported; Vue shell composition uses named slots. Do not pass a bundled component into
another Vue runtime. Mounts do not add another frame around the region's own semantic root.

Load `conversation.css` and `styles.css` once. One ancestor's `--mui-*` configuration controls
colors, typography, spacing, radii, control size and shell geometry across independent mounts and
overlays. Rules use low-priority layers and stable `mweb-*` hooks, without unrelated host resets.
Theme changes do not remount controls or discard drafts/IME state.

## Current behavior

The composer sends explicit `{text, context}` on capable kernels. Add context selects a Skill by
name, collects declared MCP prompt arguments, or uploads a selected file through the binary object
endpoint. Marker-shaped authored text remains literal. Pending/failed attachments stay removable and
block Send until resolved. Command completion uses the server's UTF-16 token range and retains
textarea focus. Older kernels keep the text path and report structured selection unavailable.

The queue inspector displays startup failures and offers **Restore draft** for originating copies.
Restoration preserves a newer draft behind **Restore saved newer draft** and never resubmits it.
Recovery is tab-owned (128 items, 30 minutes) and survives conversation observer eviction. Missing
outcomes and older peers are shown as explicit recovery limitations. Lost admission acknowledgements
retain the draft and require inspection and an explicit decision before another submission.

- Live addressed sessions, stored titles plus opened volatile sessions, paged history, explicit
  server queue, stop, profile/interaction settings and uncertain-admission guards. Session-changing
  command replies repin to the returned session without overwriting retained drafts. Completed root
  replay settles stale run state; it cannot become a child or replace a newer active projection.
  Snapshot navigation supersedes older session reads. Typed cancel rejections keep the event streams
  alive and retain the run identity for late terminal frames. An already received terminal event is
  never replaced by the cancel reply.
- Scoped human questions and legacy stdin/approvals; bounded public tool/child reports. Child
  questions addressed to the parent stay with the Agent. Process consent remains single-use.
- Shared Markdown/template/assistant/MIME selection and the authenticated VitePress compiler,
  including fences, containers, Mermaid and math. Authored Vue executes only in owned network-denied
  workers; unsupported DOM capabilities fall back to readable SSR with retry. Data-only forms
  restore and submit through the addressed binary comm plane. No IDE capability is announced. Image
  references use authenticated binary fetch and bounded Blob previews/downloads. Existing session
  output-target preferences are respected; new sessions declare the available image presenter.
- Native binary uploads and canonical frontend-v1 markers. Pending upload disables submission, not
  draft editing. Read-only local snapshots work without authorization or a model connection.
- Chinese/English application labels with explicit per-component localization, light/dark themes,
  reduced-motion preferences, open/recent session grouping and responsive sheets. Preferences
  contain no credentials or drafts. Native windows, generic checkpoints and presentation journals
  remain separate work; this browser host does not claim those broader design stages complete.

Limits: eight session observers, 2,000 loaded catalog entries, 64 pending requests/tool details, 128
retained received objects, 24 MiB object transfers, 8 MiB snapshots with 10,000 cells and 100,000
entries. Capacity failures are visible. Search filters loaded titles; the stored catalog does not
enumerate every live/zero-turn session. Sensitive drafts stay in memory.

## Build and verification

```sh
deno task check
deno task test
deno task test:browser
deno task test:presentation
# The same isolated fixture can be opened in Safari:
deno task test:presentation --serve
deno task build
```

The Deno tasks run Vite to generate ignored `dist/` assets and work with Deno alone. `dotnet build`
and `dotnet publish` invoke this module's `maieutics-web.proj` before embedding resources; no manual
frontend build is required. From the Deno workspace, `deno task clean` removes generated module
assets. Dependencies reuse the workspace's pinned versions. Tests use local fake services and real
Chromium, not external models. Shared component edits require shared UI/VS Code regression checks;
host edits require executable tests, NativeAOT publish and smoke.

### Deno permissions

Vite uses build-tool permissions to read this module, shared sources and dependencies, load its
compiler and write local build files. The application and public component entries share hashed
JavaScript chunks. The asset packer reads generated files from `dist/` and writes gzip resources and
version digests under `dist/embedded/`. The .NET host negotiates gzip or identity, keeps entry pages
uncached and serves immutable assets for matching version URLs. Runtime code uses browser
fetch/WebSocket to the authorized origin, explicit clipboard/file-picker gestures and bounded Blob
URLs; it has no Deno permissions and reads no local path automatically. Unit tests need `NODE_ENV`
and loopback networking. Browser conformance additionally owns temporary bundles/profiles, a
loopback fixture and a Chromium child through the shared test runner. JSON responses are read
through the same bounded byte reader: generic API replies allow 8 MiB; bootstrap credentials and
upload descriptors allow 64,000 bytes. Overflow cancels the read and cannot authorize the tab or
append an attachment marker to its draft.

The rich-presentation suite additionally loads the real output compiler with Deno's worker-options
feature and local source/style reads. Its browser worker uses the separately served
`component-worker.js` allowlisted asset. Page CSP permits self workers but no eval; worker CSP
permits local Blob modules and blocks network access, nested workers and external scripts. Authored
code receives no credentials. Every worker has an owner, a bounded request queue, host watchdog and
direct termination. The worker's custom DOM surface supports reactive Vue output and data inputs,
with plugin fetch available only through an explicit host grant. See ADR 0059 and the browser shell
design for limits.

.NET analysis builds can set `BuildFrontend=false` to skip generation; `BuildFrontend=true` requires
Deno and complete generation. Existing `dist/` assets are still embedded when generation is skipped.

## Plugin pages

Plugin management opens an approved page on the frontend origin. The signed path under
`/plugin-ui/{pluginId}/` identifies one live gateway mount for 90 seconds. It accepts GET and HEAD
only. Writes require the authenticated frontend API. Reload plugin management to obtain a fresh link
after a mount change or expiry. The proxy validates approval on every request and rejects redirects.
Page scripts run with an opaque origin and can fetch relative resources under their grant. The
browser sends no Agent credentials to the plugin gateway.
