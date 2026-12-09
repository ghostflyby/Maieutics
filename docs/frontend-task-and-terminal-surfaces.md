# Frontend Task and Terminal Surfaces

This document records the task-plane and terminal-view surfaces shared by the browser application
(`maieutics-web`) and the VS Code extension (`maieutics-vscode`). Both consume the same versioned
frontend API; the wire shapes live in `Maieutics/Frontend/FrontendWireModels.cs` with source-generated
JSON for the NativeAOT publish path.

## Task plane

The task plane is the session-scoped view of running work a session spawned (ADR 0028, ADR 0030).
A session address is resolved before any task logic runs, so an unknown session is the usual typed
`404 not_found` and another session's task is `403 task_forbidden` on cancel.

| Route | Semantics |
| --- | --- |
| `GET /v1/agent/sessions/{sid}/tasks` | Lists the addressed session's live tasks (`terminal` one-shots and `agent` child runs). |
| `GET /v1/agent/sessions/{sid}/tasks/{kind}/{id}` | Reads one fresh task snapshot; a task that left the plane is `404 resource_not_found`. |
| `POST /v1/agent/sessions/{sid}/tasks/cancel` | Cancels one task by URI; an already-terminal task answers unchanged (idempotent). |

`FrontendConversationView` projects each child run into one bounded `child-run` row. The shared
`maieutics-ui` conversation surface renders those rows as collapsible activity cards in both hosts, so
child transcripts never enter the parent conversation and a child's token stream cannot grow or seal
the parent's rows. The Web inspector's Tasks tab reuses the shared `ConversationTasks` component and
`core/taskPlane.ts` presentation helpers; VS Code keeps its quick-pick surface over the same helpers.
Task reads are pull-only by design (the plane has no push); the clients refresh on run/tool lifecycle
edges and on explicit demand.

## Terminal plane

A terminal is owned by exactly one Agent session and addressed through that session. The registry
keys terminals by owner session, so a terminal id from another session is indistinguishable from a
missing one and never crosses the session boundary.

| Route | Semantics |
| --- | --- |
| `GET /v1/agent/sessions/{sid}/terminals` | Lists the session's live persistent shells and timed-out one-shots. |
| `GET /v1/agent/sessions/{sid}/terminals/{terminalId}/stream` | Half-duplex WebSocket of bounded screen frames. |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/input` | Writes viewer text verbatim as UTF-8 and answers the resulting snapshot. |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/interrupt` | Sends the terminal key path's interrupt and answers the resulting snapshot. |

### Frame model

The first frame of a connection is `terminal.snapshot`; later redraws are `terminal.frame`; a session
that left the registry ends with `terminal.closed`. Each frame carries the session state, exit code,
screen dimensions, cursor address and content window, alternate-buffer flag, and the bounded row set.
A frame is a complete bounded redraw: `TerminalSession.CaptureViewFrame` captures it without touching
the snapshot baseline the model tools diff against, so a viewer and `terminal_*` calls never consume
each other's changed rows.

### Backpressure and replay

The socket is a half-duplex view: the server never reads application input, and input/interrupt stay
on REST routes. Frames are produced only after the previous send completes, so a slow viewer delays
later redraws instead of growing an unbounded queue. A reconnect starts from a fresh bounded snapshot;
there is no unbounded frame log to replay. The socket closes when the client disconnects, the request
is aborted, the host shuts down, or the terminal session ends.

### Cancellation and lifecycle

Closing a terminal session publishes its final state and then a `terminal.closed` frame. A one-shot
that completes and leaves the registry ends the stream the same way. Viewer input is authorization
checked by the addressed session and by the terminal's own launch policy; a command approved to run
outside the sandbox rejects subsequent viewer input (`terminal_input_denied`). Interrupt uses the same
key encoding as the model's terminal tools, so an approved-outside-sandbox session is closed rather
than receiving synthesized input.

### Hosts

- **Web**: the inspector's Terminals tab lists the session's terminals and attaches a lightweight
  viewer to the stream. The viewer renders the bounded rows, sends command text on submit, exposes an
  explicit interrupt, and can detach without closing the PTY.
- **VS Code**: `maieutics.openTerminal` lists the addressed session's terminals and opens an
  integrated pseudoterminal. Keyboard input is forwarded through the input route; `Ctrl+C` is written
  as the interrupt byte the PTY's line discipline expects. The viewer is transient and does not own
  the terminal's lifetime.

## Deferred

- PTY resize (the kernel owns a fixed size in this version).
- Scrollback beyond the emulator's screen; the frame is the current screen only.
- A user-initiated close for persistent terminals; the model's `terminal_close` and the task cancel
  endpoint remain the close surfaces.
- Task transcripts or reports after a parent run joins its children; the plane stays bounded to live
  tasks and preview detail.

## Change map

| Change | Files |
| --- | --- |
| Terminal stream, list, input, interrupt, and wire models | `Maieutics/Execution/TerminalSession.cs`, `TerminalRegistry.cs`, `Maieutics/Frontend/FrontendHost.cs`, `FrontendWireModels.cs`, `Maieutics.Product.Tests/FrontendTerminalViewTests.cs` |
| Shared task presentation and Web task/terminal surfaces | `deno/maieutics-ui/core/taskPlane.ts`, `deno/maieutics-ui/vue/ConversationTasks.vue`, `deno/maieutics-web/session.ts`, `application.ts`, `components/InspectorDrawer.vue`, `components/TerminalDrawer.vue` |
| VS Code pseudoterminal | `deno/maieutics-vscode/terminalView.ts`, `terminalScreen.ts`, `client.ts`, `extension.ts`, `package.json` |
