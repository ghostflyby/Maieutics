# Agent Hooks & Loop Governance Follow-Ups

This note records the follow-ups landed after [Agent Hooks, User Submission Plane, and Loop Governance](agent-hooks-and-loop-governance.md), plus the downstream permission consumers still tracked in subsequent design documents.

## 1. Frontend Composer & Management UI Surfaces (Web and VS Code)

The kernel exposes active static and provider `PromptTemplate` metadata via `GET /v1/prompts`, masked plugin settings and `settingsSchema` via `FrontendManagementSnapshot` and `PUT /v1/plugins/{pluginId}/settings`, and typed wire definitions in `deno/maieutics-frontend/frontendProtocol.ts`, `deno/maieutics-vscode/client.ts`, and `deno/maieutics-web/application.ts`.

- Web and VS Code composers discover `/<templateName>` entries from `GET /v1/prompts` `templates` with inline argument pickers. Template selection stays separate from inline slash commands and server command completion; templates shadowed by a plugin command are omitted from discovery and completion, and busy-run routing preserves the server turn queue.
- Web and VS Code management views render schema-driven plugin configuration forms from `plugins[].settingsSchema` and `plugins[].settings`, including empty secret-entry controls for `writeOnly` fields (strings, objects, enums, arrays, and nested children) that never display stored values. `PUT /v1/plugins/{pluginId}/settings` validates submitted values against the schema and active legacy/environment overrides, clears omitted ordinary fields (schema defaults may re-fill them), preserves omitted `writeOnly` values in nested objects and matching array items with unchanged non-secret identity fields, rejects submitted changes that legacy/environment configuration would override, writes `Maieutics:Plugins:Settings.<pluginId>`, and returns masked settings.
- `FrontendConversationView` publishes a distinct live `continuation` row when a `TurnStop` continuation runs, with structured presentation metadata for localized rendering. Stored continuation feedback replays as the same `continuation` kind with attempt, ceiling, and reason metadata preserved; ordinary system messages remain ordinary messages.

## 2. Dedicated Continuation Wire Frame & Transform `note` Surfacing

- `turn.continuation` event frames carry `continuationAttempt`, `maxContinuations`, `feedback`, and `reason` across `FrontendWireModels`, `AgentEventFrameMapper`, `FrontendConversationView`, and `deno/maieutics-frontend/frontendProtocol.ts`.
- Sanitized, bounded `AgentToolPostInvoke` transform `note` metadata travels on `AgentToolFinished`, `tool.finished`, and `FrontendViewTool`, is rendered separately from result JSON by the output renderer and Markdown tool snapshots, and is suppressed when a replacement is rejected or superseded by a later transform.

## 3. Legacy `Prompts:Contributors:*:Options` Environment/CLI Override Parity

`Maieutics:Plugins:Settings` supports native `JsonDocument` loading, post-merge `settingsSchema` validation over legacy `Prompts:Contributors:<id>:Options` (`RawSourceOptions`), and case-insensitive typed environment/CLI overrides. Legacy `Prompts:Contributors:<id>:Options` environment/CLI overrides support scalars, whole objects and arrays, array index paths, and `RawSourceOptions` type fidelity through the same typed coercion and `ComputePromptsFingerprint` inputs as plugin settings. Invalid overrides are diagnosed and ignored; a genuine plugin override can restore a raw file value over legacy options, and rejected hot-reload files keep the last-known-good settings snapshot.

## 4. Downstream Consumers of the Unified Content-Access Permission Matrix

`inspections.contentReadAll`, `inspections.userInputRead`, `inspections.assistantOutputRead`, and `inspections.toolResultTransform` enter `PluginDeclarationFingerprint`, `%plugin review`, and `%plugin list`, and are enforced across `AgentToolPreInvoke`, `AgentToolPostInvoke`, `UserPromptSubmit`, and `TurnStop`. The shared `PluginContentAccessInspections` matrix is the single permission interpretation used by existing hook consumers.

- Reuse the exact `inspections` matrix for external agent hook adapters in [External Agent Plugin and Declarative Asset Compatibility](../external-agent-plugin-compatibility.md).
- Reuse `contentReadAll` (external `ToolPresenter`) and `assistantOutputRead` (`ArtifactPresenter`) in [Inline Tool Presenters and Assistant Artifact Rendering](../inline-tool-and-artifact-rendering.md).

These downstream adapters and presenters remain tracked in those subsequent design documents.

## 5. Expanded Runtime, Multi-Plugin, and Real-Host Test Parity

Unit, simulated-host contract, and real Deno plugin-host tests cover:

- Direct `MaieuticsRuntimeConfiguration.ResolvePluginSettings` cases for untyped JSON arrays, empty `[]`/`{}` and `required` environment overrides, `builtin:*` env-only keys, legacy scalar/container/array-index overrides, `RawSourceOptions` fingerprint fidelity, and rejected hot-reload snapshot isolation.
- Multi-plugin chained `AgentToolPostInvoke` transforms (including intermediate payload visibility, superseded notes, and invalid second replacements under `failOpen` and `failClosed`), mid-continuation `MaxTurnDuration` expiry, denied/deferred tools excluded from `TurnStop.toolsInvoked`, unapproved-plugin `DescribePluginSettings` returning `(null, null)` and approved recovery, and bounded/sanitized continuation reasons.
- All four `SessionLifecycle` events (`subagent.started`, `subagent.settled` with `profile`, `compaction.before`, `compaction.after` with nullable `runId`) and real Deno plugin-host end-to-end coverage on Linux, macOS, and Windows for `UserPromptSubmit`, `TurnStop`, dynamic `PromptTemplate`, schema defaults/enum validation, `writeOnly` masking, and live-reloaded settings.
