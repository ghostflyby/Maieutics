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

export const instructions = defineExtensionPoint("SystemPrompt", ({ workspaceRoot }) =>
  workspaceRoot ? [{ name: "paths", content: "Use workspace-relative paths." }] : []
)
```

The provider names the worker entry. Prefer a static declaration for constant
instructions. Keep dynamic content bounded and exclude secrets. Declare only
the capabilities and permissions the handler needs. Type-check the module in
the plugin project, inspect `%plugin list`, then let the user review the
declaration before approval. Use `%plugin revoke` to withdraw access.
