---
title: Interactive terminals
description: Run commands, drive full-screen editors, paste text, read screen changes and recover from sandbox or session errors.
maieutics:
  skill: maieutics-terminal
  appliesTo:
    tools: ["terminal_run"]
---

# Interactive terminals

## Choose a session

For an interactive shell, call `terminal_input` directly. This starts the
default shell on first use and reuses it on subsequent calls.

```json
{"input":"x pwd"}
```

Omitting `sessionId` targets `"default"`, normally `/bin/sh` on Unix or
`powershell.exe` on Windows. Input and paste can start it. Reads and
interrupts require an existing session.

Use `terminal_run` with a timeout in seconds for a single command. Pass arguments
as an array. For shell syntax, explicitly launch a shell with a trusted script.

```json
{"executable":"/bin/sh","argumentsList":["-c","pwd && ls"],"timeout":10}
```

The timeout limits how long the call waits. A returned `taskUri` means the
session is retained. Read the task for status, inspect the screen with
`terminal_snapshot` and release the handle with `terminal_close`. A one-shot
that returns without a task URI has already been released.

Omit `timeout` for a persistent editor, shell or REPL. Each `terminal_run`
creates a separate session and leaves the default target unchanged. Pass the
returned `sessionId` to every subsequent call for that program.

## Send text and keys

Each line of `terminal_input.input` describes one operation. The entire batch
is checked before any write. Blank lines are ignored. Operations run in order
without waiting for replies between them.

| Input | Effect |
| --- | --- |
| `t i` | Send the literal letter i without Enter |
| `x pwd` | Send pwd followed by Enter |
| `k <CR>` | Send Enter |
| `k <Esc>` | Send Escape |
| `k <C-c>` | Send Ctrl+C |
| `k 3<Down> <End>` | Move down three times, then send End |

Use `t` for short interactive text. Two consecutive `t` lines concatenate.
Applications can apply completion and indentation. Neither `t` nor `x`
interprets escape sequences. When the next step depends on the result, send
separate calls and check the screen. On a write failure, check `failedLine`
and `executedLines` before retrying. Earlier writes may have taken effect.

Prefer `terminal_paste` for prose, code and multiline text. Check
`frame.bracketedPaste` first. When disabled, the program receives raw text
and newlines can submit commands. The returned `bracketed` flag reports the
mode actually used for the write.

## Edit a file in Vim or Neovim

1. Start the editor with the file path as an argument. Wait for the editor
   screen and address any startup prompt first.
2. From normal mode send `t i` and confirm insert mode. Paste the text with
   `terminal_paste` and inspect the resulting buffer.
3. Send `k <Esc>` separately. Check for completion popups or prompts before
   sending `x :w`. Confirm the save succeeded before sending `x :q`.
4. If the screen looks stale, read a snapshot before sending another Enter.
   A second Enter can act on a different mode.

The application's status line is the best mode indicator. A bar cursor can
suggest insert mode and a block cursor normal mode. Applications control
`cursor.style`. The `cursor.unambiguous` flag describes whether the nearby
text uniquely locates the cursor within its row.

## Interpret results

Input, paste and interrupt wait briefly for an updated screen to go quiet or
for the program to exit. A live session with no update returns `settled=false`.
Even a quiet screen can contain just the shell echo while a command is running.
Look for the expected output or the next prompt before sending more input.

If output is missing or `settled` is false, pass the last `frame.version` as
`afterVersion` to `terminal_snapshot` for another bounded wait. An unchanged
live screen returns `settled=false` when this wait expires. Omit `afterVersion`
for an immediate read. Check `state` and `exitCode` for process completion.

Check `frame.full` on every response. A full frame replaces the previous
viewport. The terminal sends one on the first read, after a resize, when
entering or leaving the alternate screen, and when at least half the viewport
rows change (15 of 30 by default). A repeated cursor row alone does not count.
Check `frame.alternateBuffer` to see which screen is active.

For an incremental frame, apply each row by its `row` number to the screen at
`frame.baseVersion`. Keep the other rows. Request `full=true` if the version
does not match, after context compaction, or whenever the screen is unclear.
Both formats respect `maxCharacters`. If `truncated` is true, request a full
frame with a larger budget before relying on missing rows.

Use `terminal_list` to identify sessions by launch program and state. A
`completed` process has exited. A `faulted` terminal encountered a launch
or PTY problem. Retained sessions still count against `frame.launch.maxSessions`.
Inspect the final frame, call `terminal_close`, then use `terminal_run` to start
again. Closing a live program can terminate it and discard unsaved work.

## Workspace and sandbox

Full frames include `launch.workingDirectory`, the initial OS path of
`workspace://local/`. A shell can change directories later. Inspect
`launch.sandboxed`, `hostRead`, `networkAllowed` and `writeGrants` for the
launch policy. The grants show up to twelve candidate roots. Protected paths,
explicit denials and OS permissions still apply. An operation denied by the
OS can have several causes. Check the target path before retrying.

Prefer workspace paths for durable files. The private temporary directory
and sandboxed terminal state are removed on disposal. Environment policy
controls whether `TMPDIR` and `XDG_STATE_HOME` are supplied. Writable presets
also grant access to the platform's system temporary directories subject to
denials.

If policy permits, request approval for a specific one-shot command using
`outsideSandbox=true` with a timeout. Approved commands outside the sandbox
cannot receive further input. Respect denials. For IDE-backed builds or tests
that depend on dirty documents, use `saveWorkspace=true` on run, input or paste
to require a successful save first.
