# Backend Frontend Plane Streaming, Retention, and Host Decomposition

> **Archived status**: Completed on `perf/frontend-host` (with enduring protocol and logging behavior synced into [web-frontend-protocol.md](../../contracts/web-frontend-protocol.md) and [logging.md](../../contracts/logging.md)). Implemented lazy `FrontendConversationView` materialization from replay with safe `view_capacity`/`view_unavailable` ordering, lazy `ReplayAppended` TCS, cached frame serialization and shared `FrontendMetadataUpdates` snapshots, typed `row.Tool` and `_activeRows` tracking in `FrontendConversationView`, single-encode `FrontendCommStream` with `Queue<CommRecord>`, pooled buffers in `ReadActorCallFrameAsync`/`DrainReceiveAsync`/`WebFetchClient.ReadBoundedAsync`, cleared `_replay` on eviction, `SessionRunHub` wakeup signal with forgotten-waiter cleanup, session-release cleanup hooks, dead catch removal in `WriteMemory`, zero-allocation span `ClosesFence` in `FrontendArtifactRenderer`, lock-free batched async `FileLogging`, and shared `FrontendWebSocketPump` across `/events`, `/view/events`, `/comms`, and terminal streams. Follow-ups intentionally deferred: eliminating `WaitToReadAsync().AsTask()`/`Task.WhenAny` in `ServeStreamAsync`, reusing `FrontendWebSocketPump` in `FrontendPluginActorRelay`, avoiding tool `Arguments`/`Result` text duplication in `FrontendConversationView`, and extracting `FrontendHost`'s endpoint mapper groups into separate files.

## Context and Scope

`Maieutics/Frontend/` (plus `Maieutics/Web/` and `Maieutics/FileLogging.cs`) implements the authenticated HTTP/WebSocket/SSE frontend API, run event streaming, server-owned conversation views, comm relay streams, turn queues, and artifact rendering.

Static audit of this layer identified eager work on every turn admission, heavy per-token and per-subscriber allocations, unbounded retention of completed run replay buffers and session queues, and a 4,056-line god class (`FrontendHost`):

- **Eager `FrontendConversationView` seeding on every turn**: `FrontendSessionService.StartSubmissionAsync` unconditionally calls `ReserveConversationForRun(session)` -> `OpenConversation(session)` before the turn starts—even when no `/view/*` client is connected—pulling the entire transcript snapshot, querying SQLite turn boundaries, building the family `BranchIndex`, and mapping every historical turn.
- **Hot-path streaming allocations**:
  - `FrontendRunStream.PublishLocked` allocates a brand-new `TaskCompletionSource` on every single delta frame solely for an internal test seam (`ReplayAppended`).
  - `FrontendHost.ServeStreamAsync` / `SendFrameAsync` allocates a `Task<bool>`, `Task.WhenAny` array, closure, `frame with { TranscriptCallId = null }` copy, and separate `JsonSerializer.SerializeToUtf8Bytes` buffer per subscriber per token delta.
  - Title/plan updates trigger `DescribeSession(sessionId)` independently per connected `/events` socket (each re-snapshotting the transcript and querying SQLite usage).
  - `FrontendConversationView` deserializes and re-serializes `FrontendViewTool` `JsonElement`s on every tool progress/presentation/finish frame, calls `GetRawText().Length` (allocating a full JSON string just to measure length), duplicates tool arguments/results into both `TextBuilder` and `Presentation.Value`, and linearly scans up to 100,000 `_rows` on `run.completed` and `repl.clear`.
  - `FrontendCommStream.Publish` calls `ReplCommCodec.Encode(message).LongLength` (encoding up to 16 MiB and discarding it) while holding `lock (_gate)`, uses `List.RemoveAt(0)`, and `HandleComms` re-encodes the entire multi-MB frame once per subscriber.
- **Unbounded retention defeating registry caps**:
  - `FrontendRunStream.DisposeAsync()` never clears its 4,096-frame `_replay` list; `FrontendRunStreams._hubs` retains a `SessionRunHub` forever (never pruned on LRU eviction), pinning `_latest` plus up to 8 superseded `FrontendRunStream` instances inside `_announcements`.
  - `FrontendTurnQueue.Sessions` is populated on every `/events` connection and never pruned on session eviction or deletion (retaining up to 128 outcomes per session forever).
- **`FrontendHost` god class and miscellaneous hotspots**: `FrontendHost.cs` (4,056 lines, 24 constructor parameters, 100+ endpoints) duplicates WebSocket send-gate/drain/close pumps across 5 endpoints; `FrontendSessionService.WriteMemory` has an unreachable catch block; `FrontendArtifactRenderer` compiles a `new Regex(...)` inside the loop for every fenced code block; `WebFetchClient` / `FrontendHost` allocate unpooled per-call buffers; `FileLogging` flushes synchronously under a global lock on every log line.

### Exclusive Ownership Domain

- `Maieutics/Frontend/` (all files **except** `FrontendOutputRenderer.cs`, which belongs to [Output Renderer MathML Migration and Code Splitting](output-renderer-mathml-and-code-splitting.md))
- `Maieutics/Web/`
- `Maieutics/FileLogging.cs`

### Soft Dependencies

- Subscribes `FrontendRunStreams`, `FrontendTurnQueue`, `FrontendCommRouter`, and conversation view cache to the session eviction/deletion lifecycle hook introduced in [Agent Runtime, Persistence, and Session Lifecycle Optimization](agent-runtime-and-persistence-optimization.md).

---

## Design and Implementation Specifications

### 1. Lazy `FrontendConversationView` Materialization

- **Targets**:
  - `Maieutics/Frontend/FrontendSessionService.cs` (`OpenConversation`, `StartSubmissionAsync`, `ReserveConversationForRun`)
  - `Maieutics/Frontend/FrontendConversationView.cs`
- **Current behavior**: `StartSubmissionAsync` calls `ReserveConversationForRun(session)` -> `OpenConversation(session)` unconditionally on every turn start, incurring full history snapshot + SQLite boundary query + `BranchIndex` build even when no view client exists.
- **Target design**:
  - On `StartSubmissionAsync`, check whether a `FrontendConversationView` is **already open** for `session.Id`.
    - If a view already exists, attach it to the new run stream as today.
    - If no view exists, **do not** construct one on turn admission.
  - When a `/view/*` route later calls `OpenConversation(session)` during an active run, atomically materialize the view from committed transcript + the active `FrontendRunStream`'s replay buffer (subscribing under the run stream's lock so no delta is missed or duplicated, preserving strict snapshot+subscription atomicity and view epoch semantics).

### 2. Eliminate Hot-Path Streaming Allocations Across `FrontendRunStream`, `/events`, `FrontendConversationView`, and `FrontendComm`

- **Targets**:
  - `Maieutics/Frontend/FrontendRunStream.cs` (`ReplayAppendedLocked`, `PublishLocked`)
  - `Maieutics/Frontend/FrontendHost.cs` (`HandleEvents`, `ServeStreamAsync`, `SendFrameAsync`, `HandleComms`, `DrainReceiveAsync`, `ReadActorCallFrameAsync`)
  - `Maieutics/Frontend/FrontendConversationView.cs` (`Publish`, `ReadTool`, `PutToolLocked`, `PutLocked`)
  - `Maieutics/Frontend/FrontendComm.cs` (`FrontendCommStream.Publish`, `_replay`)
- **Target design**:
  - **Lazy `ReplayAppended` TCS**: Allocate `_replayAppended` in `FrontendRunStream` only when a waiter actually accesses `ReplayAppended` (fast-path null check under `_gate` with zero allocations in production).
  - **Serialize once per frame on `/events` fanout**:
    - Pre-compute the wire-sanitized UTF-8 frame bytes (`TranscriptCallId` stripped except for `tool.finished` and `tool.presentation`) once per published frame (lazily cached on the replay entry or encoded once when `subscribers.Count > 0`) and write `ReadOnlyMemory<byte>` directly to each subscriber's WebSocket without per-subscriber `with` record copies, closures, or repeated `JsonSerializer.SerializeToUtf8Bytes`.
    - Replace per-wakeup `WaitToReadAsync().AsTask()` + `Task.WhenAny` array allocations in `ServeStreamAsync` with a single-channel `await foreach` / `ReadAllAsync` loop driven by a combined `CancellationToken`.
    - Coalesce/share session metadata snapshots for title/plan broadcasts rather than calling `DescribeSession(sessionId)` (full transcript snapshot + SQLite usage query) once per connected WebSocket.
  - **Eliminate JSON round-trips and linear scans in `FrontendConversationView`**:
    - Store typed `FrontendViewTool` directly on the internal row record (converting to wire `JsonElement` only when emitting a wire snapshot/delta) instead of round-tripping through `ReadTool`/`PutToolLocked` on every progress/presentation/finish frame.
    - Avoid duplicating full tool `Arguments`/`Result` text inside `TextBuilder` when the row already stores the structured `FrontendViewTool` (or measure byte length directly from UTF-8/UTF-16 counts without calling `presentation.Value.GetRawText().Length`).
    - Track the active run's open row indices/IDs in a small `List<int>` (typically 1–5 rows) so `run.completed` and `repl.clear` seal/update in `O(openRows)` instead of scanning all `_rows` (up to 100,000 rows) and allocating `.ToArray()`.
  - **Zero-waste `FrontendCommStream` publishing & fanout**:
    - Compute or pass the already-encoded binary comm payload into `FrontendCommStream.Publish` (retaining the encoded frame bytes on `CommRecord` or prepending the 8-byte sequence header directly) instead of calling `ReplCommCodec.Encode(message).LongLength` under `lock (_gate)` and discarding it, then re-encoding per subscriber in `HandleComms`.
    - Replace `List<CommRecord>` (`_replay.RemoveAt(0)`) with `Queue<CommRecord>`, and combine the two back-to-back `lock (_gate)` blocks in `Publish` into one.
  - **Pooled receive/read buffers**: Rent transient buffers from `ArrayPool<byte>.Shared` in `ReadActorCallFrameAsync`, `WebFetchClient.ReadBoundedAsync`, and reuse a small buffer in `DrainReceiveAsync`.

### 3. Bounded Retention and Lifecycle Cleanup for `FrontendRunStreams` and `FrontendTurnQueue`

- **Targets**:
  - `Maieutics/Frontend/FrontendRunStreams.cs` (`_hubs`, `Forget`, `SessionRunHub`)
  - `Maieutics/Frontend/FrontendRunStream.cs` (`DisposeAsync`, `MarkCompleted`, `FrontendRunRegistry`)
  - `Maieutics/Frontend/FrontendTurnQueue.cs` (`Sessions`, `WaitForChangeAsync`)
  - `Maieutics/Frontend/FrontendSessionService.cs` (`ForgetSessionState`, `WriteMemory`)
- **Target design**:
  - **Clear `_replay` on stream eviction**: When `FrontendRunRegistry` evicts and disposes a settled `FrontendRunStream` (beyond `RetainedCompletedStreams = 16`), clear `_replay` under `_gate` (while keeping `Settled` / `RunId` metadata so late checks fail deterministically with `run.missing`).
  - **Stop pinning 8 superseded streams in `SessionRunHub._announcements`**: Replace `Channel<FrontendRunStream>` (capacity 8) with a lightweight version counter + `TaskCompletionSource` wakeup signal (mirroring `FrontendTurnQueue`'s notification pattern), retaining only the single `_latest` stream reference (and releasing `_latest`'s replay once superseded or evicted).
  - **Hook session eviction and deletion**:
    - Connect the session eviction/deletion lifecycle callback to `FrontendRunStreams.Forget`, `FrontendTurnQueue.Forget`, `FrontendCommRouter`, and the conversation view cache: on session deletion, immediately forget all state for that session; on session LRU eviction, drop idle hubs/empty queues/unobserved views so long-lived hosts do not leak per-session metadata indefinitely.
    - Do not eagerly insert an empty `SessionQueue` into `FrontendTurnQueue.Sessions` just because `/events` called `WaitForChangeAsync` on an idle session if no queue entries exist (or remove empty `SessionQueue` entries once their last waiter exits and outcome list is empty).
  - **Fix unreachable catch block**: Remove the dead `catch (InvalidOperationException)` shadowed by `catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)` in `FrontendSessionService.WriteMemory`.

### 4. `FrontendArtifactRenderer` and `FileLogging` Improvements

- **Targets**:
  - `Maieutics/Frontend/FrontendArtifactRenderer.cs` (L125)
  - `Maieutics/FileLogging.cs` (`OpenWriter`, `Write`)
- **Target design**:
  - Replace `new Regex($"^ {{0,3}}{Regex.Escape(fence[..1])}{{{fence.Length},}}[ \\t]*$", ...)` inside the fence loop in `FrontendArtifactRenderer` with a zero-allocation `ReadOnlySpan<char>` helper checking 0–3 leading spaces, `>= fence.Length` matching fence chars, and trailing spaces/tabs only.
  - In `FileLogging.cs`, batch or offload log writes through a bounded background channel / buffered flush (with deterministic drain on `Dispose` and bounded drop/warning policy on extreme overflow) instead of synchronous `AutoFlush = true` disk writes under a global lock on caller threads.

### 5. Decompose `FrontendHost` (4,056 Lines) and Unify WebSocket Pumps

- **Targets**: `Maieutics/Frontend/FrontendHost.cs`, `FrontendHost.PluginUi.cs`, `FrontendHost.Uploads.cs`, `FrontendPluginActorRelay.cs`.
- **Target design**:
  - Extract a shared internal `FrontendWebSocketPump` (owning the single-writer send gate, bounded backpressure disconnect semantics, receive drain loop, and bounded close handshake) reused across `/events`, `/view/events`, `/comms`, `/terminals/*/stream`, and plugin actor relays.
  - Split `FrontendHost.MapEndpoints` into cohesive internal endpoint-group mappers sharing the single `RouteGroupBuilder` tagged with `FrontendRouteMetadata.Instance`:
    - `SessionFrontendEndpoints` (sessions, runs, events, view, history, queue, uploads),
    - `WorkspaceFrontendEndpoints` (workspaces, files, checkpoints, memory, tasks, prompts),
    - `ProviderFrontendEndpoints` (providers, models, ChatGPT auth),
    - `TerminalFrontendEndpoints` (terminals & terminal streams),
    - `PluginFrontendEndpoints` (plugins, approvals, settings, UI surfaces, comms, actor relays, rendering).
  - Keep `FrontendHost` as the slim root registering the bearer-auth middleware, `FrontendRouteMetadata` group, and delegating to the focused endpoint mappers (also simplifying `CreateForTesting`).

---

## Invariants and Guardrails

- **Bearer authentication boundary**: Every `/v1/` route must remain registered under the `FrontendRouteMetadata` group so constant-time bearer validation remains route-table driven (`Maieutics/AGENTS.md`). `/ui/` and `/plugin-ui/` trust boundaries must remain unchanged.
- **No silent drops on event/comm streams**: Backpressure on `/events`, `/view/events`, and `/comms` must still terminate the overflowing WebSocket deterministically so the client resumes from sequence/snapshot state.
- **Wire protocol compatibility**: Keep all wire DTOs source-generated JSON only (never expose `Microsoft.Extensions.AI` types on the wire). Preserve `TranscriptCallId` visibility rules (`tool.finished` and `tool.presentation` only) and `epoch_changed` / `truncated` / `run.missing` semantics.
- **Native binary comm payloads**: Keep comm frames native binary (no Base64), 16 MiB per-message ceiling, and 64 MiB replay retention ceiling.
- **Static analysis**: Zero InspectCode warnings, CodeQL clean, no `!`, `System.Threading.Lock` only, never hold locks across `await`.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **Lazy `FrontendConversationView` tests**:
   - Submitting a turn without any `/view/*` subscriber does not construct a `FrontendConversationView` or run `FindCommittedTurnBoundaries`.
   - Opening `/view/events` mid-run materializes the view atomically with committed history plus in-flight run deltas and zero missing/duplicated sequence numbers.
2. **Streaming & retention tests**:
   - `FrontendRunStream` / `/events` multi-subscriber test verifying `TranscriptCallId` filtering, exact backpressure disconnect, and cleared `_replay` after registry eviction (`run.missing` on stale sequence).
   - `SessionRunHub` test verifying superseded runs without listeners do not pin old `FrontendRunStream` instances.
   - `FrontendTurnQueue` & `FrontendRunStreams` session eviction/deletion cleanup tests.
   - `FrontendConversationView` tool progress/presentation/finished lifecycle test verifying typed tool storage produces identical wire JSON and `run.completed` seals open rows accurately.
3. **`FrontendComm`, `FrontendArtifactRenderer`, and `FileLogging` tests**:
   - Binary comm fanout test with multiple subscribers verifying byte-identical frames and bounded queue eviction.
   - `FrontendArtifactRenderer` fenced code block edge cases (0–3 leading spaces, nested backticks/tildes, trailing spaces/tabs).
   - `FileLogging` dispose drain test verifying all queued log lines are flushed cleanly on shutdown.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~Frontend|FullyQualifiedName~Comm|FullyQualifiedName~Artifact|FullyQualifiedName~WebFetch|FullyQualifiedName~FileLog"
dotnet format Maieutics.slnx --verify-no-changes
```
