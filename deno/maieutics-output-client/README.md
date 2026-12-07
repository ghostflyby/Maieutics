# Browser output client

Standalone browser ES Module for Maieutics output. The VS Code conversation webview uses the same
implementation for timeline DOM, passive Markdown fallback, SSR snapshots, scoped CSS, progressive
Vue templates, ClientOnly, code controls, diagnostics, declarative Vue forms and component disposal.

```sh
deno task build
```

Serve `dist/outputClient.js` and `dist/outputClient.d.ts` as static assets. The JS is one
self-contained ESM file, including the pinned Vue runtime and Markdown-it. It requires no package
manager, import map, CDN, VS Code extension or global bridge at runtime. Importing it starts no I/O
and mounts no DOM. The TypeScript source entry is `mod.ts`; public declarations are maintained in
`types.d.ts` and used by the implementation and build. This is a repository module; registry
publication is not configured.

```js
import { createOutputRenderer } from "/assets/outputClient.js";

const client = createOutputRenderer({
  sendMessage(message) {
    // Route to your authenticated presentation host; observe asynchronous delivery errors there.
    transport.send(message);
  },
});
const subscription = transport.subscribe((message) => client.receive(message));

await client.render({
  id: "answer-1",
  kind: "turn",
  value: { text: "# Answer\n\nOrdinary Markdown", streaming: true },
}, document.getElementById("answer"));

// Reuse the same id and element when text advances. Receive backend replies separately.
// When the containing view closes:
subscription.dispose();
client.dispose();
```

`transport` is supplied by the application, not an export of this package. `sendMessage` and
`receive` use the existing `maieutics-output` presentation envelopes: render/cancel/copy/applied
outbound and rendered/unavailable/copy-result inbound. A transport adapter owns authentication,
backend route selection, request coalescing, clipboard and subscription lifetime. The VS Code host
uses `OutputRenderingBridge` for these services. The output-rendering path contains no bearer token
and makes no network or clipboard calls. The separately injected plugin HTTP client below performs
only explicit requests. Server compilation and SSR stay in the kernel's Deno renderer.

`render` resolves after native fallback preparation and request dispatch, not after a backend
commit. The `applied` message identifies a committed request and engine. Await `receive` when
processing a reply because a progressive Vue update can be asynchronous; `vueUpdatesComplete` awaits
queued local Vue DOM changes. Unknown and stale replies are ignored. `disposeOutput(id)` releases
one output; omitting id releases all current outputs while keeping the scope usable. `dispose()`
aborts pending preparation and unmounts all apps, is idempotent and terminal, and prevents late
preparation/replies from committing. Hosts must observe returned promises and release transport
subscriptions themselves. An injected asynchronous `renderMarkdown` must honor its context signal.

Output kinds are `turn` (passive timeline snapshot), `assistant` (host-authorized live assistant),
`vue` (explicit live `{version:1,format,source}`), and `template` (data-only template snapshot).
Selecting assistant/vue authorizes execution of backend-compiled code: do it only for live output or
kernel-verified canonical history. Never select it because an arbitrary saved file supplies a marker
or factory. The module is executable UI, not an untrusted-code sandbox; the host's CSP must permit
its chosen Vue factory execution policy. Source, factory, HTML/CSS bounds and progressive revision
checks are unchanged from the [frontend protocol](../../docs/web-frontend-protocol.md).

The default Markdown renderer disables HTML and executable links, including command URLs. Hosts can
inject `renderMarkdown(text, element, context)` for native rendering. A trusted host can supply
`stylesheetUrl` for its packaged CSS; the default Markdown shadow root loads it, and SSR roots load
it after backend styles. Preload that sheet in the host document to avoid a cold first-render style
change. A custom `renderMarkdown` adapter owns its own styles. CSS inherits optional VS Code theme
variables with browser defaults; hosts can set those variables or `.dark` without installing any
editor integration. `renderTurn` and `renderSubagents` are pure timeline markup helpers; their
default Markdown fallback is escaped source. They do not grant trust to arbitrary HTML callbacks.

Both output and form renderers accept `localize(message, ...args)` for renderer-owned labels,
diagnostics, and default form actions. English message sources and the Simplified Chinese catalog
live in `locales/`. Hosts choose the language. Form labels supplied by the author are rendered as
provided.

For hosts that already own SSR DOM, `mountVueIsland(element, compiledCode, progressive?)` exposes
the lower-level hydration/update/disposal primitive using the same bundled Vue runtime. Only pass
backend-verified factories; it does not authenticate or sanitize executable code. Prefer the full
renderer for revision checks, pending preparation, diagnostics and source/response correlation.

## Integration and verification

The VS Code conversation webview compiles the shared renderer and conversation components into one
browser bundle. The read-only snapshot editor uses the renderer's `offline` option to display
passive Markdown with the bundled parser. The extension's Node runtime imports the shared Form Actor
source directly and bundles it through native Deno tasks; no copied runtime bundle is maintained.
Browser tests exercise the standalone ESM, SSR, progressive state, and abort during preparation.

Run `deno task test:browser` for shared Markdown, SSR replies, form state, and native browser
streaming. The runner needs a Chromium executable, loopback HTTP, and permission to read sources,
write a temporary browser profile and bundles, and launch Deno and Chromium.

This browser module needs no Deno permissions at runtime. Vite uses build-tool permissions to read
local sources and dependencies, load its compiler and bundle both standalone ESM files under
`dist/`. `build:host` emits the standalone Form Actor host and metadata in the same directory. No
new runtime filesystem, environment or process permission is introduced. Plugin Fetch requires the
browser host to allow its specific gateway connection, or to inject a streaming native Fetch
adapter. Source-level Deno tests allow NODE_ENV for Vue's Node entry; the bundled browser artifact
has no environment permission dependency.

## Declarative Vue forms

`createFormRenderer({sendMessage})` is the shared normal-Vue form implementation for standalone
message adapters. Call `render(outputId, {version:1,modelId,state}, element)`, pass host
state/closed messages to `receive` and release views with `disposeOutput(id)` or terminal
`dispose()`. The host owns transport subscriptions. `receive` awaits Vue DOM updates; use the
existing `vueUpdatesComplete` barrier for local user edits.

The renderer has no family/component registry, injected source or JSX runtime. Local drafts remain
stable across unrelated server updates, and several views share backend state without sharing local
edits. Fields/actions stay disabled until the host confirms live state. A snapshot carrying
`snapshot:true` never sends a mount, accepts live messages or emits actions. Closing a view sends
only an attachment-unmount notification; it does not destroy the shared model. Model/transport
closure makes retained content readonly. Up to 128 views and 128 fields/options per form are
accepted. The VS Code host translates the form contract to the existing authenticated session comm
endpoint; generic action-result RPC is not supplied by this API.

## Conversation form Actors

The conversation webview uses `createActorFormRenderer`, backed by shared Vue components and the
product-owned Actor runtime (ADR 0054). A standalone embedding host can use it too:

```js
import { createActorFormRenderer } from "/assets/outputClient.js";
const client = createActorFormRenderer({ postMessage: (message) => channel.post(message) });
const subscription = channel.subscribe((message) => client.receive(message));
client.render("view-1", { version: 1, modelId: "form-1", state }, element);
// On final view disposal:
client.disposeOutput("view-1");
// On containing scope disposal:
subscription.dispose();
await client.dispose();
```

The host runs `FormActorHost` from `dist/formActorHost.js` (build with `deno task build:host`), with
the accompanying declarations. It supplies editor identity, pinned-session lookup, visibility,
message delivery and the existing form adapter's handle/release operations. Route renderer messages
to `host.receive(editor, message)` and adapter state to `host.post(editor,
message)`. Report
visibility changes through `updateVisible`, revoke changed/closed pins through `releaseWhere`, and
await `dispose`. This ESM contains no Vue, VS Code, process creation or Node adapter dependencies.
`build:host` produces its bytes/declarations under `dist/`. The extension bundles the shared TS
source directly and generates its browser ESM separately under its own `dist/`.

Only live mounts request a host-issued connection. The advertised surfaces are form
mount/unmount/events and browser state delivery. Correlated calls use the stock payload codecs over
binary graph frames. The host provides a one-use scoped endpoint; no generic Actor acquire surface
or kernel-wide credential is provided. Hidden editors release their Actor and comm owners, and
same-session visibility restores mounts on a fresh generation. Actions are never replayed. Session
changes invalidate old mounts even while hidden. Overlapping model IDs cannot revive retired views
or saved snapshots. Browser construction and snapshot-only rendering start no I/O.

Async post promises are owned; a rejection or false delivery result fails the attachment. Disposal
joins current/retired connection work and reports cleanup errors. Each binary frame and
reconstructed backing storage is bounded to one MiB, with 16,384 objects, 65,536 items/array slots
and depth 64. Transport decoding admits four MiB/512 frames; bootstrap/native-message posts are
bounded too. Editor, view, RPC and logical-channel budgets are also bounded. Binary stays native.
The current form API carries data-only field/state values; raw comm binary buffers do not cross this
attachment.

The build reads the existing local Actor runtime sources and writes local `dist/`. Browser
networking obeys the host-issued endpoint and host CSP. Kernel Deno permission flags remain
unchanged.

The build copies the original Actor runtime LICENSE/NOTICE into `dist/` and the extension's `dist/`;
distribute them with these bundled artifacts.

The conversation form data channel uses `maieutics-binary-graph/1` over a one-use authenticated
WebSocket (ADR 0055). The JSON renderer bridge carries request/offer/release/closed controls only.
An embedding host supplies `FormActorHost`'s `listen(owner, signal, accept)` hook: return the
host-authorized endpoint and pass an OPEN standard WebSocket to `accept`. Abort revokes that
endpoint and closes the peer. Without `listen`, a standalone adapter must preserve native byte
arrays in `postMessage`; a JSON message adapter is insufficient.

The VS Code extension owns a lazy loopback listener and uses `asExternalUri` for remote forwarding.
Its narrow capability is independently authenticated and invalidated on visibility/session changes.
Hosts must allow the chosen ws/wss connection in CSP. A failed/blocked data channel stays readonly
with diagnostics; there is no JSON data fallback or automatic relaxation of host policy. This
introduces a host-owned network listener, not a new kernel permission grant. The gateway's pinned ws
dependency and MIT license are confined to the extension; the browser/runtime encoding adds no
package dependency.

Cyclic/shared graphs, undefined, Map/Set and native bytes survive this Actor hop. Typed views retain
offsets and shared backing. Unexposed implicit backing spans reconstruct as zeros; explicitly
passing a buffer includes its whole contents. Existing form field/comm schemas retain their data
contract; this transport does not expose arbitrary REPL execution or expand form business types.

## Plugin HTTP and Vue Fetch

HTTP is the primary transport for new plugin component data/actions (ADR 0051). A trusted host
obtains an approved plugin's live scoped URL from `/v1/plugins` and creates an independent request
scope:

```js
const http = createPluginHttpClient(plugin.pageUrl);
const disposeIsland = mountVueIsland(element, verifiedCompiledCode, undefined, http);
// On view close: disposeIsland(). This aborts only that view's requests.
// On plugin host-context close: http.dispose(). This aborts every request in the client.
```

An explicitly compiled component uses the virtual import linked by the kernel compiler:

```vue
<script setup>
import { onMounted, ref } from 'vue'
import { useFetch } from '@maieutics/output-client'
const fetch = useFetch()
const items = ref([])
onMounted(async () => {
  const response = await fetch('/api/items')
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  items.value = await response.json()
})
</script>
```

Acquire `useFetch()` synchronously in setup, before the first await. Native RequestInit and Response
retain their semantics: text/JSON/FormData/Blob/bytes, response streams and caller signals are not
wrapped in JSON envelopes. Choose decoders/content types explicitly and consume or cancel bodies.
There is no default timeout, cache, retry or reconnect. Browser upload restrictions remain native.
The host may inject `createPluginHttpClient(url, {fetch: nativeAdapter})`; the adapter must preserve
streaming, cancellation and native response semantics.

Paths resolve inside the plugin root; path escape is rejected. Requests omit ambient credentials,
reject redirects and suppress Referer. The gateway independently checks the per-plugin credential
and supports credentialless CORS after admission. This helper alone does not isolate arbitrary
executable code; the host still owns browser execution/CSP boundaries. Never give a component the
host-wide gateway token or another plugin's client. `install(app)` is available for hosts already
using the same Vue runtime. SSR receives no transport, and requests reject explicitly; imports,
ordinary assistant output and saved files gain no authority automatically.

Approved reusable plugin component delivery and automatic context assignment in the conversation
remain subsequent work; this change supplies the public transport and low-level mounting primitives.

## Source integration for conversation hosts

`conversation.ts` owns assistant/tool/MIME selection for both the VS Code webview and local browser
application. `bridge.ts`, `renderProtocol.ts`, `commTransport.ts` and `formBridge.ts` share compiler
request coordination, validation, bounded binary comms and form state. Their VS Code compatibility
entrypoints re-export the same implementations. Hosts supply transport, clipboard, optional binary
resources and component execution; presentation metadata is not interpreted in a second host switch.
These source adapters do not change the existing standalone ESM exports.

`createOutputRenderer` accepts an optional `mountVueIsland` host capability. The local browser uses
it for the network-denied Worker/custom-DOM surface in ADR 0059; authored factories never enter the
credential-bearing page. The default mount remains available to existing editor hosts. Execution
lifetime belongs to the mounted region rather than an individual revision request. Compilation
failure preserves readable content and diagnostics, and retry requests only another rendering pass.
Offline output does not acquire live execution or comm authority from stored MIME markers.

Build entry points run directly with Deno; `build` emits both browser and Form Actor host entries.
The module's `.proj` imports common MSBuild targets and declares its shared Actor source inputs.
Standalone generated files stay in ignored `dist/`; the extension host bundles the shared TS source
directly. License copies are staged under the extension's `dist/licenses/`.
