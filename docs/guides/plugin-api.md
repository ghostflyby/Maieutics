---
title: Plugin API reference
description: Complete manifest schema, capability catalog, extension points, tool definitions, and host configuration for Maieutics plugins.
maieutics:
  skill: maieutics-plugin-api
  appliesTo:
    capabilities: ["FunctionCalling"]
---

# Plugin API reference

This reference documents the complete public plugin contract supported by the Maieutics kernel and `@maieutics/plugin-sdk`. For a task-oriented quickstart, see [Plugin authoring](plugin-authoring.md). For generated TypeScript symbol documentation, open **Plugin SDK API** in the site navigation (or consult `llms-plugin-sdk.txt`).

---

## 1. Package layout and lifecycle

A Maieutics plugin is a directory containing a `maieutics.json` manifest and an optional `deno.json` package file.

- **`maieutics.json`** (authoritative plugin declaration): declares worker entrypoints, data entrypoints (`mcp`, `ui`), `ssrFragments`, `frontendActors`, `actorRequester`, `capabilities`, `extensions`, `inspections`, `settingsSchema`, `toolResultTransformFailurePolicy`, `triggers`, `dependencies`, and `isolation`.
- **`deno.json`** (package metadata and Deno runtime permissions): declares `name`, `imports`, and `permissions.default` (`env`, `net`, `read`, `write`, `run`, `ffi`, `sys`, `import`). Exports in `deno.json` never start workers; only `maieutics.json` entrypoints do.
- **Namespace**: Third-party plugin directory names cannot use the reserved `builtin:` prefix. Built-in plugins materialized by the kernel carry `builtin:<id>` identifiers (`builtin:agents-md`, `builtin:output-target`, `builtin:compaction`, `builtin:session-title`, `builtin:subagent-profiles`).
- **Approval & fingerprinting**: Every non-empty declaration enters `PluginDeclarationFingerprint`. Third-party plugins start in `PendingApproval` until approved via `%plugin approve <id>` (or the management UI). Any declaration change — including entrypoints, dependencies, isolation, `ssrFragments`, `frontendActors`, `actorRequester`, capabilities, extensions, inspections, `settingsSchema`, `toolResultTransformFailurePolicy`, triggers, MCP servers, and Deno permissions — changes the fingerprint and requires re-approval. Use `%plugin list`, `%plugin review <id>`, and `%plugin revoke <id>` to inspect or withdraw access.

---

## 2. Manifest schema (`maieutics.json`)

```json
{
  "entrypoints": {
    "worker": {
      "main": ["./mod.ts"]
    },
    "mcp": "./mcp.json",
    "ui": "./ui.json"
  },
  "capabilities": [
    "workspace.read",
    "model.complete",
    "session.read",
    "memory.read",
    "memory.write"
  ],
  "extensions": {
    "SystemPrompt": [{ "provider": "main" }],
    "CompactionPrompt": [{ "name": "default", "priority": 0, "content": "..." }],
    "SessionTitle": [{ "provider": "main" }],
    "SubagentProfile": [{ "name": "researcher", "description": "...", "instructions": "..." }],
    "InstructionSurface": [{ "pattern": "**/TASKS.md" }],
    "PermissionProfile": {
      "toolchain": { "platforms": ["macos", "linux"], "write": { "allow": ["${env.TOOL_CACHE:-${var.cacheDir}/tool}"] } },
      "compiler": "./permissions/compiler.json",
      "build": ["./permissions/cache.json", "./permissions/services.json"]
    }
  },
  "inspections": {
    "agentHooks": {
      "main": ["AgentToolPreInvoke", "AgentToolPostInvoke", "UserPromptSubmit", "TurnStop", "SessionLifecycle"]
    },
    "contentReadAll": false,
    "userInputRead": false,
    "assistantOutputRead": false,
    "toolResultTransform": false,
    "turnStopSubagents": false
  },
  "toolResultTransformFailurePolicy": "failOpen",
  "settingsSchema": {
    "type": "object",
    "properties": {
      "mode": { "type": "string", "enum": ["fast", "careful"], "default": "careful" },
      "apiKey": { "type": "string", "writeOnly": true }
    },
    "additionalProperties": false
  },
  "dependencies": [],
  "ssrFragments": {
    "card": "./ui/card.vue"
  },
  "frontendActors": {
    "math": { "worker": "main", "actor": "math" }
  },
  "actorRequester": "main",
  "isolation": "worker",
  "triggers": []
}
```

### Top-level fields

| Field | Type | Purpose |
| --- | --- | --- |
| `entrypoints.worker` | `Record<string, string[]>` | Maps export group names (e.g., `"main"`) to relative TypeScript module paths run inside isolated Deno workers. |
| `entrypoints.<data>` | `string` | Relative path to a kernel-parsed JSON data file. Supported data entry names: `mcp`, `ui`. |
| `capabilities` | `string[]` | Deny-by-default kernel capabilities requested by this plugin (must be listed in the capability catalog below). |
| `extensions` | `Record<string, object[]>` | Declarative contributions and worker-provider registrations keyed by contribution kind. |
| `inspections.agentHooks` | `Record<string, string[]>` | Explicitly authorizes worker exports to receive `AgentToolPreInvoke`, `AgentToolPostInvoke`, `UserPromptSubmit`, `TurnStop`, or `SessionLifecycle`. PromptTemplate providers are declared through `extensions.PromptTemplate` and are not in this map. |
| `inspections.contentReadAll` | `boolean` | Broad conversation/tool content read grant (implies the specific text grants); required alongside `toolResultTransform` for result transformation. |
| `inspections.userInputRead` | `boolean` | Allows `UserPromptSubmit` to receive raw user `text` (otherwise the text field is omitted). |
| `inspections.assistantOutputRead` | `boolean` | Allows `TurnStop` to receive bounded `assistantText` and presenters/hooks to read assistant output. |
| `inspections.toolResultTransform` | `boolean` | Opts an approved `AgentToolPostInvoke` hook into returning validated replaced tool-result envelopes; also requires `contentReadAll` and `agentHooks`. |
| `inspections.turnStopSubagents` | `boolean` | Also delivers `TurnStop` verification to child (subagent) runs; off by default so root-only hooks do not observe child content. |
| `toolResultTransformFailurePolicy` | `"failOpen" \| "failClosed"` | Per-plugin transform failure handling. `failOpen` (default) keeps the last valid envelope; `failClosed` replaces output with a bounded status-preserving withheld envelope. |
| `settingsSchema` | `object` | Optional bounded JSON Schema subset for declarative plugin settings: object/array/string/number/integer/boolean/null, properties, required, additionalProperties, items, default, enum, minimum, maximum, maxLength, description, title, writeOnly. Defaults fill missing keys, invalid settings fall back with diagnostics, and `writeOnly` values stay available to the worker but are masked from management/status snapshots. |
| `dependencies` | `string[]` | Declared plugin package dependencies for cross-plugin Actor/service interop. |
| `ssrFragments` | `Record<string, string>` | Named SSR Vue components at plugin-root-relative paths. The host exposes only declared files, for approved plugins, and includes the declaration in the approval fingerprint. |
| `frontendActors` | `Record<string, { worker?: string; actor: string }>` | Named frontend-accessible Actor endpoints (max 16/plugin, lowercase ASCII names) relayed by Kestrel over binary WebSocket frames to the specified worker's `defineActor` export. `worker` defaults to the sole worker for single-worker plugins and must name a declared worker export. Reviewed in `%plugin review` and included in `PluginDeclarationFingerprint`. |
| `actorRequester` | `string` | Worker export name that dispatches fragment Actor calls for a multi-worker plugin. Must name a declared worker export; joins the approval review and fingerprint. Single-worker plugins default to their sole worker. |
| `isolation` | `string` | Worker isolation mode. |
| `triggers` | `object[]` | Declarative activation triggers. |

### `deno.json` permission grants

Workers default to **zero** Deno permissions. To request OS permissions, declare `permissions.default` in `deno.json` (`env`, `net`, `read`, `write`, `run`, `ffi`, `sys`, `import`), each as a boolean or string array. Prefer kernel capabilities (`workspace.read`, `model.complete`, `session.read`, `memory.read`/`memory.write`) over raw OS grants whenever possible.

---

## 3. Kernel capability catalog

All capabilities are invoked via `capabilities.*` (or `callCapability`) from `@maieutics/plugin-sdk`, gated twice by the kernel (catalog membership + approved manifest declaration), and never carry caller-spoofable identity.

| Capability | SDK Helper | Bounds & Invariants | Typed Error Codes |
| --- | --- | --- | --- |
| `workspace.read` | `capabilities.workspace.getRoots()`, `stat(uri)`, `listEntries(uri, opts?)`, `readText(uri, opts?)` | Read-only against live `WorkspaceSnapshot` and global workspace read policy; no Deno `--allow-read` required. Strict UTF-8, bounded bytes/depth/entries. | `workspace_invalid_arguments`, `workspace_read_forbidden`, `workspace_not_found`, `workspace_not_directory`, `workspace_not_file`, `workspace_not_regular_file`, `workspace_file_too_large`, `workspace_invalid_utf8`, `workspace_read_failed` |
| `model.complete` | `capabilities.model.complete(request, opts?)` | Bounded tool-free (`ChatToolMode.None`) auxiliary completion; never mutates canonical transcript; disposes profile lease in `finally`. Hard ceilings: `input` ≤ 32,768 chars, `systemPrompt` ≤ 8,192 chars, `maxOutputTokens` clamped to `1..2048` (default 256), response ≤ 32,768 chars, timeout default 15s (max 30s; SDK outer default 35s), per-plugin concurrency default 2 (max 16). | `model_invalid_arguments`, `model_profile_unknown`, `model_unavailable`, `model_rate_limited`, `model_timeout` |
| `session.read` | `capabilities.session.getMetadata(opts?)`, `getRecentTurns(opts?)` | Read-only projection over committed turns (foreground session when `sessionId` omitted). Strips reasoning blocks, system prompts, binary attachments, and tool payloads. `maxTurns` default 6 (max 16); `maxCharacters` default 16,384 (max 32,768). | `session_invalid_arguments`, `session_not_found`, `session_unavailable` |
| `memory.read` | `capabilities.memory.list(scope, opts?)`, `find(scope, id, opts?)` | Reads `"user"` or `"project"` notes from `MemoryStore`. | `memory_invalid_arguments`, `memory_not_found`, `memory_unavailable` |
| `memory.write` | `capabilities.memory.write(scope, input, opts?)`, `delete(scope, id, opts?)` | Atomic create/replace/delete in `"user"` or `"project"` scope (`MaximumNotesPerScope = 256`, `MaximumNoteCharacters = 4,000`). | `memory_invalid_arguments`, `memory_limit_reached`, `memory_not_found`, `memory_unavailable` |
| `ide.query` | `capabilities.ide.query(tool, args, opts?)` | Whitelisted read-only IDE tools (diagnostics, hover, navigation, document/workspace symbols, code actions, IDE FS read/list/search). Write tools are unreachable. | `invalid_capability_invoke`, `capability_unavailable` |
| `tools.invoke` | `capabilities.tools.invoke(tool, args, opts?)` | Invokes script-callable kernel tools through the control registry. | `invalid_capability_invoke`, `capability_unavailable` |
| `ui.models` | `capabilities.ui.*` / `callCapability("ui.models", frame)` | Pushes versioned `maieutics.form` comm frames (`open` / `message` / `close`) into the active session comm plane. | `invalid_capability_invoke`, `ui_frame_rejected`, `capability_unavailable` |
| `skills.publish` | `callCapability("skills.publish", skills)` | Atomically replaces the plugin's runtime-published skill entries (`{ name, description, body? }[]`). | `invalid_capability_invoke`, `capability_unavailable` |
| `permissions.publish` | `capabilities.permissions.publish(names, options)` | Replaces the plugin's active dynamic permission set names in one workspace. An empty array withdraws them. | `invalid_capability_invoke` |

Common kernel/host capability error codes include `capability_unknown`, `capability_denied`, `capability_timeout`, `capability_unavailable`, `capability_overloaded`, `capability_failed`, and `invalid_capability_invoke`.

### Publishing permission profiles

Declare `permissions.publish` and mark the sets your worker controls with `"dynamic": true`.
All fragments of one named set must agree on this flag. A static set remains active
independently of publications while the plugin is enabled and approved.

```json
{
  "capabilities": ["permissions.publish"],
  "entrypoints": { "worker": { "main": ["./mod.ts"] } },
  "extensions": {
    "PermissionProfile": {
      "compiler": {
        "dynamic": true,
        "write": { "allow": ["${var.cacheDir}/compiler"] }
      }
    }
  }
}
```

Publish only names from your approved declaration. The following calls activate
and withdraw the compiler set for the workspace bound to the session.

```ts
await capabilities.permissions.publish(["compiler"], { sessionId });
await capabilities.permissions.publish([], { sessionId });
```

You can also address a registered workspace by `workspaceRoot`. Only a worker
in a workspace overlay can omit the target. A worker cannot publish into another
overlay. An invalid replacement leaves the previous selection intact. Reload,
disablement, approval revocation and host disconnect clear the selection.
New processes use the updated policy. Running terminals retain their launch policy.

---

## 4. Extension points and contribution kinds

Register worker extension points with `defineExtensionPoint(kind, handler)` (or `defineTool` / `defineChatProvider`) from `@maieutics/plugin-sdk`.

### 4.1 Prompts, compaction, titles, and subagents

| Contribution / Extension Point | Form | Summary & Bounds |
| --- | --- | --- |
| `SystemPrompt` | Static manifest entries or worker provider (`{ "provider": "main" }`) | Contributes segmented system instructions (`phase`, `priority`, `name`, `content`) to `PromptOrchestrator`. |
| `PromptTemplate` | Static entries (`{ name, description?, arguments?, template }`) or named worker providers (`{ name, description?, arguments?, provider }`). Provider `provider` must name a declared worker export. | Expands `/name` submissions into plain user text. Static templates interpolate declared `{{argument}}` placeholders; providers receive `PromptTemplateInvokePayload` (`name`, resolved `arguments`, `sessionId`, `workspaceRoot`, `options`) and return `{ text }` or a string. Both forms expose `name`/`description`/`arguments` in `/v1/prompts` (commands stay in `/v1/agent/complete`); non-matching `/word` text stays ordinary user text. Precedence for duplicate names: workspace (non-built-in) plugin > built-in plugin > ordinal plugin id. |
| `CompactionPrompt` | Static entries (`{ name, content, priority? }`) or worker provider (`{ provider, priority? }`) | Contributes bounded history-compaction directives (max 8 entries, 4,096 chars/entry, 8,192 chars/plugin, 5s wait budget). Receives `CompactionPromptContext` (`workspaceRoot`, `trigger` (`"auto"` / `"command"` / host reason), `turnCount`, `cutoffTurns`, `retainedTurns`, `maxSummaryCharacters`, `options` with the resolved plugin settings). |
| `SessionTitle` | Worker provider (`extensions.SessionTitle: [{ "provider": "main" }]`) | Receives `SessionTitleContext` (`initialRequest`, `latestAnswer`, `currentTitle`, `profile?`, `options` with the resolved plugin settings) and returns `{ title: string | null }`. Kernel normalizes title (single line, ≤ 80 chars) and owns `ControlRevision` fencing. |
| `SubagentProfile` | Static manifest entries only (no worker required, max 16/plugin) | Declares reusable `agent_spawn` presets (`name`, `description` ≤ 512 chars, `instructions` ≤ 8,192 chars, optional `tools`/`excludeTools` ≤ 64 names, `maxTurnDurationSeconds` `1..3600`, `maxDepth` `0..8`). Strictly monotonic narrowing against parent tools, depth, and duration. |
| `InstructionSurface` | Static manifest entries (`{ "pattern": "<glob>" }`) | Additive workspace-relative glob patterns protected alongside built-in `AGENTS.md` and `.agents/` rules. |

### 4.2 Tools, hooks, and lifecycle governance

| Extension Point | Authorization | Contract |
| --- | --- | --- |
| `Tool` | `defineTool(...)` export | Model-callable tool with JSON Schema input validation (`schema.*`), timeout (`1s..10m`, default `120s`), MCP-style `annotations` (`readOnly`, `destructive`, `idempotent`, `openWorld`, `title`), optional `approvalScope: { keys: string[] }` (1–8 unique ASCII keys, 1–64 chars each), and `AbortSignal` cancellation on `context.signal`. |
| `AgentToolPreInvoke` | `inspections.agentHooks` | Runs **before** the approval gate. Returns `{ decision: "allow" | "deny" | "requireApproval", reason? }` (backward-compatible with `{ allow: boolean, reason? }`). Monotonic: `allow` never weakens kernel approval; `requireApproval` bypasses prior `AlwaysAllow` and cannot be remembered; `deny` rejects immediately as `tool_denied`; stale/revoked hooks are skipped. |
| `AgentToolPostInvoke` | `inspections.agentHooks` | Observational hook invoked after tool execution (`event: "tool.after"`, `status`, optional `result` when `contentReadAll: true`). 5s budget. With `inspections.contentReadAll` **and** `inspections.toolResultTransform` it may return `{ action: "replace", result, note? }`; the chain runs before object-store spillover, validates every hop against the previous valid envelope (status, object/media identities, embedded object URIs), and supports `toolResultTransformFailurePolicy`. |
| `UserPromptSubmit` | `inspections.agentHooks` (text needs `userInputRead` or `contentReadAll`) | Receives `submissionId`, `sessionId`, `templateName`, `attachmentCount`, `workspaceRoot`, `options`, and optional raw `text`. Returns `{ decision: "allow" | "deny", reason?, additionalUserContext? }`. Evaluated once per cached submission generation/session with a 5s budget; `deny` rejects the submission with `submission_denied`, additional context is bounded, and hook text reads only happen with the explicit grant. |
| `TurnStop` | `inspections.agentHooks` (assistant text needs `assistantOutputRead` or `contentReadAll`; children need `turnStopSubagents`) | After a completed assistant response, returns `{ decision: "accept" }` or `{ decision: "continue", feedback, reason? }` to request another in-run model pass. `feedback` and `reason` are bounded, observations are fail-open, and continuations share model/tool/response/duration budgets and honor `MaxTurnStopContinuations` (default 2, max 5). |
| `SessionLifecycle` | `inspections.agentHooks` | Observational hook receiving `created`, `resumed`, `forked`, `turn.beforeSubmit`, `turn.completed`, `subagent.started`, `subagent.settled`, `compaction.before`, and `compaction.after`. |
| `ToolPreInvoke` / `ToolPostInvoke` | Worker export | REPL/control-bus tool lifecycle hooks. |
| `ToolPresenter` | Static manifest entries (`name`, `tools`, optional `provider`, `component`, `maxHeightPx`, `actions`) | Renders bounded inline cards or sandboxed Vue components for tool results. Presenting a plugin's own tool is implicit; external tool patterns, including wildcards, require `inspections.contentReadAll: true`. Tool results carry an optional `presentation` envelope (`summary`, `badge`, `blocks`, `display`, `component`) that is excluded from model input. Declared `actions` dispatch through the kernel `FrontendPluginActionDispatcher`. |
| `ArtifactPresenter` | Static manifest entries (`name`, `fences`, `mimeTypes`, optional `provider`, `mode: "ssr" | "component"`, `actions`) | Renders assistant code fences and declared MIME blocks offline. Requires `inspections.assistantOutputRead: true` (or `inspections.contentReadAll: true`); otherwise the presenter is inactive with a diagnostic. SSR output is sanitized, cached by content and plugin generation, and bounded by timeout and per-session quotas. |

Tool and artifact presenters are part of `PluginDeclarationFingerprint`; changing declarations or a Vue component's source invalidates approval. The SDK exposes `toolResult(value, presentation)` (or a static `presentation` on `defineTool`) and the UI helpers `usePresenter()` / `emitAction()` inside compiled components. Both frontends render the same presentation blocks and sandboxed components, including a raw JSON inspection toggle and static read-only replay when a plugin is disabled or revoked.

#### Kernel-hashed `approvalScope` for plugin tools

When a tool declares `approvalScope: { keys: ["path"] }`, the kernel computes a deterministic `SHA-256` digest over canonicalized JSON of the declared top-level argument properties (explicitly distinguishing missing keys from `null`) and binds `AgentToolApprovalScope.Kind` to `plugin:<pluginId>:<toolName>`. Omitting `approvalScope` keeps the tool fresh-decision-per-call.

```ts
import { defineTool, schema, ToolError } from "@maieutics/plugin-sdk";

export const editDoc = defineTool({
  name: "edit_document",
  description: "Replace content in one tracked document.",
  input: schema.object({
    path: schema.string(),
    text: schema.string(),
  }),
  annotations: { readOnly: false, destructive: false, idempotent: true, openWorld: false },
  approvalScope: { keys: ["path"] },
  handler({ path, text }, { signal }) {
    if (signal.aborted) throw new ToolError("cancelled", "The call was cancelled.");
    return { path, bytes: text.length };
  },
});
```

### 4.3 Commands, context, resources, skills, MCP, providers, sandbox, and UI

| Contribution / Extension Point | Form | Summary |
| --- | --- | --- |
| `Command` | Worker export | Registers custom slash/management commands (`CommandRequest` → `CommandResult`). |
| `ContextProvider` | Worker export | Supplies `@`-mentionable context attachments (`ContextProviderRequest` → `ContextProviderResult`). |
| `ResourceProvider` | Worker export | Exposes read-only virtual `resource://` URIs bounded by kernel byte ceilings. |
| `Skills` | Worker export and/or `skills.publish` | Dynamically generates or publishes bounded `SkillGeneration[]` entries into `SkillCatalog`. |
| `McpDiscover` / `McpAdjust` | `entrypoints.mcp` data file and/or worker export | Declares MCP servers (with variable interpolation) or adjusts discovered server definitions. |
| `ModelProviderAuth` / `ChatProvider` | `extensions.ModelProvider` + worker exports (`defineChatProvider`) | Supplies dynamic auth tokens for declarative providers or implements a Tier 2 streaming chat provider (requires explicit Deno `net` grant). |
| `PermissionProfile` | Named permission sets, inline or in one or more relative JSON files | Each kind takes `allow` and `deny` arrays. Optional `scopes` default to `["process"]`. Use `platforms` for OS-specific rules, `env` for access and `environment` for child defaults. A same-name boolean plugin setting can disable a profile. File contents, activation mode and order participate in approval. |
| `UiEvent` / `entrypoints.ui` / `http` | Data entry `ui` JSON, worker `UiEvent`, and SDK `http` router | Supports declarative `maieutics.form` UI definitions, `ui.models` interactive comm updates, and host-mounted zero-permission plugin HTTP pages (`/v1/plugins/{pluginId}/ui/...`). |

---

## 5. Cross-plugin actors and reactive collections

`@maieutics/plugin-sdk` includes Vue-based reactivity and typed Actor primitives for plugin-to-plugin composition:

- **Actors**: `defineActor`, `defineDependency`, `depActor`, `defineService`, `defineServiceExtensionPoint`.
- **Reactive collections**: `collection`, `provide`, `unprovide`, `snapshot`, `subscribe`, `values`, `providerCount`, `markCollectionStream`.
- **Reactivity primitives**: `ref`, `shallowRef`, `reactive`, `shallowReactive`, `readonly`, `shallowReadonly`, `computed`, `watch`, `effectScope`, `onScopeDispose`.

Actor acquisition is checked by plugin principal: actors owned by the requesting plugin are always allowed, while actors owned by another plugin require that plugin in the requester's declared `dependencies`. The dependency list is part of the plugin approval fingerprint.

Declared `ssrFragments` are served only to authenticated frontend requests:
`GET /v1/plugins/{pluginId}/ssr-fragments/{fragmentName}` returns the declared source and
`POST /v1/plugins/{pluginId}/ssr-fragments/{fragmentName}/render` returns a rendered
`FrontendRenderedMarkdown` response for an approved, enabled plugin. That render receives a
host-issued `importActor` closure. An SSR
component imports it from `@maieutics/output-client` and names an actor as
`"<module specifier>#<actor export>"`:

```ts
import { importActor } from "@maieutics/output-client";

const ui = importActor<typeof pluginUi>("@acme/my-plugin/main#pluginUi");
const card = await ui.loadCard("demo");
```

The actor surface resolves under the fragment's plugin principal through the worker host bridge;
components cannot pass a plugin id. The fragment render request may include a JSON body
`{"replyId":"..."}`; the host then supplies the matching reply-once ledger, so an SSR callback may
use `importActor`. Reply-once completions are scoped to that plugin principal and reply; assistant
replies keep a separate scope. A callback that completes before rendering fails is still recorded.
A browser plugin host that creates a plugin-scoped `ComponentGrant` can pass
`ComponentGrant.actor`; ordinary conversation mounts create no such grant.

Actor arguments and results use the shared bounded binary graph codec on native binary frames.
The renderer posts an `application/vnd.maieutics.actor-call-v1` body to
`/v1/plugins/{pluginId}/actor-calls` and receives an `application/vnd.maieutics.actor-result-v1`
response. The kernel and plugin host exchange `host.actorInvoke` and `host.actorResult` binary
WebSocket frames. Every frame is a four-byte big-endian header length, a small UTF-8 JSON
metadata header for routing and correlation, and the binary graph payload. JSON carries no
values, and there is no Base64 fallback.

The graph includes `Uint8Array`, `ArrayBuffer` and typed views, `Map`, `Set`, `Date`, `RegExp`,
errors, `BigInt`, cycles and shared references. A result's `kind` distinguishes a method that
returned no value (`void`, with an empty payload) from an explicit `null` or any other value.
Worker boundaries encode arguments and results before crossing and decode them only in the target
realm, so these values do not pass through structured clone in their decoded form. The host route
and plugin-host control layer forward the graph bytes without decoding or re-encoding them.
Functions, symbols, promises, arbitrary class instances and Actor references are rejected before
dispatch or result encoding, and the hook does not record a completion for a rejected call.
`importActor<typeof pluginUi>(...)` projects callable members to asynchronous methods. Rejected
component Actor calls retain a stable `Error.code` such as `actor_grant_invalid`,
`actor_invalid_argument` or `actor_result_encoding`.

Fragment rendering requires a short-lived kernel-issued grant bound to the approved plugin
declaration, fragment, active plugin generation and permitted targets (the plugin's own workers and
its approved direct dependencies). The grant stays in the renderer adapter; the
`/v1/plugins/{pluginId}/actor-calls` route requires it together with the render's kernel-issued
render identifier in addition to frontend authentication. Workspace-scoped renders also carry
their workspace root on the callback so the workspace overlay that issued the grant validates it.
The grant is revoked when the render ends and becomes stale on reload, disablement or approval
withdrawal.
A single-worker plugin uses that worker as the requester. A multi-worker plugin selects one
explicitly with `"actorRequester": "<workerName>"` in `maieutics.json`; the declaration is
reviewed and fingerprinted with the rest of the plugin declaration. A multi-worker plugin without
that declaration has no requester and Actor calls remain unavailable.
Actor calls are bounded by the render budget and the mount lifetime; cancellation is cooperative
and an accepted method cannot be undone. Retrying an unknown Actor outcome can repeat side
effects, so persistent mutations should use a business-level idempotency key.

### Sandboxed plugin page `iframe` bridge

Plugin HTTP UI pages (`/plugin-ui/{pluginId}/...`) render inside an opaque-origin `iframe`
(`sandbox="allow-scripts"`, `Origin: null`) without bearer tokens, ambient cookies, or same-origin
write permissions. After the `iframe` loads, the host page injects a private `MessagePort` via
`postMessage` and both ends run `createActorConnection(fromMessagePort(port, { peerLimits }))`
with custom codecs and callbacks disabled.

Pages connect using `connectPluginPageHost()` from `@maieutics/plugin-sdk/ui`:

```ts
import { connectPluginPageHost } from "@maieutics/plugin-sdk/ui";

const host = await connectPluginPageHost();
// Reactive readonly Vue ref updated as theme/session change:
console.log(host.state.value.theme, host.state.value.sessionId);
// Actions are deny-by-default; only host-permitted action names succeed:
await host.invokeAction("refresh", { scope: "panel" });
```

The host page permits framing only `/plugin-ui/` routes on the loopback host (`frame-src`),
rotates to a fresh `MessageChannel` on every `iframe` reload, watches
`GET /v1/plugins/{pluginId}/page-lease` (SSE) for real-time approval or lifecycle revocation
(including `%plugin revoke`, external revocations, and manifest fingerprint changes), and tears
down connections, ports, and the `iframe` (`about:blank`) immediately on unmount, workspace switch,
or approval revocation.

### Kestrel-relayed plugin worker ↔ frontend Actor channels

Approved plugins declaring `frontendActors` expose named `defineActor` worker exports directly to
authenticated frontends over a Kestrel binary WebSocket frame relay:

- **Route**: `GET /v1/plugins/{pluginId}/actors/{endpointName}/ws` (authenticated via bearer header
  or `?token=...`, with optional `?sessionId=` or `?workspaceRoot=` workspace scoping).
- **Wire encoding**: Native binary WebSocket frames carrying `BINARY_GRAPH_CODEC` Actor frames
  end-to-end (`webSocketTransport(..., { codec: createBinaryGraphCodec(), peerLimits })`). Text
  frames are rejected with `PolicyViolation`; binary payloads (`Uint8Array`, `ArrayBuffer`,
  `AsyncIterable<T>`, `AbortSignal`) never use Base64 and require no C# Actor runtime.
- **Kestrel boundary quotas**: Enforces binary-only frames, 512 KiB maximum frame size
  (`MessageTooBig`), 128 inbound frames/second (`PolicyViolation`), 64-frame bounded outbound
  backpressure (`PolicyViolation`), and concurrency limits (8 relays/plugin, 32 global — HTTP `429`
  `relay_quota_exceeded`), in addition to endpoint `peerLimits` on both the frontend and plugin worker.
- **Revocation and lifecycle teardown**: Every relay session is bound to the plugin's approved
  declaration fingerprint, workspace scope, and worker lifecycle generation. Approval revocation,
  manifest changes, plugin disablement, worker stop/reload, or host disconnect immediately closes
  the WebSocket with `PolicyViolation` and releases the worker port.

Frontends connect via `connectRelayedPluginActor(socket, actorName)` (from
`maieutics-output-client/pluginActorRelay.ts`) or through `connection.pluginActorSocket(...)` /
`client.pluginActorSocket(...)`.

---

## 6. Host configuration (`maieutics.json`)

Operators configure built-in and third-party plugin behavior in the host `maieutics.json` under `"Maieutics"` (supports live reload):

```json
{
  "Maieutics": {
    "Prompts": {
      "Contributors": {
        "builtin:agents-md": { "Enabled": true, "Options": {} },
        "builtin:subagent-profiles-prompt": { "Enabled": true }
      }
    },
    "Subagents": {
      "Profiles": {
        "researcher": {
          "Enabled": true,
          "Tools": ["read_text", "list_directory", "search_text"],
          "MaxTurnDurationSeconds": 180,
          "MaxDepth": 0
        }
      }
    },
    "Compaction": {
      "Contributors": {
        "builtin:compaction": { "Enabled": true }
      }
    },
    "SessionTitle": {
      "Provider": "builtin:session-title"
    },
    "Agent": {
      "MaxTurnStopContinuations": 2
    },
    "Plugins": {
      "Settings": {
        "my-plugin": {
          "mode": "careful",
          "apiKey": "operator-secret"
        }
      },
      "ModelComplete": {
        "MaxConcurrentPerPlugin": 2,
        "MaxOutputTokens": 2048,
        "TimeoutSeconds": 15
      },
      "Rendering": {
        "Enabled": true,
        "InteractiveComponents": true,
        "MaxPayloadBytes": 131072,
        "SsrTimeoutMs": 2000,
        "FenceOverrides": {
          "mermaid": "my-plugin/architecture-diagram"
        }
      }
    }
  }
}
```

`Maieutics:Plugins:Rendering` controls inline presentation bounds and hot-reloads with the rest of the host configuration. `FenceOverrides` selects an active plugin presenter over a built-in or contested fence target; duplicate claims otherwise resolve deterministically by ordinal plugin id with diagnostics.

`Maieutics:Plugins:Settings.<pluginId>` holds declarative raw JSON settings. When a plugin declares `settingsSchema`, the kernel validates and types these values (including defaults, enums, bounds, arrays, and nested objects), overlays legacy `Maieutics:Prompts:Contributors.<pluginId>.Options` for prompt contributors, and accepts case-insensitive environment/CLI overrides such as `MAIEUTICS__Plugins__Settings__my-plugin__mode=fast`. Legacy `Prompts:Contributors.<pluginId>.Options` environment/CLI overrides use the same typed coercion (scalars, whole objects and arrays, and array index paths) and configuration fingerprint inputs as plugin settings. Invalid overrides are diagnosed and ignored; rejected hot-reload files keep the last-known-good settings snapshot and never leak into live resolution. The resolved settings are delivered to workers as `context.options`, and management snapshots mask `writeOnly` fields (including nested object properties and array item schemas). The Web management panel and VS Code Plugin Settings view render schema-driven forms from `plugins[].settingsSchema` and `plugins[].settings`; `PUT /v1/plugins/{pluginId}/settings` validates submitted values against the schema and active legacy/environment overrides, writes `Maieutics:Plugins:Settings.<pluginId>`, removes omitted ordinary fields (subject to schema defaults), preserves omitted `writeOnly` values in nested objects and matching array items, rejects changes—including secret rotations—that legacy or environment configuration would immediately override, and returns masked settings. Invalid legacy/environment override diagnostics are logged and ignored without blocking unrelated settings updates. Configuration changes participate in the runtime generation/fingerprint, so pending submissions re-evaluate prompt hooks after a plugin enablement or settings change.

`Maieutics:Agent:MaxTurnStopContinuations` sets the per-run TurnStop continuation ceiling (default 2, allowed 0–5). The shared user-input ceiling is `Maieutics:Agent:MaxInputCharacters` (default 32,000 UTF-16 characters).
