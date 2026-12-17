# Agent Hooks, User Submission Plane, and Loop Governance

This document defines the first wave of the next Maieutics extensibility roadmap: completing the Agent lifecycle hook architecture, adding a dedicated user-submission plane, introducing a bounded completion verification gate, and unifying plugin configuration schemas. It builds on [Prompt Orchestration](archive/prompt-orchestration.md) and [Plugin Companion Capabilities and Agent Extension Surfaces](archive/plugin-capabilities-and-agent-extensions.md).

**Recommended implementation order**: **1 of 3** (foundational). Both [External Agent Plugin and Declarative Asset Compatibility](external-agent-plugin-compatibility.md) and [Inline Tool Presenters and Assistant Artifact Rendering](inline-tool-and-artifact-rendering.md) build on the `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, lifecycle events, and `settingsSchema` contracts introduced here.

---

## 1. Goals, Scope, and Kernel-Ownership Boundaries

### Goals

- **Close the Agent loop governance gap**: Give plugins deterministic, monotonic participation at every key boundary of a turn — before user submission (`UserPromptSubmit` / `PromptTemplate`), before tool execution (`AgentToolPreInvoke`, already shipped), after tool execution (`AgentToolPostInvoke` bounded sanitization), before turn completion (`TurnStop`), and across subagent/compaction lifecycle transitions.
- **Unify plugin configuration**: Replace ad-hoc C# options bindings and reserved empty `options: {}` placeholders with a single declarative manifest `settingsSchema` and validated per-plugin configuration channel shared by all extension points.
- **Preserve one security and approval stack**: Every new extension point, hook declaration, and opt-in transformation privilege flows through `ContributionKindCatalog`, `PluginDeclarationFingerprint`, and `PluginApprovalStore`.
- **Keep `Maieutics.Agent` host-neutral**: All new delegates on `AgentSessionOptions` remain optional with clean standalone fallbacks when no plugin host is attached.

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
  - Template expansion output is bounded to `32,768` characters and strictly enters the turn as `ChatRole.User` text (never `ChatRole.System`).
  - Static template interpolation supports only declared argument placeholders (`{{arg}}`) and never executes expressions or shell commands.
  - Completion discovery exposes active `PromptTemplate` names, descriptions, and argument metadata alongside skills and commands in `/v1/prompts` and frontend composer completion.

### 2.2 Pre-Submit Governance Hook (`UserPromptSubmit`)

Allows policy, redaction, and routing plugins to inspect or reject a user submission before `AgentSession.StartTurnAsync` starts a run.

- **Extension point**: `UserPromptSubmit` (`ReplExtensionPointName.UserPromptSubmit`), authorized via `inspections.agentHooks` (same approval-fingerprinted declaration gate as `AgentToolPreInvoke`).
- **Context and return contract** (`@maieutics/plugin-sdk`):
  ```ts
  export interface UserPromptSubmitContext {
    readonly sessionId: string;
    readonly text: string;
    readonly templateName?: string | null;
    readonly attachmentCount: number;
    readonly workspaceRoot: string | null;
    readonly options: Readonly<Record<string, unknown>>;
  }

  export type UserPromptSubmitDecision =
    | { readonly decision: "allow"; readonly additionalUserContext?: string }
    | { readonly decision: "deny"; readonly reason?: string };
  ```
- **Execution semantics in `FrontendSessionService.BuildTurnAsync` / `AgentSession`**:
  - Runs after `PromptTemplate` expansion and before acquiring the run slot.
  - Hooks execute in deterministic order (`pluginId`, `exportName`, ordinal) under a shared 5-second wall-clock budget.
  - **Aggregation**:
    - Any `deny` (or active hook error/timeout) rejects the submission cleanly with typed frontend error `submission_denied` and sanitized `reason` (≤ 256 chars) without mutating transcript history.
    - `additionalUserContext` segments (bounded to 4,096 chars per plugin, 16,384 chars total) are appended as clearly delimited `ChatRole.User` context blocks; hooks cannot rewrite the user's raw authored text or inject `ChatRole.System` instructions.
  - **Stale/revoked hooks**: Skipped rather than becoming a global veto, matching `AgentToolPreInvoke`.

---

## 3. Completion Verification Gate (`TurnStop`)

Enables reliable verify-before-stop workflows (for example running a fast build/lint check, asserting required citations, or verifying policy compliance when the model finishes a turn) without letting plugins trap the session in an infinite loop.

- **`Maieutics.Agent` boundary**:
  - Add an optional `AgentTurnStopHook? TurnStop` delegate and `int MaxTurnStopContinuations` (default `2`, hard ceiling `5`) on `AgentSessionOptions`.
  - When the model finishes streaming a response with no further tool calls (and the turn was not cancelled, failed, truncated, or already at `MaxToolCallsPerTurn` / `MaxTurnDuration`), `AgentSession` invokes `TurnStop` before finalizing `BuildCompletedMessagesAsync` and committing the turn.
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
    readonly assistantText: string;
    readonly toolsInvoked: readonly string[];
    readonly workspaceRoot: string | null;
    readonly options: Readonly<Record<string, unknown>>;
  }

  export type TurnStopDecision =
    | { readonly decision: "accept" }
    | { readonly decision: "continue"; readonly feedback: string; readonly reason?: string };
  ```
  - `assistantText` is bounded to 16,384 chars and omitted unless the plugin holds `inspections.contentReadAll`.
- **Kernel enforcement**:
  - Deterministic hook order (`pluginId`, `exportName`) under a 10-second per-check budget (linked to the turn's `loopToken` and `MaxTurnDuration`).
  - If all active hooks return `accept` (or fail/time out — **fail-open on hook failure** for `TurnStop`, with warning diagnostics, so a broken verifier never blocks the user from receiving an answer), the turn commits normally.
  - If one or more hooks return `continue` and `continuationAttempt < MaxTurnStopContinuations`:
    - The kernel aggregates bounded `feedback` blocks (≤ 2,048 chars per plugin, ≤ 6,144 chars total), appends a synthetic continuation prompt to the in-flight model loop (emitting a typed `AgentTurnContinuationRequested` event so frontends display why the turn continued), increments `continuationAttempt`, and runs another model pass inside the same turn budget (`MaxTurnDuration` and `MaxToolCallsPerTurn` still apply).
  - Once `continuationAttempt >= MaxTurnStopContinuations`, the kernel forces turn completion and records a diagnostic note rather than calling `TurnStop` again.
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
- **Kernel enforcement**:
  - Runs in `AgentSession` after tool completion and before `PublishResultAsync` / model return, under a strict 3-second budget per hook.
  - Replacement envelopes are re-validated by the kernel: must stay within the tool result byte ceiling, cannot alter `status` from `"error"`/`"denied"` to `"ok"`, and cannot fabricate or drop kernel-owned `object://` artifact references unless explicitly redacted.
  - When a hook fails, times out, or returns an invalid shape, the kernel keeps the previous valid result and logs a safe warning (never drops tool execution outcomes).
  - Multiple transform hooks chain deterministically by `(pluginId, exportName)` ordinal order.

---

## 6. Unified Plugin `settingsSchema` and `options` Plumbing

Currently `Prompts.Contributors.*.Options` is handled separately from `Compaction.Contributors` and `SessionTitle`, and both `CompactionPromptContext.options` and `SessionTitleContext.options` forward `{}`.

- **Manifest declaration (`settingsSchema`)**:
  - Plugins may declare a bounded JSON Schema (subset: `object` root, primitive/array/object properties, `default`, `enum`, `minimum`, `maximum`, `maxLength`, `description`, `title`; max 32 KB, max 64 properties, no `$ref` network URIs) in `maieutics.json`:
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
- **Host configuration (`Maieutics:Plugins:Settings`)**:
  - Add a unified `Plugins.Settings` dictionary (`pluginId -> JsonElement`) in `MaieuticsOptions` participating in `MaieuticsRuntimeConfiguration`'s configuration fingerprint and live reload.
  - At reload/snapshot time, the kernel validates configured values against each active plugin's `settingsSchema`, fills declared defaults, and falls back to schema defaults with a diagnostic when user configuration is invalid (never crashing reload).
  - Existing `Prompts.Contributors.<id>.Options` remains supported and merges cleanly over `Plugins.Settings.<id>` for prompt contributors.
- **Universal `options` delivery**:
  - Wire the resolved, schema-validated `JsonElement` object into `SystemPrompt`, `CompactionPrompt`, `SessionTitle`, `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, and `AgentToolPreInvoke` / `AgentToolPostInvoke` contexts.
- **Management UI integration**:
  - Expose `settingsSchema` and effective (non-secret) settings in `FrontendManagementSnapshot` so VS Code and Web management views can render typed plugin configuration forms automatically.

---

## 7. Phased Implementation Plan

1. **Unified Plugin Settings (`settingsSchema` + `Plugins.Settings`)**
   - Add `settingsSchema` parsing/validation to `PluginManifest` and `PluginDeclarationFingerprint`.
   - Add `MaieuticsOptions.Plugins.Settings` and wire resolved options into `CompactionPrompt`, `SessionTitle`, and `SystemPrompt` (eliminating the `{}` placeholders).
2. **Expanded `SessionLifecycle` Events**
   - Emit `subagent.started`, `subagent.settled`, `compaction.before`, and `compaction.after` from `AgentSession` / `AgentSubagentHost` and whitelist them in `PluginHostManager.AgentHooks.cs`.
3. **User Submission Plane (`PromptTemplate` + `UserPromptSubmit`)**
   - Add `PromptTemplateContributionKind` to `ContributionKindCatalog`, expose templates in `/v1/prompts` and composer completion, and wire `UserPromptSubmit` into `FrontendSessionService.BuildTurnAsync` with `AgentAuthoredInput` preservation.
4. **Completion Verification Gate (`TurnStop`)**
   - Add `AgentTurnStopHook`, `MaxTurnStopContinuations`, and `AgentTurnContinuationRequested` to `Maieutics.Agent`, wire `PluginHostManager.CaptureTurnStopHook()`, and surface continuation diagnostics in `FrontendConversationView`.
5. **Controlled `AgentToolPostInvoke` Output Sanitization**
   - Add `inspections.toolResultTransform` to `PluginManifest` and `PluginDeclarationFingerprint`, implement bounded chained replacement in `AgentSession`, and enforce monotonic status/size invariants.

---

## 8. Verification and Acceptance Criteria

- **NativeAOT and SDK Gates**: All new DTOs and manifest schemas use source-generated `JsonSerializerContext`; `dotnet build Maieutics.slnx -warnaserror`, `deno fmt --check`, `deno lint`, and `npm run build --prefix docs && node --test docs/.vitepress/site.test.mjs` pass.
- **Security and Approval Boundaries**:
  - Declaring `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, `inspections.toolResultTransform`, or `settingsSchema` is never approval-exempt, alters `PluginDeclarationFingerprint`, and requires re-approval on change.
  - `UserPromptSubmit` deny rejects before `StartTurnAsync`; `additionalUserContext` enters only `ChatRole.User`, never `ChatRole.System`.
  - `TurnStop` tests prove bounded continuations stop at `MaxTurnStopContinuations`, respect `MaxTurnDuration` / `MaxToolCallsPerTurn`, fail-open on broken hooks, and skip stale/revoked hooks.
  - `AgentToolPostInvoke` transform tests prove unauthorized plugins cannot alter results, error/denied statuses cannot be rewritten to `ok`, and oversized/failing replacements fall back to the prior valid envelope.
  - `settingsSchema` tests prove invalid user settings degrade safely to schema defaults and live-reload propagates updated options to `CompactionPrompt` and `SessionTitle`.
- **Cross-Platform Parity**: Real kernel + Deno plugin-host tests verify `PromptTemplate`, `UserPromptSubmit`, `TurnStop`, and `settingsSchema` across Linux, macOS, and Windows.
