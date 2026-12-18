# Agent Hooks, User Submission Plane, and Loop Governance

This document records the architecture for the Agent lifecycle hook plane, user-submission plane, bounded completion verification gate, and unified plugin configuration schemas. It builds on [Prompt Orchestration](prompt-orchestration.md) and [Plugin Companion Capabilities and Agent Extension Surfaces](plugin-capabilities-and-agent-extensions.md). Deferred UI, protocol, and test follow-ups are tracked in [Agent Hooks & Loop Governance Follow-Ups](../agent-hooks-and-loop-governance-follow-ups.md).

**Recommended implementation order**: **1 of 3** (foundational). Both [External Agent Plugin and Declarative Asset Compatibility](../external-agent-plugin-compatibility.md) and [Inline Tool Presenters and Assistant Artifact Rendering](../inline-tool-and-artifact-rendering.md) build on the `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, lifecycle events, and `settingsSchema` contracts introduced here.

---

## 1. Goals, Scope, and Kernel-Ownership Boundaries

### Goals

- **Close the Agent loop governance gap**: Give plugins deterministic, monotonic participation at every key boundary of a turn — before user submission (`UserPromptSubmit` / `PromptTemplate`), before tool execution (`AgentToolPreInvoke`, already shipped), after tool execution (`AgentToolPostInvoke` bounded sanitization), before turn completion (`TurnStop`), and across subagent/compaction lifecycle transitions.
- **Unify plugin configuration**: Replace ad-hoc C# options bindings and reserved empty `options: {}` placeholders with a single declarative manifest `settingsSchema` and validated per-plugin configuration channel shared by all extension points.
- **Preserve one security and approval stack**: Every new extension point, hook declaration, and opt-in transformation privilege flows through `ContributionKindCatalog`, `PluginDeclarationFingerprint`, and `PluginApprovalStore`.
- **Keep `Maieutics.Agent` host-neutral**: All new delegates on `AgentSessionOptions` remain optional with clean standalone fallbacks when no plugin host is attached.

### Unified Content-Access Permission Matrix

Every hook, presenter, or extension surface that reads conversation or tool content outside a plugin's own outputs must declare explicit inspection grants in `maieutics.json` under `inspections`. All inspection grants enter `PluginDeclarationFingerprint` and are rendered explicitly in `%plugin review` and management approval views:

| Content Surface | Required `inspections` Grant | Behavior When Unapproved / Omitted |
| --- | --- | --- |
| Plugin's own tool call/result or own UI model state | None (implicit) | Plugin always sees data it authored |
| Other tools' `arguments` and `result` (`AgentToolPreInvoke`, `AgentToolPostInvoke`, external `ToolPresenter`, external hooks) | `contentReadAll: true` | `arguments` and `result` are stripped (`null`/omitted); external `ToolPresenter` is rejected |
| Raw user submission text (`UserPromptSubmit`, `PromptTemplate` inspection of user input) | `userInputRead: true` (or `contentReadAll: true`) | Hook cannot read raw user text (only structural metadata: `sessionId`, `templateName`, `attachmentCount`, `workspaceRoot`) |
| Assistant reply text / artifact source (`TurnStop.assistantText`, `ArtifactPresenter` fenced/MIME source) | `assistantOutputRead: true` (or `contentReadAll: true`) | `TurnStop` omits `assistantText` (receives only `toolsInvoked` and metadata); `ArtifactPresenter` is rejected |
| Mutating tool result envelopes (`AgentToolPostInvoke` output sanitization/redaction) | `contentReadAll: true` **and** `toolResultTransform: true` | Hook stays observational; return value is ignored |

No extension point may bypass this matrix. [External Agent Plugin and Declarative Asset Compatibility](../external-agent-plugin-compatibility.md) and [Inline Tool Presenters and Assistant Artifact Rendering](../inline-tool-and-artifact-rendering.md) reuse these exact grants.

### Kernel Invariants That Stay in C#

- **Single-run execution and turn admission**: `FrontendSessionService` admission stripes, `AgentSession` single-run fencing, and durable SQLite turn commits remain exclusively in C#.
- **Monotonic permission and approval authority**: Hooks may block a submission, escalate a tool call, require a bounded verification retry, or redact tool output; they can never grant filesystem/network/process privileges, bypass kernel approvals, or silently expand a model's tool allowlist.
- **Loop termination guarantees**: Retry counts, wall-clock budgets, and character ceilings for `TurnStop` and `AgentToolPostInvoke` transformations are enforced exclusively by the kernel. A misbehaving plugin can never cause an unbounded loop or hang cancellation.
- **Authored input fidelity**: When a `PromptTemplate` or `UserPromptSubmit` hook expands or augments user input, `AgentAuthoredInput` preserves the user's original authored submission alongside the expanded `ChatRole.User` turn message for UI replay, branching, and auditing.

---

## 2. User Submission Plane (`PromptTemplate` and `UserPromptSubmit`)

Today `Command` executes out-of-band slash actions, `ContextProvider` resolves `@` references, and `SystemPrompt` injects system-phase instructions, but there is no extensible plane for expanding or governing user messages before they enter `AgentSession.StartTurnAsync`.

### 2.1 Declarative Prompt Templates (`PromptTemplate`)

Unifies reusable slash prompt macros (e.g., `/review-pr`, `/explain-diff`) into a single declarative contribution kind that expands into `ChatRole.User` content rather than polluting system instructions.

- **Contribution kind**: `PromptTemplate` in `ContributionKindCatalog` (supports both static manifest entries and worker provider entries, parallel to `SystemPrompt` and `CompactionPrompt`).
- **Static manifest schema** (`extensions.PromptTemplate`, max 32 templates per plugin):
  ```json
  {
    "extensions": {
      "PromptTemplate": [
        {
          "name": "review-pr",
          "description": "Review the current branch diff for defects and missing tests.",
          "arguments": [
            { "name": "base", "description": "Target branch name.", "required": false, "default": "main" }
          ],
          "template": "Review changes against {{base}} and cite file paths and line numbers."
        }
      ]
    }
  }
  ```
- **Worker provider form**: `{ "provider": "main" }` implementing `defineExtensionPoint("PromptTemplate", handler)` for dynamic expansion (for example reading workspace files via `workspace.read` or recent turns via `session.read` before building the prompt text).
- **Validation and precedence**:
  - `name`: 1–64 ASCII lowercase letters, digits, `-`, `_`, `:`; cannot collide with reserved built-in command prefixes (`%status`, `/compact`, etc.). Duplicate names resolve deterministically (workspace override > built-in plugin > ordinal plugin ID) with diagnostics.
  - Template expansion output strictly enters the turn as `ChatRole.User` text (never `ChatRole.System`).
  - **Unified turn input budget**: Expanded template text, raw user text, and any `UserPromptSubmit` `additionalUserContext` share `AgentSessionOptions.MaxInputCharacters` (default `32,000` UTF-16 chars). Template expansion is bounded to `MaxInputCharacters` and `additionalUserContext` is bounded to `min(4,096 chars per plugin, 8,192 chars total, remaining budget)`. If the combined user turn still exceeds `MaxInputCharacters`, the submission fails closed with typed `submission_too_large` rather than silently truncating user intent or violating `AgentSession`'s input ceiling.
  - Static template interpolation supports only declared argument placeholders (`{{arg}}`) and never executes expressions or shell commands.
  - Completion discovery exposes active `PromptTemplate` names, descriptions, and argument metadata alongside skills and commands in `/v1/prompts` and frontend composer completion.

### 2.2 Pre-Submit Governance Hook (`UserPromptSubmit`)

Allows policy, redaction, and routing plugins to inspect or reject a user submission before `AgentSession.StartTurnAsync` starts a run.

- **Extension point**: `UserPromptSubmit` (`ReplExtensionPointName.UserPromptSubmit`), authorized via `inspections.agentHooks` (same approval-fingerprinted declaration gate as `AgentToolPreInvoke`). Receiving `text` additionally requires `inspections.userInputRead: true` or `inspections.contentReadAll: true` per the content-access matrix above.
- **Context and return contract** (`@maieutics/plugin-sdk`):
  ```ts
  export interface UserPromptSubmitContext {
    readonly submissionId: string;
    readonly sessionId: string;
    /** Present only with inspections.userInputRead or inspections.contentReadAll. */
    readonly text?: string;
    readonly templateName?: string | null;
    readonly attachmentCount: number;
    readonly workspaceRoot: string | null;
    readonly options: Readonly<Record<string, unknown>>;
  }

  export type UserPromptSubmitDecision =
    | { readonly decision: "allow"; readonly additionalUserContext?: string }
    | { readonly decision: "deny"; readonly reason?: string };
  ```
- **Execution semantics, retry idempotency, and admission ordering (`FrontendSessionService` / `FrontendTurnQueue`)**:
  - Because `FrontendTurnQueue` retries transient `agent_busy` admissions up to 3 times (`FrontendTurnQueue.cs`), dynamic `PromptTemplate` expansion and `UserPromptSubmit` evaluation must **not** re-execute on every queue retry.
  - Each logical user submission is assigned a stable `submissionId` when accepted by `FrontendSessionService` / `FrontendTurnQueue`. Template expansion and `UserPromptSubmit` run **once** per `(submissionId, pluginGenerationEpoch)` and produce a prepared `AgentTurn` + decision snapshot cached on the pending submission.
  - On an `agent_busy` retry, the cached prepared turn is reused verbatim without re-invoking plugins, unless `PluginHostManager`'s approval/reload generation changed since preparation — in which case `UserPromptSubmit` re-validates once against the new generation before admission.
  - Hooks execute in deterministic order (`pluginId`, `exportName`, ordinal) under a shared 5-second wall-clock budget.
  - **Aggregation**:
    - Any `deny` (or active hook error/timeout) rejects the submission cleanly with typed frontend error `submission_denied` and sanitized `reason` (≤ 256 chars) without mutating transcript history.
    - `additionalUserContext` segments (bounded by the unified `MaxInputCharacters` budget above) are appended as clearly delimited `ChatRole.User` context blocks; hooks cannot rewrite the user's raw authored text or inject `ChatRole.System` instructions.
  - **Stale/revoked hooks**: Skipped rather than becoming a global veto, matching `AgentToolPreInvoke`.

---

## 3. Completion Verification Gate (`TurnStop`)

Enables reliable verify-before-stop workflows (for example running a fast build/lint check, asserting required citations, or verifying policy compliance when the model finishes a turn) without letting plugins trap the session in an infinite loop.

- **`Maieutics.Agent` boundary (explicit in-run state machine)**:
  - Add an optional `AgentTurnStopHook? TurnStop` delegate and `int MaxTurnStopContinuations` (default `2`, hard ceiling `5`) on `AgentSessionOptions`.
  - `TurnStop` is modeled as an **explicit state transition inside the same `AgentRun` and the same `ToolInvocationState`** — never by restarting a fresh `GetStreamingResponseAsync` invocation with reset counters.
  - **Unified cumulative turn budgets**: One shared turn-level budget object tracks every continuation within the run:
    - `MaxModelIterationsPerTurn`: shared monotonically increasing model-iteration counter across the initial pass and all `TurnStop` continuations, preserving exact tool-call-to-iteration index alignment in `AgentSession`. If remaining model iterations reach `0`, `TurnStop` is skipped and the run commits cleanly.
    - `MaxToolCallsPerTurn`, `MaxBuiltinToolCalls` (hosted tools), `MaxResponseCharacters`, and `MaxTurnDuration`: all cumulative across continuations — a continuation never resets any budget.
  - When the model finishes streaming a response with no further tool calls (and the turn was not cancelled, failed, truncated, or already at `MaxModelIterationsPerTurn` / `MaxToolCallsPerTurn` / `MaxTurnDuration`), `AgentSession` transitions to `VerifyingStop` and invokes `TurnStop` before finalizing `BuildCompletedMessagesAsync` and committing the turn.
  - When `TurnStop` is `null`, `AgentSession` commits immediately with zero overhead.
- **Extension point**: `TurnStop` (`ReplExtensionPointName.TurnStop`), authorized via `inspections.agentHooks`.
- **Context and return contract**:
  ```ts
  export interface TurnStopContext {
    readonly sessionId: string;
    readonly runId: string;
    readonly runKind: "root" | "subagent";
    readonly continuationAttempt: number;
    readonly maxContinuations: number;
    /** Present only with inspections.assistantOutputRead or inspections.contentReadAll. */
    readonly assistantText?: string;
    readonly toolsInvoked: readonly string[];
    readonly workspaceRoot: string | null;
    readonly options: Readonly<Record<string, unknown>>;
  }

  export type TurnStopDecision =
    | { readonly decision: "accept" }
    | { readonly decision: "continue"; readonly feedback: string; readonly reason?: string };
  ```
  - `assistantText` is bounded to 16,384 chars and omitted unless the plugin holds `inspections.assistantOutputRead` or `inspections.contentReadAll`.
- **Kernel enforcement, transcript semantics, and cancellation**:
  - Deterministic hook order (`pluginId`, `exportName`) under a 10-second per-check budget (linked to the turn's `loopToken` and `MaxTurnDuration`).
  - If all active hooks return `accept` (or fail/time out — **fail-open on hook failure** for `TurnStop`, with warning diagnostics, so a broken verifier never blocks the user from receiving an answer), the turn commits normally.
  - If one or more hooks return `continue` and `continuationAttempt < MaxTurnStopContinuations` (with remaining `MaxModelIterationsPerTurn` > 0):
    - The kernel aggregates bounded `feedback` blocks (≤ 2,048 chars per plugin, ≤ 6,144 chars total), emits a typed `AgentTurnContinuationRequested` event (so frontends show why the turn continued), appends a synthetic continuation message tagged with kernel metadata (`AdditionalProperties["maieutics.continuationFeedback"] = true`, serialized on `ChatRole.User` for model providers), increments `continuationAttempt`, and continues the same in-run model loop under the shared budgets.
  - **Canonical transcript & replay rules**:
    - Intermediate assistant replies that failed `TurnStop` verification and the kernel-tagged synthetic continuation feedback remain inside the single committed `AgentTranscriptTurn.Messages` sequence (preserving exact model context for subsequent turns), while `AgentTranscriptCodec` preserves the `maieutics.continuationFeedback` marker so UI replay, `session.read`, and `AgentAuthoredInput` never misclassify verifier feedback as human-authored input.
    - `session.read` (`getRecentTurns`) projects `userText` from the original authored user message and `assistantText` from the final accepted assistant message, excluding synthetic continuation feedback.
  - **Cancellation during continuation**: If cancelled or `MaxTurnDuration` expires while verifying or running a continuation, `run.InterruptedTurnMessages` and `run.InterruptedUsage` capture all completed model iterations, tool rounds, and intermediate assistant messages up to the interruption point using the existing truncated/interrupted turn commit boundary — never discarding completed tool state.
  - Once `continuationAttempt >= MaxTurnStopContinuations` (or model iterations are exhausted), the kernel forces turn completion and records a diagnostic note rather than calling `TurnStop` again.
  - Subagent runs default to skipping `TurnStop` unless the hook explicitly opts into `runKind: "subagent"` (preventing root verification hooks from slowing down read-only research subagents).

---

## 4. Expanded `SessionLifecycle` Events

Extend `PluginHostManager.AgentHooks.cs` and `AgentSession` so `SessionLifecycle` plugins observe subagent and compaction transitions without introducing bespoke hook kinds.

- **New lifecycle events** (additive to `created`, `resumed`, `forked`, `turn.beforeSubmit`, `turn.completed`):
  - `subagent.started`: `{ sessionId, runId, childSessionId, childRunId, profile? }`
  - `subagent.settled`: `{ sessionId, runId, childSessionId, childRunId, status, profile? }`
  - `compaction.before`: `{ sessionId, trigger, turnCount, cutoffTurns, retainedTurns }`
  - `compaction.after`: `{ sessionId, trigger, summarizedTurns, retainedTurns, summaryCharacters }`
- **Semantics**:
  - All new events are observational (fire-and-forget within a 5-second bounded wait; failures log warnings and never fail the run or compaction).
  - `compaction.before` runs ahead of `CompactCoreAsync` summarization so intelligence plugins with `session.read` + `memory.write` + `model.complete` can archive durable decisions into persistent memory before older turns are compressed.
  - No raw prompt content, reasoning, or tool payloads are carried on these events; plugins requiring turn excerpts must declare `session.read`.

---

## 5. Controlled `AgentToolPostInvoke` Output Sanitization

Currently `AgentToolPostInvoke` is strictly observational (`void` return). Adding an opt-in, bounded output transformation lets security and developer-experience plugins redact secrets/PII or condense noisy tool outputs before they enter the model's next context window.

- **Permission and approval boundary**:
  - Output transformation requires an explicit opt-in flag in `maieutics.json`:
    ```json
    {
      "inspections": {
        "agentHooks": { "main": ["AgentToolPostInvoke"] },
        "contentReadAll": true,
        "toolResultTransform": true
      }
    }
    ```
  - `inspections.toolResultTransform` enters `PluginDeclarationFingerprint` and is surfaced explicitly during `%plugin review` / approval UI. A plugin declaring only `AgentToolPostInvoke` remains read-only and its return value is ignored.
- **Return contract**:
  ```ts
  export type AgentToolPostInvokeResult =
    | void
    | {
      readonly action: "keep";
    }
    | {
      readonly action: "replace";
      readonly result: unknown;
      readonly note?: string;
    };
  ```
- **Exact kernel pipeline ordering & failure semantics**:
  - In `AgentSession`, the tool-completion pipeline executes in the following strict order so unredacted secrets/PII never leak into storage, events, or history:
    1. **Raw tool completion**: Tool returns raw structured result and any media/binary parts.
    2. **Transform chain (`AgentToolPostInvoke` with `toolResultTransform: true`)**: Runs **before** object-store spillover (`MaxToolResultBytes`), event publication, and transcript persistence, chaining deterministically by `(pluginId, exportName)` ordinal order under a 3-second budget per hook.
    3. **Envelope re-validation**: Kernel validates replacement envelopes — cannot change `status` from `"error"`/`"denied"` to `"ok"`, cannot fabricate `object://` references, and preserves binary/media part identities unless explicitly redacted by the hook.
    4. **Object-store spillover**: Oversized **post-sanitization** envelopes exceeding `MaxToolResultBytes` spill to the object store (guaranteeing raw unredacted content is never persisted in the object store).
    5. **Observational `AgentToolPostInvoke` hooks**, **`AgentToolFinished` event publication**, and **canonical turn persistence** all observe the post-sanitization envelope.
  - **Failure semantics**: Plugins declare `toolResultTransformFailurePolicy: "failOpen" | "failClosed"` (default `"failOpen"` for summarization/enrichment hooks, which keeps the previous valid envelope with a warning; security/redaction hooks opt into `"failClosed"`, which replaces the tool output with a bounded kernel redaction stub `"Tool output withheld because a required redaction hook failed or timed out."` rather than leaking unredacted content).

---

## 6. Unified Plugin `settingsSchema` and `options` Plumbing

Currently `Prompts.Contributors.*.Options` is handled separately from `Compaction.Contributors` and `SessionTitle`, and both `CompactionPromptContext.options` and `SessionTitleContext.options` forward `{}`.

- **Manifest declaration (`settingsSchema`)**:
  - Plugins may declare a bounded JSON Schema (subset: `object` root, primitive/array/object properties, `default`, `enum`, `minimum`, `maximum`, `maxLength`, `description`, `title`, `writeOnly`; max 32 KB, max 64 properties, no `$ref` network URIs) in `maieutics.json`:
    ```json
    {
      "settingsSchema": {
        "type": "object",
        "additionalProperties": false,
        "properties": {
          "strictMode": { "type": "boolean", "default": false, "description": "Require clean lint before stop." },
          "maxRetries": { "type": "integer", "minimum": 0, "maximum": 3, "default": 1 }
        }
      }
    }
    ```
  - `settingsSchema` is validated at manifest load time and enters `PluginDeclarationFingerprint`.
- **Host configuration (`Maieutics:Plugins:Settings`) and type fidelity**:
  - Add a unified `Plugins.Settings` dictionary (`pluginId -> JsonElement`) in `MaieuticsOptions` participating in `MaieuticsRuntimeConfiguration`'s configuration fingerprint and live reload.
  - **Preserve native JSON types**: Because `IConfiguration` flattens JSON to strings (and `MaieuticsRuntimeConfiguration`'s existing section-to-JSON conversion infers scalar types and stringifies array scalars), `Plugins.Settings` must be read directly from the source `maieutics.json` `JsonDocument` (preserving exact `string` / `number` / `boolean` / `null` / array / object JSON types for schema validation). Environment/CLI overrides targeting scalar keys are parsed strictly against the target property's declared JSON Schema type rather than heuristic inference.
  - **Legacy merge + secondary validation**: Existing `Prompts.Contributors.<id>.Options` remains supported and merges over `Plugins.Settings.<id>` for prompt contributors; schema validation runs **after** the merge so invalid legacy overrides cannot bypass `settingsSchema`. Invalid merged values fall back to schema defaults with a reload diagnostic (never crashing reload).
  - **Sensitive setting masking**: Any property marked `"writeOnly": true` in `settingsSchema` is accepted during configuration load and passed to the plugin worker, but is masked/omitted from `FrontendManagementSnapshot`, `%status`, and diagnostic logs.
- **Universal `options` delivery**:
  - Wire the resolved, schema-validated `JsonElement` object into `SystemPrompt`, `CompactionPrompt`, `SessionTitle`, `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, and `AgentToolPreInvoke` / `AgentToolPostInvoke` contexts.
- **Management UI integration**:
  - Expose `settingsSchema` and effective non-sensitive settings in `FrontendManagementSnapshot` so VS Code and Web management views can render typed plugin configuration forms automatically.

---

## 7. Phased Implementation Plan

Aligned with the cross-document implementation sequence:

1. **Unified Content-Access Authorization, Fingerprints, and Typed Settings Snapshots**
   - Implement `inspections.userInputRead`, `inspections.assistantOutputRead`, and `inspections.toolResultTransform` in `PluginManifest`, `PluginDeclarationFingerprint`, and `%plugin review`.
   - Implement direct `JsonDocument`-backed `Maieutics:Plugins:Settings` loading with type fidelity and sensitive-field masking.
2. **`settingsSchema`, Expanded `SessionLifecycle` Events, `PromptTemplate`, and `UserPromptSubmit`**
   - Add `settingsSchema` validation and wire resolved `options` into `CompactionPrompt`, `SessionTitle`, and `SystemPrompt` (with secondary post-merge validation for legacy `Prompts.Contributors.*.Options`).
   - Emit `subagent.started`, `subagent.settled`, `compaction.before`, and `compaction.after` on `SessionLifecycle`.
   - Add `PromptTemplateContributionKind`, unified `MaxInputCharacters` turn-input budgeting, and `submissionId`-cached idempotent `UserPromptSubmit` in `FrontendSessionService` / `FrontendTurnQueue`.
3. **`TurnStop` In-Run State Machine and `AgentToolPostInvoke` Transform Chain**
   - Implement `TurnStop` as an in-run state transition sharing `MaxModelIterationsPerTurn`, `MaxToolCallsPerTurn`, `MaxBuiltinToolCalls`, `MaxResponseCharacters`, and `MaxTurnDuration`, with `maieutics.continuationFeedback` transcript/replay markers.
   - Implement pre-spillover `AgentToolPostInvoke` transform chaining with explicit `failOpen`/`failClosed` policy.

---

## 8. Verification and Acceptance Criteria

- **NativeAOT and SDK Gates**: All new DTOs and manifest schemas use source-generated `JsonSerializerContext`; `dotnet build Maieutics.slnx -warnaserror`, `deno fmt --check`, `deno lint`, and `npm run build --prefix docs && node --test docs/.vitepress/site.test.mjs` pass.
- **Security and Content-Access Boundaries**:
  - Declaring `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, `inspections.userInputRead`, `inspections.assistantOutputRead`, `inspections.toolResultTransform`, or `settingsSchema` is never approval-exempt, alters `PluginDeclarationFingerprint`, and requires re-approval on change.
  - Negative authorization tests prove plugins without `userInputRead`/`contentReadAll` never receive `UserPromptSubmit.text`, plugins without `assistantOutputRead`/`contentReadAll` never receive `TurnStop.assistantText`, and plugins without `toolResultTransform` cannot alter tool results.
- **Loop, Budget, and Persistence Correctness**:
  - `UserPromptSubmit` tests prove `agent_busy` queue retries do not re-execute templates/hooks, combined input enforces `MaxInputCharacters` (`submission_too_large`), and `additionalUserContext` enters only `ChatRole.User`.
  - `TurnStop` tests prove continuations share `MaxModelIterationsPerTurn`, `MaxToolCallsPerTurn`, `MaxBuiltinToolCalls`, `MaxResponseCharacters`, and `MaxTurnDuration`, stop at `MaxTurnStopContinuations`, preserve `maieutics.continuationFeedback` separation on replay/`session.read`, commit clean truncated turns on cancellation, fail-open on broken hooks, and skip stale/revoked hooks.
  - `AgentToolPostInvoke` transform tests prove redaction runs **before** object-store spillover (raw secret never stored in object store), error/denied statuses cannot be rewritten to `ok`, and `failClosed` redaction hooks withhold output on error/timeout.
  - `settingsSchema` tests prove exact JSON scalar/array type preservation (no stringification corruption), post-merge validation over legacy `Prompts.Contributors.*.Options`, `writeOnly` masking in management snapshots/logs, and live-reload propagation.
- **Cross-Platform Parity**: Real kernel + Deno plugin-host tests verify `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, and `settingsSchema` across Linux, macOS, and Windows.
