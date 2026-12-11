# Frontend Task and Terminal Surfaces

This document records the task-plane and terminal-view surfaces shared by the browser application
(`maieutics-web`) and the VS Code extension (`maieutics-vscode`). Both consume the same versioned
frontend API; the wire shapes live in `Maieutics/Frontend/FrontendWireModels.cs` with source-generated
JSON for the NativeAOT publish path.

## Task plane

The task plane is the session-scoped view of running work a session spawned (ADR 0028, ADR 0030).
A session address is resolved before any task logic runs, so an unknown session is the usual typed
`404 not_found` and another session's task is `403 task_forbidden` on cancel.

| Route                                            | Semantics                                                                                                                                                             |
| ------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GET /v1/agent/sessions/{sid}/tasks`             | Lists the addressed session's live tasks (`terminal` one-shots and `agent` child runs).                                                                               |
| `GET /v1/agent/sessions/{sid}/tasks/{taskId}`    | Reads one fresh task snapshot from its path identifier; unknown is `404 resource_not_found` and an identifier shared by two live authorities is `409 task_ambiguous`. |
| `POST /v1/agent/sessions/{sid}/tasks/{taskId}`   | Cancels one task from its path identifier and answers its terminal snapshot; an already-terminal task answers unchanged (idempotent).                                 |
| `GET /v1/agent/sessions/{sid}/tasks/{kind}/{id}` | Reads one fresh task snapshot by explicit authority and path id; a task that left the plane is `404 resource_not_found`.                                              |
| `POST /v1/agent/sessions/{sid}/tasks/cancel`     | Cancels one task by URI; an already-terminal task answers unchanged (idempotent).                                                                                     |

The `{taskId}` form is the child run id for an `agent` task and the terminal session id for a
`terminal` task. It is resolved inside the addressed session only, so a task owned by another session
is the typed 404 rather than a distinguishable denial; the explicit `{kind}/{id}` route remains for
callers that must be unambiguous.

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

| Route                                                            | Semantics                                                                                                             |
| ---------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `GET /v1/agent/sessions/{sid}/terminals`                         | Lists the session's live persistent shells and timed-out one-shots.                                                   |
| `DELETE /v1/agent/sessions/{sid}/terminals/{terminalId}`         | Ends the addressed terminal and answers `204 No Content`.                                                             |
| `GET /v1/agent/sessions/{sid}/terminals/{terminalId}/stream`     | Half-duplex WebSocket of bounded screen frames.                                                                       |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/input`     | Writes viewer text verbatim as UTF-8 and answers the resulting snapshot.                                              |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/interrupt` | Sends the terminal key path's interrupt and answers the resulting snapshot.                                           |
| `POST /v1/agent/sessions/{sid}/terminals/{terminalId}/resize`    | Applies bounded character-cell dimensions to the child's pseudo-terminal and the emulator, and answers a full redraw. |

Read earlier output with `GET /v1/agent/sessions/{sid}/terminals/{terminalId}/scrollback`. It returns
up to 200 lines above the active screen within the snapshot text budget. In Web, select **Load earlier output**.
In VS Code, use **Show Session Terminal Scrollback**. Scrollback lasts for the lifetime of the terminal.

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
checked by the addressed session and by the terminal's launch policy. A persistent terminal can
receive viewer input after process approval. When approval permits only one-shot execution, the
terminal rejects viewer input (`terminal_input_denied`) and interrupt closes the session.

### Hosts

- **Web**: the inspector's Terminals tab lists the session's terminals and attaches a lightweight
  viewer to the stream. The viewer renders the bounded rows, sends command text on submit, exposes an
  explicit interrupt, and offers separate actions to detach or end the terminal.
- **VS Code**: `maieutics.openTerminal` lists the addressed session's terminals and opens an
  integrated pseudoterminal. Keyboard input is forwarded through the input route; `Ctrl+C` goes
  through the interrupt route, and pseudoterminal dimension changes resize the PTY through the
  resize route when the server advertises it. The viewer is transient. Use **End Session Terminal**
  to stop a terminal independently of its viewer.

## Deferred

- Task transcripts or reports after a parent run joins its children; the plane stays bounded to live
  tasks and preview detail.

## Change map

| Change                                                   | Files                                                                                                                                                                                                      |
| -------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Terminal stream, list, input, interrupt, and wire models | `Maieutics/Execution/TerminalSession.cs`, `TerminalRegistry.cs`, `Maieutics/Frontend/FrontendHost.cs`, `FrontendWireModels.cs`, `Maieutics.Product.Tests/FrontendTerminalViewTests.cs`                     |
| Shared task presentation and Web task/terminal surfaces  | `deno/maieutics-ui/core/taskPlane.ts`, `deno/maieutics-ui/vue/ConversationTasks.vue`, `deno/maieutics-web/session.ts`, `application.ts`, `components/InspectorDrawer.vue`, `components/TerminalDrawer.vue` |
| VS Code pseudoterminal                                   | `deno/maieutics-vscode/terminalView.ts`, `terminalScreen.ts`, `client.ts`, `extension.ts`, `package.json`                                                                                                  |
