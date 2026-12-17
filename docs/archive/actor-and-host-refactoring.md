# Actor Runtime & Host Refactoring

This document describes the architecture of the Actor runtime, plugin SDK, VS Code Webview bridge, and C# plugin host and the boundaries between them. Trusted JS runtimes share a strongly typed bidirectional Actor protocol. The vendored `actor-runtime` remains suitable for extraction.

## 1. Strategic Boundary: Bidirectional Actors Across Trusted JS Runtimes

- **Trusted JS-to-JS boundaries use `actor-runtime`**:
  - **Deno server-side runtimes**: `PluginHost` ↔ Plugin Workers ↔ `DenoRepl` ↔ `ReplManager` continue using `actor-runtime` (`spawn`/`serveWorker`, `spawnProcess`/`serveProcess`, `link`).
  - **VS Code Extension Host ↔ Webview**: Both sides are trusted Maieutics JS/TS runtimes; consolidating their `postMessage` IPC onto a single `createActorConnection` eliminates hand-rolled untyped request tables, duplicated correlation layers, and the loopback form WebSocket hop.
- **Boundaries outside this phase**:
  - **C# Kestrel ↔ JS frontends** stay on HTTP/SSE/WebSocket without introducing a C# Actor runtime.
  - **Untrusted or relayed JS boundaries** (Protected Component Worker, sandboxed plugin page `iframe`, and Kestrel-relayed Plugin Worker ↔ Frontend channels) stay unchanged for now and are tracked in [Deferred JS Actor Boundaries](../deferred-js-actor-boundaries.md). Optional deferred refinements from this refactoring are tracked in [Actor Runtime & Host Deferred Follow-Ups](../actor-and-host-follow-ups.md).
- **No Base64 for binary byte streams**: Binary payloads and byte streams must never be Base64-encoded inside JSON or text Actor RPC messages. Use native binary channels instead (structured-clone `Uint8Array`/`ArrayBuffer` or `Transferable` streams over `postMessage`/`MessagePort`, binary WebSocket frames, or dedicated binary HTTP streaming endpoints).

## 2. Preserving `actor-runtime` as an Extractable Package

`deno/maieutics-plugin-sdk/actor-runtime/` is vendored from an upstream worker-actor library and may be extracted back into a standalone package in the future. Therefore:
- **Retain `reactive_ref` and `pool`**: Keep `actor-runtime/pool.ts` and `reactive_ref.ts` (along with their test suites) intact for cross-worker pooled execution and strongly typed reactive state synchronization across both Deno workers and trusted frontend Actor connections.
- **Keep browser entry lean**: `actor-runtime/browser.ts` (`createActorConnection`, `messageTransport`, `fromMessagePort`, and core codecs) stays tree-shakeable and never imports Deno process-spawn APIs. The native binary graph codec lives on a dedicated `@maieutics/plugin-sdk/actor/binary-graph` entry (`actor-runtime/binary_graph.ts`) so JSON-only Webview callers do not pull it in.
- **Avoid product-specific coupling inside `actor-runtime/`**: Keep `actor-runtime/` free of Maieutics domain logic so extraction remains mechanical.
- **`spawnProcess` carries `env` and `pid`**: `actor-runtime/spawn_process.ts` accepts a complete child `env` and exposes the spawned child `pid` on the actor handle. `deno/maieutics-plugin-host/repl_manager.ts` builds each child environment per spawn and reports the spawn pid, so the legacy `worker-actor 0.4.0` workaround is gone (no global `Deno.env` mutation and no double PID handshake in `process_rpc.ts`).
- **Clean up legacy aliases**: The workspace import map (`deno/deno.json`) no longer defines `@ghostflyby/worker-actor*`; internal code imports `@maieutics/plugin-sdk/actor*`. The published SDK package and the plugin-host materialized config keep the legacy aliases only as a compatibility surface for existing plugins. The [storage pool](../../deno/maieutics-plugin-host/storage_pool.ts) retains its own routing because each plugin needs a stable SQLite owner. Receipt acknowledgements distinguish requests the router can fail on a worker crash from requests already owned by the worker.

## 3. Unify the VS Code Extension Host ↔ Webview Bridge on `actor-runtime`

The VS Code Extension Host ↔ Webview boundary now runs over one trusted `postMessage` `createActorConnection` (`messageTransport` with in-band `__mux` multiplexing):
- Strongly typed Extension Host actors (`session`, `management`, `rendering`, `forms`) and typed Webview callbacks (`frames`, `drafts`, `live state`) replaced the hand-rolled `ViewRequests` / `ViewEvent` protocol, manual correlation tables, and the `OutputRenderingBridge` transport layer. Session results travel as explicit envelopes so frontend error codes and statuses survive the Actor boundary.
- Each `ActorConnection` lifetime (`AbortSignal`) is bound to the active view/session generation, starts its handshake when the Webview loads, cancels in-flight calls on disposal or session switch, and releases per-call cancellation exports upon settlement.
- Form lifecycle calls (`mount`, `unmount`, `event`) travel over the `postMessage` Actor connection into `UiBridgeViews`; `FormActorHost`, `FormActorClient`, `FormActorProtocol`, `actorForms.ts`, and the `/actor/<id>` WebSocket upgrade path are removed, and `binary_graph.ts` no longer reaches browser or Webview bundles.
- Attachment bytes stream through `AttachmentUploadGateway` (dedicated one-use loopback HTTP gateway with bounds and revocation, keeping binary bytes off Base64-in-JSON `postMessage`).

Live state (`profile`, `context`, `usage`, `plan`, `draft`) currently uses typed view callbacks; replacing those callbacks with `ReactiveRef<T>` streams remains an optional future refinement over the same connection.

## 4. Consolidate Duplicate SDK & IPC Primitives

1. **SDK entry point and reference calls**
   - [mod.ts](../../deno/maieutics-plugin-sdk/mod.ts) exposes the public SDK. Extension definitions live in `extension_points.ts`, kernel calls in `capabilities.ts`, lazy dependencies in `dependency_stubs.ts`, worker setup and teardown in `worker_init.ts`, and service definitions in `service_proxies.ts`.
   - [actor_ref.ts](../../deno/maieutics-plugin-sdk/actor_ref.ts) adapts the reference channel's `call`, `result`, and `released` frames to the Actor runtime's `createRpcProxy`. Service and dependency references share correlation, payload codecs and failure handling. Concurrent first calls to a dependency surface share one acquisition. A cancelled acquisition releases a port that arrives late.
2. **Shared synchronous mailboxes**
   - The internal [SyncMailbox](../../deno/maieutics-plugin-sdk/sync_mailbox.ts) module owns the 12-byte header, bounded UTF-8 payload, synchronous wait and reply notification. It stays inside the SDK so the package can be published independently.
   - Admission and REPL input use a fresh buffer per request and may truncate text at a UTF-8 character boundary. Storage requires complete JSON messages and reuses a buffer only after a reply. A timeout retires the storage mailbox because a late reply could overwrite a subsequent request.

## 5. Plugin host ownership

[PluginHostManager](../../Maieutics/Plugins/PluginHostManager.cs) owns discovery, process supervision and the active host generation. It composes the following components.

- [PluginHostConnection](../../Maieutics/Plugins/PluginHostConnection.cs) owns control-bus framing, the bounded single-writer queue, pending extension calls and REPL derivations. Replies and cancellations belong to the socket captured for the original call. A generation releases its connection after the writer and REPL registrations have been cleaned up.
- [PluginWatcherReloadCoordinator](../../Maieutics/Plugins/PluginWatcherReloadCoordinator.cs) debounces plugin and approval edits independently. It groups changed paths by their most specific plugin root, coalesces restarts and rechecks membership after the successor starts. External shutdown prevents a new generation from starting.
- [PluginCapabilityDispatcher](../../Maieutics/Plugins/PluginCapabilityDispatcher.cs) verifies each request against the kernel catalog and the active plugin's grants. It uses the authenticated plugin identity for scoped operations, bounds execution and sends responses through the requesting socket.
- [PluginApprovalCoordinator](../../Maieutics/Plugins/PluginApprovalCoordinator.cs) owns declaration fingerprints, persisted approvals and dependency blocking. Explicit decisions and external edits share the reconciliation semaphore. The manager applies the resulting transitions to workers, views and contributions.
- [ContributionCoordinator](../../Maieutics/Plugins/Contributions/ContributionCoordinator.cs) combines [manifest declarations and worker registrations](../../Maieutics/Plugins/Contributions/ContributionCoordinator.Registry.cs) for the kinds in `ContributionKindCatalog`. Registry-wide deliveries receive complete snapshots. Per-plugin deliveries reconcile export changes, reload epochs and retries. [Invocation checks](../../Maieutics/Plugins/Contributions/ContributionCoordinator.Invocations.cs) discard stale results when a declaration or worker export loses its owner. Kind-specific adapters retain payload validation, budgets and fallback behavior.
