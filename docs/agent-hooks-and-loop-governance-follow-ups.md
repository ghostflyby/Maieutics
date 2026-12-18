# Agent Hooks & Loop Governance Follow-Ups

This short note tracks the items intentionally deferred from [Agent Hooks, User Submission Plane, and Loop Governance](archive/agent-hooks-and-loop-governance.md)—both the cross-cutting permission consumers reserved by the original design for subsequent waves and the frontend, protocol, and test follow-ups deferred from the initial kernel and SDK landing.

## 1. Frontend Composer & Management UI Surfaces (Web and VS Code)

- **Current state**: The kernel exposes active static and provider `PromptTemplate` metadata via `GET /v1/prompts`, masked plugin settings and `settingsSchema` via `FrontendManagementSnapshot` and `PUT /v1/plugins/enabled`, and typed wire definitions in `deno/maieutics-frontend/frontendProtocol.ts`, `deno/maieutics-vscode/client.ts`, and `deno/maieutics-web/application.ts`. Slash-command completion (`POST /v1/agent/complete`) intentionally stays separate from prompt templates so busy-queue routing is preserved.
- **Deferred work**:
  - Surface `/<templateName>` discovery and argument pickers in the Web and VS Code composer from `GET /v1/prompts` `templates` without conflating templates with inline slash commands during busy runs.
  - Render schema-driven plugin configuration forms in the Web and VS Code management views from `plugins[].settingsSchema` and `plugins[].settings`, including dedicated `writeOnly` secret-entry controls that never display stored values.
  - Render a distinct live continuation indicator in `FrontendConversationView` when a `TurnStop` continuation runs (currently `AgentTurnContinuationRequested` maps to `"provider.notice"`, which is not rendered live in `FrontendConversationView.Publish` while continuation feedback replays as a `"system"` message on reload).

## 2. Dedicated Continuation Wire Frame & Transform `note` Surfacing

- **Current state**: `AgentEventFrameMapper` maps `AgentTurnContinuationRequested` onto `"provider.notice"` (carrying `feedback` and `reason` but omitting `continuationAttempt` and `maxContinuations`), and `AgentSession` records `AgentToolPostInvokeTransformDecision.Note` via `Trace.TraceInformation` rather than on frontend events or audit trails.
- **Deferred work**:
  - Introduce a dedicated `turn.continuation` event frame carrying `continuationAttempt`, `maxContinuations`, `feedback`, and `reason` across `FrontendWireModels`, `AgentEventFrameMapper`, `FrontendConversationView`, and `deno/maieutics-frontend/frontendProtocol.ts`.
  - Surface sanitized `AgentToolPostInvoke` transform `note` metadata in tool-result diagnostics or presenter metadata once inline tool presentation lands.

## 3. Legacy `Prompts:Contributors:*:Options` Environment/CLI Override Parity

- **Current state**: `Maieutics:Plugins:Settings` supports native `JsonDocument` loading, post-merge `settingsSchema` validation over legacy `Prompts:Contributors:<id>:Options` (`RawSourceOptions`), and case-insensitive typed environment/CLI overrides.
- **Deferred work**: If operators continue overriding legacy `Prompts:Contributors:<id>:Options` keys through environment variables or CLI flags rather than migrating to `Maieutics:Plugins:Settings`, extend typed override capture and `ComputePromptsFingerprint` to cover `RawSourceOptions` and legacy override paths consistently.

## 4. Downstream Consumers of the Unified Content-Access Permission Matrix

- **Current state**: `inspections.contentReadAll`, `inspections.userInputRead`, `inspections.assistantOutputRead`, and `inspections.toolResultTransform` enter `PluginDeclarationFingerprint`, `%plugin review`, and `%plugin list`, and are enforced across `AgentToolPreInvoke`, `AgentToolPostInvoke`, `UserPromptSubmit`, and `TurnStop`.
- **Deferred work (tracked in subsequent design docs)**:
  - Reuse the exact `inspections` matrix for external agent hook adapters in [External Agent Plugin and Declarative Asset Compatibility](external-agent-plugin-compatibility.md).
  - Reuse `contentReadAll` (external `ToolPresenter`) and `assistantOutputRead` (`ArtifactPresenter`) in [Inline Tool Presenters and Assistant Artifact Rendering](inline-tool-and-artifact-rendering.md).

## 5. Expanded Runtime, Multi-Plugin, and Real-Host Test Parity

- **Current state**: Unit and simulated-host contract tests cover `AgentSession` `TurnStop` and pre-spillover transforms, `PluginSettingsSchema`, `UserPromptSubmit` / `TurnStop` / `AgentToolPostInvoke` hook contracts, `%plugin review`, and HTTP `/v1/prompts` + static template expansion.
- **Deferred test additions**:
  - Direct unit tests for `MaieuticsRuntimeConfiguration.ResolvePluginSettings` covering untyped JSON arrays, empty `[]`/`{}` and `required` environment overrides, `builtin:*` env-only keys, and rejected hot-reload snapshot isolation.
  - Multi-plugin chained `AgentToolPostInvoke` transform tests (first plugin redacts, second plugin returns an invalid replacement under both `failOpen` and `failClosed`), mid-continuation `MaxTurnDuration` expiry, denied/deferred tools excluded from `TurnStop.toolsInvoked`, and unapproved-plugin `DescribePluginSettings` returning `(null, null)`.
  - Dedicated assertions for all four new `SessionLifecycle` events (`subagent.started`, `subagent.settled` with `profile`, `compaction.before`, `compaction.after` with nullable `runId`) and real Deno plugin-host end-to-end tests across Linux, macOS, and Windows for `UserPromptSubmit`, `TurnStop`, dynamic `PromptTemplate`, and live-reloaded `settingsSchema`.
