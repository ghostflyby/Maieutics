# GUI Agent Core Roadmap

This document defines the target capabilities required for Maieutics to function reliably as a daily-usable GUI coding and general-purpose Agent in both the local browser application (`maieutics --web`) and the VS Code extension.

## 1. Baseline Blockers to Resolve First

Before expanding higher-level features, five concrete baseline issues must be fixed so out-of-the-box workflows succeed without manual configuration workarounds:

1. **Mounted project read/write access**: `WorkspaceHome` places managed workspace links under `<DataRoot>/workspaces/projects/<name>`, which `WorkspaceSnapshot.ToPhysicalPath` resolves to external repository paths. `WorkspacePermissionSurface.ModelToolBaseline` currently grants only `<DataRoot>/workspaces`, causing `workspace_read_forbidden` and `workspace_write_forbidden` on linked projects (and blocking sandboxed writes to those repositories). Baseline read/write grants and sandbox writable mounts must include mounted project roots.
2. **Default `Shell` and `ImageInput` capabilities**: `TerminalFunctions` (`terminal_*`) require `"Shell"` in resolved model capabilities, yet neither `OpenAiChatClientFactory.FormatCapabilities`, `AnthropicChatClientFactory.FormatCapabilities`, nor `CapabilityRegistry.BuiltInVendors` includes `"Shell"`. Likewise, `"ImageInput"` is omitted from `CapabilityRegistry.BuiltInVendors`, silently disabling native image input on default OpenAI and Anthropic profiles.
3. **Incremental streaming updates (`append` vs `upsert`)**: `FrontendConversationView` concatenates full strings on every `text.delta` / `reasoning.delta` and emits `upsert`, forcing the frontend to refetch `/view/content` over HTTP and rebuild projections on every token even though `deno/maieutics-ui/core/runtime.ts` already supports incremental `append`.
4. **Multi-session subagent routing and missing task endpoints**: `SubagentEventBuffer` is a process singleton holding a single `FrontendRunStream`, causing concurrent sessions to overwrite each other's subagent streams. `FrontendHost` also lacks `/v1/agent/sessions/{sid}/tasks*` routes expected by the VS Code client, and `FrontendConversationView` never emits `child-run` rows despite UI support.
5. **Windows sandbox ergonomics**: The absence of a native sandbox launcher under default `Prefer` mode hard-blocks persistent shells and forces non-rememberable single-use prompts for every one-shot command.

## 2. Core GUI Agent Capabilities

### 2.1 Context Compaction & Window Visibility

- **Current state**: `AgentSession.CommitTurn` and `GetCommittedChatMessages` drop oldest turns past `MaxRetainedTurns` (50) or `MaxHistoryBytes` (400 KB), emitting typed `history.trimmed` notifications. Profiles may declare a `ContextWindow`; the session reports estimated usage, and automatic or `/compact` summarization keeps the raw turns in SQLite behind one durable summary turn. See `docs/context-compaction-and-memory.md`.
- **Target**:
  - Track context window capacity per model profile and surface current usage ratio in both Web UI and VS Code conversation headers.
  - Emit a typed `history.compacted` / `history.trimmed` event when history is summarized or truncated.
  - Provide automatic threshold-triggered summarization and an explicit `/compact` (`%session compact`) action that replaces older turns with a durable summary turn while preserving full raw history in SQLite for audit/export.

### 2.2 Persistent Memory & Automatic `AGENTS.md` Loading

- **Current state**: Workspace-root and mounted-project `AGENTS.md` files are discovered and injected through the system-prompt pipeline; nested files are readable on demand through `read_instructions`. `MemoryStore` provides user- and project-scoped persistent notes through prompt injection, dedicated tools, and the `memory://` resource plane, with a Web inspector surface. The write side of `InstructionSurface` is unchanged. See `docs/context-compaction-and-memory.md`.
- **Target**:
  - Automatically discover and inject bounded workspace `AGENTS.md` (and nested directory instructions on demand) through the system prompt pipeline, closing the loop with `InstructionSurface`.
  - Introduce a structured, user-inspectable memory layer (project-scoped and user-scoped notes) exposed via dedicated tools or a virtual resource plane (`memory://`), editable from the GUI inspector.

### 2.3 Turn-Level Workspace Checkpoints & Rollback

- **Current state**: `WorkspaceChangeJournal` remains the single-file review ring (256 entries / 16 MiB), while `WorkspaceCheckpointStore` persists one before-image checkpoint per mutating run: affected files are content-addressed in `ObjectStore`, indexed per session/run in bounded SQLite (`checkpoints.db`), inspectable as a multi-file diff, and restorable as a whole with fail-closed revision checks. A read-only `WorkspaceGitProbe` reports repository cleanliness and affected paths. The REST surface is `/v1/agent/sessions/{sid}/checkpoints`, `.../{checkpointId}`, `.../{checkpointId}/restore`, and `.../workspace/git`; Web and VS Code expose the same review/restore flow.
- **Target**:
  - Back file-change snapshots by `ObjectStore` (content-addressed, deduplicated) and associate change sets with committed `runId` / turn boundaries in SQLite so they survive restarts.
  - Support multi-file turn rollback ("Restore workspace to before this turn") integrated with conversation branching (`POST /v1/agent/sessions/{sid}/fork`).
  - Provide a read-only Git status/diff summary surface in the inspector without exposing raw `.git` directory writes to the model.

### 2.4 Persisted Token, Cache & Cost Accounting

- **Current state**: `RunToolState` sums input, output, total, cached-input, cache-creation, and reasoning counts across a run's model iterations; `AgentTranscriptTurn.Usage` persists them with the committed turn (SQLite schema 9), fork-lineage reads aggregate visible turns, and `FrontendTranscriptMapper` projects per-turn and session totals with a display-only model-priced cost estimate. Web and VS Code headers show session totals, and settled conversation rows show per-turn tokens, cache, and cost with the producing model.
- **Target**:
  - Extend usage records with cached input tokens, cache creation tokens, reasoning tokens, and per-turn totals.
  - Persist usage metadata alongside committed turns in SQLite and project it into conversation views.
  - Render concise per-turn and session-total token/cache/estimated-cost indicators in both `maieutics-web` and `maieutics-vscode`.

### 2.5 Subagent & Task Plane Visibility

- **Current state**: `SubagentEventBuffer` routes child frames to the display owner's session and parent run, so concurrent sessions never collide and nested children ride the top-level stream under their own run ids. `/v1/agent/sessions/{sid}/tasks`, `/tasks/{taskId}`, and `/tasks/{kind}/{id}` serve the task plane over REST, with the typed `404 resource_not_found` and `409 task_ambiguous` answers. `FrontendConversationView` emits one bounded `child-run` row per child, rendered as a collapsible activity card by the shared `maieutics-ui` surface in both Web UI and VS Code. The Web inspector adds a task list with bounded detail and cancel; VS Code keeps its task quick pick over the same endpoints. Subagents default to `MaxDepth = 1`.
- **Target**:
  - Keep task presentation and cancellation on the shared `maieutics-ui` helpers rather than per-host formatting.
  - Settled child activity rows include a bounded final report and token usage without fetching child transcripts.
  - Revisit task retention after a parent run joins its children once task history becomes a product requirement.

### 2.6 Interactive Terminal / PTY Surface

- **Current state**: `/v1/agent/sessions/{sid}/terminals` lists the session-owned terminals, `/terminals/{terminalId}/stream` publishes bounded full-screen frames over a half-duplex WebSocket, and `/terminals/{terminalId}/input`, `/interrupt`, and `/resize` carry viewer writes and dimensions. The Web inspector has a terminal viewer/takeover drawer; VS Code has an integrated pseudoterminal opened by "Attach to Session Terminal". Both show long-running commands live and send input, interrupt, or resize. See `docs/frontend-task-and-terminal-surfaces.md`.
- **Target**:
  - Add bounded scrollback beyond the emulator screen and a user-initiated close for persistent terminals.
  - Keep the terminal stream half-duplex: input, interrupt, and resize stay on REST routes, never on the screen socket.

### 2.7 Provider-Independent Web Fetch & Search Fallback

- **Current state**: A built-in `web_fetch` tool is attached when the active endpoint lacks hosted `WebSearch`. Every hop is resolved, checked against loopback/private/link-local/multicast/cloud-metadata ranges, and pinned for the transport so a redirect or DNS answer change cannot reach a private address; redirects, response bytes, characters, and wall-clock time are bounded. HTML is converted to Markdown with headings, links, and code blocks preserved, text passes through, and binary responses return a safe summary. The fetch fails closed on the session's `net` policy: an empty policy grants nothing, only `AllowAll` or a matching host allowlist admits a target, explicit denials win, and the read-only preset denies by default. It also passes through the normal approval gate. A plugin or MCP `web_search` remains available when hosted search is absent and is suppressed when the endpoint hosts search, so the provider tool is never duplicated.
- **Target**:
  - Keep the local fetch and search fallback bounded and permission-governed as providers add hosted fetch variants.
  - Surface richer fetch diagnostics (content-type and truncation reasons) in the Web and VS Code tool rows when the existing tool events do not carry enough detail.

### 2.8 Conversation & Management UX Parity

- **Current state**: `DELETE /v1/agent/sessions/{sid}` marks a stored session deleted (typed `session_busy` / `session_has_children` conflicts) while keeping its turns readable as a fork's lineage; `POST .../archive` and `POST .../pin` maintain retention metadata; archived sessions are hidden from the default list and both session explorers expose an archived view. Fork-point rows carry the sibling sessions of their boundary, so `maieutics-ui` renders one inline `< 1 / N >` switcher shared by Web and VS Code. Interrupted turns expose a one-click Continue that appends one user turn and replays the canonical transcript. `update_plan` records a bounded session checklist, pushed as `session.updated` and pinned in both conversation headers. The conversation projection emits typed status keys and truncation flags instead of display-language fallbacks. Management surfaces refresh model discovery, mount/unmount projects, reload MCP servers, approve/revoke plugins, and edit permissions.
- **Session lifecycle**: Add `DELETE /v1/agent/sessions/{sid}` (and archive/pin metadata) with confirmation in both Web UI and VS Code `SessionExplorer`.
- **Inline branch navigation**: Render inline `< 1 / N >` sibling-branch switchers at fork points inside `maieutics-ui` so both Web and VS Code share one implementation.
- **Continue interrupted turns**: Add a one-click "Continue" action on `truncated: true` turns.
- **Structured Plan / Todo tracking**: Add a lightweight session-scoped plan/task checklist tool and pinned progress widget in the conversation header.
- **Localization hygiene**: Remove hardcoded Chinese fallback strings from `FrontendConversationView.cs` and emit typed status/placeholder keys localized in `maieutics-ui`.
- **Actionable GUI management**: Upgrade read-only summaries in Web `ManagementPanel` and VS Code status views into interactive controls for model discovery refresh, project mount/unmount, MCP server status/reload, plugin approval/revocation, and permission editing.
