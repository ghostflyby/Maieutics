# GUI Agent Core Roadmap

Maieutics provides a GUI agent for coding and general-purpose work in the local browser application (`maieutics --web`) and the VS Code extension. Both hosts expose the same session, conversation, tool, and management capabilities through the shared frontend API.

## 1. Workspace and Model Inputs

- The workspace and its managed `projects/<name>` mounts resolve to their physical roots. Default workspace permissions authorize reads and workspace-scoped writes on mounted projects. The process sandbox includes the permitted physical roots.
- Local `terminal_*` tools use the kernel's Shell capability. Default profiles surface the supported local tools and native image inputs. Native provider features follow the resolved profile capabilities.
- Streaming text and reasoning update their open conversation blocks through incremental `append` operations. Clients update the affected row as deltas arrive.
- The execution sandbox reports launcher availability. When an OS launcher is unavailable in `Prefer` mode, shell execution uses scoped approval. See [Permissions & Sandbox Model](permissions-and-sandbox.md).

## 2. Core GUI Agent Capabilities

### 2.1 Context Compaction & Window Visibility

A model profile declares its context window. Conversation headers show the shared estimated usage and capacity. History limits are reflected in typed `history.trimmed` events. Automatic threshold compaction and the explicit `/compact` and `%session compact` actions create a durable summary and emit `history.compacted`. Raw turns remain available in SQLite, and Resume and Fork restore the summary and the retained suffix at the applicable boundary.

### 2.2 Persistent Memory & Automatic `AGENTS.md` Loading

The prompt includes bounded instructions from the workspace root and mounted projects. `read_instructions` resolves nested instructions on demand. The instruction surface protects guidance from unapproved edits. Persistent notes have user and project scopes and are available through the memory tools, `memory://`, and editable inspectors in both hosts. See [Context Compaction, Window Visibility, and Persistent Memory](context-compaction-and-memory.md).

### 2.3 Turn-Level Workspace Checkpoints & Rollback

A checkpoint records before-images for a mutating run. `ObjectStore` deduplicates content and SQLite associates each checkpoint with the corresponding session and committed run. Both hosts show multi-file diffs and offer whole-checkpoint restoration. Forking from a turn can restore the workspace to the state before that turn after validating the revision of every affected path.

The workspace inspector exposes read-only Git status and diff summaries. The model's file editing surface protects repository metadata. Session-addressed routes expose checkpoint listing, detail, restore, and workspace Git status.

### 2.4 Persisted Token, Cache & Cost Accounting

The committed transcript stores per-turn provider usage, including input, output, cached input, cache creation, and reasoning tokens. Aggregates follow the visible fork lineage. Conversation rows show the producing model, per-turn usage, and estimated cost. Both conversation headers show session totals.

### 2.5 Subagent & Task Plane Visibility

Child events are scoped to their display owner's session and parent run. Nested child runs retain their own identifiers. Subagents use a default maximum depth of one. The conversation projects bounded `child-run` cards with settled reports and usage. Both hosts use shared task formatting and cancellation semantics.

Session-addressed task list and detail routes expose active tasks and retained terminal task summaries. An unknown task returns `resource_not_found`. An ambiguous identifier returns `task_ambiguous`, and callers can address the task by its explicit authority and ID. See [Frontend Task and Terminal Surfaces](frontend-task-and-terminal-surfaces.md).

### 2.6 Interactive Terminal / PTY Surface

The terminal inspector in Web and the integrated pseudoterminal in VS Code show the session's live output. Both support input, interrupt, bounded scrollback, and separate actions to detach a viewer or end its terminal. Screen frames travel over a half-duplex WebSocket. Mutations use session-addressed REST routes. The closing frame includes the final screen and the reported process exit code. See [Frontend Task and Terminal Surfaces](frontend-task-and-terminal-surfaces.md).

### 2.7 Provider-Independent Web Fetch & Search Fallback

A provider's resolved capabilities control hosted tools. When hosted search is unavailable, the session can expose built-in `web_fetch` and a connected plugin or MCP search tool. The model sees one search surface.

The fetch tool applies the session's network and approval policies. Each redirect is reauthorized. The connection is pinned to an approved address, and fetches block private and metadata ranges. Redirects, duration, bytes, and characters are bounded. HTML becomes Markdown, text passes through, and binary responses produce a summary. Tool rows display the media type and truncation reason. See [Model Providers, Built-In Tools & Capability Probing](providers-tools-and-probing.md).

### 2.8 Conversation & Management UX Parity

- Session explorers support archive, pin, confirmed delete, and browsing archived sessions. A running session or session with children returns a typed deletion conflict. Forks retain access to their lineage.
- Inline sibling navigation uses a shared branch switcher. Continue appends a user turn and replays the canonical transcript for an interrupted response.
- `update_plan` maintains a bounded session checklist, shown in both conversation headers.
- Conversation projections carry typed status keys and truncation flags. Both hosts localize the shared presentation.
- Management tools refresh model discovery, mount or unmount projects, show and reload MCP servers, approve or revoke plugins, and edit session permissions.
