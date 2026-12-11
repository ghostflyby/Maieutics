# Context Compaction, Window Visibility, and Persistent Memory

The Agent owns canonical history and compaction. The executable owns model profile configuration,
workspace instruction discovery, memory persistence, and the shared frontend projection.

## Context window

A profile may declare `ContextWindow` in tokens beside `Source` and `Model`. The runtime estimates
context usage as `ceil(UTF-8 JSON bytes / 4)`. The estimate drives threshold compaction and the
conversation header. Provider usage remains the basis for billing estimates.

`IAgentSession.GetContextUsage(long? capacityTokens)` returns the estimated usage, optional
capacity, and retained turn count. Web and VS Code read `context.usedTokens`,
`context.capacityTokens`, `context.ratio`, and `context.retainedTurns` from the session description.

## Compaction and replay

A durable summary is a canonical turn marked `IsSummary`. It starts with the summary in a user
message and ends with an assistant acknowledgement. Compaction replaces a prefix of the replayed
history and keeps the configured tail. The SQLite transcript retains the original turns in commit
order for history, audit, and export.

A summary records exact coverage in `summaryCoverage`. Its `replacedRunIds` identifies the canonical
turns replaced by this operation, including any prior summary in that prefix. `retainedRunIds`
identifies the canonical turns kept after the new summary. The original commit order resolves those
IDs across a fork lineage. A fork before a summary's commit replays the history visible at that
boundary. Resume and forks at or after the summary use the latest summary, its recorded tail, and
subsequent turns. An older summary with unknown exact coverage omits the coverage field. Migrations
preserve the earlier replay semantics for those rows.

Automatic compaction uses `AutoCompactionThreshold` against the configured context window or
`MaxHistoryBytes`. A zero threshold disables automatic compaction. `CompactionRetainTurns`,
`CompactionMaxSummaryCharacters`, and `CompactionInputCharacters` bound replay and summarization.
Automatic compaction runs in the turn's reservation before its first provider request. On
summarization failure the turn continues with the normal history bounds. `%session compact` and
`/compact` use the same mutation reservation, acquire one profile lease, and return a command
summary.

## History events

`IAgentSession.SubscribeHistory(IAgentHistoryObserver)` delivers `AgentHistoryCompacted` and
`AgentHistoryTrimmed`. Trim reason `evicted` means complete turns left retained canonical history.
`replay` means the next request used a smaller suffix. Notification handlers observe committed
history and cannot alter commit or turn outcomes.

The session socket at `GET /v1/agent/sessions/{sid}/events` carries unsequenced `history.compacted`
and `history.trimmed` frames with refreshed context usage. The session description provides the
authoritative usage after reconnect.

## Workspace instructions

The runtime injects bounded sections from the workspace root and each mounted project's `AGENTS.md`
after Skills and before persistent memory. The model can call `read_instructions` for a nested
directory's instruction chain. Reads are scoped to `workspace://local` and exclude foreign links.
Changes to instruction files require an explicit instruction-surface grant.

## Persistent memory

`MemoryStore` saves user and project notes to one JSON document under the Agent data root. User
notes follow the user across workspaces, and project notes follow the active workspace root. Each
scope allows 256 notes and each note allows 4,000 characters. Writes replace the JSON file
atomically. An unreadable memory document is replaced by the next successful write.

The same notes supply bounded prompt context, the `memory_list`, `memory_write`, and `memory_delete`
tools, and the read-only `memory://user/<id>` and `memory://project/<id>` resources.

The `memory` capability advertises the session inspector. The Web inspector's **Persistent memory**
tab and VS Code's **Manage Persistent Memory** command list, add, edit, and delete notes. They use
`GET` and `POST /v1/agent/sessions/{sid}/memory` and
`DELETE /v1/agent/sessions/{sid}/memory/{id}?scope=`.
