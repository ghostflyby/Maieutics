# Actor Runtime & Host Refactoring

This document defines the refactoring plan for the Actor runtime, plugin SDK, VS Code Webview bridge, and C# plugin host so trusted JS runtimes share one strongly typed bidirectional Actor architecture while keeping the vendored `actor-runtime` clean for future extraction.

## 1. Strategic Boundary: Bidirectional Actors Across Trusted JS Runtimes

- **Trusted JS-to-JS boundaries use `actor-runtime`**:
  - **Deno server-side runtimes**: `PluginHost` ↔ Plugin Workers ↔ `DenoRepl` ↔ `ReplManager` continue using `actor-runtime` (`spawn`/`serveWorker`, `spawnProcess`/`serveProcess`, `link`).
  - **VS Code Extension Host ↔ Webview**: Both sides are trusted Maieutics JS/TS runtimes; consolidating their `postMessage` IPC onto a single `createActorConnection` eliminates hand-rolled untyped request tables, duplicated correlation layers, and the loopback form WebSocket hop.
- **Boundaries outside this phase**:
  - **C# Kestrel ↔ JS frontends** stay on HTTP/SSE/WebSocket without introducing a C# Actor runtime.
  - **Untrusted or relayed JS boundaries** (Protected Component Worker, sandboxed plugin page `iframe`, and Kestrel-relayed Plugin Worker ↔ Frontend channels) stay unchanged for now and are tracked in [Future JS Actor Boundaries](future-js-actor-boundaries.md).
- **No Base64 for binary byte streams**: Binary payloads and byte streams must never be Base64-encoded inside JSON or text Actor RPC messages. Use native binary channels instead (structured-clone `Uint8Array`/`ArrayBuffer` or `Transferable` streams over `postMessage`/`MessagePort`, binary WebSocket frames, or dedicated binary HTTP streaming endpoints).

## 2. Preserving `actor-runtime` as an Extractable Package

`deno/maieutics-plugin-sdk/actor-runtime/` is vendored from an upstream worker-actor library and may be extracted back into a standalone package in the future. Therefore:
- **Retain `reactive_ref` and `pool`**: Keep `actor-runtime/pool.ts` and `reactive_ref.ts` (along with their test suites) intact for cross-worker pooled execution and strongly typed reactive state synchronization across both Deno workers and trusted frontend Actor connections.
- **Keep browser entry lean**: `actor-runtime/browser.ts` (`createActorConnection`, `messageTransport`, `fromMessagePort`, and core codecs) stays tree-shakeable and never imports Deno process-spawn APIs. The native binary graph codec lives on a dedicated `@maieutics/plugin-sdk/actor/binary-graph` entry (`actor-runtime/binary_graph.ts`) so JSON-only Webview callers do not pull it in.
- **Avoid product-specific coupling inside `actor-runtime/`**: Keep `actor-runtime/` free of Maieutics domain logic so extraction remains mechanical.
- **`spawnProcess` carries `env` and `pid`**: `actor-runtime/spawn_process.ts` accepts a complete child `env` and exposes the spawned child `pid` on the actor handle. `deno/maieutics-plugin-host/repl_manager.ts` builds each child environment per spawn and reports the spawn pid, so the legacy `worker-actor 0.4.0` workaround is gone (no global `Deno.env` mutation and no double PID handshake in `process_rpc.ts`).
- **Clean up legacy aliases**: The workspace import map (`deno/deno.json`) no longer defines `@ghostflyby/worker-actor*`; internal code imports `@maieutics/plugin-sdk/actor*`. The published SDK package and the plugin-host materialized config keep the legacy aliases only as a compatibility surface for existing plugins. Consider adopting `actor-runtime/pool.ts` inside `deno/maieutics-plugin-host/storage_pool.ts` to remove duplicate worker-pool plumbing.

## 3. Unify the VS Code Extension Host ↔ Webview Bridge on `actor-runtime`

Currently, three separate protocols cross the same Extension Host ↔ Webview boundary:
- `ViewRequests` / `ViewEvent` (`deno/maieutics-vscode/conversationProtocol.ts` + `webview/requests.ts`): hand-rolled `postMessage` RPC with 30 weakly typed (`Record<string, unknown>` / `unknown`) methods, manual `abort` frames, custom timeout/pending tracking, manual `ViewAddress` generation checks, and 9 push event types.
- `OutputRenderingBridge` (`deno/maieutics-output-client/bridge.ts`): a second hand-rolled request/response/cancel correlation layer multiplexed onto the same `postMessage` channel.
- The 7-hop form pipeline (`FormActorClient` → `maieutics-binary-graph/1` → `FormActorGateway` loopback WS → `FormActorHost` → `UiBridgeViews` → `UiBridge` → `ReplCommCodec` → Kestrel `/v1/.../comms`), whereas `maieutics-web` talks directly to `/v1/.../comms` via `UiBridge`.

**Refactoring steps**:
1. Establish a single bidirectional `createActorConnection` over `messageTransport` wrapping VS Code `webview.postMessage`. Because `createActorConnection` multiplexes channels in-band (`__mux`) over structured-clone / JSON messages, it works natively over VS Code `postMessage` without requiring `MessagePort` transfer or a loopback WebSocket.
2. Expose strongly typed Extension Host actors (`session`, `management`, `rendering`, `forms`) and Webview callbacks / `AsyncIterable` streams / `ReactiveRef<T>` state (`profile`, `context`, `usage`, `plan`, `draft`), replacing the untyped `ViewRequests` / `ViewEvent` protocol and the `OutputRenderingBridge` correlation layer.
3. Bind each `ActorConnection` lifetime (`AbortSignal`) to the active view/session generation so disposal and session switches automatically cancel in-flight calls and drop stale traffic instead of relying on manual `ViewAddress` checks.
4. Route form lifecycle calls (`mount`, `unmount`, `event`) directly over the unified `postMessage` Actor connection into `UiBridgeViews`; delete `FormActorHost`, `FormActorClient`, `FormActorProtocol`, `actorForms.ts`, and the WebSocket `/actor/<id>` upgrade path in `FormActorGateway`, and remove `binary_graph.ts` from browser/Webview bundles.
5. Narrow `FormActorGateway` into a tiny dedicated loopback binary streaming upload gateway (`AttachmentUploadGateway`) — or replace it entirely with Kestrel-proxied scoped binary uploads once plugin/upload proxy routes are unified — so attachment bytes always stay on a native binary streaming channel rather than being Base64-encoded over `postMessage`.

## 4. Consolidate Duplicate SDK & IPC Primitives

1. **Split `deno/maieutics-plugin-sdk/mod.ts` (1,888 LOC)**:
   - Separate into cohesive modules: `extension_points.ts`, `capabilities.ts`, `dependency_stubs.ts`, `worker_init.ts`, and `service_proxies.ts`.
   - Replace the bespoke `createRefProxyForStub` (`mod.ts:1578-1651`) with `actor-runtime/core/rpc.ts`'s `createRpcProxy`, removing duplicated RPC proxy logic across `mod.ts`, `actor_ref.ts`, and `core/rpc.ts`.
2. **Unify the three `SharedArrayBuffer` mailboxes**:
   - `deno/maieutics-plugin-sdk/admission.ts` (218 LOC), `deno/maieutics-runtime/storage_channel.ts` (406 LOC), and `deno/maieutics-deno-repl/input_mailbox.ts` (187 LOC) each re-implement an `Int32Array` + `Atomics.wait`/`Atomics.notify` + UTF-8 length-prefixed payload state machine.
   - Extract one shared, tested `SyncMailbox` primitive under `deno/shared/` and rebase all three callers onto it.

## 5. Decompose `PluginHostManager.cs` (4,270 LOC)

`Maieutics/Plugins/PluginHostManager.cs` currently aggregates process supervision, discovery, approval, file watching, WebSocket bus I/O, extension invocation, capability dispatch, REPL delegation, HTTP gateway snapshots, and dynamic MCP orchestration in one monolithic class.

**Target decomposition**:
- `PluginHostConnection` — control-bus WebSocket framing, outbound queue, invoke correlation, and cancellation.
- `PluginWatcherReloadCoordinator` — file-system watching, debouncing, and safe generation swap.
- `PluginCapabilityDispatcher` — kernel-side capability execution (`tools.invoke`, `ui.models`, `skills.publish`, `ide.query`, and future capabilities) with authoritative `pluginId` enforcement.
- `PluginApprovalCoordinator` — declaration fingerprinting, approval store synchronization, and pending-approval state transitions.
- **Unified `ContributionCoordinator`** — bring `SystemPrompt`, `Tool`, `Ui`, `Skills`, `McpDiscover`, and upcoming contributions (`Command`, `ContextProvider`, `ResourceProvider`, `ModelProvider`) under one consistent coordinator lifecycle.
