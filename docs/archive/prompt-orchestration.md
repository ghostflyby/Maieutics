# Extensible Prompt Orchestration and Built-in Prompt Extensions

This document specifies how Maieutics transitions from ad-hoc system-prompt assembly to a **declarative, segmented prompt orchestration architecture**. Under this design:

- The C# host retains a single authoritative **Prompt Orchestrator and Registry** where C#-native feature modules register their own companion prompts without being rewritten in Deno.
- Prompt injections that are not coupled to C# tool implementations — starting with workspace `AGENTS.md` instructions (together with its `read_instructions` tool and instruction-surface declaration) and output-target capability instructions — migrate to **built-in Deno plugins** running through the existing plugin host, manifest declaration, and permission/approval framework.
- Extensions receive narrow, kernel-enforced **companion capability APIs** (starting with read-only workspace root and file discovery) so built-in and third-party prompt plugins can inspect workspace roots, prompt files, and `.agents/` directories without raw Deno filesystem grants.

---

## 1. Goals and Scope

### Goals

1. **Single authoritative system-prompt pipeline**: Consolidate all per-run system instruction assembly into one declarative segmented orchestrator with deterministic ordering, explicit prompt-cache stability tiers, applicability filtering, and unified budget accounting.
2. **Coexistence of C# companion prompts and Deno prompt plugins**: Keep C#-native tool-paired modules (`Skills`, `Memory`, `SessionTitle`, subagent task directives) registered in-process in C#, while migrating standalone prompt injections (`AGENTS.md`, `OutputTarget`) into built-in Deno plugins.
3. **Reuse the existing plugin permission and approval architecture**: Built-in and external Deno plugins share one manifest schema, capability catalog, declaration fingerprint, and approval store. No parallel permission system is introduced.
4. **Safe companion APIs for workspace discovery**: Expose kernel-mediated workspace root, directory listing, stat, and bounded UTF-8 read APIs to Deno plugins so prompt extensions operate strictly inside workspace containment and permission boundaries.
5. **Configuration and observability**: Support per-contributor enable/disable, ordering, budget overrides, and custom options in `maieutics.json`, plus structured per-run inspection of what was composed, skipped, or truncated.

### Non-Goals and Scope Boundaries

- **User-turn message expansions stay out of scope**: `@skill` (`FrontendSkillExpansion`) and `@prompt` (`FrontendPromptExpansion`) expand into `ChatRole.User` content and enter canonical history; they remain on the user-submission plane.
- **Auxiliary single-purpose model calls stay out of scope**: Internal summarization (`AgentSession.CompactionInstructions`) and background title generation (`SessionTitleGenerator.Instructions`) keep their dedicated prompts.
- **No imperative cross-source rewriting**: External plugins remain strictly declarative and isolated (preserving ADR 0049). They cannot read, mutate, or replace the configured base `SystemPrompt`, other contributors' text, transcripts, or secrets.

### Accepted Runtime Trade-off

Enabling default built-in Deno plugins (`builtin:agents-md`, `builtin:output-target`) means the lazy Deno plugin host starts on the first conversation run even when no third-party plugins are installed, and stays warm across subsequent runs. This one-time cold-start cost is accepted. Minimal or unit-test hosts where the plugin host is disabled or absent must degrade cleanly by omitting Deno plugin contributions without failing runs.

---

## 2. Current State and Target Ownership Split

System instructions are currently assembled across six disconnected code paths: `MaieuticsOptions.SystemPrompt` (`ChatOptions.Instructions`), `SystemPromptComposer` (plugin `SystemPrompt`, `SkillPromptComposer`, `WorkspaceInstructions`, `MemoryStore`), `SessionTitleService.Decorate` (mutating `SystemInstructions` before composition), `AgentSession.StartTurnAsync` (appending `AgentOutputTarget.Instructions` after composition), and `AgentSubagents.ChildProfileProvider` (replacing `SystemInstructions` with `[spec.Instructions]`).

### Migration Rule

- **Paired with C# tools/subsystems → stay in C#**, registered directly into the unified C# `PromptOrchestrator` registry.
- **Not paired with C# tools → migrate to built-in Deno plugins**, consuming kernel companion APIs and the expanded `SystemPrompt` contract.

| Existing Prompt Source | Current Implementation | Target Owner | Target Phase | Notes |
| --- | --- | --- | --- | --- |
| Base `SystemPrompt` | `MaieuticsOptions.SystemPrompt` → `ChatOptions.Instructions` | Core host config | `base` | Remains first in `ChatOptions.Instructions`; immutable by plugins. |
| Output target capabilities | `AgentOutputTarget.Instructions` appended in `AgentSession` | **Built-in Deno plugin** (`builtin:output-target`) | `capabilities` | `AgentOutputTarget` stays as structured metadata in `Maieutics.Agent`; standalone `Maieutics.Agent` keeps fallback only when no host orchestrator is attached. |
| Skills catalog | `SkillPromptComposer` in `SystemPromptComposer` | **C# companion contributor** (`builtin:skills`) | `catalog` | Paired with `read_text`, `SkillCatalog`, `skill://` resource provider, and `BuiltInSkillSource`. |
| Workspace `AGENTS.md` | `WorkspaceInstructions` + `read_instructions` + `InstructionSurface` | **Built-in Deno plugin** (`builtin:agents-md`) | `workspace` | Uses `workspace.read` capability, registers `read_instructions` via `Tool` extension point, and declares `**/AGENTS.md` via `InstructionSurface`. Retires `WorkspaceInstructions.cs`. |
| Persistent memory notes | `MemoryStore.ComposePromptSection` in `SystemPromptComposer` | **C# companion contributor** (`builtin:memory`) | `memory` | Paired with `memory_write`, `memory_delete`, and `memory_list`. |
| Automatic session title | `SessionTitleService.Decorate` mutating `SystemInstructions` | **C# companion contributor** (`builtin:session-title`) | `session` | Paired with `set_task_title`; scoped via `runKinds: ["root"]` so subagents no longer clear `SystemInstructions` manually. |
| Subagent task instructions | `ChildProfileProvider` seeding `SystemInstructions` | **C# core contributor** (`builtin:subagent-task`) | `task` | Fed from `PromptComposeContext.TaskInstructions` for child/detached runs. |
| External plugin prompts | `PluginHostManager.SystemPrompts` + `SystemPromptCatalog` | **External Deno plugins** (bridged by `PluginHostManager`) | Declared phase (default `session` or `capabilities`) | Backward-compatible with existing `{ name, content }` and `{ provider }` manifests. |

---

## 3. Declarative Segmented Orchestration Model (C# Core)

### Canonical Phases

Segments are ordered into seven canonical phases arranged from highest KV/prompt-cache prefix stability to most dynamic per-run content:

1. `base` — Configured root `SystemPrompt` (emitted via `ChatOptions.Instructions`, never concatenated with segments).
2. `capabilities` — Output-target capabilities and static tool/MCP/rendering usage guidance.
3. `catalog` — Semi-static capability and skill catalogs (`builtin:skills`).
4. `workspace` — Workspace and mounted-project instruction surfaces (`builtin:agents-md`, third-party repository-rule plugins).
5. `memory` — Persistent user and project memory notes (`builtin:memory`).
6. `session` — Per-session dynamic state (`builtin:session-title`, dynamic plugin context).
7. `task` — Per-run and subagent task directives (`spec.Instructions`).

### Deterministic Ordering

Within each phase, emitted segments are sorted deterministically by:

1. Effective `Priority` (ascending integer; default `0`, overridable via configuration).
2. `OriginTier` (`Base < BuiltInCSharp < BuiltInPlugin < ExternalPlugin`).
3. `Source` (ordinal string comparison, e.g., `builtin:agents-md` or plugin ID).
4. `Name` (ordinal string comparison; static manifest entries in declaration order when names differ only by order, or explicit ordinal tie-break).

### Core Abstractions

- **`PromptPhase`**: Closed enumeration (`Base`, `Capabilities`, `Catalog`, `Workspace`, `Memory`, `Session`, `Task`) with canonical lowercase wire names.
- **`PromptComposeContext`**: Immutable per-run snapshot constructed at run admission containing:
  - `SessionId` (optional in standalone tests),
  - `RunKind` (`Root`, `Child`, `Detached`),
  - `WorkspaceRoot` (`string?`),
  - `Tools` (`IReadOnlyList<AIFunction>` and derived tool-name set),
  - `McpServers` (`IReadOnlySet<string>`, server IDs backing admitted tools),
  - `ActiveExtensionPoints` (`IReadOnlySet<string>`),
  - `Capabilities` (`AgentModelCapabilities`),
  - `OutputTarget` (`AgentOutputTarget?`),
  - `TaskInstructions` (`string?`, populated for child/detached runs),
  - Host-side internal state accessors (such as session title state) that stay strictly in-process and are never serialized to Deno workers.
- **`IPromptContributor`**: Uniform registration contract implemented by C# companion modules (`SkillsPromptContributor`, `MemoryPromptContributor`, `SessionTitlePromptContributor`, `SubagentTaskPromptContributor`) and by the plugin bridge (`PluginPromptContributor`). Each contributor exposes a stable `Id`, `SourceKind`, default `Phase`/`Priority`, and `CollectAsync(PromptComposeContext, PromptContributorConfig?, CancellationToken)` returning bounded `PromptSegmentCandidate` records plus diagnostics (skipped/empty/truncated/failed).
- **`PromptOrchestrator`**:
  - Owns the registered `IPromptContributor` collection and reads live `Prompts` configuration overrides.
  - Invokes contributors (respecting enablement, applicability predicates, and per-contributor budgets), sorts included segments by `(Phase, Priority, OriginTier, Source, Name)`, enforces the global `MaxInstructionCharacters` ceiling, and returns a `PromptCompositionResult` containing both the final `ImmutableArray<string>` system messages and a `PromptCompositionReport`.
  - Replaces `SystemPromptComposer` and `SystemPromptCatalog` as the single composition entrypoint wired into `AgentSessionOptions.ComposeInstructions`.

### `Maieutics.Agent` Boundary

- `Maieutics.Agent` remains host- and plugin-neutral.
- `AgentSessionOptions.ComposeInstructions` evolves to accept a structured `AgentPromptComposeRequest` (carrying `Tools`, `Capabilities`, `OutputTarget`, `RunKind`, and `TaskInstructions`) and return composed system instructions.
- When `ComposeInstructions` is supplied by the host (`Maieutics`), the orchestrator owns all segmented sections — including `OutputTarget` (via `builtin:output-target`) and `TaskInstructions` (in the `task` phase) — so `AgentSession.StartTurnAsync` does not duplicate `OutputTarget.Instructions`.
- When `ComposeInstructions` is `null` (standalone `Maieutics.Agent` consumers and unit tests), `AgentSession` preserves its existing behavior of appending `OutputTarget.Instructions` and keeping `SystemInstructions` intact.
- Aggregate budget enforcement (`(SystemPrompt?.Length ?? 0) + sum(SystemInstructions) <= MaxInstructionCharacters`) stays fail-closed in `AgentSession.StartTurnAsync`, disposing the acquired profile lease on overflow without silent truncation.

### Declarative Applicability

Both C# contributors and plugin `SystemPrompt` entries use one declarative applicability model (`PromptApplicability`). Every declared category must match, and within each category at least one listed value must match:

- `tools`: exact, case-sensitive admitted tool names.
- `mcp`: exact MCP server IDs backing admitted tools.
- `extensions`: active extension-point catalog names.
- `runKinds`: subset of `["root", "child", "detached"]`.
- `outputTargets`: subset of `["human", "parentAgent", "unattended"]`.
- `capabilities`: subset of canonical capability names (`functionCalling`, `imageInput`, `documentInput`, `streamingText`, etc.).

Unknown category keys, invalid enum values, or empty arrays fail closed during manifest validation (matching ADR 0049).

### Native Framing and Attribution

- Each composed segment becomes an independent `ChatMessage(ChatRole.System, ...)` sent before conversation history (never joined by Markdown/XML wrappers).
- External plugin segments continue carrying kernel-authored source attribution (`SystemPrompt <source>/<name>\n\n<content>`).
- Built-in segments (`BuiltInCSharp` and `BuiltInPlugin`) emit clean native system messages without adding redundant `SystemPrompt` boilerplate when not needed, while still carrying exact `Source`/`Name`/`Id` metadata in `PromptCompositionReport`.

---

## 4. Companion Capability APIs and Expanded Plugin Contracts

All new capabilities and extension schemas integrate directly into the existing plugin security stack: `PluginCapabilityCatalog`, `PluginManifest`, `PluginDeclarationFingerprint`, and `PluginApprovalStore`.

### 4.1 Read-Only Workspace Discovery Capability (`workspace.read`)

Add `"workspace.read"` to `PluginCapabilityCatalog` and expose a typed `maieutics.workspace` surface in `@maieutics/plugin-sdk`:

| Method | Request | Response | Kernel Enforcement |
| --- | --- | --- | --- |
| `getRoots()` | `{}` | `{ roots: Array<{ uri: string; kind: "workspace" \| "project"; name: string }> }` | Captures live `WorkspaceSnapshot`; returns `workspace://local` and every mounted project matching `WorkspacePermissionSurface.MountedProjectLinks` (`Verified` or `Relocated`). Never exposes withheld/broken links or raw host paths outside the workspace. |
| `stat(uri)` | `{ uri: string }` | `{ exists: boolean; uri?: string; kind?: "file" \| "directory" \| "other"; bytes?: number }` | Resolves via `WorkspaceSnapshot.Resolve` (strict containment, symlink/escape checks) and `WorkspacePermissionSurface` read policy. |
| `listEntries(uri, options?)` | `{ uri: string; maxDepth?: number; maxEntries?: number }` | `{ uri: string; entries: Array<{ uri: string; name: string; kind: "file" \| "directory" }>; truncated: boolean }` | Bounded depth (default `1`, kernel max e.g. `4`) and bounded entry count (default `128`, kernel max e.g. `512`); skips unreadable/escaped entries safely; enforces read policy. Enables discovering prompt files and `.agents/` trees. |
| `readText(uri, options?)` | `{ uri: string; maxBytes?: number }` | `{ uri: string; text: string; bytes: number; truncated?: boolean }` (or typed error on oversized/non-UTF-8/not-found) | Enforces `WorkspaceSnapshot.Resolve`, regular-file check, `WorkspacePermissionSurface` read policy, kernel byte ceiling (e.g., `64 * 1024` default, capped at `256 * 1024`), and strict UTF-8 decoding. |

**Security invariants**:

- Plugins using `workspace.read` require **no Deno `--allow-read` permission**.
- Every call runs against a live `WorkspaceSnapshot` in the kernel and is bounded by workspace containment, mounted-link health, and the global workspace read policy (app/workspace layers). Capability invocations carry no authoritative session identity, so session-scoped read overrides are not consulted; a plugin cannot supply a session id to relax the kernel policy.
- Third-party plugins declaring `"capabilities": ["workspace.read"]` automatically enter `PluginDeclarationFingerprint` (`capability:workspace.read`) and require persisted user approval through the existing approval workflow.

### 4.2 Expanded `SystemPrompt` Extension Point

Extend the existing `SystemPrompt` contribution kind (`SystemPromptContributionKind` and `@maieutics/plugin-sdk`) additively:

- **Manifest static entries** (`extensions.SystemPrompt`):
  ```json
  {
    "name": "repo-rules",
    "content": "Follow repository conventions.",
    "phase": "workspace",
    "priority": 10,
    "appliesTo": {
      "tools": ["read_text"],
      "runKinds": ["root", "child"],
      "outputTargets": ["human"]
    }
  }
  ```
  - `phase` (optional; defaults to `"capabilities"` for static entries and `"session"` for worker entries if omitted, preserving compatibility with existing plugins).
  - `priority` (optional integer, bounded e.g. `-1000..1000`; default `0`).
  - `appliesTo` (optional; extended with `runKinds`, `outputTargets`, `capabilities`).
- **Manifest provider selectors**:
  ```json
  { "provider": "main", "phase": "workspace", "priority": 0 }
  ```
  - Declaring a default `phase`/`priority` on the provider selector is optional and enters the extension fingerprint.
- **Worker `SystemPromptContext` payload** (serialized via `ReplControlJsonContext` for NativeAOT):
  ```ts
  export interface SystemPromptOutputTarget {
    readonly kind: "human" | "parentAgent" | "unattended";
    readonly media: {
      readonly text: boolean;
      readonly structured: boolean;
      readonly image: boolean;
      readonly document: boolean;
    };
  }

  export interface SystemPromptContext {
    readonly workspaceRoot: string | null;
    readonly runKind: "root" | "child" | "detached";
    readonly outputTarget: SystemPromptOutputTarget | null;
    readonly tools: readonly string[];
    readonly mcpServers: readonly string[];
    readonly capabilities: readonly string[];
    readonly options: Readonly<Record<string, unknown>>;
  }
  ```
- **Worker result entries**:
  ```ts
  export interface SystemPromptEntry {
    readonly name: string;
    readonly content: string;
    readonly phase?: PromptPhaseName;
    readonly priority?: number;
    readonly appliesTo?: SystemPromptApplicability;
    readonly truncated?: boolean;
  }
  ```
  - Existing plugins returning `[{ name, content }]` continue working unchanged.
  - Per-plugin bounds remain enforced (max 32 entries, 16,384 chars per entry, 32,768 chars per plugin source unless explicitly raised/lowered within safety limits by user config for that contributor).
  - `PluginDeclarationFingerprint` already canonicalizes and hashes `extensions` JSON, so any change to `phase`, `priority`, or `appliesTo` in a third-party manifest revokes prior approval automatically.

### 4.3 Declarative Instruction-Surface Write Protection (`InstructionSurface`)

The kernel keeps `AGENTS.md` and `.agents/` as core protected instruction surfaces. To let built-in and approved external prompt plugins declare additional protected instruction surfaces:

- **Core invariant**: `AGENTS.md` (at any depth) and `.agents/` (at any depth, including mounted project spellings under `projects/<name>/`) remain protected by core policy and cannot be removed by plugins.
- **New declarative contribution kind `InstructionSurface`** (data-only, no worker required):
  ```json
  {
    "extensions": {
      "InstructionSurface": [
        { "pattern": "**/TASKS.md" }
      ]
    }
  }
  ```
- **Validation and safety bounds**:
  - Patterns are workspace-relative normalized globs (forward slashes, no `..`, no absolute paths, bounded pattern count per plugin e.g. max 16).
  - Overly broad catch-all patterns that would lock down arbitrary workspace files (such as `*`, `**`, `**/*`, or single-extension wildcards without a specific instruction filename/directory segment) are rejected at validation time.
  - Declarations enter `PluginDeclarationFingerprint` and require approval for third-party plugins.
- **Runtime resolution**:
  - Replace the static `InstructionSurface.IsInstructionSurface(relativePath)` helper with an injectable/thread-safe `InstructionSurfaceRegistry` (backed by core `AGENTS.md`/`.agents/` rules plus active approved/built-in plugin `InstructionSurface` declarations).
  - `WorkspaceEditFunctions`, `WorkspaceBridgeFunctions`, and `WorkspacePermissionSurface` consult the registry. Disabling or revoking a plugin immediately withdraws its custom patterns.

---

## 5. Built-in Deno Plugin Infrastructure and Migrations

### 5.1 Packaging, Materialization, and Identity

- **Repository layout**: Built-in Deno plugins live under `deno/maieutics-builtin-plugins/<name>/` (each a standard Maieutics plugin package with `deno.json` and TypeScript source files importing `@maieutics/plugin-sdk`).
- **NativeAOT embedding**: `Maieutics/Maieutics.csproj` embeds built-in plugin files (excluding `*_test.ts`) as `EmbeddedResource` entries under `Deno/maieutics-builtin-plugins/...`, alongside `maieutics-plugin-host` and `maieutics-plugin-sdk`.
- **Materialization**: `PluginHostModule` materializes embedded built-in plugins into the content-addressed `DenoModuleCache` root. No runtime network access or JSR resolution is required to load built-in plugins.
- **Discovery and reserved identity**:
  - `PluginHostManager` discovers built-in plugins from the materialized built-in directory before scanning user `pluginsRoot`.
  - Built-in descriptors receive `IsBuiltIn = true` and IDs in the reserved `builtin:<name>` namespace.
  - User plugins loaded from disk cannot declare `builtin:*` IDs (rejected with a clear diagnostic) and can never set `IsBuiltIn = true`.

### 5.2 Permission and Approval Semantics

- Built-in plugins declare their actual `capabilities` (`workspace.read`, etc.) and `extensions` (`SystemPrompt`, `Tool`, `InstructionSurface`) in their manifest just like external plugins. The runtime capability gate (`PluginHostManager.IsCapabilityGranted`) still verifies every capability call against the manifest — built-in origin never grants undeclared capabilities.
- Because built-in plugins ship inside the application binary, they receive `PluginApprovalState.BuiltIn` (treated as approved without prompting on first launch, and not written to `plugin-approvals.json`).
- Built-in plugins remain visible in `%plugins` and frontend plugin status views, clearly labeled as built-in, and can be disabled individually via configuration (`Prompts.Contributors["builtin:..."].Enabled = false` or plugin disablement). When disabled, their prompt segments, companion tools, and instruction surfaces are deactivated on reload/next run.

### 5.3 Initial Built-in Deno Plugins

#### `builtin:agents-md`

Replaces `Maieutics/Execution/WorkspaceInstructions.cs`:

- **Manifest**:
  - `capabilities`: `["workspace.read"]`
  - `extensions.SystemPrompt`: `[{ "provider": "main", "phase": "workspace" }]`
  - `extensions.Tool`: `read_instructions` export
  - `extensions.InstructionSurface`: `[{ "pattern": "**/AGENTS.md" }]`
  - Deno `permissions`: empty (zero raw filesystem/network/env/run grants).
- **Prompt behavior**:
  - Calls `maieutics.workspace.getRoots()` on each run.
  - Reads `workspace://local/AGENTS.md` and each mounted project's `workspace://local/projects/<name>/AGENTS.md` via `maieutics.workspace.readText` within per-file (default 16,384 chars) and aggregate (default 32,768 chars) bounds.
  - Supports optional `context.options` overrides (e.g., `filenames`, `maxFileCharacters`, `maxTotalCharacters`) clamped to kernel ceilings.
  - Missing, unreadable, or non-UTF-8 files are treated as absent (best-effort; never fails a turn).
- **Companion tool `read_instructions`**:
  - Preserves the existing tool name, schema (`{ uri?: string }`), ancestor-walk semantics, 16,384-char nested budget, and structured result (`{ uri, files: [{ uri, text }], truncated }`), implemented using `maieutics.workspace.stat` and `maieutics.workspace.readText`.
  - Runs under the kernel capability bridge with the global workspace read policy (containment, mounted-link health, and app/workspace permission layers). Capability calls carry no authoritative invocation identity, so session-scoped read overrides are not applied.
- **Retirement**: Once parity is verified against existing `WorkspaceInstructions` and `InstructionSurface` tests, remove `Maieutics/Execution/WorkspaceInstructions.cs` and its direct wiring in `MaieuticsHost.cs` and `MaieuticsAgentSessionManager.cs`.

#### `builtin:output-target`

Migrates `AgentOutputTarget.Instructions` out of hardcoded `AgentSession` product injection:

- **Manifest**:
  - `capabilities`: `[]`
  - `extensions.SystemPrompt`: `[{ "provider": "main", "phase": "capabilities", "appliesTo": { "runKinds": ["root", "child", "detached"] } }]`
  - Deno `permissions`: empty.
- **Prompt behavior**:
  - Reads `context.outputTarget` (`kind` and `media.{text, structured, image, document}`).
  - Returns `[]` when `context.outputTarget` is `null`; otherwise emits the output-target capability instruction describing the consumer (`human`, `parent agent model`, `unattended consumer`) and supported media.
- **Fallback safety**:
  - When `PluginHostManager` is unavailable/disabled in minimal hosts, or when `AgentSession` runs without a host orchestrator, `Maieutics.Agent` / the host orchestrator can fall back cleanly so output-target capability semantics are never silently dropped in headless tests.

---

## 6. Configuration and Observability

### 6.1 Configuration (`maieutics.json`)

Add a `Prompts` configuration section to `MaieuticsOptions` (bound via NativeAOT-safe source-generated configuration binding / JSON context):

```json
{
  "Prompts": {
    "Contributors": {
      "builtin:agents-md": {
        "Enabled": true,
        "Phase": "workspace",
        "Priority": 0,
        "MaxCharacters": 32768,
        "Options": {
          "filenames": ["AGENTS.md"]
        }
      },
      "builtin:memory": {
        "Enabled": true
      },
      "my-custom-rules": {
        "Phase": "workspace",
        "Priority": 20
      }
    }
  }
}
```

- **Keys**: Match either a contributor/plugin ID (`builtin:agents-md`, `builtin:skills`, `builtin:memory`, `builtin:session-title`, `builtin:output-target`, `<pluginId>`) or a specific entry (`<pluginId>/<entryName>`).
- **Fields**:
  - `Enabled` (`bool?`, default `true`): disables a C# contributor or suppresses a plugin's prompt contribution.
  - `Phase` (`string?`): moves a contributor into a valid canonical phase (cannot move into `base`).
  - `Priority` (`int?`): overrides intra-phase ordering.
  - `MaxCharacters` (`int?`): caps characters emitted by that contributor (validated `>= 1` and cannot bypass global `Agent.MaxInstructionCharacters`).
  - `Options` (`JsonElement?`): read-only JSON object forwarded to C# contributors and to Deno hooks via `SystemPromptContext.options`.
- **Reload semantics**: Changes in `maieutics.json` take effect on the next run acquisition through `MaieuticsRuntimeConfiguration` without requiring a process restart. Invalid phase names or non-positive budgets fail configuration validation cleanly.

### 6.2 Observability and Inspection (`PromptCompositionReport`)

Every `PromptOrchestrator.ComposeAsync` call produces an immutable `PromptCompositionReport` alongside the composed system messages:

```csharp
internal sealed record PromptCompositionReport(
    DateTimeOffset ComposedAt,
    string RunKind,
    int BaseCharacters,
    int TotalCharacters,
    int MaxInstructionCharacters,
    ImmutableArray<PromptCompositionEntryReport> Entries);

internal sealed record PromptCompositionEntryReport(
    string Id,
    string Source,
    string Name,
    PromptSourceKind SourceKind, // Base, BuiltInCSharp, BuiltInPlugin, Plugin
    PromptPhase Phase,
    int EffectivePriority,
    PromptEntryStatus Status, // Included, Disabled, Filtered, Empty, Failed, BudgetExceeded
    string? Reason,
    int Characters,
    bool Truncated);
```

- **Retention**: Store the latest `PromptCompositionReport` per live session (metadata only — never persists raw secrets or full prompt text into SQLite transcripts).
- **Surfaces**:
  - **Management command**: Add `%prompts` (listing active contributors, phases, enabled state, and the latest run's composition breakdown with character counts and skip/truncation reasons) and include a concise summary in `%status`.
  - **Frontend / Management API**: Expose the latest session report and registered contributor catalog through the existing management HTTP/JSON surface (using source-generated JSON serialization) so both Web UI and VS Code can inspect prompt orchestration state.

---

## 7. Phased Implementation Plan

Each phase is independently testable and shippable without breaking existing sessions or plugins:

1. **C# Declarative Prompt Orchestrator & Companion Registration**
   - Implement `PromptPhase`, `PromptApplicability`, `PromptComposeContext`, `IPromptContributor`, `PromptOrchestrator`, `PromptCompositionReport`, and `Prompts` configuration options.
   - Evolve `AgentSessionOptions.ComposeInstructions` to pass structured run context (`RunKind`, `OutputTarget`, `TaskInstructions`, `Tools`, `Capabilities`) while preserving standalone `Maieutics.Agent` fallback behavior.
   - Migrate C# companion prompts (`builtin:skills`, `builtin:memory`, `builtin:session-title`, `builtin:subagent-task`) onto `IPromptContributor` registrations and bridge existing `ISystemPromptSource`. Remove manual `SystemInstructions` mutation from `SessionTitleService.Decorate` and `ChildProfileProvider`.
2. **Workspace Discovery Capability & Expanded Plugin Contracts**
   - Implement `workspace.read` capability (`getRoots`, `stat`, `listEntries`, `readText`) in `PluginHostManager` / `PluginCapabilityCatalog` and typed `maieutics.workspace` helpers in `@maieutics/plugin-sdk`.
   - Extend `SystemPromptContributionKind`, `PluginHostManager.SystemPrompts`, and `@maieutics/plugin-sdk` with `phase`, `priority`, expanded `appliesTo`, and rich `SystemPromptContext`.
   - Implement `InstructionSurface` declarative contribution kind and `InstructionSurfaceRegistry`, keeping core `AGENTS.md`/`.agents/` protection non-removable.
3. **Built-in Deno Plugin Infrastructure**
   - Add `deno/maieutics-builtin-plugins/` embedding in `Maieutics.csproj` and materialization in `PluginHostModule`.
   - Add `IsBuiltIn` / reserved `builtin:*` discovery and `PluginApprovalState.BuiltIn` handling in `PluginHostManager`, ensuring disk plugins cannot spoof built-in identity and built-in plugins can be disabled cleanly.
4. **Migrate `AGENTS.md` and `OutputTarget` to Built-in Deno Plugins**
   - Implement `deno/maieutics-builtin-plugins/agents-md` (`SystemPrompt` + `read_instructions` `Tool` + `InstructionSurface`) and `deno/maieutics-builtin-plugins/output-target` (`SystemPrompt`).
   - Wire both into the host composition root, verify full behavioral parity, and retire `Maieutics/Execution/WorkspaceInstructions.cs`.
5. **Observability and Management Surfaces**
   - Wire `%prompts` command, `%status` summary, and the frontend management API endpoint for `PromptCompositionReport` and contributor inspection.

---

## 8. Verification and Acceptance Criteria

Implementations should be verified against the following invariants:

- **NativeAOT & Protocol Safety**: All new control-bus payloads, workspace capability DTOs, `Prompts` config types, and `PromptCompositionReport` DTOs use source-generated `JsonSerializerContext` with zero reflection fallback and pass `dotnet build Maieutics.slnx -warnaserror`.
- **Deterministic Ordering & Cache Stability**: Tests verify segments emit strictly in `base → capabilities → catalog → workspace → memory → session → task` order and deterministically within each phase across repeated runs and config overrides.
- **Subagent & RunKind Semantics**: Root runs receive `builtin:session-title` and `human` output target; in-turn child runs omit `builtin:session-title`, receive `parentAgent` output target and `task`-phase `spec.Instructions`; detached child runs receive `unattended` output target.
- **Security & Approval Boundaries**:
  - `builtin:agents-md` runs with zero Deno `--allow-read` permissions and cannot read outside workspace containment or withheld/broken project links.
  - Disk-loaded plugins cannot claim `builtin:*` IDs or bypass approval.
  - Third-party plugins declaring `workspace.read`, `InstructionSurface`, or changing `SystemPrompt` `phase`/`priority`/`appliesTo` produce distinct `PluginDeclarationFingerprint` values and transition to `PendingApproval`.
  - Overly broad `InstructionSurface` globs are rejected; core `AGENTS.md`/`.agents/` write protection stays active even when `builtin:agents-md` is disabled.
- **Budget & Lifecycle Safety**: Aggregate overflow past `MaxInstructionCharacters` fails run admission and disposes the profile lease without silent truncation. Slow or unavailable Deno plugin host respects `CollectionWaitBudget`, propagates caller cancellation, holds no locks across awaits, and degrades cleanly when disabled.
- **End-to-End Integration**: Real kernel + Deno plugin-host tests verify cold-start collection of `builtin:agents-md` and `builtin:output-target`, `read_instructions` ancestor resolution, live `maieutics.json` reload of `Prompts.Contributors`, and `PromptCompositionReport` accuracy.
