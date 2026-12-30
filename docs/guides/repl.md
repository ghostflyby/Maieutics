---
title: Deno REPL
description: Run TypeScript, call tools, control terminals, inspect tasks and display results in the Deno REPL.
maieutics:
  skill: maieutics-repl
  appliesTo:
    tools: ["repl_execute"]
---

# Deno REPL

Use `repl_execute` for a stateful TypeScript cell. Pass the session ID returned by
`repl_create` to isolate a calculation. Restarting clears bindings. Console output
and the final expression are private to the model.

## Read resources

The host binds `globalThis.maieutics`. Inspect the catalog before reading a URI.
Check the response status and limit how much data you return to the model.

```ts
const api = globalThis.maieutics
const catalog = await api.resources.list()
const response = await api.resources.read("skill://maieutics-workspace")
if (!response.ok) throw new Error(String(response.status))
console.log((await response.text()).slice(0, 800))
```

For a registered resource scheme, `fetch(uri)` reads through the resource bridge.
HTTP requests follow network policy. Use `await api.tools.list()` to inspect
script-callable tool names and JSON input schemas, `api.tools.invoke(name, args)`
to call a tool, and `api.tools.start(name, args)` to observe progress.

The REPL starts with `Deno.cwd()` set to the workspace root. Direct Deno
filesystem operations follow the workspace and mounted-project permission grants
rather than the terminal's `/tmp` write grant; use `api.terminal.run` when a
command needs `/tmp`.

## Tasks and processes

Use `api.model.spawnSubagent(options)` only for authorized delegation. Discover
active `task://` URIs via `api.resources.list()` and track an existing task with
`api.tasks.get(uri)`. A task reference is awaitable and exposes an abort
controller.

Use `api.terminal.run({ executable, args, timeoutSeconds })` for a one-shot
command. The wrapper maps `args` and `timeoutSeconds` to the direct tool's
`argumentsList` and `timeout`. A timeout can leave a live session. Omit it to
start an interactive program. Read `skill://maieutics-terminal` for input,
paste, screen interpretation, sandbox policy and editor examples.

```ts
const terminal = globalThis.maieutics.terminal
const shell = await terminal.run({ executable: "/bin/sh" })
try {
  const result = await terminal.input(shell.sessionId, "x pwd", { full: true })
  const screen = result.settled
    ? result
    : await terminal.snapshot(shell.sessionId, { afterVersion: result.frame.version, full: true })
  console.log(screen.frame.lines)
} finally {
  await terminal.close(shell.sessionId)
}
```

Use explicit executable and argument arrays for `Deno.Command`. With Prefer or
Require sandboxing, `output()` uses the kernel process policy. Respect a denied
operation and request approval through the host when needed. Keep credentials out
of command arguments and displayed results.

## User-visible results

```ts
await Deno.jupyter.display(
  { "text/plain": "Total 42", "text/markdown": "**Total** 42" },
  { raw: true, display_id: "summary" }
)
```

Update the same `display_id` with `update: true`. Use `api.ui.form` for supported
interactive forms and `api.comm` for a cooperating frontend's comm protocol.
Read `skill://maieutics-rendering` before authoring live Vue output.
