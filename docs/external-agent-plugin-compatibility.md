# External Agent Plugin and Declarative Asset Compatibility

This document defines how Maieutics imports, adapts, and governs plugin packages and declarative Markdown assets authored for other coding agents (such as Claude Code, Codex CLI, Cursor, and `.agents/` conventions), as well as plugin installation and team recommendation workflows.

**Recommended implementation order**: **2 of 3**. Depends on [Agent Hooks, User Submission Plane, and Loop Governance](archive/agent-hooks-and-loop-governance.md) so external slash commands, subagent roles, user-submit checks, and stop verifiers compile directly onto native Maieutics contribution kinds (`PromptTemplate`, `SubagentProfile`, `UserPromptSubmit`, `TurnStop`, `McpDiscover`, `SkillCatalog`, `SystemPrompt`, `InstructionSurface`).

---

## 1. Goals, Core Principle, and Security Boundaries

### Core Architectural Principle: Compile-to-Native-Descriptor

Maieutics **never** adds a second plugin runtime, a second permission store, or a privileged compatibility bypass. Instead, a dedicated **Compatibility Adapter Layer** compiles foreign plugin packages and declarative Markdown directories into standard Maieutics `PluginDescriptor` records (and `SkillCatalog` entries) at discovery time:

```mermaid
flowchart LR
    Foreign["External Package / Markdown Tree<br/>(.claude-plugin, .claude, .agents)"] --> Adapter["Compatibility Adapter<br/>(Pure Parse & Compile)"]
    Adapter --> Descriptor["Standard PluginDescriptor<br/>(Native Contributions + Diagnostics)"]
    Descriptor --> Fingerprint["PluginDeclarationFingerprint<br/>& PluginApprovalStore"]
    Fingerprint --> Runtime["Maieutics Kernel<br/>(PromptTemplate, SubagentProfile, MCP,<br/>Hooks, ProcessSandbox)"]
```

Every imported capability, MCP server, subagent preset, prompt template, or hook therefore passes through the **exact same** `%plugin review`, `PluginDeclarationFingerprint`, `PluginApprovalStore`, `WorkspacePermissionSurface`, and `ProcessSandbox` enforcement as native Maieutics plugins.

### Non-Negotiable Security Invariants

- **Zero silent code execution**: Discovering an external plugin or cloning a repository containing `.claude/` or `.agents/` hooks **never** executes shell commands, scripts, or MCP servers automatically. Every executable surface enters `PendingApproval` and stays inert until explicitly approved by the user.
- **Strict sandbox-only enforcement for foreign shell hooks**: External shell hooks (`command` hooks in Claude Code `hooks.json`) **only** accept a `ProcessLaunchPlan` with `Sandboxed == true`. They never accept `ProcessSandboxMode.Off`, never invoke `Prefer` bypass approval paths, and never run with `outsideSandbox`. On platforms without a native sandbox launcher (currently Windows in `PolicyProcessSandboxPolicy`), `ExternalHookCommand` fails closed with a typed diagnostic until native isolation is implemented.
- **Unified content-access authorization**: Foreign hooks (`PreToolUse`, `PostToolUse`, `UserPromptSubmit`, `Stop`) obey the exact `inspections` content-access matrix defined in [Agent Hooks, User Submission Plane, and Loop Governance](archive/agent-hooks-and-loop-governance.md): no raw tool arguments/results without `contentReadAll`, no raw user input without `userInputRead`/`contentReadAll`, and no assistant reply text without `assistantOutputRead`/`contentReadAll`.
- **Instruction-surface protection**: Foreign instruction directories (`.claude/rules/`, `.claude/commands/`, `.claude/agents/`, `CLAUDE.md`) automatically join `InstructionSurface` protection so the model cannot silently edit them without explicit user permission.
- **Deterministic provenance and fail-closed diagnostics**: Every adapted contribution records its origin format and source file path in diagnostics; unsupported foreign fields, unmappable denylist/matcher entries, or unsupported hook events fail closed with clear, actionable diagnostics rather than being silently dropped or weakening constraints.

---

## 2. Supported Formats and Compatibility Matrix

### 2.1 Asset Compatibility Matrix

| External Ecosystem Asset | Source Convention | Maieutics Target Surface | Fidelity & Notes |
| --- | --- | --- | --- |
| **Skills** | `skills/<name>/SKILL.md` (YAML frontmatter) | `SkillCatalog` (already supported under `.agents/skills/`) | **Native 1:1**; extend discovery to plugin packages and `.claude/skills/` |
| **Slash Commands / Prompt Macros** | `commands/*.md` (YAML frontmatter + `$ARGUMENTS` / `$1`) | `PromptTemplate` (static contribution) | **Native 1:1**; `$ARGUMENTS` and positional placeholders normalized to Maieutics template grammar |
| **Subagent Role Definitions** | `agents/*.md` (`name`, `description`, `tools`, `disallowedTools`, body as instructions) | `SubagentProfile` | **Native 1:1** with monotonic narrowing (`tools` / `excludeTools`); foreign tool aliases mapped via kernel alias table (see §3.2) |
| **MCP Server Bundles** | `.mcp.json` / `mcpServers` in plugin manifest | `McpDiscover` (`mcp` data entry) | **Native 1:1**; variable interpolation and executable approval reuse existing MCP pipeline |
| **Workspace / Glob Rules** | `.claude/rules/*.md`, `.cursor/rules/*.mdc` (`globs`, `alwaysApply`), `CLAUDE.md` | `SystemPrompt` (static/scoped) + `InstructionSurface` | **Adapted**; `alwaysApply` maps to static `SystemPrompt`; glob-scoped rules attach path filters evaluated by `PromptOrchestrator` |
| **Prompt-Based Hooks** | `hooks.json` entries with `type: "prompt"` | Native hook + `model.complete` | **Adapted**; compiled into a kernel-hosted prompt-hook evaluator bounded by `Plugins.ModelComplete` limits (zero shell execution) |
| **Command / Shell Hooks** | `hooks.json` entries with `type: "command"` | `ExternalHookCommand` (see §4) | **Sandboxed & Approval-Gated**; mapped onto `AgentToolPreInvoke`, `AgentToolPostInvoke`, `UserPromptSubmit`, `TurnStop`, and `SessionLifecycle` |
| **External HTTP Webhooks / Arbitrary Host APIs** | `type: "http"` hooks, IDE-proprietary APIs | Unsupported in Phase 1 | **Fail-closed with diagnostic** surfaced in `%plugin list` / `%plugin review` |

### 2.2 Hook Event Mapping Table

| Foreign Hook Event (Claude Code / Gemini CLI) | Maieutics Extension Point | Notes |
| --- | --- | --- |
| `PreToolUse` | `AgentToolPreInvoke` | Exit code / JSON decision maps to `allow` / `deny` / `requireApproval`; matcher regex/tool-name filter enforced kernel-side |
| `PostToolUse` | `AgentToolPostInvoke` | Observational by default; transformation requires explicit `toolResultTransform` approval |
| `UserPromptSubmit` | `UserPromptSubmit` | Block or append bounded `ChatRole.User` context |
| `Stop` | `TurnStop` | Bounded continuation feedback under `MaxTurnStopContinuations` |
| `SubagentStart` / `SubagentStop` | `SessionLifecycle` (`subagent.started` / `subagent.settled`) | Observational |
| `PreCompact` | `SessionLifecycle` (`compaction.before`) | Observational |
| `SessionStart` | `SessionLifecycle` (`created` / `resumed`) | Observational |
| `PermissionRequest` | Not mapped | Maieutics preserves kernel-authoritative approval policies; foreign plugins cannot auto-approve permissions |

---

## 3. Declarative Markdown Authoring and Foreign Package Loaders

### 3.1 Native Markdown + Frontmatter Support

To lower authoring friction for both native Maieutics users and cross-agent teams, support zero-code Markdown assets inside both Maieutics plugins and workspace `.agents/` trees:

- **`.agents/commands/<name>.md`** (and `<plugin>/commands/<name>.md`):
  - YAML frontmatter: `description`, optional `arguments`, optional `name` (defaults to filename stem).
  - Body compiles directly into a static `PromptTemplate` entry.
- **`.agents/agents/<name>.md`** (and `<plugin>/agents/<name>.md`):
  - YAML frontmatter: `name`, `description`, optional `tools`, optional `excludeTools` (or foreign alias `disallowedTools`), optional `maxDepth`, optional `maxTurnDurationSeconds`.
  - Body compiles directly into a static `SubagentProfile` entry subject to all existing bounds (≤ 8,192 chars, monotonic narrowing).
- **`.agents/rules/<name>.md`** (optional scoped rules):
  - YAML frontmatter: `description`, `globs` (optional workspace-relative glob list), `alwaysApply` (boolean).
  - Compiles into bounded `SystemPrompt` entries (`InstructionSurface`-protected automatically).

### 3.2 Foreign Package Detection and Tool Alias Normalization

- **Package detector (`PluginManifestFormat`)**:
  - When scanning a plugin root directory:
    1. If `maieutics.json` exists → load natively via `PluginManifest.TryLoad`.
    2. Else if `.claude-plugin/plugin.json` exists → load via `ClaudePluginAdapter` and compile into a `PluginDescriptor` tagged with `CompatibilityFormat = "claude-plugin"`.
    3. Else if the directory contains recognized standalone Markdown asset folders (`commands/`, `agents/`, `skills/`, `.mcp.json`) under an explicitly configured external plugin root → load via `DeclarativeAssetAdapter`.
  - Workspace-level compatibility discovery (`.claude/commands`, `.claude/agents`, `.claude/skills`, `.claude/rules`, `CLAUDE.md`) is controlled by a `maieutics.json` toggle (`Compatibility.ClaudeWorkspace: true | false`, default `false` for executable hooks and opt-in or read-only for prompt/agent/skill discovery so existing workspaces never experience unexpected behavior changes).
- **Tool Name Alias Map (`ToolAliasCatalog`) & Unified Local + Hosted Tool Narrowing**:
  - Foreign `SubagentProfile` `tools`/`disallowedTools` and hook `matcher` expressions frequently reference Claude Code tool names (`Read`, `Edit`, `Write`, `Glob`, `Grep`, `Bash`, `WebFetch`, `WebSearch`, `Task`/`Agent`).
  - Provide a deterministic, kernel-owned alias table mapping foreign names onto both local `AIFunction` tools and provider-hosted `AITool` capabilities (`AgentSubagentHost` must apply `SubagentProfile` narrowing to **both** local `Tools` and `HostedTools`, closing the current gap where `AgentSubagents.cs` inherits `profile.HostedTools` unfiltered):
    - `Read` → `read_text`, `read_image`
    - `Glob` → `list_directory`
    - `Grep` → `search_text`
    - `Write` → `write_text`
    - `Edit` / `MultiEdit` → `edit_text`, `apply_patch`
    - `Bash` → `terminal_run`
    - `WebFetch` → `web_fetch` + hosted `WebFetch` capability
    - `WebSearch` → hosted `WebSearch` capability
    - `Agent` / `Task` → `agent_spawn`
  - **Strict narrowing & fail-closed rules**:
    - **Omitted `tools` (`null`) vs. explicit empty `tools: []`**: Omitting `tools` inherits the parent's local and hosted tools minus `excludeTools`; declaring `tools: []` grants **zero** local tools and **zero** hosted tools.
    - **Allowlists (`tools`)**: A subagent profile with a non-null `tools` allowlist admits **only** the mapped local tools and mapped hosted tools that intersect the parent's admitted set (for example, `tools: ["Read"]` admits `read_text`/`read_image` and strips hosted `WebSearch`, `WebFetch`, and `CodeExecution`). Unmapped allowlist entries emit a diagnostic and grant nothing.
    - **Denylists (`disallowedTools` / `excludeTools`) and hook `matcher`s fail closed**: If a foreign profile's denylist or a hook's matcher names an unknown or unmappable tool that cannot be reliably mapped to Maieutics tool identities, the kernel **invalidates that profile or hook declaration with an explicit diagnostic** rather than silently dropping the restriction and running with weaker constraints.

---

## 4. Sandboxed Execution Model for Foreign Hooks (`ExternalHookCommand`)

External shell hooks are the highest-risk compatibility surface. They must never bypass Maieutics's security posture.

- **Contribution kind**: `ExternalHookCommand` (internal compiled representation in `ContributionKindCatalog`; cannot be approval-exempt).
- **Manifest fingerprint & review visibility**:
  - Every adapted shell hook records its target hook event, tool matcher pattern, exact command string / argv, working directory policy, and timeout into `PluginDeclarationFingerprint`.
  - `%plugin review` displays the exact command line, matcher, and sandbox mode before the user approves it.
- **Runtime execution (strict `Sandboxed == true` enforcement)**:
  - Requests a launch plan from `IProcessSandboxPolicy` (`ProcessSandbox`) with a mandatory-sandbox contract (`outsideSandbox: false`) and **rejects any plan where `plan.Sandboxed != true`**. Specifically:
    - If `ProcessSandbox.Mode == Off`, `ExternalHookCommand` refuses execution with a clear diagnostic rather than launching unwrapped.
    - If `ProcessSandbox.Mode == Prefer` and no sandbox launcher is available, `ExternalHookCommand` refuses execution rather than entering `RequestBypass`.
    - On Windows (where `PolicyProcessSandboxPolicy` currently has no native sandbox launcher), `ExternalHookCommand` fails closed with a typed `sandbox_unavailable` diagnostic until a native Windows isolation launcher exists.
  - Uses the workspace sandbox profile and a minimal sanitized environment allowlist (`MAIEUTICS_WORKSPACE_ROOT`, `MAIEUTICS_HOOK_EVENT`, `PATH`, etc. — **never** provider API keys, OAuth tokens, or frontend bearer tokens).
  - Receives bounded JSON event payload on `stdin` (≤ 64 KB), strictly filtered by the unified content-access permission matrix (`contentReadAll`, `userInputRead`, `assistantOutputRead`).
  - Hard ceilings: 5-second timeout (10s for `TurnStop`), 32 KB stdout/stderr cap, process-tree termination on timeout/cancellation via the existing process supervisor.
  - **Exit-code & JSON stdout translation**:
    - Exit `0` + empty/allow JSON → `allow` / `accept`.
    - Exit `2` (Claude Code blocking convention) or JSON `{ "decision": "block" | "deny", "reason": "..." }` → `deny` (for `PreToolUse` / `UserPromptSubmit`) or `continue` (for `TurnStop`).
    - JSON `{ "decision": "ask", "reason": "..." }` → `requireApproval` (never `autoAllow` — monotonic security forbids foreign hooks from downgrading kernel approvals).
- **Prompt-based foreign hooks (`type: "prompt"`)**:
  - Never spawn a shell process. Compiled into a kernel-managed `model.complete` invocation (requiring explicit `model.complete` capability approval in the compiled `PluginDescriptor`), returning strict structured JSON parsed by the kernel.

---

## 5. Plugin Distribution, Lockfile, and Team Recommendations

To make both native Maieutics plugins and compatible external plugins practical across machines and teams:

- **CLI / Management commands**:
  - `maieutics plugin install <source>` (supports local directory/symlink, Git repository URL with pinned tag/commit, or JSR package specifier for Deno plugins).
  - `maieutics plugin update [id]` — fetches updated revision, computes the new `PluginDeclarationFingerprint`, and shows a structured **declaration diff** (added/removed capabilities, hooks, permissions, MCP servers) before transitioning to `PendingApproval` whenever the fingerprint changes.
  - `maieutics plugin remove <id>` — unloads plugin, revokes approval entry, and removes managed install directory.
- **Pinned Lockfile (`plugins.lock.json` under Maieutics data root)**:
  - Records resolved plugin ID, source URI, exact Git commit SHA / content hash, compatibility format, and installed timestamp so updates are auditable and reproducible.
- **Workspace-Recommended Plugins (`.agents/plugins.json`)**:
  - Repositories may declare recommended plugins (name, source, pinned ref, rationale) without vendoring third-party code into Git.
  - Opening the workspace surfaces unapproved/uninstalled recommendations in `%status`, `%plugin list`, and VS Code/Web management views; nothing is downloaded or enabled until the user explicitly confirms installation and approval.

---

## 6. Configuration

Add a NativeAOT-safe `Compatibility` section under `MaieuticsOptions` (`maieutics.json`):

```json
{
  "Maieutics": {
    "Compatibility": {
      "ExternalPluginAdapters": true,
      "MarkdownAssets": true,
      "ClaudeWorkspace": {
        "ReadOnlyAssets": true,
        "ExternalHooks": false
      }
    }
  }
}
```

- `ReadOnlyAssets`: discovers workspace `.claude/skills`, `.claude/commands`, `.claude/agents`, `.claude/rules`, and `CLAUDE.md` (no executable code, still subject to `InstructionSurface` protection and character budgets).
- `ExternalHooks`: defaults to `false`; even when enabled, every discovered `ExternalHookCommand` requires explicit per-fingerprint user approval before running.

---

## 7. Phased Implementation Plan

Aligned with the cross-document implementation sequence (steps 4–5):

1. **Markdown Asset Compilers, Read-Only Foreign Adapters, and Unified Tool Narrowing**
   - Extend `AgentSubagentHost` to enforce `SubagentProfile` allowlists/denylists across **both** local `Tools` and `HostedTools`, distinguishing `tools: []` from `tools: null`.
   - Implement bounded YAML frontmatter compilers (`.agents/commands`, `.agents/agents`, `.agents/rules`) and `ClaudePluginAdapter` + `ToolAliasCatalog` (fail-closed on unmappable denylists/matchers, `InstructionSurface` auto-protection, provenance diagnostics).
2. **Strict-Sandbox Foreign Hooks, Distribution, Lockfile, and Workspace Recommendations**
   - Implement `ExternalHookCommand` enforcing `plan.Sandboxed == true` only (safe fail-closed refusal + diagnostic on `Off`, missing launcher, or Windows) and `model.complete`-backed prompt hooks (rejecting `PermissionRequest` / `autoAllow`).
   - Add `plugin install / update / remove`, `plugins.lock.json` content pinning, fingerprint-diff review on upgrade, and `.agents/plugins.json` recommendation surfacing.

---

## 8. Verification and Acceptance Criteria

- **Zero Security Bypass**:
  - Foreign packages declaring `.mcp.json`, `SubagentProfile`, `PromptTemplate`, or `ExternalHookCommand` are never approval-exempt, alter `PluginDeclarationFingerprint`, and remain completely inert in `PendingApproval` until approved.
  - `ExternalHookCommand` tests prove `Sandboxed == false` plans (`Off`, `Prefer` bypass, or missing launcher) are always refused, no secret environment variables leak, timeouts kill child process trees, `PermissionRequest` / `autoAllow` cannot bypass kernel approvals, and unapproved foreign hooks never receive raw tool/user/assistant content.
  - Subagent narrowing tests prove `tools: ["Read"]` strips parent `HostedTools` (`WebSearch`, `WebFetch`, `CodeExecution`), `tools: []` yields zero local and zero hosted tools, and unmappable `disallowedTools` fail closed by invalidating the profile with a diagnostic.
- **Adapter Fidelity & Determinism**:
  - Golden fixture tests verify compiling a realistic Claude Code plugin package (containing `plugin.json`, `skills/`, `commands/`, `agents/`, `.mcp.json`, and `hooks/hooks.json`) produces deterministic `PluginDescriptor`s, byte-stable fingerprints, accurate tool alias mapping, and clear diagnostics for unsupported hook types.
  - Duplicate names across native and foreign sources resolve deterministically with conflict diagnostics.
- **Cross-Platform Parity**:
  - Markdown asset loading, read-only foreign adapter compilation, unified local+hosted tool narrowing, and prompt-based hooks pass across Linux, macOS, and Windows CI.
  - `ExternalHookCommand` sandboxed execution passes on Linux (bubblewrap) and macOS (seatbelt); Windows CI explicitly verifies safe fail-closed refusal and diagnostics until a native Windows sandbox launcher is available.
