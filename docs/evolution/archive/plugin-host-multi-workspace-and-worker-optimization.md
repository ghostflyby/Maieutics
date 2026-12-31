# Plugin Host, Multi-Workspace Execution, and Worker Runtime Optimization

> **Archived status**: Completed on `perf/plugin-workers` (with `capability_overloaded` synced into [plugin-api.md](../../guides/plugin-api.md)). Implemented `BoundedChannelFullMode.Wait` + typed `capability_overloaded` error replies on capability queue saturation, `#reverseWaves` cascade ordering fix, `WeakMap<Worker, WorkerHandle>` worker lookup (registered before listener attachment), deferred static built-in worker boot, lazy `HttpGateway.ensureRouter`, slim `actor-runtime/worker.ts` entrypoint (keeping `actor-runtime/` extractable), lazy 1 MiB storage `SharedArrayBuffer`, cross-plugin parallel `SystemPrompt` RPCs, single-pass `PluginEnvelope<T>` control-bus JSON, sliced `ActorWireProtocol.TryDecodeView` relay frames, and lifecycle-bounded `_presenterDiagnosticsWarned`. Follow-ups intentionally deferred: eliminating BuiltIn/User duplication inside workspace overlays, bounded LRU/idle retirement for `_overlayHosts`, pre-parsing all 7 contribution kinds into typed descriptor records, lazy dynamic imports for optional SDK codecs and restricted browser `actor-runtime` entrypoints, and decomposing `PluginHostManager` into separate coordinator classes.

## Context and Scope

Maieutics runs out-of-process Deno plugin hosts (`deno/maieutics-plugin-host/`), the plugin authoring SDK and vendored Actor runtime (`deno/maieutics-plugin-sdk/`), shared worker runtime primitives (`deno/maieutics-runtime/`), built-in showcase plugins (`deno/maieutics-builtin-plugins/`), and the C# host supervisor (`Maieutics/Plugins/`).

**Design constraints explicitly preserved**:
- Built-in Deno plugins (`output-target`, `agents-md`, `session-title`) **remain Deno plugin workers** as live end-to-end showcases of the plugin SDK and extension points.
- `deno/maieutics-plugin-sdk/actor-runtime/` **remains extractable as a standalone package** (keeping `pool.ts`, `reactive_ref.ts`, `spawnNode`/`serveNode`, `transport_v8.ts`, their tests, and published legacy compatibility aliases intact per [Actor Runtime & Host Refactoring](archive/actor-and-host-refactoring.md)).
- Global plugin workers operate in a **monolithic multi-service** model: one worker serves multiple workspaces by receiving `workspaceRoot` / `sessionId` in invocation context and passing them to scoped capabilities.

Audit of this boundary revealed major process proliferation, worker startup/RSS waste, lock contention, per-turn re-parsing, and two concrete correctness defects:

- **Unbounded per-workspace Deno overlay processes**: Whenever any workspace contains a plugins directory, `PluginHostManager.Overlays.cs` spawns a dedicated child `PluginHostManager` and a full `deno run` OS process running `Overlay(BuiltIn, User, Workspace)`—duplicating every BuiltIn and User worker, a loopback `Deno.serve` HTTP gateway, and a 4-worker storage pool per workspace, with no cap or idle eviction, and spawning the Deno process *before* checking whether any workspace plugin is enabled.
- **Eager startup + 30 s idle-reclaim thrashing**: `host.ts` `startAll()` boots every plugin worker on startup (even when `maieutics.json` statically declares its extensions), only for `#startIdleMonitor` to stop them 30 seconds later (`DEFAULT_IDLE_GRACE_MS = 30_000`), forcing a full cold start on the next turn. Meanwhile `mod.ts` unconditionally binds a loopback `Deno.serve()` HTTP gateway on every plugin host boot even when zero plugins declare HTTP routes.
- **Heavy per-worker V8 module graph and eager 1 MiB SAB**: Every plugin worker imports `actor-runtime/mod.ts` (dragging in `pool.ts`, `spawn_process.ts`, `transport_v8.ts`, and `node:v8`), `reactive.ts` (`@vue/reactivity`), `binary_graph.ts`, `http_codec.ts`, and `ref_protocol.ts` into its own isolated V8 heap, and `storage_channel.ts` eagerly allocates a **1 MiB `SharedArrayBuffer`** per worker even if the plugin never accesses `localStorage`.
- **Per-turn JSON re-parsing, lock-held FS scans, and sequential prompt RPCs**: `PluginHostManager` (8,057 lines across 13 partial files) re-parses raw `PluginExtensionEntry.Data` `JsonElement`s across 7 contribution kinds on every turn/query, calls `WorkspaceCompatibilityAssets.Load` 5+ times in a loop while holding `lock (_gate)`, invokes dynamic `SystemPrompt` providers sequentially, and double-serializes control-bus JSON in `PluginHostConnection`.
- **Correctness defects**:
  - `_capabilityQueue` (capacity 256, shared across global and all overlay hosts) uses `BoundedChannelFullMode.DropWrite` and `DispatchHostMessage` ignores `TryWrite` failures without replying `capability.error`, causing silent hangs up to the 30–35 s `capability_timeout`.
  - `host.ts` `#reverseWaves` has the exact same body as `#computeStartWaves` without reversing the waves, stopping dependencies *before* dependents during `#cascade`.
  - `host.ts` allocates `[...this.#workers.values()].find(...)` on every worker capability/storage/admit/acquire frame instead of `WeakMap<Worker, WorkerHandle>`.

### Exclusive Ownership Domain

- `Maieutics/Plugins/`
- `deno/maieutics-plugin-host/`
- `deno/maieutics-plugin-sdk/`
- `deno/maieutics-runtime/`
- `deno/maieutics-builtin-plugins/` (kept as showcase Deno plugins; no functional removal)

### Soft Dependencies

- Consumes watcher-backed `WorkspaceCompatibilityAssets` from [Workspace Execution, Checkpoints, Permissions, and Compatibility Optimization](workspace-execution-permissions-and-compatibility-optimization.md).

---

## Design and Implementation Specifications

### 1. Fix `_capabilityQueue` Silent Drops, `#reverseWaves` Cascade Ordering, and `WeakMap` Lookup

- **Targets**:
  - `Maieutics/Plugins/PluginHostManager.cs` (`_capabilityQueue`, `DispatchHostMessage`)
  - `deno/maieutics-plugin-host/host.ts` (`#reverseWaves`, worker requester lookups)
- **Target design**:
  - Change `_capabilityQueue` from `BoundedChannelFullMode.DropWrite` to `BoundedChannelFullMode.Wait` (or keep non-blocking `TryWrite` on the socket reader loop and, whenever `TryWrite` returns `false`, immediately send a typed `capability.error` frame with code `capability_overloaded` back over the requesting socket instead of silently dropping the request).
  - Fix `#reverseWaves` in `deno/maieutics-plugin-host/host.ts` to actually reverse wave order (`waves.reverse()`), stopping dependents before their dependencies as documented.
  - Maintain a `WeakMap<Worker, WorkerHandle>` in `host.ts` to replace all 5 `[...this.#workers.values()].find((handle) => handle.worker === requester)` allocations on the hot worker message path.

### 2. Align Multi-Workspace Execution with the Monolithic Multi-Service Model

- **Targets**:
  - `Maieutics/Plugins/PluginHostManager.Overlays.cs` (`EnsureWorkspaceHostReadyAsync`, `ResolveOrMaterializeHost`, `GetOrCreateOverlayHost`, `_overlayHosts`)
  - `Maieutics/Plugins/PluginHostManager.cs` (`BuildConfig`, `ForWorkspace`)
  - `deno/maieutics-plugin-host/host.ts`, `storage_pool.ts`
- **Target design**:
  - **C#-side pre-check before spawning any overlay**:
    - Before calling `GetOrCreateOverlayHost`, run `PluginDiscovery` + `_approvals` enablement check on `workspacePluginsRoot` in C#. If zero workspace plugins are approved/enabled with a worker entrypoint (or only pure declarative workspace manifests exist), handle declarative contributions in C# and **do not spawn a workspace overlay Deno process** (caching the negative probe by `(currentGlobalGen, stamp, approvalsGeneration)`).
  - **Eliminate BuiltIn/User duplication inside workspace overlays**:
    - Global BuiltIn and User plugins already run in the shared global host and receive `workspaceRoot` / `sessionId` per invocation.
    - When a workspace enables workspace-local worker plugins, do not duplicate non-overridden BuiltIn/User workers inside the workspace overlay process: route non-overridden BuiltIn/User contributions to the shared global host (passing the workspace context), and run only the workspace's own enabled plugins (plus any explicit dependency closure or workspace-scoped override) inside the workspace overlay host.
    - Ensure workspace-scoped plugin storage keys partition cleanly by workspace identity when invoked on global workers that opt into workspace-scoped storage, while keeping workspace-local plugins confined to `WorkspacePluginDataRoot`.
  - **Bounded LRU and idle retirement for `_overlayHosts`**:
    - Add a bounded overlay capacity (e.g., `MaxActiveOverlayHosts = 8`) and idle retirement timer on `_overlayHosts`.
    - Track active leases per overlay (in-flight extension calls, active `PluginPageLease`s, active `FrontendActorRelayRegistration`s, active MCP leases) and never evict an overlay with non-zero active leases. Idle overlays transparently re-materialize on next `EnsureWorkspaceHostReadyAsync`.

### 3. Lazy Worker Boot, Lazy `HttpGateway`, Slim Worker/Browser SDK Entrypoints, and Lazy SAB

- **Targets**:
  - `deno/maieutics-plugin-host/host.ts` (`startAll`, `#ensureStarted`, `#startIdleMonitor`)
  - `deno/maieutics-plugin-host/mod.ts` (`gateway.startRouter`)
  - `deno/maieutics-plugin-sdk/worker_init.ts`, `deno/maieutics-plugin-sdk/actor-runtime/` (new `worker.ts` entrypoint + `browser.ts` / `core/connection.ts`)
  - `deno/maieutics-runtime/storage_channel.ts` (`installPluginStorage`)
  - `Maieutics/Plugins/PluginHostModule.cs` & `deno/deno.json` & `deno/maieutics-plugin-sdk/deno.json` (import maps for new worker subpath if added)
- **Target design**:
  - **Trust static manifest `extensions` for lazy worker boot**:
    - In `host.ts`, register statically declared `extensions` from `maieutics.json` immediately into the initial `extension.registry` without spawning every plugin's V8 Worker during `startAll()`.
    - Boot a worker eagerly on startup only when the plugin declares triggers, HTTP roots, dynamic runtime contracts, or explicit eager startup; boot on-demand extension workers lazily on first invocation via `#ensureStarted` (which already computes topological `#requirementsClosure(key)`).
    - Tune or suppress unnecessary idle-reclaim thrashing for frequently called built-in showcase workers (or keep them warm while sessions are active and reclaim only after genuine host idleness).
  - **Lazy `HttpGateway.startRouter`**:
    - Start the loopback `Deno.serve()` HTTP router inside `HttpGateway` lazily on the first `admit()` / `serveCollection()` for `HTTP_AGGREGATOR_SPECIFIER` instead of binding a TCP port on every host startup when no HTTP plugin exists.
  - **Slim `actor-runtime` worker and browser entrypoints (keeping `actor-runtime/` extractable)**:
    - Keep `pool.ts`, `reactive_ref.ts`, `spawnNode`/`serveNode`, `transport_v8.ts`, and `actor-runtime/mod.ts` intact for extractability.
    - Add a dedicated lean `deno/maieutics-plugin-sdk/actor-runtime/worker.ts` exporting only what plugin workers actually need (`serveWorker`, `createRpcProxy`, `messageTransport`, `fromMessagePort`, core codecs—**no** `pool.ts`, `spawn_process.ts`, `transport_v8.ts`, `node:v8`, or `websocket.ts`).
    - Update `deno/maieutics-plugin-sdk/worker_init.ts` to import from `./actor-runtime/worker.ts` and dynamically `import(...)` optional heavy helpers (`openFrontendActorRelay` / `binary_graph.ts`, `http_codec.ts`, `reactive.ts` / `@vue/reactivity`) only when a worker uses frontend relays, HTTP handlers, or reactive references.
    - Refactor `actor-runtime/core/connection.ts` and `actor-runtime/browser.ts` so restricted browser connections do not statically import `callbackCodec` (292 lines) or `connectActor` (104 lines), restoring Vite tree-shaking across Web, VS Code, and output-client bundles.
  - **Lazy 1 MiB `SharedArrayBuffer` in `storage_channel.ts`**:
    - Defer allocating `new SharedArrayBuffer(STORAGE_HEADER_BYTES + STORAGE_PAYLOAD_BYTES)` (1 MiB) in `installPluginStorage()` until the plugin first accesses a `localStorage` method/property, saving 1 MiB of committed memory per worker that never uses Web Storage.

### 4. Pre-Parsed Contribution Declarations, Parallel Prompt RPCs, and Single-Pass Control-Bus JSON

- **Targets**:
  - `Maieutics/Plugins/PluginManifest.cs`, `Maieutics/Plugins/Contributions/ContributionCoordinator.cs`
  - `Maieutics/Plugins/PluginHostManager.{SystemPrompts,PromptTemplates,SubagentProfiles,Compatibility,SessionTitles,CompactionPrompts,Providers,AgentHooks,UserPromptSubmit,WorkspaceView,Presentation}.cs`
  - `Maieutics/Plugins/PluginHostConnection.cs` (`InvokeExtensionPointAsync`, `AttachAsync`, `HandleMessage`, `ParsePayload`, `PushAsync`)
  - `Maieutics/Plugins/ActorWireProtocol.cs`
- **Target design**:
  - **Pre-parse contributions at descriptor/publish time**:
    - Parse and validate each `PluginExtensionEntry` into typed immutable contribution records once when building `PluginDescriptor` or publishing exports in `ContributionCoordinator` (including compiling external hook matcher regexes once via `ToolAliasCatalog.TryCompileMatcher`).
    - Retain raw canonical JSON solely for `PluginDeclarationFingerprint.Compute` so v2 approval fingerprints stay byte-for-byte identical.
  - **Remove lock-held `WorkspaceCompatibilityAssets.Load` calls & parallelize `SystemPrompt` RPCs**:
    - Capture the watcher-backed `WorkspaceCompatibilityAssets.Load` snapshot once per run/turn **outside** `PluginHostManager._gate` and pass it into hook/prompt/subagent collectors; deduplicate repeated `IsExternalHookCurrent` fingerprint recomputation by comparing cached asset stamp/version.
    - Run independent dynamic `SystemPrompt` plugin provider RPCs concurrently via `Task.WhenAll` (bounded by the shared `budget.Token`), then apply results in deterministic plugin/export order after verifying `_invocations.IsCurrent(source.Descriptor)`.
  - **Single-pass control-bus JSON and pooled relay framing**:
    - In `PluginHostConnection.PushAsync`, serialize `ReplEnvelope` directly via `JsonSerializer.SerializeToUtf8Bytes` without an intermediate `JsonElement` DOM + UTF-16 string.
    - In `AttachAsync`/`HandleMessage`/`ParsePayload<T>`, deserialize `ReplEnvelope` directly from `ReadOnlySpan<byte>` (avoiding `Encoding.UTF8.GetString`) and deserialize `payload` directly via `payload.Deserialize(JsonTypeInfo)` without `payload.GetRawText()`.
    - In `ActorWireProtocol.TryDecode`, slice `ReadOnlyMemory<byte>` over the received buffer where ownership allows instead of allocating an extra copy when relaying to Kestrel WebSockets.
  - **Bound `_presenterDiagnosticsWarned`**: Clear or evict entries in `PluginHostManager.Presentation.cs` on plugin reload/removal.

### 5. Decompose `PluginHostManager` (8,057 Lines Across 13 Partial Files)

- **Targets**: `Maieutics/Plugins/PluginHostManager.cs` and its 12 partial files.
- **Target design**:
  - Complete the decomposition started in [Actor Runtime & Host Refactoring](archive/actor-and-host-refactoring.md) by extracting remaining domain logic from partial files into focused internal collaborators with narrow constructor dependencies:
    - `PluginOverlayRegistry` (owning `_overlayHosts`, `_workspaceProbeCache`, C# pre-check, bounded LRU, active-lease tracking, and idle retirement),
    - `PluginPromptCoordinator` (`SystemPrompts`, `PromptTemplates`, `CompactionPrompts`, `SessionTitles`, `SubagentProfiles`),
    - `PluginAgentHookCoordinator` (`AgentHooks`, `UserPromptSubmit`, compatibility external hook execution),
    - `PluginFrontendRelayCoordinator` (`FrontendActors`, `Presentation`, page leases, SSR fragment grants),
    - `PluginProviderRegistry` (`Providers`).
  - Keep `PluginHostManager` as a slim facade coordinating host lifecycle, generation transitions, and `ForWorkspace` routing, eliminating the 30+ parameter constructor and 421-line `WorkspaceView` forwarding boilerplate.

---

## Invariants and Guardrails

- **Built-in showcase plugins**: `builtin:agents-md`, `builtin:output-target`, and `builtin:session-title` remain functional Deno plugins executed through the plugin host; all existing end-to-end tests for built-in plugins must continue to pass.
- **Approval fingerprint byte stability**: `PluginDeclarationFingerprint.Compute` output must remain **byte-for-byte identical** so existing persisted v2 approval files are never silently invalidated.
- **No silent drops on control/actor channels**: Never use `BoundedChannelFullMode.DropWrite` on capability or actor channels (`maieutics-plugins-and-actors`).
- **Actor runtime extractability & transfer safety**: Keep `deno/maieutics-plugin-sdk/actor-runtime/` free of Maieutics domain logic; never transfer `subarray()` views sharing a larger backing `ArrayBuffer` across `MessagePort` (`maieutics-plugins-and-actors`).
- **Offline packaging alignment**: Any new file under `deno/maieutics-plugin-sdk/` (e.g., `actor-runtime/worker.ts`) is automatically picked up by `Maieutics.csproj` glob `..\deno\maieutics-plugin-sdk\**\*.ts`, and its subpath export must be added to `deno/deno.json`, `deno/maieutics-plugin-sdk/deno.json`, and `Maieutics/Plugins/PluginHostModule.cs` in lockstep.
- **Lock discipline**: Never hold `PluginHostManager._gate` or `_overlayGate` across filesystem scans, `await`, or Deno IPC.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`Maieutics.Product.Tests`**:
   - Multi-workspace plugin test: workspace with an empty or unapproved plugins directory spawns **zero** overlay Deno processes (`ActiveOverlayHostCount == 0`); workspace with an enabled workspace plugin serves BuiltIn/User plugins from the global host with correct `workspaceRoot` without duplicating BuiltIn/User workers.
   - Overlay LRU eviction test: exceeding `MaxActiveOverlayHosts` retires the least-recently-used idle overlay while refusing to evict an overlay with an active call/page lease/actor relay.
   - `_capabilityQueue` saturation test verifying immediate `capability_overloaded` error reply instead of 30 s timeout.
   - Parallel `SystemPrompt` collection test verifying deterministic ordering and concurrent latency.
   - `PluginDeclarationFingerprint` golden test asserting unchanged v2 fingerprints after pre-parsing contributions.
2. **Deno tests (`deno/maieutics-plugin-host`, `deno/maieutics-plugin-sdk`, `deno/maieutics-runtime`)**:
   - `#reverseWaves` cascade-stop test verifying dependent workers stop *before* their dependencies.
   - Lazy worker boot & lazy `HttpGateway` test verifying static extension points appear in initial registry without spawning workers or binding a TCP gateway port until invoked/admitted.
   - `worker_init.ts` module graph check verifying worker entrypoint does not import `node:v8`, `pool.ts`, or `spawn_process.ts`.
   - `storage_channel.ts` lazy SAB test verifying zero `SharedArrayBuffer` allocation until first `localStorage` access.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~Plugin|FullyQualifiedName~Actor|FullyQualifiedName~Overlay"
cd deno && deno task check && deno task fmt && deno task lint && deno test --frozen --allow-env --allow-read --allow-write --allow-net --allow-run --allow-import --unstable-worker-options maieutics-plugin-sdk/ maieutics-plugin-host/ maieutics-runtime/ maieutics-builtin-plugins/
```
