# Plugin Companion Capabilities and Agent Extension Surfaces

This document defines the next wave of Maieutics plugin extensibility, building on the declarative segmented prompt orchestration and built-in Deno plugin architecture in [Prompt Orchestration](archive/prompt-orchestration.md). It introduces:

1. **Three foundational companion capability APIs** (`model.complete`, `session.read`, `memory.read`/`memory.write`) that extend `PluginCapabilityCatalog` and reuse the existing `PluginDeclarationFingerprint` / `PluginApprovalStore` security stack.
2. **Four high-leverage Agent extension surfaces** — declarative subagent role presets (`SubagentProfile`), extensible history compaction (`CompactionPrompt`), pluginized automatic session titling (`SessionTitle`), and monotonic tool-policy/scoped-approval extensions (`AgentToolPreInvoke` three-way decisions and declarative plugin `Tool` `approvalScope`).
3. **Clear kernel-ownership boundaries** specifying which authority invariants remain permanently in C#.

---

## 1. Goals, Scope, and Kernel-Ownership Boundaries

### Goals

- **Reuse one permission and approval stack**: Every new capability enters `PluginCapabilityCatalog`, every new declarative extension enters `ContributionKindCatalog`, and every third-party declaration flows through `PluginDeclarationFingerprint` and `PluginApprovalStore`. No parallel permission system is added.
- **Dogfood through built-in Deno plugins**: Standalone intelligence/policy surfaces that are not coupled to transactional C# state machines — default compaction guidance, automatic title generation, and optional built-in subagent presets — move onto `deno/maieutics-builtin-plugins/` using the same contracts available to third-party plugins.
- **Keep `Maieutics.Agent` host-neutral**: Every new hook or composer surface on `AgentSessionOptions` has a clean standalone fallback when no host plugin orchestrator is attached.
- **Enforce monotonic security invariants**: Plugins may narrow subagent tools/budgets, add compaction guidance, or escalate tool calls to human approval/denial, but can never escalate permissions, bypass kernel-required approvals, read credentials, or mutate canonical history directly.

### Non-Goals (Deferred Separate-Plane Extensions)

The following surfaces live on distinct UI/submission planes and are deliberately outside this document's implementation scope:

- **User-submission prompt macros / templates** (`PromptTemplate` / `InputExpander` unifying `@skill`, `@prompt`, and slash prompt macros into `ChatRole.User`).
- **Inline assistant artifact / fenced-block renderers** (`ArtifactPresenter` / MIME presenters inside `maieutics-output-renderer`).

### Kernel Invariants That Stay in C#

The following responsibilities never move to Deno plugins:

- **Filesystem containment and permission adjudication**: `WorkspaceSnapshot`, `WorkspacePermissionSurface` (deny-wins), and `ProcessSandbox` enforcement remain exclusively in C#.
- **Transactional state machines and persistence**: SQLite transcript storage, checkpoint/rollback, `AgentSession` single-run/tool-loop execution, and `SessionTitleService`'s `ControlRevision` fencing stay in C#.
- **High-frequency editing and PTY tools**: Workspace read/edit/patch tools and terminal PTY supervision remain in C#.
- **Credentials and transport authentication**: Provider API keys, OAuth tokens, frontend bearer tokens, and Windows named-pipe bootstrap credentials never cross into plugin workers.

---

## 2. Foundational Companion Capability APIs

All new capabilities live in `PluginCapabilityCatalog` (`Maieutics/Control/ReplControlMessages.cs`), dispatch through `PluginHostManager` (verifying `IsPluginActiveLock(pluginId)` and manifest capability grants on every call), use source-generated JSON serialization (`JsonSerializerContext`), and are exposed as typed helpers with full JSDoc on `capabilities` in `@maieutics/plugin-sdk`.

### 2.1 `model.complete` — Bounded, Tool-Free Auxiliary Model Completion

Enables plugins (built-in and approved external) to invoke a configured host model profile for auxiliary tasks (summarization, naming, memory extraction, classification) without needing provider API keys or Deno `--allow-net` permissions.

- **Capability name**: `"model.complete"`
- **SDK surface**: `capabilities.model.complete(request, options?)`
- **Request schema**:
  ```ts
  export interface ModelCompleteRequest {
    /** Optional configured profile ID; omit to use the active default/selected profile. */
    readonly profile?: string;
    /** Optional system instruction for this auxiliary call (bounded to 8,192 chars). */
    readonly systemPrompt?: string;
    /** User prompt input text (non-empty, bounded to 32,768 chars). */
    readonly input: string;
    /** Requested output token ceiling (default 256, clamped by kernel to 1..2,048). */
    readonly maxOutputTokens?: number;
  }

  export interface ModelCompleteResult {
    readonly text: string;
    readonly modelId: string;
    readonly truncated: boolean;
  }
  ```
- **Kernel enforcement**:
  - Acquires a profile lease from `MaieuticsRuntimeConfiguration` (using the named profile if allowed or the active default profile) and **always disposes the lease** in `finally` regardless of success, timeout, or cancellation.
  - Invokes `IChatClient` strictly with `ToolMode = ChatToolMode.None`, no tools, and no canonical transcript mutation.
  - Enforces hard kernel ceilings: input ≤ 32,768 chars, systemPrompt ≤ 8,192 chars, output tokens ≤ 2,048, response text ≤ 32,768 chars, wall-clock timeout default 15s (max 30s), and bounded per-plugin concurrency (e.g. max 2 in-flight calls per plugin, configurable in `maieutics.json`).
  - Never holds locks across awaits and never logs provider headers, tokens, or prompt secrets.
  - Typed error codes: `model_invalid_arguments`, `model_profile_unknown`, `model_unavailable`, `model_rate_limited`, `model_timeout`.

### 2.2 `session.read` — Bounded Read-Only Session Context

Gives lifecycle, command, and intelligence plugins bounded read-only visibility into session metadata and recent turn excerpts without exposing private reasoning, raw system prompts, or secrets.

- **Capability name**: `"session.read"`
- **SDK surface**: `capabilities.session.getMetadata(options?)`, `capabilities.session.getRecentTurns(options?)`
- **Methods**:
  - `getMetadata({ sessionId? })` → `{ sessionId, title, titleMode, manualTitle, turnCount, modelProfile, createdAt, updatedAt }` (defaults to the foreground session when `sessionId` is omitted).
  - `getRecentTurns({ sessionId?, maxTurns?, maxCharacters? })` → `{ sessionId, turns: Array<{ runId, userText, assistantText, createdAt }>, truncated }`.
- **Kernel enforcement**:
  - Strictly read-only projection over committed canonical turns; strips private reasoning blocks, raw `SystemPrompt` / `SystemInstructions`, binary attachment bytes, and tool approval payloads.
  - Hard bounds: `maxTurns` defaults to `6` (capped at `16`), `maxCharacters` defaults to `16_384` (capped at `32_768`).
  - Typed error codes: `session_invalid_arguments`, `session_not_found`, `session_unavailable`.

### 2.3 `memory.read` and `memory.write` — Scoped Persistent Memory Access

Splits memory access into separate read and write capabilities so read-only context/sync plugins never request write authority.

- **Capability names**: `"memory.read"`, `"memory.write"`
- **SDK surface**:
  - `capabilities.memory.list(scope, options?)` and `capabilities.memory.find(scope, id, options?)` (require `memory.read`).
  - `capabilities.memory.write(scope, input, options?)` and `capabilities.memory.delete(scope, id, options?)` (require `memory.write`).
  - `scope`: `"user" | "project"`.
- **Kernel enforcement**:
  - Delegates directly to `MemoryStore` (`Maieutics/Memory/MemoryStore.cs`), preserving its existing bounds (`MaximumNotesPerScope = 256`, `MaximumNoteCharacters = 4_000`), lock discipline, and atomic JSON persistence.
  - Typed error codes: `memory_invalid_arguments`, `memory_limit_reached`, `memory_not_found`, `memory_unavailable`.

---

## 3. Agent Extension Surfaces

### 3.1 Declarative Subagent Role Presets (`SubagentProfile`)

Allows built-in plugins, approved external plugins, and `maieutics.json` to define reusable subagent roles (for example `researcher`, `reviewer`, `planner`) instead of requiring the parent model to synthesize ad-hoc instructions and tool allowlists on every `agent_spawn` call.

- **Contribution kind**: `SubagentProfile` (data-only declaration in `ContributionKindCatalog`, no worker required; enters `PluginDeclarationFingerprint` automatically).
- **Manifest schema** (`extensions.SubagentProfile`, max 16 profiles per plugin):
  ```json
  {
    "extensions": {
      "SubagentProfile": [
        {
          "name": "researcher",
          "description": "Read-only codebase exploration and evidence gathering.",
          "instructions": "Explore the codebase using read-only tools and return concise file-and-line citations.",
          "tools": ["read_text", "list_directory", "search_text"],
          "excludeTools": ["agent_spawn"],
          "maxTurnDurationSeconds": 180,
          "maxDepth": 0
        }
      ]
    }
  }
  ```
- **Validation rules**:
  - `name`: unique 1–64 ASCII letters/digits/`-_`, case-sensitive; duplicate names across plugins resolve deterministically (`maieutics.json` override > built-in plugin > ordinal plugin ID) with diagnostics on conflict.
  - `description`: non-blank, ≤ 512 chars.
  - `instructions`: non-blank, ≤ 8,192 chars.
  - `tools` / `excludeTools`: optional bounded string arrays (≤ 64 entries each, valid tool names).
  - `maxTurnDurationSeconds`: optional positive integer (≤ 3,600).
  - `maxDepth`: optional non-negative integer (≤ 8).
  - Unknown fields fail closed at manifest load time.
- **Monotonic narrowing invariants**:
  - A profile **never** expands authority beyond the parent run or host configuration:
    - Effective allowed tools = `parentAdmittedTools ∩ (profile.tools ?? parentAdmittedTools) \ (profile.excludeTools ?? ∅) ∩ (caller.tools ?? parentAdmittedTools)`.
    - Effective `MaxTurnDuration` = minimum positive duration among host `MaxChildTurnDuration` and `profile.maxTurnDuration`.
    - Effective `MaxDepth` = `min(parent.MaxDepth - 1, profile.maxDepth)` when `profile.maxDepth` is set.
    - Effective `AgentSubagentSpec.Instructions` = `profile.instructions` followed by caller `instructions` (when both are non-empty), flowing through the existing `task` phase of `PromptOrchestrator`.
- **Integration**:
  - `AgentSubagentFunctions.SpawnAsync` (`agent_spawn`) and `ReplControlHost.HandleSubagentSpawnAsync` (`SubagentSpawnRequest`) accept an optional `profile?: string` parameter; unknown or disabled profile names return typed `agent_spawn_invalid_arguments`.
  - A C# companion `IPromptContributor` (`builtin:subagent-profiles-prompt`, `catalog` phase, applicable only when `agent_spawn` is in admitted tools and at least one profile is active) lists available profile names and short descriptions so the parent model can select them.
  - Ship an optional built-in Deno plugin (`builtin:subagent-profiles`, static-only manifest requiring no worker process) or built-in defaults that users can enable, disable, or override in `maieutics.json` under `Subagents.Profiles`.

### 3.2 Extensible History Compaction (`CompactionPrompt`)

Extracts compaction guidance from the hardcoded `AgentSession.CompactionInstructions` constant into a declarative segmented pipeline while preserving `Maieutics.Agent` standalone behavior and fail-safe degradation.

- **`Maieutics.Agent` boundary**:
  - Add an optional `Func<AgentCompactionComposeRequest, CancellationToken, Task<string>>? ComposeCompactionInstructions` delegate on `AgentSessionOptions`, where `AgentCompactionComposeRequest` carries `(AgentSessionId SessionId, string Trigger, int TurnCount, int CutoffTurns, int RetainedTurns, int MaxSummaryCharacters, int MaxInputCharacters)`.
  - When `ComposeCompactionInstructions` is `null`, `AgentSession.CompactCoreAsync` uses its existing default `CompactionInstructions`.
  - When configured, `CompactCoreAsync` calls it under the compaction cancellation token; if the composed text is empty or exceeds the compaction instruction budget (16,384 chars), it falls back to default `CompactionInstructions` rather than failing the turn.
- **Contribution kind**: `CompactionPrompt` (static manifest entries and/or worker provider in `ContributionKindCatalog`, parallel to `SystemPrompt`):
  - Manifest static form: `{ "name": "notebook-state", "content": "Preserve active variable names and failing assertions.", "priority": 10 }`.
  - Worker provider form: `{ "provider": "main", "priority": 0 }`, invoked with sanitized `CompactionPromptContext`:
    ```ts
    export interface CompactionPromptContext {
      readonly workspaceRoot: string | null;
      readonly trigger: "auto" | "command" | string;
      readonly turnCount: number;
      readonly cutoffTurns: number;
      readonly retainedTurns: number;
      readonly maxSummaryCharacters: number;
      readonly options: Readonly<Record<string, unknown>>; // reserved: currently {}
    }
    ```
  - `trigger` is `"auto"` for automatic compaction, `"command"` for `/compact`, or a host-provided reason.
  - Worker returns `{ name: string; content: string; priority?: number }[]` (max 8 entries, 4,096 chars per entry, 8,192 chars per plugin, 5-second total collection wait budget).
- **Built-in plugin migration (`builtin:compaction`)**:
  - Ship `deno/maieutics-builtin-plugins/compaction/` (static or lightweight worker, zero Deno permissions) carrying the default coding-assistant compaction prompt.
  - Host `CompactionPromptOrchestrator` orders `builtin:compaction` first (`priority` ascending, `BuiltInPlugin < ExternalPlugin`, ordinal `Source`/`Name`), appends active approved external plugin directives, and falls back to `AgentSession`'s default constant whenever `builtin:compaction` is unavailable or disabled and no replacement plugin produced instructions.

### 3.3 Built-in Session Title Generation (`SessionTitle`)

Migrates the auxiliary prompt and LLM call in `Maieutics/Commands/SessionTitleGenerator.cs` into a built-in Deno plugin (`builtin:session-title`) while keeping `SessionTitleService` in C# as the sole authority for title ownership, manual-override precedence, `ControlRevision` fencing, and the `set_task_title` C# tool.

- **Extension point**: `SessionTitle` (`ReplExtensionPointName.SessionTitle`, worker provider form selected in manifest via `extensions.SessionTitle: [{ "provider": "main" }]`).
- **Invocation contract**:
  - `SessionTitleService.CommitCore` retains its exact `Eligible(state)` check, `ControlRevision` fence, and single-flight background ownership.
  - When generating an initial/updated title, `SessionTitleService` invokes the active `SessionTitle` provider (defaulting to `builtin:session-title`, overridable via `SessionTitle.Provider` in `maieutics.json`) with sanitized bounded input:
    ```ts
    export interface SessionTitleContext {
      readonly initialRequest: string;
      readonly latestAnswer: string | null;
      readonly currentTitle: string | null;
      readonly profile?: string | null;
      readonly options: Readonly<Record<string, unknown>>; // reserved: currently {}
    }

    export interface SessionTitleResult {
      readonly title: string | null;
    }
    ```
  - The plugin passes the session's resolved `profile` to `capabilities.model.complete` (e.g. `maxOutputTokens: 96`) to generate a candidate title and returns `{ title }`.
  - The **kernel** validates and sanitizes the returned string through `SessionTitleGenerator.Normalize` (single plain line, ≤ 80 chars, no control chars, surrogate-safe) and re-checks `ControlRevision` before committing.
- **Built-in plugin (`builtin:session-title`)**:
  - Declares `capabilities: ["model.complete"]` and `extensions.SessionTitle: [{ "provider": "main" }]`, with zero Deno permissions.
  - If the plugin host is disabled/unavailable, `SessionTitleService` falls back to the existing C# generator; a provider timeout skips naming rather than issuing a duplicate model request. The host waits beyond the configured model-completion timeout and does not fail the turn.
- **Broader post-turn intelligence pattern**:
  - Because `SessionLifecycle` already fires on run completion, external plugins that declare `SessionLifecycle` + `session.read` + `model.complete` + `memory.write` can implement automatic memory extraction, session tagging, or audit summaries without requiring bespoke kernel hooks for each workflow.

### 3.4 Monotonic Tool Policy and Scoped Approval for Plugin Tools

Closes two key gaps in the existing tool-governance model (`AgentToolPreInvoke` and `PluginTools`):

#### A. Three-Way Monotonic `AgentToolPreInvoke` Decisions

Currently `AgentToolPreInvoke` runs *after* `ApproveAsync` in `AgentSession.cs` and returns only `{ allow: boolean }`, so a policy plugin can only hard-deny a tool call and cannot ask the user for interactive confirmation.

- **Upgraded return contract** (fully backward-compatible with `{ allow: boolean }`):
  ```ts
  export type AgentToolPreInvokeDecision =
    | { readonly allow: boolean; readonly reason?: string }
    | {
      readonly decision: "allow" | "deny" | "requireApproval";
      readonly reason?: string;
    };
  ```
- **Execution order in `AgentSession.cs`**:
  - Evaluate `AgentToolPreInvoke` hooks **before** `ApproveAsync`:
    1. If any hook returns `deny` (`allow: false`), fails, or times out (while still active/current), reject the tool call immediately as `tool_denied` with the sanitized policy reason (bounded to 256 chars) without prompting the user.
    2. If no hook denies, and at least one hook returns `requireApproval`, pass an escalation flag + policy reason into `ApproveAsync`.
    3. `ApproveAsync` enforces **monotonic escalation**:
       - A hook's `allow` **never** weakens or bypasses kernel approval requirements.
       - A hook's `requireApproval` forces an interactive approval prompt even if the base policy or a prior session `AlwaysAllow` allowance would normally auto-approve the call (and `AlwaysAllow` cannot be persisted to suppress future hook-mandated `requireApproval` escalations).
    4. `AgentToolPostInvoke` continues executing in `finally` after tool invocation.
- **Stale/revoked hook behavior**: Preserve the existing `Current()` check — a hook whose plugin was disabled, revoked, or replaced mid-run is skipped rather than becoming a global veto.

#### B. Kernel-Hashed Declarative Approval Scopes for Plugin `Tool`s

Currently `AgentSession.ApproveAsync` only checks/remembers `AlwaysAllow` when a trusted `AgentToolApprovalScope` resolver is attached (`"maieutics.approvalScope"`), which excludes plugin tools.

- **Declarative scope keys on plugin `Tool` definitions**:
  - Extend `defineTool` in `@maieutics/plugin-sdk` and `PluginToolProtocol.TryReadDefinition` (`Maieutics/Plugins/PluginTools.cs`) with an optional `approvalScope` field:
    ```ts
    export interface PluginToolApprovalScope {
      /** 1–8 top-level argument property names hashed by the kernel into a scoped allowance. */
      readonly keys: readonly string[];
    }
    ```
  - Validation: `keys` must contain 1–8 unique ASCII property names (1–64 chars each); invalid declarations fail tool description cleanly.
- **Kernel-authoritative scope computation**:
  - When a described `PluginToolDefinition` carries valid `ApprovalScopeKeys`, `PluginToolFunction` attaches an `AgentToolApprovalScope` resolver under `AgentToolApprovalScope.ResolverKey`:
    - Extracts the declared top-level properties from the detached `JsonElement` tool arguments (representing absent keys explicitly so `{ a: null }` and `{}` never collide).
    - Canonicalizes the extracted object deterministically (reusing `PluginDeclarationFingerprint`-style sorted-key UTF-8 JSON) and computes `SHA-256`.
    - Returns `new AgentToolApprovalScope($"plugin:{pluginId}:{toolName}", sha256Hex)`.
  - **Security invariant**: The plugin never chooses the scope `Kind` prefix or raw identity string — the kernel binds `Kind` to `plugin:{pluginId}:{toolName}` and hashes the argument subset itself, preventing cross-plugin collisions and wildcard always-allow spoofing. When `approvalScope` is omitted, the tool stays fresh-decision-per-call.

---

## 4. Configuration and Observability

Add NativeAOT-safe configuration sections to `MaieuticsOptions` (`maieutics.json`), participating in `MaieuticsRuntimeConfiguration`'s configuration fingerprint and live reload:

```json
{
  "Subagents": {
    "Profiles": {
      "researcher": {
        "Enabled": true,
        "MaxTurnDurationSeconds": 180
      }
    }
  },
  "Compaction": {
    "Contributors": {
      "builtin:compaction": {
        "Enabled": true
      }
    }
  },
  "SessionTitle": {
    "Provider": "builtin:session-title"
  },
  "Plugins": {
    "ModelComplete": {
      "MaxConcurrentPerPlugin": 2,
      "MaxOutputTokens": 2048,
      "TimeoutSeconds": 15
    }
  }
}
```

- **Observability**:
  - `%status` and management snapshots expose active `SubagentProfile` names (and source/enabled state) alongside prompt orchestration contributors.
  - Compaction and title-generation diagnostics log only safe metadata (plugin ID, duration, status, character counts — never prompt contents, transcript excerpts, or model credentials).
  - `CompactionPromptContext.options` and `SessionTitleContext.options` are reserved in this stage: the kernel forwards `{}` until configuration-level per-contributor options are added.

---

## 5. Phased Implementation Plan

Each phase is independently testable and shippable:

1. **Subagent Role Presets (`SubagentProfile`)**
   - Add `SubagentProfileContributionKind` to `ContributionKindCatalog` and `SubagentProfileRegistry` with monotonic narrowing rules.
   - Extend `agent_spawn` (`AgentSubagentFunctions`), `SubagentSpawnRequest` (`ReplControlHost.Model`), and `MaieuticsOptions.Subagents.Profiles`.
   - Register the C# `builtin:subagent-profiles-prompt` companion `IPromptContributor` (when `agent_spawn` is admitted) and surface active profiles in management/status views.
2. **Monotonic Tool Policy and Plugin Tool Approval Scopes**
   - Upgrade `AgentToolPreInvoke` to three-way `{ decision: "allow" | "deny" | "requireApproval", reason? }` (backward-compatible with `{ allow: boolean }`) and run pre-invoke policy ahead of `ApproveAsync` in `AgentSession.cs` with monotonic escalation enforcement.
   - Add `approvalScope: { keys }` validation to `PluginToolProtocol` / `@maieutics/plugin-sdk` and attach kernel-hashed `AgentToolApprovalScope` resolvers to `PluginToolFunction`.
3. **Foundational Companion Capabilities (`model.complete`, `session.read`, `memory.read`, `memory.write`)**
   - Add the four capability constants to `PluginCapabilityCatalog` and implement kernel dispatchers (`PluginModelCapabilities`, `PluginSessionCapabilities`, `PluginMemoryCapabilities`) with hard bounds, rate/concurrency limits, lease disposal, and source-generated JSON contexts.
   - Add typed `capabilities.model`, `capabilities.session`, and `capabilities.memory` helpers with complete JSDoc to `@maieutics/plugin-sdk` and update `docs/guides/plugin-authoring.md`.
4. **Extensible History Compaction (`CompactionPrompt` + `builtin:compaction`)**
   - Add `AgentCompactionComposeRequest` and optional `ComposeCompactionInstructions` to `AgentSessionOptions` while preserving standalone `Maieutics.Agent` fallback.
   - Implement `CompactionPromptContributionKind`, `CompactionPromptOrchestrator`, `MaieuticsOptions.Compaction`, and `deno/maieutics-builtin-plugins/compaction/`.
5. **Pluginized Session Title Generation (`SessionTitle` + `builtin:session-title`)**
   - Add `ReplExtensionPointName.SessionTitle` and `SessionTitleContributionKind` to `PluginHostManager` and `@maieutics/plugin-sdk`.
   - Implement `deno/maieutics-builtin-plugins/session-title/` using `capabilities.model.complete`, wire it into `SessionTitleService` preserving `ControlRevision` fencing and `SessionTitleGenerator.Normalize`, and add graceful fallback when disabled/unavailable.

---

## 6. Verification and Acceptance Criteria

- **NativeAOT, Formatting, and Documentation Gates**:
  - All new control-bus payloads, capability DTOs, and configuration models use source-generated `JsonSerializerContext` and pass `dotnet build Maieutics.slnx -warnaserror`.
  - Every new `@maieutics/plugin-sdk` export and property carries JSDoc so `npm run build --prefix docs && node --test docs/.vitepress/site.test.mjs` stays within the `sdk-reference.mts` `missing-jsdoc` limit, and `deno fmt --check && deno lint` pass with zero errors.
- **Security and Approval Boundaries**:
  - Third-party manifests declaring `model.complete`, `session.read`, `memory.read`, `memory.write`, `SubagentProfile`, `CompactionPrompt`, or `SessionTitle` are never approval-exempt, alter `PluginDeclarationFingerprint`, and transition to `PendingApproval` on any declaration change.
  - `SubagentProfile` tests prove monotonic narrowing (cannot add tools omitted by parent, cannot raise `MaxDepth` or `MaxChildTurnDuration`).
  - `AgentToolPreInvoke` tests prove `deny` blocks before prompting, `requireApproval` overrides session `AlwaysAllow`, `allow` never bypasses kernel-required approval, and stale/revoked hooks are skipped.
  - Plugin tool `approvalScope` tests prove kernel-computed SHA-256 scopes isolate per `(pluginId, toolName)`, distinguish missing vs. `null` keys, and reject invalid key declarations.
  - `model.complete` tests prove `ToolMode.None`, token/input/concurrency ceilings, zero transcript mutation, and profile lease disposal on error/timeout/cancellation.
  - `session.read` tests prove private reasoning, base `SystemPrompt`, and binary attachments are stripped and bounds are enforced.
- **Cross-Platform End-to-End Parity**:
  - Real kernel + Deno plugin-host tests verify `builtin:compaction` and `builtin:session-title` (including fallback when the plugin host is disabled/unavailable) and run cleanly across Linux, macOS, and Windows (including Windows named-pipe bootstrap).
