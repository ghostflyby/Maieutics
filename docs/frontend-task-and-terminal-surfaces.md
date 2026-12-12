# Frontend Task and Terminal Surfaces

This document records the task-plane and terminal-view surfaces shared by the browser application
(`maieutics-web`) and the VS Code extension (`maieutics-vscode`). Both consume the same versioned
frontend API; the wire shapes live in `Maieutics/Frontend/FrontendWireModels.cs` with
source-generated JSON for the NativeAOT publish path.

## Task plane

<<<<<<< HEAD
The task plane is the session-scoped view of running work a session spawned (ADR 0028, ADR 0030). A
session address is resolved before any task logic runs, so an unknown session is the usual typed
`404 not_found` and another session's task is `403 task_forbidden` on cancel.

| Route                                            | Semantics                                                                                                                                                             |
| ------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GET /v1/agent/sessions/{sid}/tasks`             | Lists the addressed session's live tasks (`terminal` one-shots and `agent` child runs).                                                                               |
| `GET /v1/agent/sessions/{sid}/tasks/{taskId}`    | Reads one fresh task snapshot from its path identifier; unknown is `404 resource_not_found` and an identifier shared by two live authorities is `409 task_ambiguous`. |
| `POST /v1/agent/sessions/{sid}/tasks/{taskId}`   | Cancels one task from its path identifier and answers its terminal snapshot; an already-terminal task answers unchanged (idempotent).                                 |
| `GET /v1/agent/sessions/{sid}/tasks/{kind}/{id}` | Reads one fresh task snapshot by explicit authority and path id; a task that left the plane is `404 resource_not_found`.                                              |
| `POST /v1/agent/sessions/{sid}/tasks/cancel`     | Cancels one task by URI; an already-terminal task answers unchanged (idempotent).                                                                                     |
=======
The task plane is the session-scoped view of live tasks and retained reports (ADR 0028, ADR 0030).
A session address is resolved before any task logic runs, so an unknown session is the usual typed
`404 not_found` and another session's task is `403 task_forbidden` on cancel.

| Route | Semantics |
| --- | --- |
| `GET /v1/agent/sessions/{sid}/tasks` | Lists live tasks first, then retained child reports, up to 256 entries. |
| `GET /v1/agent/sessions/{sid}/tasks/{taskId}` | Reads one fresh task snapshot from its path identifier; unknown is `404 resource_not_found` and an identifier shared by two authorities is `409 task_ambiguous`. |
| `POST /v1/agent/sessions/{sid}/tasks/{taskId}` | Cancels one task from its path identifier and answers its terminal snapshot; an already-terminal task answers unchanged (idempotent). |
| `GET /v1/agent/sessions/{sid}/tasks/{kind}/{id}` | Reads one fresh task snapshot by explicit authority and path id; a task that left the plane is `404 resource_not_found`. |
| `POST /v1/agent/sessions/{sid}/tasks/cancel` | Cancels one task by URI; an already-terminal task answers unchanged (idempotent). |
>>>>>>> 3b414a7c (Retain bounded child reports with visible parent turns and expose session task history)

The `{taskId}` form is the child run id for an `agent` task and the terminal session id for a
`terminal` task. It is resolved inside the addressed session only, so a task owned by another
session is the typed 404 rather than a distinguishable denial; the explicit `{kind}/{id}` route
remains for callers that must be unambiguous.

A committed parent turn retains up to 64 child results, including nested runs. Each result carries
the terminal status, a report preview of up to 2,000 UTF-16 code units, a truncation flag and
available token counts. Retained snapshots carry `historical: true`. Waiting or cancelling returns
the settled snapshot unchanged. A fork sees only the reports of turns in its visible lineage.
Durable reports survive a restart and expire with their stored turn. In-memory sessions retain
up to 256 reports within the retained turns.

`FrontendConversationView` projects each child run into one bounded `child-run` row. The shared
`maieutics-ui` conversation surface renders those rows as collapsible activity cards in both hosts,
so child transcripts never enter the parent conversation and a child's token stream cannot grow or
seal the parent's rows. A settled child activity row includes a bounded final report and token usage. The Web inspector's Tasks tab reuses the shared `ConversationTasks`
component and `core/taskPlane.ts` presentation helpers; VS Code keeps its quick-pick surface over
the same helpers. Task reads are pull-only by design (the plane has no push); the clients refresh on
run/tool lifecycle edges and on explicit demand.

## Terminal plane

A terminal is owned by exactly one Agent session and addressed through that session. The registry
keys terminals by owner session, so a terminal id from another session is indistinguishable from a
missing one and never crosses the session boundary.

| Route                                                            | Semantics                                                                                                             |
| ---------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `GET /v1/agent/sessions/{sid}/terminals`                         | Lists the session's live persistent shells and timed-out one-shots.                                                   |
| `DELETE /v1/agent/sessions/{sid}/terminals/{terminalId}`         | Ends the addressed terminal and answers `204 No Content`.                                                             |
| `GET /v1/agent/sessions/{sid}/terminals/{terminalId}/stream`     | Half-duplex WebSocket of bounded screen frames.                                                                       |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/input`     | Writes viewer text verbatim as UTF-8 and answers the resulting snapshot.                                              |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/interrupt` | Sends the terminal key path's interrupt and answers the resulting snapshot.                                           |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/resize`    | Applies bounded character-cell dimensions to the child's pseudo-terminal and the emulator, and answers a full redraw. |

Read earlier output with `GET /v1/agent/sessions/{sid}/terminals/{terminalId}/scrollback`. It
returns up to 200 lines above the active screen within the snapshot text budget. In Web, select
**Load earlier output**. In VS Code, use **Show Session Terminal Scrollback**. Scrollback lasts for
the lifetime of the terminal.

### Frame model

The first frame of a connection is `terminal.snapshot`. Later redraws use `terminal.frame`. On
terminal end, `terminal.closed` carries the final bounded screen and the exit code when the process
reports one. Each frame carries the session state, exit code, screen dimensions, cursor address and
content window, alternate-buffer flag, and the bounded row set. A frame is a complete bounded
redraw: `TerminalSession.CaptureViewFrame` captures it without touching the snapshot baseline the
model tools diff against, so a viewer and `terminal_*` calls never consume each other's changed
rows.

### Backpressure and replay

The socket is a half-duplex view: the server never reads application input, and input/interrupt stay
on REST routes. Frames are produced only after the previous send completes, so a slow viewer delays
later redraws instead of growing an unbounded queue. A reconnect starts from a fresh bounded
snapshot; there is no unbounded frame log to replay. The socket closes when the client disconnects,
the request is aborted, the host shuts down, or the terminal session ends.

### Cancellation and lifecycle

Ending a terminal or observing its process exit closes the screen stream after delivering the final
frame. The viewer remains attached to the same terminal instance until the stream ends, even if the
registry has released its entry. Natural exits allow a bounded drain of the remaining PTY output.
The addressed session and the terminal's launch policy govern viewer input. A persistent terminal
can receive viewer input after process approval. When approval permits only one-shot execution, the
terminal rejects viewer input (`terminal_input_denied`) and interrupt closes the session.

### Hosts

- **Web**: the inspector's Terminals tab lists the session's terminals and attaches a lightweight
  viewer to the stream. The viewer renders the bounded rows, sends command text on submit, exposes
  an explicit interrupt, and offers separate actions to detach or end the terminal.
- **VS Code**: `maieutics.openTerminal` lists the addressed session's terminals and opens an
  integrated pseudoterminal. Keyboard input is forwarded through the input route; `Ctrl+C` goes
  through the interrupt route, and pseudoterminal dimension changes resize the PTY through the
<<<<<<< HEAD
  resize route when the server advertises it. The viewer is transient. Use **End Session Terminal**
  to stop a terminal independently of its viewer.
=======
  resize route when the server advertises it. The viewer is transient and does not own the
  terminal's lifetime.
>>>>>>> 3b414a7c (Retain bounded child reports with visible parent turns and expose session task history)
