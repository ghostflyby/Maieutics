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
`@maieutics/plugin-sdk` entry point. A plugin package declares worker modules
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
