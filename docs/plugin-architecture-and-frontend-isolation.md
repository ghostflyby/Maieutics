# Plugin Architecture & Frontend Isolation

This document establishes the communication boundary between frontends, the `.NET` kernel, and plugins, defines how frontend UI extensions are isolated from backend authority, and lays out the plugin extension-point roadmap.

## 1. Core Architectural Boundary

- **External plane (Frontends & UI Extensions ↔ Kernel)**: **Controlled HTTP/WS + explicit capability routing**. Browser, VS Code Webview, remote port forwarding, and binary streaming are all native HTTP/WS workloads.
- **Internal plane (Kernel ↔ Plugin Host ↔ Plugin Workers ↔ Deno REPL)**: **Server-side Actor runtime + control bus**. Actors remain strictly inside the server/host boundary and are not exposed to frontends.

## 2. Frontend-to-Plugin Communication & Backend Isolation

### 2.1 Single-Origin Kestrel Proxy for Plugin UI
Currently, `maieutics-plugin-host/http.ts` binds a separate ephemeral loopback port (`/<token>/plugins/<pluginId>/<path>`), `PluginHttpFetch` (`useFetch()`) is unwired in both `maieutics-web` and `maieutics-vscode`, and plugin HTML pages receive `CSP: connect-src 'none'` (blocking even same-plugin fetches).

**Target design**:
1. **Reverse-proxy through Kestrel**: Mount `/v1/plugins/{pluginId}/ui/{*path}` on `FrontendHost` and stream requests internally to the plugin host HTTP gateway.
   - Frontends talk to a single origin/port; CSP `connect-src` stays fixed across plugin reloads and Remote-SSH forwarding works automatically.
2. **Strict backend scope isolation**:
   - Frontend UI extensions (embedded panels, inspector tabs, or inline Vue islands) **never receive the global `/v1/agent/*` Bearer token**.
   - Each mounted plugin UI receives a **plugin-scoped capability handle** that permits `fetch` **only** to `/v1/plugins/{pluginId}/ui/*` (pinning origin + path prefix, rejecting `..`, `//`, `\`, and redirects). Requests to `/v1/agent/*` or another plugin's `/v1/plugins/{otherId}/ui/*` are impossible from extension code.
   - Relax standalone plugin HTML CSP from `connect-src 'none'` to `connect-src 'self'` scoped under its plugin path, while keeping `frame-ancestors` restricted to Maieutics frontends.
3. **Explicit UI Capability Bridge**:
   - When a plugin UI needs host context (such as current `sessionId`, theme tokens, or triggering an approved plugin action), it calls a narrow, host-mediated UI bridge rather than raw kernel REST endpoints.
   - Every kernel capability exercised by the plugin still runs server-side inside the plugin worker under the kernel-enforced `capabilities` grant from its approved manifest (`tools.invoke`, `ide.query`, `skills.publish`, etc.).

### 2.2 Unified `ProtectedComponents` Across Web and VS Code
- **Current gap**: `maieutics-web` isolates live Vue islands inside a dedicated Web Worker (`protectedComponent.ts` + `componentWorker.ts`) with a whitelisted VDOM command protocol and `CSP: connect-src 'none'`. By contrast, `maieutics-vscode` runs `new Function(...)` directly inside the Webview main realm with `'unsafe-eval'`, sharing the JS realm with `acquireVsCodeApi()`.
- **Target**:
  - Extract `ProtectedComponents` (`protectedComponent.ts` + `componentWorker.ts`) from `maieutics-web` into `maieutics-output-client` so both Web UI and VS Code Webview share one sandboxed component host.
  - Remove `'unsafe-eval'` from the VS Code conversation Webview document CSP (isolating compilation/execution inside the worker).
  - Wire `useFetch()` through the host side of `ProtectedComponents`: the worker keeps `connect-src 'none'` and forwards scoped `pluginFetch` requests to the host, which enforces the plugin prefix and streams the response back.

## 3. Core Extensibility Roadmap (Plugin Extension Points)

Existing worker exports (`Tool`, `ToolPreInvoke`, `ToolPostInvoke`, `SystemPrompt`, `Skills`, `McpDiscover`, `McpAdjust`, `UiEvent`, `PluginEvent`) and capabilities (`tools.invoke`, `ui.models`, `skills.publish`, `ide.query`) form a solid base. To avoid hardcoding product features in C#, expand the extension surface along the following boundaries:

### 3.1 Agent-Level Tool & Session Lifecycle Hooks
- **Current gap**: `ToolPreInvoke` and `ToolPostInvoke` only intercept REPL script tool calls (`ReplControlHost`), not model-invoked tools inside `AgentSession`.
- **Target**:
  - Add approved Agent-level hooks: `AgentToolPreInvoke` / `AgentToolPostInvoke` (supporting audit logging, argument validation, post-edit formatting/linting, and policy checks; payload visibility gated on `inspections.contentReadAll`).
  - Add session lifecycle hooks: `SessionLifecycle` (`created`, `resumed`, `forked`, `turn.beforeSubmit`, `turn.completed`) for memory extraction, telemetry, and workspace automation.

### 3.2 Slash Commands & `@` Context Providers
- **Current gap**: The 7 `%` commands are hardcoded in `MaieuticsCommandLanguage`, and inline `@`/`$` completions only query built-in skills and MCP prompts.
- **Target**:
  - Add a `Command` contribution kind allowing plugins to register `/command` entries (declarative metadata + completion provider + worker handler), surfaced automatically in the shared `ConversationComposerForm` completion popup.
  - Add a `ContextProvider` extension point allowing plugins to contribute `@`-mention items and structured attachment resolvers directly into the composer context picker.

### 3.3 Frontend UI Slots & Standalone Declarative Forms
- **Current gap**: `entrypoints.ui` parses `submitTool` without wiring it; `PluginUiOwner` rejects `ui.models` frames unless an active run stream is open; no sidebar/inspector/composer UI slots exist.
- **Target**:
  - Wire `submitTool` for data-only `ui` plugins so declarative forms work without requiring a live worker.
  - Decouple session/workspace plugin panels from active run streams so plugins can mount persistent UI independently of an active turn.
  - Introduce declarative **UI Contributions** (`sidebarView`, `inspectorTab`, `composerAction`, `toolbarAction`) rendered consistently in both `maieutics-web` and `maieutics-vscode`, backed either by declarative forms or an isolated plugin UI surface via `/v1/plugins/{pluginId}/ui/*`.

### 3.4 Virtual Resource Scheme Providers (`<scheme>://`)
- **Current gap**: Only five built-in schemes (`workspace`, `task`, `objects`, `skill`, `mcp`) plus static `appsettings` `httpBridge` entries exist.
- **Target**:
  - Add a `ResourceProvider` extension point (approval-fingerprinted by scheme name, e.g. `git://`, `memory://`, `issue://`) integrating cleanly with `list_resources`, `read_text`, and REPL URI `fetch()`.

### 3.5 Declarative Sandbox & Policy Profiles (Trusted-Kernel Boundary)
- **Boundary rule**: The permission evaluator (`Maieutics/Permissions/`) and OS sandbox launchers (Seatbelt / Bubblewrap) remain in the trusted C# kernel; plugins **cannot** weaken deny rules or execute arbitrary OS sandbox bypasses.
- **Target**:
  - Allow plugins to contribute **declarative sandbox profiles** (e.g., named toolchain presets declaring required cache paths or read-only SDK roots) subject to explicit user approval in `PluginApprovalStore`, merged through the standard permission/sandbox pipeline.

### 3.6 Model Provider Extension Point (Two-Tier Design)
Enable community and enterprise LLM integrations without degrading streaming performance or security:
- **Tier 1 — Declarative Provider + Dynamic Auth Hook (Primary)**:
  - Plugins declare protocol flavor (`openai-responses`, `openai-chat`, `anthropic-messages`, `gemini`), endpoint URL, auth variable/header metadata, default capability hints, and optional custom model-discovery parsing.
  - An optional `resolveAuth` hook allows dynamic token acquisition (OAuth2 refresh, enterprise SSO, cloud IAM/Entra/ADC) while the `.NET` NativeAOT `IChatClient` streams HTTP/SSE directly with zero per-token JS hop and zero worker `net` permission.
- **Tier 2 — Scriptable Streaming Provider (Escape Hatch)**:
  - For non-standard protocols, custom request signing (e.g., SigV4), or multi-model routing plugins, an opt-in `ChatProvider` worker export (requiring explicit `net` approval) streams canonical chat chunks (`text`, `reasoning`, `tool_call`, `usage`, `finish`) to the kernel.
- **Implementation**: Tier 1 declarations live under `extensions.ModelProvider` and reuse the built-in OpenAI, Anthropic, and Gemini adapters in C#; `ModelProviderAuth` supplies dynamic tokens. Tier 2 exports use `defineChatProvider` from `@maieutics/plugin-sdk` and are exposed only while the plugin holds a network grant. See [Model Providers, Built-In Tools & Probing](providers-tools-and-probing.md) §3 for the declaration shape.

### 3.7 SDK Ergonomics Cleanup
- Export `ide.query` as a first-class helper on `capabilities` in `@maieutics/plugin-sdk` (matching the already-implemented C# capability).
- Unify `SystemPrompt`, `Tool`, `Ui`, `Skills`, `McpDiscover`, and future contributions under `ContributionCoordinator` so discovery, hot-reload, diagnostics, and approval fingerprinting follow one consistent pipeline.
