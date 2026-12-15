# Maieutics plugin SDK

The SDK includes the product-owned Actor runtime under `actor-runtime/` (ADR 0052), exported as
`@maieutics/plugin-sdk/actor`, `/actor/codec`, `/actor/codecs`, `/actor/browser`, and
`/actor/binary-graph`. Host, SDK, and REPL use the same local sources; no separate `worker-actor`
JSR package is required. Its license, origin commit, boundaries, and test command are documented in
[the runtime README](actor-runtime/README.md). The browser entry provides explicitly owned,
bidirectional Actor connections with host-selected encoding (ADR 0053). It grants no notebook
session or kernel authority by itself.

`createBinaryGraphCodec` on `/actor/binary-graph` offers the bounded, versioned native-binary graph
format in ADR 0055. Cycles/shared references, typed views, native errors and raw bytes cross
browser, Node and Deno peers without textual binary encoding. Existing host V8 adapters retain their
encoding.

SDK for writing Maieutics script plugins. A plugin is a standard Deno package:

- `deno.json` with `name`, `version`, `exports` (one subpath per extension carrier module), the
  standard `permissions` field (Deno 2.5+ named permission sets, positive grants only), and a
  `maieutics` marker field.
- The extension carrier module exports extension point implementations; the host recognizes them by
  their versioned marker symbols, not by export names.

Extension points are declared with `defineExtensionPoint(name, impl)` or by attaching the marker
symbol manually:

```ts
import { defineExtensionPoint, ExtensionPoint, type McpDiscovery } from "@maieutics/plugin-sdk";

export default defineExtensionPoint("McpDiscover", {
  handler(): McpDiscovery[] {
    return [{
      module: "npm:@scope/server",
      transport: { type: "http", url: "http://127.0.0.1:8080" },
    }];
  },
});
```

Object implementations must expose a `handler(context)` method; callable functions are accepted
directly. Markers are `Symbol.for` keys under `maieutics/extensionPoint/v1/...`, so they are stable
across worker isolates.

## Vue reactivity (SDK 0.3)

The backend reactive core now uses pinned Vue 3.5.13. Import native `ref`, `shallowRef`, `reactive`,
`computed`, `watch`, `effectScope` and `onScopeDispose` from the SDK. `signal`, the old
disposer-returning `effect`, and the Preact `Signal` type are removed. Update explicit SDK imports
to `@^0.3`; the kernel-materialized package is version 0.3.0. Older authoring APIs are not silently
reinterpreted.

```ts
import { computed, provide, shallowRef } from "@maieutics/plugin-sdk";

const value = shallowRef<number | undefined>(1);
provide(metrics, computed(() => value.value));
value.value = 2;
value.value = undefined; // Temporarily withdraw from this collection.
```

`metrics` above is an imported extension-point contract. Use shallowRef for object/function/service
contributions to retain their original identity; use reactive/ref intentionally for mutable local
business state. `provide` accepts Vue refs (including readonly computed refs) and rejects plain
objects or non-Vue signals. Collection snapshots remain registration-ordered, and undefined retains
its contribution-withdrawal meaning. This does not introduce a UI pending-value convention.

Subscriptions use synchronous raw Vue watch observers, not the browser renderer's default flush
queue. `changesOf`, `subscribe` and `values` own one effect scope per iterator; return stops the
watcher, releases buffered values and settles pending next. A surrounding Vue scope also owns the
iterator if it was created there. Only one pending next is permitted. Each iterator retains at most
1024 changes; overflow terminates with `ReactiveSubscriptionError("reactive_backpressure")` instead
of dropping transitions. Callers must observe iterator failures and close subscriptions they stop
consuming. A remote provide captures its change observer before the first asynchronous handoff;
unprovide releases it even while a remote read is pending.

The SDK loads the upstream headless production ESM, avoiding the Node entry's NODE_ENV read. No new
worker environment, network or filesystem grant is needed. Vue import identity is pinned by the
host; plugins cannot override the reserved `@vue/reactivity` mapping. Ordinary backend refs remain
local. Explicit state capabilities bridge detached snapshots through Actor channels as described
below.

## Shared state across Actors

`shareRef(refOrComputed)` publishes a readonly Vue state capability. Plugin Actor services can
return it or accept it as an argument; the plugin runtime registers the codec automatically:

```ts
import { computed, defineActor, ref, shareRef } from "@maieutics/plugin-sdk";

const count = ref(0);
const state = shareRef(computed(() => ({ count: count.value, doubled: count.value * 2 })));
export const counter = defineActor({
  state: () => state,
  increase: () => ++count.value,
});
```

A consumer acquires `counter` with the existing `depActor` API, then uses the returned ref normally:

```ts
const state = await counter.state();
const label = computed(() => `Count: ${state.value.count}`);
await counter.increase(); // Action acknowledgement; state delivery may follow asynchronously.
// Watch state.status.value for { kind: "live", revision } or { kind: "closed", revision, error }.
state[Symbol.dispose](); // Release this mirror when its consumer stops.
```

For raw Actor connections import `reactiveRefCodec` from `@maieutics/plugin-sdk/reactive-ref` and
register it on both peers with exactly the same ordered codec list. The codec list is a wire
compatibility contract even though the base Actor protocol is still version 2: adding a codec to one
peer breaks the handshake for older consumers, including calls that do not carry refs. Update both
peers together; in-tree plugin deployments already pin host/worker SDK imports in lockstep. That
subpath also exports `shareRef`, `ReactiveRef`, `ReactiveRefStatus` and `ReactiveRefError`, without
starting the plugin runtime. A shared source created in an `effectScope` closes when that scope
stops; otherwise dispose it explicitly. Async acquisitions need an explicit owner even when
initiated from a Vue setup function.

A native MessagePort cannot report that its peer isolate disappeared. Ref endpoints propagate
observed parent-transport closure, but raw connection users must connect worker/process supervision
to connection close/abort. `spawn(Worker)` handles Worker error events and its own teardown; silent
worker exit or an independent `worker.terminate()` is not automatically detectable. In the plugin
host, declared dependency cascades cover their consumers; dynamically acquired providers outside
that closure do not yet supply a per-provider death signal to Ref ports. Without one, a mirror may
retain its last value with live status until explicitly invalidated/disposed.

Sharing captures bounded, detached data snapshots, including nested reactive objects, Map/Set,
undefined, cycles and binary. Own enumerable symbol-keyed properties are rejected with a typed
snapshot failure; non-enumerable properties are outside the data projection. Project functions,
services, nested refs and class instances into data. The receiver has its own Vue graph: local
computed/watch work, but assignments cannot mutate the owner. Vue readonly wrappers ignore ordinary
object assignments and Map/Set mutations. Native values such as TypedArray remain locally mutable:
an edit changes that mirror's local bytes, not the owner or another mirror, and the next
authoritative snapshot replaces it. Intermediate revisions may coalesce under load. Keep event
streams for every-transition semantics, and project related fields together for coherent snapshots.
Repeated acquisitions reuse a live mirror within a receiving registry and share its lifetime;
coordinate multiple consumers under one owner. Reacquiring after disposal creates a fresh mirror.
Forwarding creates an owned relay whose loss closes downstream subscribers when its parent failure
is observed or a terminal Ref frame arrives. No reconnect/action replay is implicit. See
[ADR 0056](../../docs/architecture/decisions/0056-actor-reactive-refs.md).

## System instructions

`SystemPrompt` contributes actual system-level instructions at the start of each conversation run.
Declare static entries or explicitly select a worker provider in `maieutics.json`:

```json
{
  "extensions": {
    "SystemPrompt": [
      { "name": "style", "content": "Use concise explanations." },
      { "provider": "main" }
    ]
  },
  "entrypoints": { "worker": { "main": ["./mod.ts"] } }
}
```

```ts
import { defineExtensionPoint } from "@maieutics/plugin-sdk";

export const instructions = defineExtensionPoint("SystemPrompt", ({ workspaceRoot, runKind }) => [
  { name: "workspace", content: `Workspace: ${workspaceRoot ?? "unset"} (${runKind}).` },
]);
```

`provider` is the **worker export name** (`main`), not the JavaScript binding (`instructions`). The
plugin declaration must be approved; registering a hook alone grants no instruction surface.
Changing the text or provider selector changes its approval fingerprint. No additional Deno I/O
permission is granted. A static-only contribution needs no worker or tool call.

The configured base prompt stays first. Each contribution is sent as its own native system message
(or Anthropic `system` text block), with source/name attribution. Bodies are never joined together
by Markdown/XML delimiters. This preserves API framing rather than promising semantic isolation
between instructions. Built-ins precede plugins; plugins and their providers sort ordinally, with
static entries in declaration order before worker results. The hook receives the workspace root, run
kind, output-target media capabilities, admitted tool names, MCP server ids, model capability names,
and the contributor's `options` object. It never receives the base prompt, transcript, or secrets.
It runs once per acquisition, under one five-second collection wait budget. Errors and invalid
results are logged and omitted without stale cached instructions. Revocation/removal affects
subsequent acquisitions; an active run keeps its captured instructions. Metadata-only title requests
and child-agent task prompts keep their existing behavior.

Entries may carry an optional `phase` (`capabilities`, `catalog`, `workspace`, `memory`, `session`,
or `task`), an integer `priority` from -1000 through 1000, and `appliesTo` filters for `tools`,
`mcp`, `extensions`, `runKinds`, `outputTargets`, and `capabilities`. Every declared category must
match and at least one listed value in each category must match. Static entries default to the
`capabilities` phase; worker entries default to `session`.

Return at most 32 unique `{name, content}` entries per plugin, totalling at most 32,768 UTF-16
units. Names are 1–64 ASCII letters/digits/`-_.`; content is nonblank and at most 16,384 units per
entry. The combined instructions and source framing have a 65,536-unit per-run cap; overflow fails
profile acquisition before calling the model. No interpolation or automatic file loading occurs.
Unlike skills, these instructions need no body read; unlike MCP prompts, they require no user
selection.

See [ADR 0049](../../docs/architecture/decisions/0049-system-prompt-extensions.md) for the contract.

## Declarative instruction surfaces

`InstructionSurface` marks additional workspace files as instruction surfaces. Writes from the
model's edit tools, the script bridge, and the session permission gate then require an explicit
`instructions` allow in the calling session's policy, exactly like `AGENTS.md` and `.agents/`.

```json
{
  "extensions": {
    "InstructionSurface": [
      { "pattern": "**/TASKS.md" },
      { "pattern": "docs/agent-rules/**" }
    ]
  }
}
```

Patterns are workspace-relative normalized globs (forward slashes, no `..`, no absolute paths). Up
to 16 patterns are accepted per plugin. Catch-all patterns without a specific file or directory
segment (`*`, `**`, `**/*`, `*.md`) are rejected. The kernel's `AGENTS.md` and `.agents/` protection
is always active and cannot be removed by a plugin; declared patterns only add surfaces. Disabling
or revoking the plugin withdraws its patterns immediately, and the declaration participates in the
approval fingerprint.

## Model-callable tools

`defineTool` declares a function the model can call. One export is one tool, so a carrier module
declares one `Tool` export (a second marked export logs a diagnostic and replaces the first). The
`input` schema is the single source of truth: it renders the provider-visible JSON Schema, validates
the model's arguments in the worker, and infers the handler's parameter type.

```ts
import { defineTool, schema, ToolError } from "@maieutics/plugin-sdk";

export const search = defineTool({
  name: "docs_search",
  description: "Search the local documentation index.",
  timeoutMs: 30_000,
  input: schema.object({
    query: schema.string({ description: "Free-text query.", minLength: 1 }),
    limit: schema.default(schema.integer({ minimum: 1, maximum: 50 }), 10),
    scopes: schema.optional(schema.array(schema.string())),
  }),
  async handler({ query, limit, scopes }, context) {
    const matches = await index.search(query, {
      limit,
      scopes,
      signal: context.signal,
    });
    if (matches.length === 0) throw new ToolError("no_match", "Nothing matched.");
    return { matches };
  },
});
```

- The tool name must be 1-64 ASCII letters, digits, underscores, or hyphens, and must not collide
  with a built-in, terminal, IDE, or MCP tool name; the kernel hides colliding declarations.
- `additionalProperties` defaults to `false`: an unknown input key is a typed `tool_input_invalid`
  error instead of being silently dropped. Pass `{ additionalProperties: true }` to accept them.
- No type coercion is performed (`"3"` is not a number). `schema.raw(jsonSchema)` is the escape
  hatch for JSON Schema the builders cannot express.
- `context.signal` aborts when the kernel cancels the call or the handler exceeds its `timeoutMs`. A
  handler that ignores it keeps running (its result is discarded), so honour the signal for long
  work.
- `timeoutMs` is the **handler's** budget, measured from the moment the handler starts: worker
  startup is not charged to it, so a short budget does not fire because the worker was cold. An
  over-budget call reports `tool_timeout`; a cancellation reports `tool_cancelled`.
- `ToolError` becomes a recoverable `{status: "error", code, message}` result; any other exception
  becomes `tool_failed`. Neither aborts the turn.
- Return JSON-serializable values. Return `undefined`/nothing for a null result. Binary content does
  not belong in a tool result; return a `workspace://` or `objects://` reference instead.

The kernel describes each tool export at registration and again on plugin reload or approval
transition; a failed describe keeps the previous declaration and retries on the next registry frame.

### Annotations

`annotations` classifies a tool for approval and presentation surfaces. These are hints only — no
authorization decision reads them, so declare them honestly.

```ts
export const removeFile = defineTool({
  name: "remove_file",
  description: "Delete a file from the workspace.",
  input: schema.object({ path: schema.string() }),
  annotations: {
    title: "Remove File",
    readOnly: false,
    destructive: true,
    idempotent: true,
    openWorld: false,
  },
  handler: ({ path }) => fs.remove(path),
});
```

| Member        | Meaning                                                    | Default                 |
| ------------- | ---------------------------------------------------------- | ----------------------- |
| `title`       | Display name; may contain spaces and punctuation           | absent (`name` is used) |
| `readOnly`    | The tool changes no state                                  | `false`                 |
| `destructive` | The tool may destroy data or resources                     | `true`                  |
| `idempotent`  | Repeating the call has no additional effect                | `false`                 |
| `openWorld`   | The tool reaches an unpredictable set of external entities | `true`                  |

The defaults are pessimistic in MCP's direction: an undeclared tool is assumed able to destroy, to
be non-idempotent, and to reach outside. Omitting the block entirely and passing `{}` mean the same
thing. A non-boolean hint or a blank/oversized title fails the declaration at load time rather than
silently keeping the default.

## HTTP contribution lifetime

HTTP service contributions retain their one-root registration across `undefined` pauses. Use
`unprovide(registration)` to release it before another worker provides the plugin's root. Remote
contribution change streams encode every item through the collection codec, including function
handler replacements; they are not limited to structured-clone values.

## Read-only IDE queries

Declare `ide.query` in the plugin manifest's `capabilities` list. An approved plugin worker can call
`capabilities.ide.query("ide_diagnostics")` from `@maieutics/plugin-sdk` to receive a tool result
envelope. Pass the tool's argument object as the second parameter when the query requires it.

## Read-only workspace discovery

Declare `workspace.read` in the plugin manifest's `capabilities` list. The kernel resolves every
path through the live workspace snapshot; the plugin needs no Deno `--allow-read` grant.

```ts
const roots = await capabilities.workspace.getRoots();
const agents = await capabilities.workspace.readText("workspace://local/AGENTS.md");
const listing = await capabilities.workspace.listEntries("workspace://local", { maxDepth: 2 });
const stat = await capabilities.workspace.stat("workspace://local/.agents");
```

`getRoots` exposes the workspace root and every healthy mounted project. `stat` reports existence,
kind, and file size. `listEntries` is bounded to depth 4 and 512 entries. `readText` defaults to 64
KiB and rejects files over 256 KiB, non-UTF-8 content, missing paths, and paths outside the
workspace. Reads are bounded by the kernel's global workspace policy (containment, mounted-link
health, and app/workspace permission layers). Capability calls carry no authoritative invocation
identity, so session-scoped read overrides are not consulted and a plugin cannot supply its own
session id. Third-party plugins declaring `workspace.read` require the same persisted approval as
any other manifest declaration.

## Deno permissions

The SDK module itself performs no runtime I/O and requires no permissions to import. Plugins
importing it from `jsr:@maieutics/plugin-sdk` need the `import` permission for that specifier when
the host enforces import domains. The plugin package's own `permissions` field is enforced by the
host (worker permission grant for each carrier worker). Any change to the SDK that alters
environment, network, or filesystem behavior must update this list in the same change.

Validation: `deno task check` and `deno task test`.

## Declarative forms and removed component APIs (0.3)

The `./widgets` exports, widget JSX/TSX dialect, generic `./ui` family/model registration and
bundled component-source contract are removed. The browser uses ordinary Vue components in the
standalone output ESM; there is no replacement custom component engine.

Inside the REPL, use `await maieutics.ui.form(definition, handlers)` and display the returned
handle. Standalone producers may use `FormController.bind(host)` from `./ui` to their owned comm
transport. A handle has readonly Vue-ref `state`, awaited serialized `update(patch)` and idempotent
`close()`; updates accept detached plain data, not proxies/functions. This form data contract uses
MIME `application/vnd.maieutics.form+json` version 1 and target `maieutics.form`.

Approved plugin workers use `ui.form` from `./plugin-ui` through the existing `ui.models`
capability. It carries form data only; old arbitrary family targets are rejected. Saved form output
is permanently readonly and never reattaches to a worker. General reusable Vue plugin components and
model action-result RPC require the subsequent catalog/model protocol.

Form code opens no filesystem, environment or network access itself: the owner supplies comm
transport, or the kernel enforces the plugin capability. The headless Vue import uses the pinned
production ESM and needs no NODE_ENV grant. Browser form code performs no automatic I/O.

## Commands, attachments and resources

Select the worker export in the approved manifest. Each extension entry contributes to the
declaration fingerprint. Duplicate names within a kind are unavailable. Built-in names and reserved
resource schemes retain their owners.

```json
{
  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
  "extensions": {
    "Command": [{ "provider": "main", "name": "review" }],
    "ContextProvider": [{ "provider": "main", "name": "issue" }],
    "ResourceProvider": [{ "provider": "main", "scheme": "issue" }]
  }
}
```

Use `defineExtensionPoint` with the matching kind. A worker exports one handler per kind and uses
`request.name` to distinguish declarations. Each handler receives an AbortSignal named `signal`.
Calls have a five-second deadline. Check cancellation before side effects.

- `/review` uses `complete` for argument suggestions and `execute` for a Markdown response. Return
  `{ matches: string[] }` or `{ markdown: string }`. The argument text is in `input`.
- `@issue/` calls `suggest` with the search suffix. Return `{ matches: string[] }`. Selection stores
  the name and a session-bound reference. At admission, `resolve` receives the selected name in
  `input` and returns `{ text: string }`. Select again after a worker generation change.
- `list` returns `{ resources: [{ uri, name, mimeType }] }` for the declared scheme. `read` receives
  the URI in `input` and returns `{ text, mimeType }` or `{ base64, mimeType }` up to `maxBytes` (at
  most 512 KiB). The catalog, `read_text` and REPL `fetch` use the same registry.
