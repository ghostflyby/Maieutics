---
title: Plugin authoring
description: Declare and implement an approved plugin worker with the public SDK.
maieutics:
  skill: maieutics-plugin-authoring
  appliesTo:
    capabilities: ["FunctionCalling"]
---

# Plugin authoring

Choose the smallest extension point that fits the task. Use the public
`@maieutics/plugin-sdk` entry point. See [Plugin API reference](plugin-api.md)
(`skill://maieutics-plugin-api`) for the complete manifest schema, capability
catalog, and extension-point reference. A plugin package declares worker modules
and contributions in `maieutics.json`. For example, a workspace-aware system
instruction can use this declaration.

```json
{
  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
  "extensions": { "SystemPrompt": [{ "provider": "main" }] }
}
```

Export the handler from `mod.ts`.

```ts
import { defineExtensionPoint } from "@maieutics/plugin-sdk"

export const instructions = defineExtensionPoint("SystemPrompt", ({ workspaceRoot, runKind }) =>
  workspaceRoot ? [{ name: "paths", content: "Use workspace-relative paths." }] : []
)
```

The provider names the worker entry. Prefer a static declaration for constant
instructions. Keep dynamic content bounded and exclude secrets. Declare only
the capabilities and permissions the handler needs. Type-check the module in
the plugin project, inspect `%plugin list`, then let the user review the
declaration before approval. Use `%plugin revoke` to withdraw access.

## Reading workspace files

Declare `workspace.read` to inspect prompt files, `.agents/` trees, or mounted
projects without a Deno filesystem grant. The kernel resolves each path against
the live workspace snapshot and applies the global workspace read policy;
session-scoped read overrides are not consulted because capability calls carry
no authoritative invocation identity.

```json
{ "capabilities": ["workspace.read"] }
```

```ts
const roots = await capabilities.workspace.getRoots()
const agents = await capabilities.workspace.readText("workspace://local/AGENTS.md")
```

`stat` reports existence and file size; `listEntries` is bounded by depth and
entry count; `readText` returns strict UTF-8 within a bounded byte range.

## Auxiliary model calls, session context, and memory

The kernel exposes bounded helper capabilities so a plugin can summarize,
classify, read recent session context, or manage scoped memory without provider
keys or Deno filesystem grants. Declare exactly the capabilities the handler
uses.

```json
{
  "capabilities": ["model.complete", "session.read", "memory.read", "memory.write"]
}
```

```ts
import { capabilities } from "@maieutics/plugin-sdk"

const metadata = await capabilities.session.getMetadata()
const turns = await capabilities.session.getRecentTurns({ maxTurns: 4 })
const completion = await capabilities.model.complete({
  input: "Summarize the recent work.",
  maxOutputTokens: 256,
})
const notes = await capabilities.memory.list("user")
await capabilities.memory.write("project", { text: "Preserve the migration order." })
```

`model.complete` runs without tools, never mutates the transcript, and is
bounded by the configured per-plugin concurrency, output-token, and time
limits. `session.read` returns metadata and sanitized committed-turn excerpts
for the foreground session or a named `sessionId`, never reasoning blocks,
system prompts, or attachments. `memory.read` lists and finds notes;
`memory.write` creates, replaces, and deletes them. Call options accept a
per-call `timeoutMs`; omit `sessionId` to read the foreground session. Failures
use typed codes such as `model_rate_limited`, `session_not_found`, and
`memory_not_found`.

## Compaction, title, and subagent contributions

Static `CompactionPrompt` entries and worker providers add bounded guidance to
history compaction. The kernel orders them by priority and plugin identity and
falls back to its built-in instructions when no replacement is available.

```json
{
  "extensions": {
    "CompactionPrompt": [
      { "name": "notebook-state", "priority": 10, "content": "Preserve active variable names." }
    ]
  }
}
```

`SessionTitle` worker providers receive sanitized excerpts and return
`{ title }`, or `{ title: null }` to keep the current title. The kernel still
owns title precedence, manual overrides, and revision fencing. `SubagentProfile`
declarations define reusable `agent_spawn` role presets; profiles can only
narrow the parent's tools and budgets, and `maieutics.json` can disable or
override them.

## Tool policy hooks and scoped approvals

An `AgentToolPreInvoke` hook runs before the approval gate and returns `allow`,
`deny`, or `requireApproval`. Declaring the hook in `inspections.agentHooks`
authorizes its worker export; `arguments` are present only with
`inspections.contentReadAll`.

```json
{
  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
  "inspections": { "agentHooks": { "main": ["AgentToolPreInvoke"] } }
}
```

```ts
import { defineExtensionPoint } from "@maieutics/plugin-sdk"

export const policy = defineExtensionPoint("AgentToolPreInvoke", ({ tool }) =>
  tool === "write_text"
    ? { decision: "requireApproval", reason: "Review the write first." }
    : { decision: "allow" }
)
```

The older `{ allow: boolean }` result remains accepted. `requireApproval`
always prompts even when the policy or a remembered `AlwaysAllow` would
otherwise allow the call, and that approval is not remembered for later calls.

Plugin tools can declare a scoped approval key set on `defineTool`; the kernel
hashes the declared argument properties so an always-allow decision applies only
to the same target.

```ts
import { defineTool, schema } from "@maieutics/plugin-sdk"

const edit = defineTool({
  name: "edit_document",
  description: "Edit one document.",
  input: schema.object({ path: schema.string(), text: schema.string() }),
  approvalScope: { keys: ["path"] },
  handler: ({ text }) => ({ edited: text.length }),
})
```

## Prompt templates and submission governance

Static `PromptTemplate` entries define slash macros under `/name`. Interpolation
supports only declared `{{argument}}` placeholders and never evaluates
expressions. A worker `PromptTemplate` provider receives the name, arguments,
session, workspace root, and resolved settings, and returns the expanded text.

```json
{
  "extensions": {
    "PromptTemplate": [
      {
        "name": "review-pr",
        "description": "Review a branch.",
        "arguments": [{ "name": "base", "default": "main" }],
        "template": "Review changes against {{base}}."
      }
    ]
  },
  "inspections": {
    "agentHooks": { "main": ["UserPromptSubmit", "TurnStop"] },
    "userInputRead": true,
    "assistantOutputRead": true
  }
}
```

`UserPromptSubmit` runs once per logical submission before admission and may
`allow` with optional `additionalUserContext` or `deny` with a bounded reason.
Raw `text` is present only with `inspections.userInputRead` or
`inspections.contentReadAll`.

`TurnStop` verifies a finished assistant response and may return `accept` or
`continue` with bounded feedback. Continuations stay inside the same run and
share its model-iteration, tool-call, response-size, and duration budgets;
`MaxTurnStopContinuations` defaults to two and is capped at five. Raw
`assistantText` is present only with `inspections.assistantOutputRead` or
`inspections.contentReadAll`.

`AgentToolPostInvoke` stays observational unless the manifest grants both
`inspections.contentReadAll` and `inspections.toolResultTransform`. Transform
hooks run before oversized results spill to the object store and return
`{ action: "keep" }` or `{ action: "replace", result }`. Declare
`"toolResultTransformFailurePolicy": "failClosed"` to withhold output with a
bounded stub when a required transform fails or times out (the default
`failOpen` keeps the previous valid envelope).

```ts
import { defineExtensionPoint } from "@maieutics/plugin-sdk"

export const verify = defineExtensionPoint("TurnStop", ({ toolsInvoked }) =>
  toolsInvoked.includes("run_tests")
    ? { decision: "accept" }
    : { decision: "continue", feedback: "Run the tests before finishing." }
)
```

## Plugin settings

Declare a bounded JSON Schema in `settingsSchema` and configure values under
`Maieutics:Plugins:Settings:<pluginId>` or the Web/VS Code plugin settings management views.
Schema defaults, enums, numeric bounds, array items, `additionalProperties`, and `writeOnly`
masking are supported; `writeOnly` fields (including objects, enums, arrays, and nested children)
are rendered as empty secret-entry controls and are never displayed from stored values. Clearing
an ordinary optional field removes it on save unless the schema declares a default; empty optional
objects and arrays are saved as empty containers (or re-filled from schema defaults). Leaving a
`writeOnly` field empty preserves the stored secret, and array items with `writeOnly` properties keep
their stored secrets while their non-secret identity fields are unchanged. Write-only arrays expose
an explicit clear control when stored entries may exist.
Legacy `Prompts.Contributors.<pluginId>.Options` values merge over plugin
settings before validation. Resolved `options` reach system, compaction, and
title contributors, prompt templates, submission and stop hooks, tool hooks,
and tool-result transforms. `writeOnly` properties are delivered to the plugin
but omitted from management snapshots and diagnostics.

```json
{
  "settingsSchema": {
    "type": "object",
    "additionalProperties": false,
    "properties": {
      "strictMode": { "type": "boolean", "default": false },
      "maxRetries": { "type": "integer", "minimum": 0, "maximum": 3, "default": 1 },
      "apiToken": { "type": "string", "writeOnly": true }
    }
  }
}
```

## Protecting instruction files

Declare `InstructionSurface` patterns to extend the files that require an
explicit `instructions` allow before the model's edit tools may write them.
Patterns are workspace-relative globs and are additive to the kernel's
`AGENTS.md` and `.agents/` protection.

```json
{
  "extensions": {
    "InstructionSurface": [{ "pattern": "**/TASKS.md" }]
  }
}
```
