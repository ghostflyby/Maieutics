# Component Actor access and reply-scoped SSR hooks

**Proposal for [PR #427](https://github.com/ghostflyby/Maieutics/pull/427).** Keep
`importActor`, `onReplyServerOnce` and manifest-declared Vue fragments. Give each render or
mount one owner for its Actor calls. Keep completed hook keys in the kernel so a new renderer
worker can resume the same interaction.

## Recommended scope

| When | Change | Acceptance condition |
| --- | --- | --- |
| Before merging | Preserve Actor result semantics across the binary value transport. | A successful command returning `void` completes its hook. An explicit `null` reaches the caller unchanged. |
| Before merging | Count reply waiters against renderer admission and propagate cancellation through the bridge. | Queue saturation fails promptly. Timeout or shutdown releases the caller, its temporary reference and its admission slot. |
| Before exposing the Actor route as a stable frontend API | Bind calls to a kernel-issued grant for an approved fragment. | A frontend credential alone cannot select an arbitrary plugin principal for an Actor call. |
| Before enabling browser plugin mounts | Share the restricted Actor connection implementation between Vue workers. | Both hosts enforce the same limits, cancellation and revocation rules. Ordinary conversation mounts receive no plugin grant. |

The first two changes can land independently. The current callback uses the same bearer gate
as other frontend routes. Before shipping it, require the grant described below or defer
Actor-enabled fragment rendering. The browser work can follow separately. No Agent API,
transcript format, new network listener or C# Actor runtime is required.

## Ownership and call path

```mermaid
flowchart LR
    F[Authenticated frontend] -->|Render declared fragment| K[Kernel render coordinator]
    K -->|Acquire reply lease| L[ReplyOnceLedger]
    K -->|Source and scoped grant| R[Renderer service]
    R -->|Compile and render| W[Isolated Vue worker]
    W -->|Private completion port| R
    W -->|Restricted Actor port| R
    R -->|Actor call with grant| G[Kernel plugin gateway]
    G -->|Control bus| H[Plugin host]
    H -->|Authorize and dispatch| P[Actor owner worker]
    R -->|Result and completed keys| K
```

The kernel owns admission, plugin identity and completion records. The renderer service owns
the SSR worker, deadline and outstanding calls. Only the trusted adapter receives the grant.
The worker receives a private port exposing one method, `plugin.invoke`. Keep the completion
port separate so an Actor result cannot complete a hook.

Keep [plugin HTTP](archive/architecture/decisions/0051-plugin-scoped-http-fetch.md) for
resource paths, streaming bodies and standard Fetch semantics. Use the Actor bridge for
named, structured Actor methods. Its JSON headers contain only routing, correlation and
result-kind metadata; Actor values travel as bounded binary graphs on native binary frames.
Tool execution and approval stay with the
[presenter action dispatcher design](inline-tool-and-artifact-rendering.md). This proposal
does not add a generic tool invocation capability, a plugin iframe bridge or an arbitrary
binary file relay.

## Changes before merge

### Preserve successful commands and nullable results

In [worker_init.ts](../deno/maieutics-plugin-sdk/worker_init.ts), a command can finish its
work and return `undefined`. Its transport must distinguish that outcome from an explicit
`null` and every other returned value through the component adapter. Both cases affect what
a caller can safely retry.

Carry Actor arguments and results as bounded binary graphs on native binary frames, not in
the control-bus success payload. On the renderer-to-kernel route the request and response are
binary HTTP bodies; on the kernel-to-plugin-host control channel they are binary WebSocket
frames. Every frame is a four-byte big-endian header length, a versioned UTF-8 JSON metadata
header for routing and correlation, and the binary graph payload. Values never cross JSON and
have no Base64 representation. Structured failures remain JSON messages because they contain
no Actor value. Worker boundaries encode arguments before crossing and decode results only in
the target realm, so decoded graphs do not pass through structured clone.

An Actor result frame's `kind` distinguishes an omitted return value from every value the
method actually returned.

| Method outcome | Actor result | Component observes |
| --- | --- | --- |
| No return value | `kind: "void"` and an empty payload | Fulfilled promise with `undefined` |
| Explicit null | `kind: "value"` and a graph payload encoding `null` | Fulfilled promise with `null` |
| Supported value | `kind: "value"` and a graph payload encoding `false`, for example | Original value, including falsy values |
| Method rejected | Existing invocation failure with a stable error code | Rejected promise, no hook completion |
| Unsupported result after dispatch | Typed result-encoding failure | Unknown effect outcome, no automatic replay |

Change only the Actor bridge. Preserve the common `host.invoke` contract for other extension
points. Validate frame headers and result kinds in the kernel with source-generated JSON
metadata. The plugin host decodes and encodes one binary graph value per frame; the kernel
carries the opaque bytes without a JSON value round trip. Reject unknown kinds, a void result
with a payload and a value result without one.

In [mod.ts](../deno/maieutics-output-client/mod.ts), project callable members to asynchronous
methods using `Promise<Awaited<R>>` for supported returns. Keep the documented
`importActor<typeof pluginUi>(...)` usage. Validate Actor values with the shared bounded binary
graph codec before dispatch and before encoding results. The graph includes binary views, maps,
sets, dates, `BigInt`, cycles and shared references. Reject unsupported values such as
callbacks, symbols, promises, arbitrary prototypes and Actor references explicitly.

**Acceptance.** Drive a real plugin counter through the fragment route, renderer callback,
control bus and worker. Call a void increment inside a hook, force a later template error,
retry the same reply and read the counter. It must equal one. Exercise null, omitted value,
false, zero, empty string, nested null and an object with its own `kind` field across the same
boundary, together with `Uint8Array`, an `ArrayBuffer` view, a cyclic graph and a shared
reference. Confirm that the transport carries no Base64 and no value inside a JSON field.
Verify an invalid argument never reaches the method.

### Admit the whole render and isolate the ledger

In [FrontendOutputRenderer.cs](../Maieutics/Frontend/FrontendOutputRenderer.cs), the
per-reply semaphore currently precedes `Admit()`. Same-reply requests can wait outside both
the eight-request limit and the 30-second budget. Use this order for every render.

1. Validate the request and reserve admission. Establish the linked caller, shutdown and
   deadline token inside the admission cleanup block.
2. Acquire the optional reply lease with that token. Count waiters as admitted work. Acquire
   a renderer execution slot only after the lease is available.
3. Send the host's completed keys. Validate and commit reported keys on success and on
   structured render failure before exposing the outcome.
4. Release the execution slot and lease, then decrement admission. Cover cancellation before
   either acquisition. Shutdown waits for admitted cleanup.

Extract `ReplyOnceLedger` in the frontend project once the order is covered. It owns the
per-scope semaphore, waiter count, completed set and atomic capacity check. Avoid holding a
lock across an await. A cancelled waiter releases only its reference. Remove an empty entry
after its final user leaves. Preserve non-empty entries for the kernel process lifetime.

**Identity decision.** Keep the current conversation mapping from
[`entry.interactionId`](../deno/maieutics-output-client/conversation.ts) to
[`RunId`](../Maieutics/Frontend/FrontendConversationView.cs). The effective key is
`(replyId, assistant | pluginId, hookKey)`. Two assistant messages in a run share the
assistant scope. Fragments from the same plugin share its scope, so independent effects
should use distinct keys such as `card.load` and `panel.load`. A standalone fragment's
optional reply ID identifies a deduplication scope only. It conveys no session access.

Keep the limits of 64 new hooks per render and 512 completed keys per scope. Count pending
and completed registrations across nested components. Preserve progress received before
template failure or worker timeout. The renderer forwards accumulated keys to the kernel in
the final HTTP response. Cancellation, lost responses and process restarts can still cause
re-execution. Persistent mutations need an idempotency key checked by the business Actor.

**Acceptance.** Hold a lease using a completion signal, fill the admission budget with
same-scope requests and verify the next request gets `render_busy`. Cancel some waiters and
shut down with others queued. Verify the drain completes, empty states disappear and no
execution slot leaks. Retain the nested 64-hook, 512-key and cross-principal retry cases.

### Give each Actor call a bounded lifetime

| Owner | Required behavior |
| --- | --- |
| [SSR supervisor](../deno/maieutics-output-renderer/vueSsr.ts) | Create a controller per evaluation. Link it to caller cancellation, pool disposal and the five-second worker deadline. Pass its signal into every [host fetch](../deno/maieutics-output-renderer/service.ts). |
| [Browser mount](../deno/maieutics-output-client/protectedComponent.ts) | Pass the current mount generation's signal to `ComponentActorAccess.call`. Abort on unmount, failure or replacement. Keep the 1.5-second watchdog independent of plugin work. |
| [Kernel gateway](../Maieutics/Plugins/PluginHostManager.cs) | Issue a unique call ID, carry it in the bridge request and pass it as `cancellableCallId` to the [existing cancellation path](../Maieutics/Plugins/PluginHostConnection.cs). Bound the wait by the remaining render budget. |
| [Requester worker](../deno/maieutics-plugin-sdk/worker_init.ts) | Use `startCall` and `finishCall`. Check cancellation before acquiring and dispatching. On abort, dispose the private temporary stub to reject pending acquisition or RPC. Release it exactly once on every terminal path. |

Stop admitting calls before closing ports. Reject pending callers once, cancel owned work,
observe late failures and join cleanup within the remaining budget. Preserve already reported
hook keys on timeout. Cancellation of a dispatch cannot undo work that the owner has accepted.
Avoid killing a shared plugin worker to cancel one view. Propagate cooperative cancellation to
methods that support it, and treat an unconfirmed outcome as unknown.

While the adapters still use manual correlation, bound outstanding calls and reject invalid
requests with a correlated error. An argument list over 64 entries must fail immediately.
Silently dropping it strands the caller. Use the restricted runtime's concurrency budget
below as the initial limit for both adapters.

**Acceptance.** Block an Actor method on a controlled signal. Exercise cancellation before
worker startup, during acquisition and during dispatch. Verify timeout aborts the outgoing
fetch, releases the temporary reference and allows idle reclamation once work settles. A
second mount stays usable. A late result cannot update a replacement mount.

## Authorization and migration

### Bind the requester to an approved fragment

Keep the authenticated fragment source and render routes in
[FrontendHost.cs](../Maieutics/Frontend/FrontendHost.cs). Introduce a kernel-owned
`PluginFragmentRenderer` to resolve the declaration and issue a short-lived opaque grant.
Replace the internal combination of `vue`, `assistant` and `allowActor` flags with an explicit
render kind and a trusted plugin context constructed only by this path. Preserve ordinary
Markdown, assistant, template and Vue request shapes.

- Bind the grant to the approved plugin ID, declaration fingerprint, fragment, active plugin
  generation, render lifetime and permitted targets. A live view also binds its addressed
  session, view and mount generation. Keep the grant out of component code, URLs, logs and
  stored snapshots.
- Require the grant at the Actor callback route in addition to host authentication. Match
  it to the active render or mount ID and resolve the requester from the grant. If the URL
  retains a plugin ID, verify equality. Reject
  missing, expired or stale grants before waking a worker. Revoke on render completion,
  unmount, disablement, reload or approval withdrawal.
- Derive the maximum target set from the requester's own exports and approved direct
  dependencies. Check the active owner again after asynchronous startup. Reject the call
  if the original generation has retired, even if a replacement uses the same plugin ID.
- Let the plugin host resolve the owner and enforce same-plugin or approved direct dependency
  access at dispatch. Keep the kernel approval check. Move requester selection out of
  `Workers.FirstOrDefault()`. Use the sole worker by default, require an explicit approved
  requester for ambiguous multi-worker plugins, and support static rendering without any
  worker. Include new requester declarations in review and fingerprinting.
- Keep ordinary assistant output, restored snapshots and ungranted browser mounts free of
  plugin authority. A new browser mount needs its own grant. Never reuse an SSR grant.

**Compatibility.** Treat the grant change as a lockstep change to the embedded renderer and
kernel. Reject legacy unscoped callbacks. Keep static rendering available when no Actor
access is needed. Approval changes follow [ADR 0037](archive/architecture/decisions/0037-plugin-declaration-approval.md).
Require a decision on the multi-worker manifest syntax before publishing that extension.

**Acceptance.** Run two approved plugins with distinct grants. Verify that changing the
route plugin, substituting a grant from another render or withdrawing approval during
startup cannot dispatch a method. Reorder worker declarations and verify that the selected
requester stays stable. A fragment with no worker must still render static markup.

### Reuse the restricted Actor runtime on private ports

Typed component calls meet the adoption condition in
[Deferred JS Actor Boundaries](deferred-js-actor-boundaries.md). Share one component adapter
between SSR and browser workers. Replace the duplicate request maps and dispatchers with
[`createActorConnection`](../deno/maieutics-plugin-sdk/actor-runtime/core/connection.ts)
over `fromMessagePort(port, { peerLimits: {} })` at both ends before the handshake.
Advertise only `plugin.invoke({ specifier, actor, method, args })`. The adapter closes over
the trusted context. Keep `importActor` as the public proxy.

Start with the [restricted defaults](../deno/maieutics-plugin-sdk/actor-runtime/core/peer_limits.ts)
of eight concurrent calls, 64 channels, 512 KiB per frame and 128 messages per second.
Set an explicit pending-call cap and fit handshake time inside the owner deadline. Disable
callbacks and custom codecs. Enforce the bounded binary Actor graph contract even where the
runtime supports richer values. Protocol or quota violations terminate the affected worker.
Observe connection `completion` during cleanup.

Migrate the SSR port first, then the browser port with the same conformance cases. Keep
batched DOM commands, heartbeat, private completion messages and native Fetch streams on
their existing paths. Preserve [browser isolation](archive/architecture/decisions/0059-shared-browser-presentation-and-owned-component-workers.md)
and the [Actor connection lifecycle](archive/architecture/decisions/0053-browser-actor-connections.md).
Remove each old dispatcher when its replacement passes the same checks. Never retry an
Actor operation over a fallback transport.

**Release order.** Land the result envelope with both readers and writers together. Move
admission and cancellation into the render scope before extracting the ledger. Bind grants
before switching the SSR port, then reuse the adapter for browser mounts. If a rollout fails,
disable the affected capability and keep the last readable static output. Roll back the
embedded renderer and kernel together so neither side interprets an older wire shape.

## Release checks

- Run `dotnet build Maieutics.slnx -warnaserror` and the product tests covering renderer
  admission, route authentication, plugin approval and host invocation. Include a real
  fragment-to-Actor round trip with the embedded renderer and plugin host.
- Run `deno task check` and `deno task test` in the changed renderer, client, SDK and host
  packages. Rebuild the embedded renderer and run its offline smoke check. Use controlled
  completion signals for races and deadlines for failure bounds.
- Before granting browser access, run Web and VS Code component tests with real workers.
  Cover port transfer, revoked grants, stale generations, quota overflow, unmount during
  dispatch and independent mounts. Verify that the bundles contain no host-only adapters.
- Update the [rendering guide](guides/rendering.md) and [plugin contract](guides/plugin-api.md)
  with the chosen identity, result types and retry semantics. Keep browser grants disabled
  until both hosts pass the authorization and teardown checks.
