# Context Compaction, Window Visibility, and Persistent Memory

This document records the product decisions behind roadmap sections 2.1 (context compaction and window
visibility) and 2.2 (persistent memory and `AGENTS.md` loading). The change is split by layer: the Agent runtime
owns canonical history and compaction semantics; the executable owns profile configuration, workspace instruction
discovery, the memory store, and the frontend projection.

## Context window tracking

- A model profile may declare `ContextWindow` (tokens) beside its `Source` and `Model`. The value travels on
  `AgentRunProfile.ContextWindow`; a profile without one keeps the previous behavior.
- The Agent runtime estimates usage from the canonical history's UTF-8 JSON bytes as `ceil(bytes / 4)` tokens.
  The estimate is provider-independent on purpose: shipping a tokenizer per provider would couple the Agent
  runtime to provider SDKs, and the value is used for a threshold decision and a UI ratio, not for billing.
- `IAgentSession.GetContextUsage(long? capacityTokens)` exposes the estimate, the profile capacity, and the
  retained turn count. The frontend session description carries it as `context` (`usedTokens`, optional
  `capacityTokens`, optional `ratio`, `retainedTurns`). The Web and VS Code conversation headers render the same
  shared data shape.

## Compaction

- Compaction replaces older complete turns with one durable summary turn. The summary is a normal, replayable
  turn marked `IsSummary`; it starts with a user message carrying the summary and ends with a short assistant
  acknowledgement so every provider sees a well-formed turn.
- The raw replaced turns stay in the transcript store. `LoadTranscript` still returns the full stored history for
  audit and export; `Resume` and `Fork` start the model-visible state at the last stored summary turn.
- `AgentSessionOptions` owns the policy: `AutoCompactionThreshold` (fraction of the context window, or of
  `MaxHistoryBytes` when no window is declared; `0` disables), `CompactionRetainTurns`,
  `CompactionMaxSummaryCharacters`, and `CompactionInputCharacters`.
- Automatic compaction runs inside a run's reservation before its first provider request. A summarization failure
  is not a turn failure: the retained history is still bounded by the existing byte and turn limits.
- `%session compact` (and the `/compact` alias) runs an explicit compaction outside any run. It serializes on the
  same one-mutating-operation gate, acquires one profile lease, and reports the summary outcome as command
  Markdown.
- The SQLite store gained a `summary` column (schema version 8) and a `usage` column (schema version 9). Older databases migrate transactionally; raw
  turns are never deleted by compaction.

## History events

`IAgentSession.SubscribeHistory(IAgentHistoryObserver)` delivers typed `AgentHistoryCompacted` and
`AgentHistoryTrimmed` records. Trimming has two reasons: `evicted` (committed turns left the canonical state) and
`replay` (the current request replays only a suffix because limits or a profile change shrank the window).
Observers are best-effort UI notifications: they run synchronously on the committing thread, and a throwing
observer is ignored so it cannot roll back a committed turn or abort a running one.

The session socket (`GET /v1/agent/sessions/{sid}/events`) forwards these as unsequenced `history.compacted` and
`history.trimmed` frames carrying the refreshed `context` usage. They are not replayable run events; the session
description remains the authoritative state.

## Workspace instructions (`AGENTS.md`)

- `WorkspaceInstructions` reads the workspace-root `AGENTS.md` and every mounted project root's `AGENTS.md` on each
  turn and injects bounded sections through `SystemPromptComposer`, after skills and before memory.
- `read_instructions` reads the `AGENTS.md` chain of a directory and its ancestors on demand; nested files are not
  injected automatically. Reads are bounded, stay inside `workspace://local`, and never follow foreign links.
- The write side is unchanged: `InstructionSurface` still requires an explicit instruction-surface allow, so the
  model can read the guidance it is asked to follow but cannot silently rewrite it.

## Persistent memory

- `MemoryStore` persists one JSON document under the Agent data root. It holds two scopes: `user` (follows the user
  across workspaces) and `project` (keyed by the active workspace root). Notes are bounded to 256 per scope and
  4,000 characters each; writes are atomic (temporary file plus rename).
- Memory is available three ways with one data model: bounded prompt injection (`ComposePromptSection`), dedicated
  tools (`memory_list`, `memory_write`, `memory_delete`), and the read-only `memory://user/<id>` /
  `memory://project/<id>` resource plane with catalog entries.
- The frontend capability `memory` advertises the inspector. The session-addressed routes
  `GET/POST /v1/agent/sessions/{sid}/memory` and `DELETE /v1/agent/sessions/{sid}/memory/{id}?scope=` serve the
  shared wire model; the Web management panel lists, adds, and deletes notes. The VS Code client understands the
  routes but exposes no memory editor in this change.
- A corrupt memory document does not block sessions: the next write replaces it instead of failing a turn.

## Deferred

- The usage ratio is an estimate, not provider-reported input tokens; provider cache/reasoning accounting is a
  separate roadmap item (2.4).
- Compaction preserves the raw history in SQLite but does not yet store a link from the summary to the exact raw
  turn range in the wire projection; consumers can infer it from the stored turn order.
- The VS Code memory inspector and a dedicated inspector tab (rather than the management status section) are
  follow-ups.
