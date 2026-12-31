# Agent Runtime, Persistence, and Session Lifecycle Optimization

> **Archived status**: Completed on `perf/agent-persistence` (with enduring storage layout updates synced into [storage-layout.md](../../contracts/storage-layout.md)). Implemented `RecordingChatClient` cloning removal, single-pass transcript codec and `CanonicalBytes`-backed in-memory representation, schema v16 indexes, read-only open fast path, `RETURNING seq` and disposed/reused `SqliteCommand`s, `O(1)` `TranscriptConnectionCache`, lazy `ObjectStore` directory init and 64 KiB buffers, bounded incremental `object_fetch`, lightweight model-only `AcquireTitleAsync`, `AgentSessionId`-keyed `_live` with `SessionReleased` notifications, `AgentMedia` per-run cache, detached subagent cleanup, single-parse config reloads, and lock-free `MaieuticsRuntimeConfiguration` reads. Follow-ups intentionally deferred: collapsing the four `ProviderFor` decorators, co-locating `_volatile*` fields on `LiveSession`, indexing `HasPersistedSessionReferencingWorkspace`, moving `MemoryStore.EnsureLoaded` outside `_gate`, and async `SqliteTranscriptStore` read methods.

## Context and Scope

The core Agent runtime (`Maieutics.Agent/`), SQLite transcript and object persistence (`Maieutics/Persistence/`), session management (`Maieutics/Commands/`), memory store (`Maieutics/Memory/`), and runtime configuration plumbing (`Maieutics/Configuration/`) form the inner execution loop of the monolithic `maieutics` host. Profiling and static audit of these components show substantial CPU, GC/LOH, memory, and lock-contention overhead:

- Multi-tool turns deep-clone the full growing conversation history twice per iteration into an unread property (`RecordingChatClient`).
- Every turn commit and session resume executes 4–5 redundant JSON serialization/deserialization passes, retains three in-memory copies of every turn (`Messages`, `CanonicalBytes`, `PublicBytes`), and triggers `O(N)` full-history deserialization even when callers only need a turn count or the latest turn.
- `ObjectStore` allocates 1 MiB LOH `FileStream` buffers on every open/ingest, `SqliteTranscriptStore` runs write transactions on pure read paths and holds coarse locks during disk I/O, and `AgentSessionRegistry.ResolveFamily` scans all family databases on disk for uncommitted live sessions.
- `TitledAgentSession` acquires a second full `AgentRunProfile` lease (including live MCP server leases, tools, and hooks) solely to read `IChatClient` for background title generation.
- `AgentSessionRegistry` dictionaries and `AgentSubagents._detached` grow without bound over the lifetime of a long-lived host, and live session LRU eviction currently has no lifecycle hook for downstream registries.

### Exclusive Ownership Domain

- `Maieutics.Agent/`
- `Maieutics/Persistence/`
- `Maieutics/Commands/`
- `Maieutics/Memory/`
- `Maieutics/Configuration/` (core runtime configuration, profile providers, and non-provider parts of `MaieuticsModelCatalog`; provider HTTP/discovery internals belong to [Provider Transport and Discovery Optimization](provider-transport-and-discovery-optimization.md))

### Soft Dependencies

- Exposes a unified session eviction and deletion notification contract (`ISessionLifecycleSink` or event/callback registration on `MaieuticsAgentSessionManager`) consumed by sibling optimizations in `TerminalRegistry`, `DenoReplRegistry`, `FrontendRunStreams`, and `FrontendTurnQueue`.

---

## Design and Implementation Specifications

### 1. Eliminate Redundant History Cloning in `RecordingChatClient`

- **Target**: `Maieutics.Agent/AgentSession.cs` (`RecordingChatClient.GetResponseAsync`, `GetStreamingResponseAsync`, `RecordStreamingAsync`, `AddIteration`, `RecordedIteration`).
- **Current behavior**:
  - `GetResponseAsync` and `GetStreamingResponseAsync` clone the entire `messages` sequence (`messages.Select(static message => message.Clone()).ToArray()`).
  - `AddIteration` clones `requestMessages` a second time to populate `RecordedIteration.RequestMessages`, which is never read anywhere in the codebase (`NotAccessedPositionalProperty.Local`).
  - Across `K` tool iterations, this performs `2 * K` full deep-clones of the growing message history (`O(K * H + K^2 * T)` allocations).
- **Target design**:
  - Remove `RequestMessages` from `RecordedIteration` (retaining only `IReadOnlyList<ChatMessage> ResponseMessages`).
  - Stop cloning `messages` in `GetResponseAsync`, `GetStreamingResponseAsync`, and `AddIteration`. Pass `messages` directly into `AgentMedia.ProjectAsync` (which must materialize/copy only when projection actually rewrites content; see Section 6).
  - Keep `RecordedIteration` dense-order validation (`iteration != _iterations.Count + 1`), `ValidateConversationId`, `_hostedBudget.Observe`, and partial-update recording on cancellation (`finally` block in `RecordStreamingAsync`) intact.

### 2. Single-Pass Transcript Codec and Single-Representation In-Memory Retention

- **Target**:
  - `Maieutics.Agent/AgentTranscriptCodec.cs` (`DetachPrivateTurn`, `CreatePublicMessage`, `CreatePublicMessages`, `CreatePublicTranscript`, `AgentTranscriptStateTurn`)
  - `Maieutics.Agent/AgentSession.cs` (`CommitTurn`, `CommitRun`, `AgentRun.ExecuteAsync`, `Resume`, `RestoreTurns`, `RenderSummaryInput`, `GetCommittedChatMessages`)
  - `Maieutics/Persistence/SqliteTranscriptStore.cs` (`AppendTurn`, `LoadTranscript`)
  - `Maieutics/Commands/MaieuticsAgentSessionManager.cs` (`ForegroundInfo`), `Maieutics/Commands/MaieuticsCommandExecutor.cs` (`RenderSession`, `RenderSessionFor`), `Maieutics/Commands/SessionTitleService.cs` (`RegenerateAsync`, `CommitCore`)
- **Current behavior**:
  - `DetachPrivateTurn` encodes `messages` to `CanonicalBytes`, decodes back to `canonical`, then `CreatePublicMessage` re-runs `DetachPrivateMessages([message])` (a second JSON encode + decode) on every already-detached message, then encodes `PublicBytes`, and `SqliteTranscriptStore.AppendTurn` encodes `turn.Messages` a fourth time.
  - `AgentTranscriptStateTurn` holds all three representations in RAM (`ImmutableArray<ChatMessage> Messages`, `byte[] CanonicalBytes`, `byte[] PublicBytes`), even though replay deserializes `CanonicalBytes` and snapshots deserialize `PublicBytes`.
  - `CommitTurn` unconditionally runs `CreatePublicTranscript(committed)` (`O(N)` deserialization of every retained turn) even when the caller discards the returned transcript (e.g., cancellation path in `AgentRun.ExecuteAsync`).
  - `LoadTranscript` loads and decodes every turn from sequence 0 (including opening every `object://` tool presentation file from disk) even when `RestoreTurns` immediately drops everything before the latest summary turn, and `RestoreTurn` then runs `DetachPrivateTurn` again on each retained turn.
  - `ForegroundInfo` calls `_foreground.GetTranscriptSnapshot().Turns.Length` while holding `MaieuticsAgentSessionManager._gate`; `SessionTitleService.CommitCore` calls `session.GetTranscriptSnapshot()` only to read the last turn's first user and last assistant text.
- **Target design**:
  - **Eliminate double detachment in `CreatePublicMessage`**: Add an internal `CreatePublicMessageFromDetached(ChatMessage detached)` path used by `DetachPrivateTurn` that sanitizes the already-detached `canonical` message directly (stripping `TextReasoningContent`, `RawRepresentation`, `AdditionalProperties`, and non-public content) without re-serializing/re-deserializing it. Keep the fallback single-content detachment path only for un-detached public inputs.
  - **Drop retained `Messages` graph from `AgentTranscriptStateTurn`**: Store `byte[] CanonicalBytes` and `byte[] PublicBytes` (plus lightweight metadata: `RunId`, `ModelIdentity`, `Truncated`, `AuthoredInput`, `Summary`, `Usage`, `SummaryRetainedTurns`, `SummaryCoverage`, `ToolPresentations`, and optionally precomputed `FirstUserText`/`LastAssistantText` summary snippets or reconstruct on demand). Reconstruct `IReadOnlyList<ChatMessage>` from `CanonicalBytes` only on the rare `RenderSummaryInput` compaction path. Keep `RetainedByteCount` accounting identical (`CanonicalBytes.LongLength + (AuthoredInput?.ByteEstimate ?? 0)`).
  - **Reuse `CanonicalBytes` on SQLite append**: Extend `IAgentTranscriptStore.AppendTurn` (or add an overload / carry pre-encoded UTF-8 bytes on `AgentStoredTurn` / internal payload) so `SqliteTranscriptStore.AppendTurn` writes the already-validated UTF-8 `CanonicalBytes` directly instead of calling `AgentTranscriptEncoding.Encode(turn.Messages)` and re-encoding UTF-8 twice.
  - **Avoid unnecessary full-transcript snapshots**:
    - Pass a `bool includeTranscriptSnapshot` flag into `CommitTurn` (false on cancellation paths where `commit.Transcript` is unused) or construct `AgentRunResult` with only the committed turn when full transcript snapshot is not needed by observers.
    - Replace `_foreground.GetTranscriptSnapshot().Turns.Length` in `ForegroundInfo` with `_foreground.GetContextUsage(null).TurnCount` (which is `O(1)` and does not deserialize transcripts).
    - Update `SessionTitleService.CommitCore` to accept `AgentRunResult` (or the committed turn's user/assistant text directly from `TitledAgentSession.Run.FinishAsync`) instead of deserializing the entire session transcript.
  - **Summary-aware resume in `SqliteTranscriptStore.LoadTranscript`**: Add a restore query path (e.g., `LoadResumableTranscript(AgentSessionId sessionId)`) that finds the latest `is_summary = 1` turn in the session's lineage first, loads only turns from that summary forward (plus total historical turn count if needed), and constructs `AgentTranscriptStateTurn` directly from stored canonical bytes without triple-round-tripping discarded prefix turns or reading `object://` tool presentations for pruned prefix turns.

### 3. SQLite Store Lifecycle, Read-Path Purity, Indexes, and Lock-Free I/O

- **Target**:
  - `Maieutics/Persistence/SqliteTranscriptStore.cs`
  - `Maieutics/Persistence/TranscriptConnectionCache.cs`
  - `Maieutics.Agent/AgentSession.cs` (`CommitTurn`, `CompactCoreAsync`, `RecordDetachedResult`)
  - `Maieutics/Commands/AgentSessionRegistry.cs` (`ResolveFamily`, `HasPersistedSessionReferencingWorkspace`, `OpenStore`, `RemoveFamilyOwner`)
  - `Maieutics/Commands/MaieuticsAgentSessionManager.cs` (`Fork`, `ReadSessionSnapshot`, `ListStoredSessions`)
  - `Maieutics/Commands/MaieuticsCommandExecutor.cs` (`ResolveForkPointSeq`)
  - `Maieutics/Memory/MemoryStore.cs`
- **Current behavior**:
  - `SqliteTranscriptStore.Migrate` runs `ChildReportSchema` DDL and an unconditional `UPDATE sessions SET title_initial = 'settled' ... WHERE title_initial = 'pending'` even when `current == CurrentSchemaVersion` (15), acquiring a SQLite write lock during pure read operations (`ListStoredSessions`, `ResolveFamily`).
  - Multiple `SqliteCommand` instances (`AppendTurn`, `SetTitle`, `CreateForkSession`, `Migrate`) are not disposed (`using`), and loop inserts in `AppendTurn` (`blob_refs`, `turn_child_reports`, `turn_tool_presentations`) allocate and prepare a fresh command per row. `AppendTurn` also issues a separate `SELECT COALESCE(MAX(seq), -1)` instead of `RETURNING seq`.
  - Schema lacks indexes on `sessions(parent_session_id)` and `sessions(deleted_at, pinned, last_activity_at)`.
  - `SqliteTranscriptStore.Reserve()` uses sync-over-async (`pending.AsTask().GetAwaiter().GetResult()`), and `TranscriptConnectionCache.Enter` uses `LinkedList.Remove(connection)` (`O(C)` scan).
  - `AgentSessionRegistry.ResolveFamily` scans every directory under `families/` and opens every family database (thrashing `FamilyConnectionCapacity = 8`) whenever called for an uncommitted live session or unknown session ID; `ReadSessionSnapshot` triggers `ResolveFamily` 2–3 times in sequence.
  - `MaieuticsAgentSessionManager.Fork` calls `store.LoadTranscript(sourceId)` once to validate `forkPointSeq`, then `AgentSession.Fork` loads and decodes it a second time; `MaieuticsCommandExecutor.ResolveForkPointSeq` loads the entire transcript instead of calling `FindCommittedTurn`.
  - Coarse locks are held across synchronous SQLite/file I/O in `AgentSession` (`_transcriptGate`), `MaieuticsAgentSessionManager` (`_gate` during `Fork` and `ForegroundInfo`), `SessionTitleService` (`_gate` during `GetTitleState`), and `MemoryStore` (`_gate` during `EnsureLoaded`/`Persist`, plus unnecessary `_scopes.ToDictionary(...)` copy).
- **Target design**:
  - **Bump `CurrentSchemaVersion` from 15 to 16**: Add idempotent `CREATE INDEX IF NOT EXISTS` statements for `sessions(parent_session_id)` and `sessions(deleted_at, pinned, last_activity_at)`.
  - **Keep read opens read-only**: When `current == CurrentSchemaVersion`, skip DDL completely. Perform the `title_initial = 'pending'` recovery check only when a read probe (`SELECT EXISTS(SELECT 1 FROM sessions WHERE title_initial = 'pending')`) returns `1` (or run it once per store lifetime when first opened for write/resume).
  - **Dispose and reuse `SqliteCommand`s**: Wrap all `SqliteCommand`s in `using`; inside `AppendTurn` loops, prepare one command per child table before the loop and update parameter values per row. Use SQLite `RETURNING seq` (supported by SQLite 3.35+, present on all target platforms) or compute inside the single insert statement to avoid the extra round-trip.
  - **Eliminate sync-over-async and `O(C)` eviction in `TranscriptConnectionCache`**: Track `LinkedListNode<SqliteConnection>` per cached entry for `O(1)` LRU promotion, and provide async store methods (or reserve asynchronously on async callers like `CommitTurn` / `CompactCoreAsync` / `LoadTranscript`) while keeping bounded semaphore waits off thread-pool starvation paths.
  - **In-memory family index & uncommitted negative cache in `AgentSessionRegistry`**:
    - Track newly created uncommitted live sessions in an in-memory set (`_uncommittedLiveSessions`) cleared on first durable commit; `ResolveFamily` short-circuits immediately (`null`) for uncommitted sessions without scanning `families/`.
    - Maintain a lazy-populated `sessionId -> familyId` index refreshed only when an unknown ID misses and a new directory stamp is observed under `families/`, avoiding repeated `O(F)` scans across `ReadSessionSnapshot` and `HasPersistedSessionReferencingWorkspace`.
    - Wire `DeleteSession` and session eviction cleanup to remove dead entries from `_familyOwners`, `_sessionWorkspaceRoots`, and evict idle `SqliteTranscriptStore` wrappers from `_stores` (bounded LRU matching connection cache pressure).
  - **Avoid double transcript loads on fork**: Pass the validated `AgentStoredTranscript` (or validate `forkPointSeq` via lightweight `SELECT 1 FROM turns WHERE session_id = ... AND seq = ...`) instead of loading the entire transcript twice; update `ResolveForkPointSeq` to use `manager.FindCommittedTurn(sessionId, runId)`.
  - **Move I/O out of locks**:
    - In `AgentSession.CommitTurn` and `CompactCoreAsync`, the session already holds the exclusive `_runInProgress` reservation; execute durable `_transcriptStore` writes before acquiring `_transcriptGate`, then swap `_canonicalState` in a short lock-only critical section.
    - In `MaieuticsAgentSessionManager.Fork`, call `store.CreateForkSession(...)` outside `lock (_gate)`.
    - In `SessionTitleService.CommitCore`, read `sessions.GetTitleState(session.Id)` before acquiring `lock (_gate)`.
    - In `MemoryStore`, serialize snapshot bytes under `_gate` (directly from `_scopes` without copying the dictionary), then perform file write/atomic rename outside `_gate` (guarded by an async I/O serialization gate or per-write `SemaphoreSlim` so concurrent writes remain ordered without blocking readers).

### 4. `ObjectStore` Buffer Sizing and Bounded `object_fetch`

- **Target**:
  - `Maieutics/Persistence/ObjectStore.cs` (`ObjectStore` constructor, `Ingest`, `Open`)
  - `Maieutics/Persistence/SqliteTranscriptStore.cs` (`ReadToolPresentationsBatch`)
  - `Maieutics/Persistence/AgentObjectFunctions.cs` (`FetchAsync`)
- **Current behavior**:
  - `ObjectStore.Ingest` and `ObjectStore.Open` pass `bufferSize: 1 << 20` (1 MiB) to `FileStream`, allocating a 1 MiB LOH array on every single read or write (even for tiny tool presentations or small images).
  - `ObjectStore` constructor calls `Directory.CreateDirectory` (violating constructor side-effect-free rule).
  - `ReadToolPresentationsBatch` allocates `new byte[131_073]` (131 KiB LOH) per `object://` presentation.
  - `AgentObjectFunctions.FetchAsync` copies the entire stream into an unbounded `MemoryStream`, duplicates it with `.ToArray()`, parses `JsonDocument`, and clones `RootElement` (unbounded memory amplification; CodeQL risk).
- **Target design**:
  - Reduce `FileStream` buffer size in `ObjectStore.Open` and `ObjectStore.Ingest` to `64 * 1024` (matching `IngestAsync`), eliminating LOH allocations.
  - Move `Directory.CreateDirectory` out of `ObjectStore`'s constructor into lazy initialization on first `Ingest`/`IngestAsync` (or an explicit `Initialize()` method invoked at startup alongside `applicationPaths.EnsureAgentRoot()`).
  - Rent the 131 KiB buffer in `ReadToolPresentationsBatch` from `ArrayPool<byte>.Shared` and return it in `finally`.
  - Enforce an explicit maximum payload byte limit in `AgentObjectFunctions.FetchAsync` (rejecting oversized objects cleanly with `AgentToolException` before allocating) and parse `JsonDocument` directly from the bounded buffer (`ReadOnlyMemory<byte>`) without `.ToArray()`.

### 5. Lightweight Title Leases, Profile Consolidation, and Unified Session Registry

- **Target**:
  - `Maieutics/Commands/TitledAgentSession.cs`
  - `Maieutics/Commands/MaieuticsAgentSessionManager.cs` (`AcquireTitleProfileAsync`, `ProviderFor`, `InteractionProfileProvider`, `_live`, `_volatileTitles`, `_volatileRetention`, `_volatileWorkspaces`, LRU eviction)
  - `Maieutics/Commands/TitleProfileProvider.cs`, `MaieuticsSessionProfileProvider.cs`
  - `Maieutics/Commands/SessionTitleService.cs`
  - `Maieutics/Commands/MaieuticsCommandExecutor.cs` (`RenderPluginList`)
  - `Maieutics/Configuration/MaieuticsModelCatalog.cs` (constructor `PrepareCandidate` throwaway call, duplicate schema check)
  - `Maieutics/Configuration/MaieuticsRuntimeConfiguration.cs` (16 lock-per-getter properties, 3× disk parses on reload)
- **Current behavior**:
  - `TitledAgentSession.StartTurnAsync` acquires a full `AgentRunProfile` lease via `MaieuticsRunProfileProvider.FinishAcquisitionAsync` (triggering `EnsureReadyAsync`, acquiring live MCP server leases, assembling all tools and hooks), then `inner.StartTurnAsync` runs the exact same pipeline again. `SessionTitleService` only reads `ChatClient` and `ModelIdentity?.ProfileId.Value`, while pinning MCP server generations until title generation finishes.
  - `ProviderFor` stacks 4 nested `IAgentRunProfileProvider` decorators (`TitleProfileProvider` -> `InteractionProfileProvider` -> `MaieuticsSessionProfileProvider` -> `MaieuticsRunProfileProvider`).
  - Live sessions are indexed twice under two locks (`_live` keyed by `string` in `MaieuticsAgentSessionManager` vs `_liveSessions` keyed by `AgentSessionId` in `AgentSessionRegistry`), with volatile metadata split across 3 separate dictionaries.
  - `MaieuticsModelCatalog` constructor runs `_ = PrepareCandidate(runtimeConfiguration.Snapshot)` (side-effectful and discarded before `InitializeAsync` runs it again).
  - `MaieuticsRuntimeConfiguration` locks on 16 trivial snapshot getters and opens/parses `maieutics.json` from disk 3 times per reload.
  - `MaieuticsCommandExecutor.RenderPluginList` calls `scoped.GetPluginRecommendations()` inside `foreach (var plugin in plugins)`.
- **Target design**:
  - **Model-only lease for session titling**: Introduce a lightweight `IAgentModelLease` (wrapping `MaieuticsModelCatalog`'s existing model generation lease, exposing `IChatClient` and `AgentModelIdentity?` with zero MCP/tool/hook assembly) and pass it from `TitledAgentSession` to `SessionTitleService`.
  - **Collapse session profile decorators**: Merge `TitleProfileProvider`, `InteractionProfileProvider`, and `MaieuticsSessionProfileProvider` into one session-scoped `IAgentRunProfileProvider` implementation.
  - **Unify live session metadata & expose lifecycle notifications**:
    - Key `_live` by `AgentSessionId` (eliminating `sessionId.Value.ToString("N")` allocations on lookups) and co-locate volatile title/retention/workspace metadata on the live session entry record. Keep `AgentSessionRegistry` below `MaieuticsAgentSessionManager` so task resources can enumerate live subagents without cyclic dependencies.
    - Introduce an `ISessionLifecycleListener` (or `RegisterSessionEvictionHandler` / `OnSessionEvicted` + `OnSessionDeleted`) invoked asynchronously or queued outside `_gate` whenever `MaieuticsAgentSessionManager` evicts a live session from LRU or deletes a session. Downstream subsystems (`TerminalRegistry`, `DenoReplRegistry`, `FrontendRunStreams`, `FrontendTurnQueue`) register on this seam in their respective changes.
  - **Configuration hot-path cleanup**:
    - Remove the throwaway `PrepareCandidate` call from `MaieuticsModelCatalog`'s constructor (move validation into `InitializeAsync` / pure static validation helper shared with `MaieuticsRuntimeConfiguration.CreateCandidate` to eliminate duplicated `hasNewSchema`/`hasLegacySchema` checks).
    - Read `MaieuticsRuntimeConfiguration`'s immutable `ConfigurationSnapshot` via `Volatile.Read` instead of `lock (_gate)` on getters.
    - Parse `maieutics.json` once per reload in `ValidateReloadFile`/`CreateCandidate` and pass the parsed `JsonDocument` into raw plugin-settings and prompt-contributor extractors.
  - **Fix `RenderPluginList`**: Move `scoped.GetPluginRecommendations()` outside the `foreach (var plugin in plugins)` loop.

### 6. `AgentMedia` Per-Run Cache and `AgentSubagents` Detached Cleanup

- **Target**: `Maieutics.Agent/AgentMedia.cs` (`ProjectAsync`), `Maieutics.Agent/AgentSubagents.cs` (`_detached`, `TerminateChildrenAsync`, `ApplyToolFilters`/`ApplyHostedToolFilters`).
- **Target design**:
  - In `AgentMedia.ProjectAsync`, perform a zero-allocation fast scan first: if no message contains an `AgentBlobContent` or media-bearing tool result, return the input list unmodified without cloning any `ChatMessage`. When blobs exist, accept a run-scoped read-through cache (keyed by object SHA-256, bounded by the existing 12 MiB per-request media budget and disposed when the run ends) so multi-iteration tool turns read each image/PDF from `ObjectStore` once instead of once per iteration.
  - In `AgentSubagents`, once a detached child transitions to a terminal state, dispose its `LinkedCts` and release the strong references to `ChildSession` and `IAgentRun`, retaining only its settled `AgentSubagentResult` (preserving `WaitDetachedAsync` / `CancelDetachedAsync` addressability up to `MaxDetachedChildren`). Also cancel and dispose active detached `LinkedCts` in `TerminateChildrenAsync`.
  - Collapse identical `ApplyToolFilters` and `ApplyHostedToolFilters` into one generic `ApplyToolFilters<T>(...) where T : AITool`.

---

## Invariants and Guardrails

- **Immutability and isolation**: Callers receiving `AgentTranscript` must still get detached copies; private reasoning (`TextReasoningContent`) and `RawRepresentation`/`AdditionalProperties` must never leak into public projections; recorded model identity must never be replayed back to providers.
- **Atomic turn commit & reservation**: Durable store append must succeed before `_canonicalState` advances; `IAgentRun.Completion` must not resolve before session reservation and profile lease are released.
- **Provider generations**: Title generation must still pin the exact provider model generation captured at turn start so mid-turn config reloads retire old generations only after title completion.
- **Monolithic one-to-many & LRU safety**: Never evict a session with an in-flight run; session eviction callbacks must never run while holding `_gate` and must never fail/throw into the eviction caller.
- **NativeAOT & SQLite modes**: Use source-generated JSON (`AIJsonUtilities.DefaultOptions` / `JsonSerializerContext`) exclusively; schema version 16 migration must work identically under both `SqliteProviderMode=System` and `Bundled`.
- **Static analysis**: Zero InspectCode warnings, zero `!` null-forgiving operators, `System.Threading.Lock` only, side-effect-free constructors, CodeQL-bounded reads in `AgentObjectFunctions.FetchAsync`.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`Maieutics.Agent.Tests`**:
   - Multi-iteration tool turn test verifying `RecordingChatClient` produces identical transcript, tool correlation, and interrupted-turn truncation on cancellation without `RequestMessages`.
   - `AgentTranscriptCodec` test verifying public projection strips reasoning/raw metadata with zero mutation leakage and identical `RetainedByteCount` without retained `Messages`.
   - `AgentMedia` multi-iteration test with fake `IAgentObjectStore` asserting each referenced blob is opened once per run and non-media runs perform zero message clones.
   - `AgentSubagents` detached child lifecycle test verifying settled detached children release `LinkedCts`/`ChildSession` while `WaitDetachedAsync` still returns the settled result.
2. **`Maieutics.Product.Tests`**:
   - `SqliteTranscriptStore` tests: schema v16 migration (from v15 and fresh DB), read-only open does not issue writes when no `pending` rows exist, `LoadResumableTranscript` skips pre-summary turns and `object://` presentations, `AppendTurn` returns monotonic `seq` with `RETURNING`.
   - `AgentSessionRegistry` / `MaieuticsAgentSessionManager` tests: uncommitted live session `ReadSessionSnapshot` does not open unrelated family DBs; `Fork` loads transcript once; LRU eviction and deletion fire session lifecycle notifications outside locks.
   - `TitledAgentSession` / `SessionTitleService` test verifying title lease acquisition does **not** invoke MCP server lease acquisition or full tool assembly.
   - `ObjectStore` & `AgentObjectFunctions` test verifying oversized object fetch fails with bounded `AgentToolException`.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Agent.Tests/Maieutics.Agent.Tests.csproj
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~Transcript|FullyQualifiedName~Session|FullyQualifiedName~ObjectStore|FullyQualifiedName~Memory|FullyQualifiedName~Config"
dotnet format Maieutics.slnx --verify-no-changes
```
