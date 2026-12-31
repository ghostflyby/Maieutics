# Deno REPL, Control Channel, and Permission Broker Optimization

> **Archived status**: Completed on `perf/repl-control` (with enduring configuration updates synced into [configuration.md](../../contracts/configuration.md)). Implemented globally unique internal REPL instance IDs with owner-session comm routing (`ReplControlHost.Comm.cs` / `ReplControlSessionRegistry`), type-4 `ExecutionEnd` output framing eliminating the 100 ms `OutputTailDrainWindow` while keeping cancellation and abnormal eval termination deterministic, side-effect-free `ReplCommConnections.Connection` startup and deterministic disposal, single-write pooled `DenoPermissionBroker` framing with `NetworkStream` disposal, direct `ReplCommCodec`/`ReplOutputProtocol` framing, `DenoReplRegistry` global cap (`MaxSessions`) and session-release cleanup, `EsbuildResolution` cross-workspace cache key and warmup wait, streaming `DenoModuleCache` verification, and Deno REPL/client/shared leak fixes (`#commClient`, `#mailboxPort`, `kernel32.close()`, `ide.ts` delegation, `comm.on`/`comm.off` parity, `shared/comm.ts` extraction, and shared `TextEncoder`/`TextDecoder`). Follow-ups intentionally deferred: merging `ReplEvalWebSocketHost`/`ReplOutputWebSocketHost` into `SessionWebSocketHost<T>`, extracting a shared `BoundedWebSocketWriter`, unifying `NativeTcpWebSocket`/`NativeUnixWebSocket`, LRU/idle eviction in `DenoReplRegistry`, and `.complete` stamp caching in `DenoModuleCache`.

## Context and Scope

Each live Deno REPL child currently opens four separate WebSockets to Kestrel (`/v1/repl/eval/ws`, `/v1/repl/output/ws`, `/ws`, `/comm`), plus a fifth socket to `DenoPermissionBroker` and up to three Unix-proxy `Deno.HttpClient` instances. Static audit of the C# and Deno REPL/control boundary uncovered a multi-session routing bug, a mandatory 100 ms per-execution latency floor, active resource leaks, and substantial transport duplication:

- **Multi-session `"default"` collision**: `DenoReplRegistry` scopes default REPLs per Agent session using logical `sessionId = "default"`, but `LocalDenoReplSessionFactory.StartAsync` registers that unqualified `"default"` string in host-global tables (`ReplEvalWebSocketHost._slots`, `ReplOutputWebSocketHost._slots`, `ReplControlHost._connections`, `ReplCommConnections._connections`, `ReplControlSessionRegistry`, `DenoReplPolicyCache`), causing concurrent Agent sessions to collide and overwrite each other.
- **100 ms wall-clock stall on every `deno_repl_exec`**: Splitting eval and output across two independent WebSockets forces `DenoReplExecutionCollector.ConsumeOutputAsync` to wait for `OutputTailDrainWindow = 100 ms` on every execution after the eval terminal arrives.
- **Duplicated WebSocket hosts and writer task leak**: `ReplEvalWebSocketHost` and `ReplOutputWebSocketHost` duplicate ~260 lines of slot/handshake plumbing with diverging auth checks; `ReplCommConnections.Connection` duplicates `SessionBusConnection`, starts its writer loop inside its constructor, and is never disposed on unregister/replace (leaking background tasks until host shutdown).
- **Unbounded REPL process retention**: `DenoReplRegistry` allows up to 4 Deno V8 processes per Agent session with no global cap, no idle timeout, and no cleanup on Agent session eviction or deletion; `ReplOutputWebSocketConnection._lastSequences` grows unboundedly per execution ID.
- **Hot-path IPC copies and startup churn**: `DenoPermissionBroker` performs 3 buffer copies + 2 write syscalls per permission check and leaks `NetworkStream`; `ReplCommCodec` leaks `JsonDocument` rentals; `EsbuildResolution` includes unused `workingDirectory` in a single-slot cache (thrashing `deno eval` across workspaces); `DenoModuleCache` reads all bundled assets into RAM and byte-compares every file on disk on every startup.
- **Deno-side leaks and bugs**: `repl_client.ts` does not close `#commClient` on shutdown; `repl_actor.ts` does not close `#mailboxPort`; `repl_worker.ts` `commHandlers` has no unsubscribe/cap; `maieutics-repl-client/mod.ts` and `shared/resource_bridge.ts` leak `Deno.HttpClient` on repeated `connect()`; `shared/windows_bootstrap.ts` leaks `kernel32.dlopen`; `maieutics-repl-client/ide.ts` module-level exports drift from `createIde()` on 1-based/0-based line/column shifting; `createComm.on()` silently overwrites previous listeners; `comm_codec.ts` and `ipc_websocket.ts` allocate redundant `TextEncoder`/`TextDecoder` instances per frame.

### Exclusive Ownership Domain

- `Maieutics/DenoRepl/`
- `Maieutics/DenoExecution/`
- `Maieutics/Control/`
- `deno/maieutics-deno-repl/`
- `deno/maieutics-repl-client/`
- `deno/shared/`

### Soft Dependencies

- Hooks `DenoReplRegistry` into the session eviction/deletion lifecycle notification introduced in [Agent Runtime, Persistence, and Session Lifecycle Optimization](agent-runtime-and-persistence-optimization.md).

---

## Design and Implementation Specifications

### 1. Globally Unique Internal REPL Instance IDs (Fix Multi-Session `"default"` Collision)

- **Targets**:
  - `Maieutics/DenoRepl/DenoReplRegistry.cs` (`DefaultSessionId`, `Reserve`, `GetOrReserveDefault`, `TryGetOwnerSessionId`)
  - `Maieutics/DenoRepl/DenoReplSession.cs` (`StartAsync`)
  - `Maieutics/DenoRepl/DenoReplSessionFactory.cs` (`StartAsync`)
  - `Maieutics/Control/ReplControlHost.cs`, `ReplControlSessionRegistry.cs`, `ReplCommConnections.cs`
- **Target design**:
  - Keep `LogicalSessionId` (`"default"` or explicit caller-chosen ID) strictly as the per-Agent-session lookup key inside `DenoReplRegistry._sessions[ownerSessionId]`.
  - Assign every `DenoReplSession` an immutable globally unique `InstanceId` (e.g., `Guid.NewGuid().ToString("N")`, or `{ownerSessionId:N}:{logicalId}` where validated safe, with `Guid("N")` preferred for opacity and zero delimiter ambiguity).
  - Pass `InstanceId` (never the unqualified `"default"` alias) as `MAIEUTICS_REPL_SESSION` and as the routing key into `ReplEvalWebSocketHost`, `ReplOutputWebSocketHost`, `ReplControlHost`, `ReplCommConnections`, `ReplControlSessionRegistry`, and `DenoReplPolicyCache`.
  - Index `DenoReplRegistry._ownerByInstanceId` (`Dictionary<string, AgentSessionId>`) so `TryGetOwnerSessionId(instanceId)` is `O(1)` and unambiguous across concurrent Agent sessions.
  - Keep tool schemas and external responses returning the session's logical `sessionId` (`"default"` or GUID) unchanged.

### 2. Eliminate the 100 ms `OutputTailDrainWindow` and Unify WebSocket Host/Writer Plumbing

- **Targets**:
  - `Maieutics/DenoRepl/DenoReplExecutionCollector.cs` (`OutputTailDrainWindow`, `ConsumeOutputAsync`)
  - `Maieutics/DenoRepl/ReplEvalWebSocketHost.cs`, `ReplOutputWebSocketHost.cs`, `ReplOutputProtocol.cs`, `ReplOutputWebSocketConnection.cs`
  - `Maieutics/Control/SessionBusConnection.cs`, `ReplCommConnections.cs`, `ReplControlHost.Comm.cs`, `ReplControlHost.cs`
  - `deno/maieutics-deno-repl/repl_client.ts`, `deno/shared/ipc_websocket.ts`, `deno/shared/protocol.ts`
- **Target design**:
  - **Deterministic end-of-execution ordering (remove 100 ms stall)**:
    - Either (preferred) emit an explicit binary `ExecutionEnd(executionId, finalOutputSequence)` sentinel frame on `/v1/repl/output/ws` immediately after the last output frame of an execution and before sending the eval terminal envelope (or multiplex binary output frames directly onto `/v1/repl/eval/ws` as WebSocket binary frames while keeping eval JSON as text frames).
    - Because WebSocket frames on a single TCP/Unix stream are strictly FIFO, `ConsumeOutputAsync` terminates deterministically upon receiving `ExecutionEnd(executionId)` (or the eval terminal on a unified socket) in < 1 ms instead of waiting 100 ms. Keep a safety cancellation link to `execution.Completion` only for abnormal socket disconnect/crash.
    - Clean up completed `executionId` entries from `ReplOutputWebSocketConnection._lastSequences` when `ExecutionEnd` is processed (bounding dictionary size to active executions).
  - **Unify C# WebSocket hosts and bounded writers**:
    - Extract a shared `SessionWebSocketHost<TConnection>` encapsulating `ConnectionSlot`, `WaitForConnectionAsync`, `HandleWebSocketAsync`, `ResolvePeerProcessId`, `CloseRejectedAsync`, `BeginShutdown`, and `DisposeAsync`, with explicit unified peer-PID (Unix) and bearer-credential (Windows) verification policy.
    - Extract a shared `BoundedWebSocketWriter` (side-effect-free constructor; explicit `Start()` method; bounded single-writer channel; deterministic `DisposeAsync()`). Use it in both `SessionBusConnection` and `ReplCommConnections.Connection`.
    - Ensure `ReplControlHost.Comm.cs` `finally` and `ReplCommConnections.RegisterAsync` replacement always `await connection.DisposeAsync()`, eliminating the leaked `_writer` task and CTS.
    - Remove the duplicated `if (_orchestration is not null)` route registration block in `ReplControlHost.cs`.
  - **Unify Deno WebSocket wrapper**:
    - Extract a shared base class in `deno/shared/ipc_websocket.ts` for `NativeTcpWebSocket` and `NativeUnixWebSocket` (eliminating ~110 duplicated lines; subclass only handles Unix `#http` teardown).

### 3. `DenoPermissionBroker`, `ReplCommCodec`, and `ReplOutputProtocol` Zero-Copy Framing

- **Targets**:
  - `Maieutics/DenoExecution/DenoPermissionBroker.cs` (`ServeSocketConnectionAsync`, `ServeConnectionAsync`, `HandleRequestAsync`)
  - `Maieutics/DenoRepl/ReplCommCodec.cs` (`Encode`, `Decode`)
  - `Maieutics/DenoRepl/ReplOutputProtocol.cs` (`ParseJson`)
  - `deno/shared/comm_codec.ts`, `deno/shared/ipc_websocket.ts`
- **Target design**:
  - **`DenoPermissionBroker`**:
    - Dispose `NetworkStream` in `ServeSocketConnectionAsync` (`await using`).
    - Replace `List<byte> pending` + `.ToArray()` + `.GetRange()` + `.RemoveRange()` with `System.IO.Pipelines.PipeReader` (scanning for `'\n'` on `ReadOnlySequence<byte>` within `MaximumRequestLineBytes = 16 KiB` with zero intermediate allocations).
    - Serialize the decision JSON + trailing `'\n'` into a single reusable `ArrayBufferWriter<byte>` per connection and send with a single `WriteAsync` call.
  - **`ReplCommCodec` & `ReplOutputProtocol`**:
    - Wrap all `JsonDocument.Parse` calls in `using` inside `ReplCommCodec.Decode` (eliminating `ArrayPool<byte>` rental leaks).
    - Compute exact encoded length or write directly into a single rented/pre-sized buffer in `ReplCommCodec.Encode` instead of allocating 4 intermediate `byte[]` arrays.
    - In `ReplOutputProtocol.ParseJson`, parse directly from `ReadOnlyMemory<byte>` without `bytes.ToArray()` and avoid double-cloning every `JsonElement`.
  - **Deno codec/validation**:
    - Hoist module-level `TextEncoder` and `TextDecoder` singletons in `deno/shared/comm_codec.ts` and `deno/shared/ipc_websocket.ts`.
    - Avoid redundant full-string `TextEncoder.encode(data).byteLength` validation in `ipc_websocket.ts` when `data.length * 3 <= limit` (fast-path UTF-16 upper bound check; only compute exact UTF-8 byte length when `data.length * 3 > limit`).

### 4. Bounded Lifecycle for `DenoReplRegistry`, `EsbuildResolution`, and `DenoModuleCache`

- **Targets**:
  - `Maieutics/DenoRepl/DenoReplRegistry.cs` & `DenoReplOptions.cs`
  - `Maieutics/DenoRepl/DenoReplPolicyBuilder.cs` (`BuildAsync`, `ResolveEsbuildWasmAsync`, `EsbuildResolution`)
  - `Maieutics/DenoRepl/DenoReplProcess.cs` & `DenoModuleGraphWarmer.cs`
  - `Maieutics/DenoExecution/DenoModuleCache.cs` (`Extract`, `Materialize`, `IsComplete`)
- **Target design**:
  - **`DenoReplRegistry` session eviction & global cap**:
    - Subscribe to the session deletion and LRU eviction hook: dispose all REPL sessions owned by a deleted Agent session, and dispose idle (non-executing) REPL sessions owned by an evicted Agent session.
    - Add a configurable host-wide cap (e.g., `MaxGlobalSessions`, default e.g. 16) and idle TTL on `DenoReplOptions` so long-lived multi-session hosts evict the least-recently-used idle REPL process rather than accumulating unbounded V8 processes (never evicting a REPL with an in-flight execution).
  - **`EsbuildResolution` & warmup deduplication**:
    - Remove `workingDirectory` from `EsbuildResolution.Key` (since `ResolveEsbuildWasmAsync` resolves `npm:esbuild-wasm/esbuild.wasm` solely from `executable`, `configFile`, `lockFile`, and `DENO_DIR`), eliminating cross-workspace `deno eval` thrashing.
    - Await `DenoReplModule`'s in-flight `_warmup` task (bounded by cancellation) before falling back to a duplicate `InstallModuleGraphAsync` + `deno eval` cascade on cold cache.
  - **`DenoModuleCache` fast startup validation**:
    - Compute a deterministic manifest digest over the bundled resource stream sizes/contents (or embed a build-time SHA-256 stamp file generated by MSBuild) and write a verified `.complete` stamp containing the manifest digest + file count + sizes inside the content-addressed target directory.
    - On subsequent startups, when the target directory exists with a matching `.complete` stamp, valid non-reparse-point directory tree, and matching file count/lengths, skip reading all files back into RAM for byte-by-byte comparison.
    - When `AssetPackagingMode=External` and the external `share/maieutics/Deno` tree is already on disk, avoid reading every file into a `Dictionary<string, byte[]>` in RAM just to hash/verify; stream hashes or verify directly from the external tree while still keeping writable runtime lock/import-map files isolated in the cache root.

### 5. Fix Deno REPL, Client, and Shared Runtime Leaks and Behavioral Bugs

- **Targets**:
  - `deno/maieutics-deno-repl/repl_client.ts` (`#finishShutdown`)
  - `deno/maieutics-deno-repl/repl_actor.ts` (`dispose`)
  - `deno/maieutics-deno-repl/repl_worker.ts` (`commHandlers`, `patchFetch`)
  - `deno/maieutics-repl-client/mod.ts` (`connect`, `createComm`, `createControlTransport`), `deno/maieutics-repl-client/ide.ts`
  - `deno/shared/resource_bridge.ts`, `deno/shared/windows_bootstrap.ts`
- **Target design**:
  - Close `#commClient` during `ReplClient.#finishShutdown`.
  - Call `#mailboxPort.close()` in `ReplActor.dispose()`.
  - Fix `maieutics-repl-client/mod.ts` `createComm.on(event, handler)` to append to a listener list and return a disposer/unsubscribe function (plus add `off()` and a reasonable listener cap in `repl_worker.ts` `commHandlers`) instead of silently overwriting `value.onMessage`.
  - Share a single Unix-proxy `Deno.HttpClient` per `connect()` handle and expose an explicit `dispose()` / `[Symbol.dispose]()` lifecycle on the returned connection (and reuse the worker's existing control transport inside `repl_worker.ts` instead of opening 3 separate `Deno.HttpClient`s).
  - Call `kernel32.close()` in a `finally` block in `deno/shared/windows_bootstrap.ts`.
  - Fix `deno/maieutics-repl-client/ide.ts` so module-level `hover`, `navigate`, `documentSymbols`, `workspaceSymbols`, `diagnostics`, `documentDiagnostics`, and `request` delegate directly to the default `createIde(...)` instance, eliminating the 1-based/0-based position-shift drift in `hover()` and `request()`.
  - Break the inverted import from `maieutics-repl-client/mod.ts` to `../maieutics-deno-repl/comm.ts` by moving the neutral comm client transport helper into `deno/shared/` (updating `Maieutics.csproj` `DenoRuntimeModule` globs only if any file moves outside existing globs; `deno/shared/**/*.ts` is already glob-embedded).

---

## Invariants and Guardrails

- **Control/eval isolation**: Control interrupt must remain responsive even while an eval is running synchronously inside the REPL worker (`maieutics-structured-concurrency`).
- **Native binary streams**: Binary MIME outputs and comm buffers must stay native binary frames, never Base64-encoded inside JSON.
- **Shutdown ordering**: `BeginShutdown()` on all REPL WebSocket hosts must still register on `ApplicationStopping` before Kestrel begins its shutdown drain (`MaieuticsHost.cs`).
- **REPL public API compatibility**: Keep `globalThis.maieutics`, `maieutics-repl-client/` named exports, `connect()`, and `MAIEUTICS_REPL_IPC` / `MAIEUTICS_REPL_CLIENT` / `MAIEUTICS_REPL_SESSION` contracts working (`deno/AGENTS.md`).
- **Security & confinement**: Keep `DenoPermissionBroker` peer-PID / live-cwd verification, `MaximumRequestLineBytes = 16 KiB` limit, and symlink/reparse-point rejection inside `DenoModuleCache`.
- **Offline packaging**: Keep kernel-packaged Deno modules strictly offline and self-contained; ensure `Maieutics.csproj` `DenoRuntimeModule` globs and `deno.json` import maps stay aligned.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`Maieutics.Product.Tests`**:
   - Concurrent multi-session REPL test: two Agent sessions concurrently execute `deno_repl_exec` with default `sessionId` (`null`/`"default"`), verifying both attach, execute, stream output, and exchange comm frames simultaneously without `"already attached"` errors or cross-session crosstalk.
   - Execution latency test: trivial `1 + 1` execution completes well under 100 ms (verifying deterministic end-of-execution completion without `OutputTailDrainWindow` sleep) while still delivering trailing stdout/display frames before completion.
   - `DenoReplRegistry` eviction/deletion test: deleting or LRU-evicting an Agent session disposes its idle REPL child process while skipping any REPL with an active execution.
   - `DenoPermissionBroker` framing test: multi-line pipelined requests, partial reads, and >16 KiB line rejection with zero leaked streams.
   - `EsbuildResolution` test: switching `workingDirectory` between two workspaces reuses the cached path without spawning a second `deno eval`.
2. **Deno tests (`deno/maieutics-deno-repl`, `deno/maieutics-repl-client`, `deno/shared`)**:
   - `ide.ts` parity test confirming module-level `hover()`/`request()` apply identical `+1`/`-1` position shifts as `createIde()`.
   - `comm.on()` multi-listener and unsubscribe test.
   - `ReplClient` shutdown test verifying `#commClient`, sockets, and `MessagePort`s close cleanly with zero Deno resource/op sanitizer leaks.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~DenoRepl|FullyQualifiedName~Repl|FullyQualifiedName~Broker|FullyQualifiedName~ModuleCache"
cd deno && deno task check && deno task fmt && deno task lint && deno test --frozen --allow-env --allow-read --allow-write --allow-net --allow-run --allow-import --unstable-worker-options shared/ maieutics-repl-client/ maieutics-deno-repl/
```
