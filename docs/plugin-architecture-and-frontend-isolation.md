# Plugin Architecture & Frontend Isolation

This document establishes the communication boundary between frontends, the `.NET` kernel, and plugins, defines how frontend UI extensions are isolated from backend authority, and defines the plugin extension points.

## 1. Core Architectural Boundary

- **External plane (Frontends & UI Extensions ↔ Kernel)**: **Controlled HTTP/WS + explicit capability routing**. Browser, VS Code Webview, remote port forwarding, and binary streaming are all native HTTP/WS workloads.
- **Internal plane (Kernel ↔ Plugin Host ↔ Plugin Workers ↔ Deno REPL)**: **Server-side Actor runtime + control bus**. Actors remain strictly inside the server/host boundary and are not exposed to frontends.

## 2. Frontend-to-Plugin Communication & Backend Isolation

### 2.1 Single-Origin Kestrel Proxy for Plugin UI

1. **Reverse-proxy through Kestrel**: Every `/v1` request, including plugin writes under `/v1/plugins/{pluginId}/ui/`, requires frontend authentication. Only the trusted host holds this credential. An approved page loads from `/plugin-ui/{pluginId}/{grant}/`. A separate per-host key signs the live mount and read methods. The grant permits repeated GET and HEAD requests for 90 seconds so a page can load subresources. Only these reads accept an opaque browser origin. Approval and mount identity are checked on each request. Gateway requests omit frontend credentials and cookies.
   - Frontends talk to a single origin/port; CSP `connect-src` stays fixed across plugin reloads and Remote-SSH forwarding works automatically.
2. **Strict backend scope isolation**:
   - Frontend UI extensions (embedded panels, inspector tabs, or inline Vue islands) **never receive the global `/v1/agent/*` Bearer token**.
   - Each mounted plugin UI receives a **plugin-scoped capability handle** that permits resource reads **only** under `/plugin-ui/{pluginId}/{grant}/` (pinning origin + path prefix, rejecting `..`, `//`, `\`, and redirects). Requests to `/v1/agent/*` or another plugin's `/v1/plugins/{otherId}/ui/*` are impossible from extension code.
   - Relax standalone plugin HTML CSP from `connect-src 'none'` to `connect-src 'self'` scoped under its plugin path, while keeping `frame-ancestors` restricted to Maieutics frontends.
3. **Explicit UI Capability Bridge**:
   - When a plugin UI needs host context (such as current `sessionId`, theme tokens, or triggering an approved plugin action), it calls a narrow, host-mediated UI bridge rather than raw kernel REST endpoints.
   - Every kernel capability exercised by the plugin still runs server-side inside the plugin worker under the kernel-enforced `capabilities` grant from its approved manifest (`tools.invoke`, `ide.query`, `skills.publish`, etc.).

### 2.2 Unified `ProtectedComponents` Across Web and VS Code

Web and VS Code use the same sandboxed component host in `maieutics-output-client`.
A dedicated Web Worker runs each live Vue island. Only allowlisted VDOM commands
cross the worker boundary. The VS Code conversation Webview CSP excludes
`unsafe-eval`, and the worker has no access to `acquireVsCodeApi()`.
The worker keeps `connect-src 'none'`. Its `useFetch()` forwards scoped
`pluginFetch` requests to the host, which checks the plugin prefix and streams
the response back.

## 3. Plugin Extension Points

The kernel binds each approved export to a plugin, worker entry point and
generation. The contribution coordinator publishes the active declarations
and worker exports together. The same approval fingerprint covers worker
entries, capabilities, content inspection and manifest contributions.
A registry update for an unrelated plugin preserves existing handles.
Revocation, removal and reload invalidate affected handles.

### 3.1 Agent-Level Tool & Session Lifecycle Hooks

`ToolPreInvoke` and `ToolPostInvoke` observe REPL calls. Agent runs capture
their own approved hooks at profile acquisition, ordered by plugin ID and
export name. Duplicate registrations deliver one event per export.

Declare each authorized worker and hook in `maieutics.json`. Changing participation
requires renewed approval. Only the declared worker can receive the listed events.

```json
{"inspections":{"agentHooks":{"main":["AgentToolPreInvoke","AgentToolPostInvoke","SessionLifecycle"]}}}
```

- `SessionLifecycle` receives `created`, `resumed` or `forked` once at the
  first admitted turn, followed by `turn.beforeSubmit` on each turn and
  `turn.completed` after the terminal commit decision. Session and run IDs
  correlate these events without disclosing conversation text.
- `AgentToolPreInvoke` runs after tool approval and before any tool side effect.
  Every handler must return `{ "allow": true }`. A veto, invalid reply,
  or timeout from an active policy denies the call. Inactive registrations and their late replies are skipped. Hooks cannot replace arguments,
  bypass approval or grant permissions.
- `AgentToolPostInvoke` observes each attempted invocation once. Tool events
  include the tool name and call ID. Only an approved `inspections.contentReadAll`
  grant exposes arguments or a result envelope. Declined calls do not start
  the tool or trigger a post-invoke event.
- Terminal status is `succeeded`, `failed` or `cancelled`. Each event has a
  shared five-second delivery budget. Terminal observers use a separate budget
  from the cancelled operation. Observer failures leave the original outcome
  intact. Hooks support audit, argument validation, formatting, linting,
  policy checks, memory extraction, telemetry and workspace automation.

### 3.2 Slash Commands & `@` Context Providers

- A `Command` contribution registers `/command` entries (declarative metadata + completion provider + worker handler), surfaced automatically in the shared `ConversationComposerForm` completion popup.
- A `ContextProvider` contributes `@`-mention items and structured attachment resolvers directly into the composer context picker.

### 3.3 Frontend UI Slots & Standalone Declarative Forms

- Data-only `ui` forms invoke `submitTool` without a live worker.
- Session and workspace panels persist independently of active turns.
- Declarative **UI Contributions** (`sidebarView`, `inspectorTab`, `composerAction`, `toolbarAction`) render consistently in both `maieutics-web` and `maieutics-vscode`, backed either by declarative forms or an isolated plugin UI surface via `/plugin-ui/{pluginId}/{grant}/`.

The JSON document selected by `entrypoints.ui` declares a `scope` of `session` (default)
or `workspace` and a `slots` array. A page-only declaration can omit `fields`. A tool
form declares the exact tool in `submitTool` and requires an approved `tools.invoke`
capability. Its values can contain only declared fields. The kernel checks required
fields, scalar types and choice membership. Tool execution inherits the submitting
session and its permission gates.

The authenticated endpoint `POST /v1/agent/sessions/{sessionId}/plugins/{pluginId}/views`
accepts `mount`, `update`, `submit`, `cancel` and `unmount` actions. Mount returns a new
`viewId`. Other actions require that ID within the owning session or workspace.
Each mount has independent values and accepts one submission. Cancellation, unmount,
revocation and declaration replacement invalidate the view. Inactive views expire
after 30 minutes. Page actions open a fresh scoped link on the connected frontend.

### 3.4 Virtual Resource Scheme Providers (`<scheme>://`)

- A `ResourceProvider` extension point (approval-fingerprinted by scheme name, e.g. `git://`, `memory://`, `issue://`) integrates with `list_resources`, `read_text`, and REPL URI `fetch()`.

### 3.5 Declarative Sandbox & Policy Profiles (Trusted-Kernel Boundary)

- **Boundary rule**: The permission evaluator (`Maieutics/Permissions/`) and OS sandbox launchers (Seatbelt / Bubblewrap) remain in the trusted C# kernel; plugins **cannot** weaken deny rules or execute arbitrary OS sandbox bypasses.
- Plugins contribute **declarative sandbox profiles** (e.g., named toolchain presets declaring required cache paths or read-only SDK roots) subject to explicit user approval in `PluginApprovalStore`, merged through the standard permission/sandbox pipeline.

### 3.6 Model Provider Extension Point (Two-Tier Design)

Enable community and enterprise LLM integrations without degrading streaming performance or security:

- **Tier 1 — Declarative Provider + Dynamic Auth Hook (Primary)**:
  - Plugins declare protocol flavor (`openai-responses`, `openai-chat`, `anthropic-messages`, `gemini`), endpoint URL, auth variable/header metadata, default capability hints, and optional custom model-discovery parsing.
  - An optional `resolveAuth` hook allows dynamic token acquisition (OAuth2 refresh, enterprise SSO, cloud IAM/Entra/ADC) while the `.NET` NativeAOT `IChatClient` streams HTTP/SSE directly with zero per-token JS hop and zero worker `net` permission.
- **Tier 2 — Scriptable Streaming Provider (Escape Hatch)**:
  - For non-standard protocols, custom request signing (e.g., SigV4), or multi-model routing plugins, an opt-in `ChatProvider` worker export (requiring explicit `net` approval) streams canonical chat chunks (`text`, `reasoning`, `tool_call`, `usage`, `finish`) to the kernel.
- **Implementation**: Tier 1 declarations live under `extensions.ModelProvider` and reuse the built-in OpenAI, Anthropic, and Gemini adapters in C#; `ModelProviderAuth` supplies dynamic tokens. Tier 2 exports use `defineChatProvider` from `@maieutics/plugin-sdk` and are exposed only while the plugin holds a network grant. See [Model Providers, Built-In Tools & Probing](providers-tools-and-probing.md) §3 for the declaration shape.

### 3.7 SDK Capabilities and Contributions

- `capabilities.ide.query` in `@maieutics/plugin-sdk` invokes kernel-approved read-only IDE tools.
- `ContributionCoordinator` coordinates discovery, hot reload, diagnostics and approval for `SystemPrompt`, `Tool`, `Ui`, `Skills`, `McpDiscover`, `ModelProvider` and Agent hooks.
