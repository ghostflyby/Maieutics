# ADR 0017: Terminal Tool Protocol and Session Lifecycle

Status: Accepted

Date: 2026-08-15

Refines: ADR 0003, ADR 0005, and ADR 0011

## Context

The Agent needs a durable interactive terminal to run full-screen programs (vim, less, readline REPLs) whose state
lives in a terminal emulator, not in line-oriented output. The input surface is a sequence of typed characters and key
sequences; the output surface is a two-dimensional character matrix or its diff. The executable must start and supervise
a real PTY child, render its VT output into a screen buffer, and present bounded snapshots to the model. This is the
first concrete shell-like tool and follows the execution-worker boundary reserved by ADR 0005 only in the sense that it
is implemented as executable-owned tool state; it does not introduce a worker process.

## Decision

The executable exposes `terminal_input`, `terminal_run`, `terminal_snapshot`, `terminal_paste`, `terminal_list`,
`terminal_close`, and `terminal_interrupt` as ordinary Microsoft.Extensions.AI functions, gated per
run by the hosted `Shell` capability (ADR 0005 capability registry). Omitting `sessionId` selects a reserved lazy
default session that starts on the first write call (`terminal_input` or `terminal_paste`), running the configured
`Maieutics:Terminal:Shell`; reads and control calls never start a session and fail with `terminal_session_not_found`
when none exists. Sessions are scoped to one Agent session, capture the workspace root as their working directory at
creation, and never share one PTY child.

`terminal_run` starts a PTY session running a caller-selected executable with arguments. Without `timeout` it creates a
persistent interactive session and returns its first frame; with a wall-clock deadline it runs the program as a
one-shot command, returning `completed` with the exit code and final frame when the child exits in time, or `running`
with the session as a live task handle when it is still running at the deadline. The handle is polled and operated
through the same `terminal_snapshot`/`terminal_input`/`terminal_interrupt`/`terminal_close` tools; a one-shot session
never occupies the lazy default slot and counts against `MaxSessionsPerAgent`.

The terminal is composed of three deterministic parts: a PTY child (`Ghostflyby.Pty`, NuGet), a headless VT emulator
(`XTerm.NET` `Terminal`), and an exclusive output pump that decodes the PTY byte stream into the emulator. The pump
owns the emulator; the emulator is the only writer of the screen buffer and is not thread-safe.

## Input protocol

`terminal_input` takes one `input` string whose lines are each one of:

```text
t <text>
x <text>
k <keys>
```

- `t <text>` writes UTF-8 without Enter or escape processing. Only tab is allowed among C0 controls.
- `x <text>` appends one carriage return to the same payload. LF and CRLF separate operations.
  Blank lines are skipped. Errors use the original line numbers. Operations run in order without
  waiting for output between writes.
- `k <keys>` writes a sequence of key tokens, each `[count]<name>` with an optional repeat count from 1 through 10000,
  where `name` is a key from the closed vim-notation table (`<CR>`, `<Esc>`, `<Tab>`, `<S-Tab>`, `<BS>`, `<Del>`,
  `<Space>`, `<Up>`, `<Down>`, `<Left>`, `<Right>`, `<Home>`, `<End>`, `<PageUp>`, `<PageDown>`, `<F1>`-`<F12>`), a
  `C-<letter|[ \ ] ^ _ @]>` C0 control token, or an `M-<letter>`/`A-<letter>` meta token. Unknown tokens fail the whole
  batch. Special keys accept `C-`, `A-`, and `S-` modifiers in any combination.
- The whole input is statically parsed and validated before anything is written, so a syntax error never leaves a
  partially-sent batch. During execution a write failure (child closed) stops at the failing line and reports how many
  lines were sent.

Key sequences are encoded by the emulator's input generator, which tracks terminal mode, so function keys follow
application-cursor-key and keypad modes and `<C-x>` maps to the C0 control byte. A key token's bytes are written
atomically in one write; the ESC prefix of a meta token is never split from its payload so programs with a short
`ttimeoutlen` do not misparse it.

## Output protocol

Each execute, paste, interrupt, and snapshot call returns a screen frame. A frame carries the emulator version, the
matrix dimensions, the cursor, whether the alternate screen is active, and the visible rows.
A full frame replaces the viewport on the first read, resize, buffer switch, explicit request, or
when at least half of the viewport rows have changed within the character budget. Other frames
carry changed rows and the visible cursor row. Both formats report truncation.

The first interactive frame waits for output. A bounded wait allows the screen to go quiet after
startup or input. A quiet screen does not imply process completion. Snapshots optionally wait for
a version newer than `afterVersion`. Diffs refer to `baseVersion` and only model frames advance this
baseline. Full frames include the initial directory and a summary of sandbox grants.

## Termination and failure

- `terminal_interrupt` writes the `\x03` byte through the PTY, which the tty driver turns into SIGINT for the foreground
  process group.
- `terminal_close` and session disposal use the graceful-close ladder: `RequestClose` (SIGHUP / CTRL_CLOSE_EVENT), then
  force kill after a configured grace window, then block until the PTY reaper collects the child.
- The reaper records child exit for both session kinds. A retained session in `completed` state keeps
  its last screen and rejects further writes. A PTY failure can leave the session `faulted`.
  Inspect the screen and close the session before starting another one.
- Closing reports the final state and the exit code or Unix termination signal when available.

## Security

The shell is privileged code execution, not an untrusted-code sandbox: the same position ADR 0011 takes for Deno. The
child starts with an allowlisted environment that excludes model-provider credentials (`InheritParentEnvironment =
false` on the PTY), `TERM=xterm-256color` is set, and the pty environment never inherits the host's secrets. Tool
arguments and model text are untrusted. The input parser validates each payload before writing.
Sessions are bounded per Agent session and frames are size-bounded.

## Failure codes

`terminal_*` tools report expected failures as `AgentToolException` with these codes, surfaced to the model as
`{"status":"error","code":"...","message":"..."}`:

| Code | Meaning |
|---|---|
| `terminal_invalid_arguments` | A required argument is missing or a range check fails (for example `maxCharacters` outside 1..1048576). |
| `terminal_invalid_input` | The `input` batch fails static parsing: an unknown line prefix, a forbidden control byte, an unknown key name, or a count outside 1..10000. Nothing was sent. |
| `terminal_invalid_paste` | Pasted text contains an escape byte or a control character other than tab and newlines. |
| `terminal_session_limit` | The Agent session already owns the configured maximum number of terminal sessions. |
| `terminal_session_not_found` | The named session does not exist; reads and control calls never start a session. |
| `terminal_start_failed` | The PTY child could not be started. |
| `terminal_close_failed` | The session could not be closed cleanly. |
| `terminal_faulted` | The terminal failed to start or lost its PTY. |
| `terminal_session_completed` | The child exited and cannot receive further input. |

## Consequences

- The executable becomes a consumer of two third-party libraries: `Ghostflyby.Pty` (Apache-2.0) and `XTerm.NET`
  (MIT). Both are pure managed code plus P/Invoke on the PTY side; the PTY declares AOT compatibility.
- `terminal_*` tools are hidden unless the selected endpoint resolves the hosted `Shell` capability, so adding the tools
  does not change existing behavior for endpoints that do not claim them.
- The terminal screen is model-visible and never pushed to the notebook; a future presentation path may render a
  screen or diff into the notebook like the Deno REPL presentation router does, but that is separate work.
- The terminal tooling remains executable-owned product code; it does not move into `Maieutics.Agent` or the Jupyter
  libraries.
