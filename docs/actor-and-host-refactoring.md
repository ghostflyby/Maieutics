# Actor Runtime & Host Refactoring

This document defines the refactoring plan for the Actor runtime, plugin SDK, VS Code form bridge, and C# plugin host so the architecture stays lean while keeping the vendored `actor-runtime` clean for future extraction.

## 1. Strategic Boundary: Actors Stay Server-Side

- **Server-side only**: The Actor runtime (`deno/maieutics-plugin-sdk/actor-runtime/`) powers Deno-side process/worker communication (`PluginHost` ↔ Plugin Workers ↔ `DenoRepl` ↔ `ReplManager`).
- **No frontend Actor bridges**: Frontends (`maieutics-web` and `maieutics-vscode`) communicate over HTTP/WS and standard `postMessage` request correlation. Removing actors from browser/Webview bundles eliminates unnecessary wire codecs and keeps frontend bundles smaller and simpler to debug.

## 2. Preserving `actor-runtime` as an Extractable Package

`deno/maieutics-plugin-sdk/actor-runtime/` is vendored from an upstream worker-actor library and may be extracted back into a standalone package in the future. Therefore:
- **Retain `reactive_ref` and `pool`**: Keep `actor-runtime/pool.ts` and `reactive_ref.ts` (along with their test suites) intact for future cross-worker pooled execution and reactive state synchronization.
- **Avoid product-specific coupling inside `actor-runtime/`**: Keep `actor-runtime/` free of Maieutics domain logic so extraction remains mechanical.
- **Upgrade `spawnProcess` cleanly**: Add first-class `env` option and exposed child `pid` to `actor-runtime/spawn_process.ts`. This removes the legacy `worker-actor 0.4.0` workaround in `deno/maieutics-plugin-host/repl_manager.ts` (serialized global `Deno.env` mutation lock + double PID handshake in `process_rpc.ts`).
- **Clean up legacy aliases**: Remove deprecated `@ghostflyby/worker-actor*` aliases from `deno/deno.json` once internal imports reference `@maieutics/plugin-sdk/actor*` consistently (and consider adopting `actor-runtime/pool.ts` inside `deno/maieutics-plugin-host/storage_pool.ts` to remove duplicate worker-pool plumbing).

## 3. Retire the VS Code 7-Hop Form Actor Pipeline

Currently, a form submission in VS Code traverses 7–8 hops and 4 codecs (`FormActorClient` → `maieutics-binary-graph/1` → `FormActorGateway` WS → `FormActorHost` → `UiBridgeViews` → `UiBridge` → `ReplCommCodec` → Kestrel `/v1/.../comms` → REPL/PluginHost), whereas `maieutics-web` talks directly to `/v1/.../comms` via `UiBridge`.

**Refactoring steps**:
1. Route VS Code form actions (`mount`, `unmount`, `submit`, `cancel`) and form state updates over the existing typed `ViewRequests` / `ViewEvent` `postMessage` bridge (`deno/maieutics-vscode/conversationProtocol.ts` + `webview/requests.ts`) directly into `UiBridgeViews`.
2. Delete `FormActorHost`, `FormActorClient`, `FormActorProtocol`, `actorForms.ts`, and the WebSocket `/actor/<id>` upgrade path in `FormActorGateway`.
3. Narrow `FormActorGateway` into a tiny dedicated loopback streaming upload gateway (`AttachmentUploadGateway`) — or replace it entirely with Kestrel-proxied scoped uploads once plugin/upload proxy routes are unified.
4. Remove `@maieutics/plugin-sdk/actor/browser` and `binary_graph.ts` from `maieutics-output-client` and `maieutics-vscode` browser bundles.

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
