# Permissions & Sandbox Model

This document defines the target permission, approval, and sandboxing architecture so that Maieutics provides safe defaults without crippling everyday GUI Agent workflows.

## 1. Current Fragmentation to Resolve

Maieutics currently splits authorization across six loosely coordinated mechanisms:

1. Four-layer declarative `PermissionStore` (`Maieutics:Permissions`, `permissions.json`, `PermissionOverrideRegistry`).
2. Runtime `AgentToolApprovalGate` and `AgentToolApprovalMemory` (populated only by plugin tools today).
3. Startup-only `PolicyProcessSandboxPolicy` (`Off` / `Prefer` / `Require`) with single-use bypass approval.
4. Persisted `PluginApprovalStore` (`plugin-approvals.json`, declaration fingerprint only).
5. Plugin host/worker Deno permissions (ignoring `PermissionStore`).
6. IDE capability auto-join and binary VS Code Workspace Trust handling.

This produces three major usability and safety defects:

- **Broken default workspace access**: Mounted `projects/<name>` paths fail `WorkspacePermissionSurface` checks and are unwritable inside the process sandbox.
- **Inverted approval posture**: Built-in mutating tools (`write_text`, `edit_text`, `apply_patch` including deletion, `terminal_*`, `repl_eval`, `ide_debug_*`) and all MCP tools carry no `AgentToolClassification` and run with zero confirmation by default, while unannotated plugin tools default to `Destructive: true` and always prompt.
- **Cross-consumer inconsistency**: Rules such as `net` host allowlists apply to Deno REPL `fetch()` but have no effect in the process sandbox (which only supports all-or-nothing networking) or MCP servers; `Maieutics:Permissions` hot-reloads while `ToolApproval` and `ProcessSandbox` are frozen at startup.

## 2. Default-On Persistence & Tiered Permission Presets

### 2.1 Enable Persistence by Default

- `MaieuticsAgentPersistenceOptions.Enabled` defaults to `true` and is read at startup. The explicit opt-out flag `--ephemeral` / `Maieutics:Agent:Persistence:Enabled = false` keeps disposable CLI runs and isolated tests ephemeral.
- Default-on persistence guarantees that session history, branching, `ObjectStore` multimodal attachments, `read_image`, and persistent workspace checkpoints work immediately on first launch.

### 2.2 Tiered Workspace Permission Presets

Replace ad-hoc manual rule authoring as the primary user-facing concept with three clear, inspectable **Permission Presets** (layered underneath explicit user overrides in `permissions.json` and session overrides):

| Preset                        | Workspace & Mounted Projects                                                                  | Shell / Process Execution                                                                                   | Network                                                                   | Mutating / External Approvals                                                                                                                                                               |
| ----------------------------- | --------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Read-Only**                 | Read `<DataRoot>/workspaces` + mounted `projects/<name>`; all writes denied                   | Read-only / inspection commands sandboxed; writes denied                                                    | Denied                                                                    | Prompt for any write, destructive action, or outside-sandbox execution                                                                                                                      |
| **Workspace-Write (Default)** | Read & write `<DataRoot>/workspaces` + mounted `projects/<name>`                              | Sandboxed with writable mounts for `<DataRoot>/workspaces`, mounted `projects/<name>`, and private temp dir | Off in sandbox by default; interactive prompt or explicit grant to enable | Prompt for destructive/high-risk operations (deletes, outside-workspace writes, outside-sandbox commands, destructive MCP/plugin tools)                                                     |
| **Full-Access**               | Read & write workspace + mounted projects; configured host paths only when explicitly granted | Unsandboxed or full-write sandbox according to platform setting                                             | Allowed by default, subject to explicit deny rules                        | Destructive tools still prompt (`RequireForDestructive` defaults `true`); explicit `ToolApproval:Require` globs and plugin declaration approvals add prompts; read-only tools remain exempt |

Read-only tools are always exempt from approval prompts under every preset, including when an explicit `ToolApproval:Require` glob matches their name. The exemption is controlled by `Maieutics:Agent:ToolApproval:ExemptReadOnly` (default `true`); setting it to `false` is the opt-in that makes explicit `Require` rules apply to read-only tools too. `RequireForDestructive` defaults to `true`, and `RequireForMutating` defaults to `false`.

Preset switching applies cleanly across **workspace tools, Deno REPL (`fs_bridge` + broker baseline), and process sandbox**, eliminating the current asymmetry where `write_text` can write files that `Deno.writeTextFile` cannot.

Implementation notes on the current `main` contract:

- The `WorkspaceWrite` and `FullAccess` workspace grants include `.git`, so sandboxed git workflows can write the index and object store. The model edit tools (`write_text`, `edit_text`, `apply_patch`) still refuse `.git`; instruction surfaces (`AGENTS.md`, `.agents/**`) are refused by the model edit gate and by the derived Deno REPL write-deny overlay.
- `FullAccess` does not grant host paths outside the workspace automatically. Such a path is writable only when an explicit `permissions.json` or session rule allows it.
- `RequireForDestructive` defaults to `true`, so destructive tools still prompt under every preset even without an explicit `ToolApproval:Require` glob. A posture where only explicit `Require` globs prompt is a separate target change, not the current behavior.
- `FullAccess` grants network access by default. Explicit `net` denials still take precedence.

## 3. Unified Tool Approval Classification

1. **Classify every built-in and MCP tool**:
   - Assign explicit `AgentToolClassification` (`ReadOnly`, `Mutating`, `Destructive`) to all built-in tools:
     - Read-only: `list_directory`, `read_text`, `search_text`, `read_image`, `list_resources`, `object_fetch`, read-only `ide_*`.
     - Mutating: `write_text`, `edit_text`, `ide_apply_edit`, `ide_save_all`, `ide_rename`, `ide_format_document`, `repl_execute`, sandboxed `terminal_*`; `web_fetch` is non-read-only so an approval rule can name the only built-in egress the model initiates; its host must be explicitly granted by the `net` policy (an empty policy denies).
     - Destructive: `apply_patch` file deletions, outside-workspace operations, `outsideSandbox` execution, `ide_debug_*` state-mutating calls.
   - Map MCP `ToolAnnotations` (`readOnlyHint`, `destructiveHint`) in `McpServerGeneration` directly onto `AgentToolClassification` (defaulting unannotated MCP tools conservatively to `Destructive: true`, matching plugin tools).
   - The approval gate applies the read-only exemption before any name rule: a tool declaring `ReadOnly: true, Destructive: false` never prompts, even when an explicit `ToolApproval:Require` glob matches. `Maieutics:Agent:ToolApproval:ExemptReadOnly` defaults to `true`; set it to `false` to make explicit `Require` rules apply to read-only tools as well. `RequireForDestructive` defaults to `true` and `RequireForMutating` to `false`.
2. **Scoped "Allow for session" rules**:
   - Extend `AgentToolApprovalMemory` beyond bare `(session, toolName, classification)` to support safe scoped keys (e.g., command prefix or target path prefix for process approvals) and expose inspection/revocation of remembered allowances.
3. **Pause turn duration clock during human wait**:
   - Suspend `MaxTurnDuration` accounting while `AgentSession` is blocked in `IAgentToolApprovalGate` or `request_input`, and make approval wait timeout configurable and hot-reloadable (removing the silent 120 s cutoff failure when users review long diffs).
4. **Hot-reload consistency**:
   - Make `ToolApproval` policy, `WaitTimeout`, and preset selection hot-reloadable via `MaieuticsRuntimeConfiguration` and watch `plugin-approvals.json` for external edits.

## 4. Cross-Platform Process Sandbox Ergonomics

- **Mounted project mounts**: Automatically include mounted `projects/<name>` physical roots in sandbox writable paths under `Workspace-Write`, alongside optional opt-in build cache paths (e.g. NuGet/npm/Deno/Cargo caches) via declarative sandbox policy profiles.
- **macOS (Seatbelt) & Linux (Bubblewrap)**:
  - Surface launcher availability and runtime diagnostics (such as Ubuntu 24.04+ AppArmor userns blocks) explicitly in `/v1/management` and UI banners instead of opaque failures.
  - When explicit deny rules exist, keep strict enforcement by default, but allow an explicit user-confirmed policy exception flow rather than a dead-end error with no remediation.
- **Windows**:
  - Until a native Windows AppContainer / Job+restricted-token launcher ships, avoid trapping default users in broken persistent shells: clearly surface sandbox status ("No OS sandbox launcher on Windows") and route shell commands through the unified `ToolApprovalGate` with session-rememberable command-prefix approvals instead of rejecting persistent shells outright.
- **REPL `Deno.Command` ergonomics**:
  - Support controlled `cwd` (restricted to authorized workspace/project directories) in `process_bridge.ts` so scripts inside `repl_execute` can run tools inside mounted repositories cleanly.

## 5. GUI Inspection & Management Surface

Expose full permission, sandbox, and approval lifecycle controls over REST and render them in both Web UI and VS Code:

- `GET /v1/agent/sessions/{sid}/permissions` & `PUT /v1/agent/sessions/{sid}/permissions` — inspect effective rules with provenance (preset vs `maieutics.json` vs `permissions.json` vs session override), switch active preset, and add/remove/clear session overrides.
- `GET /v1/agent/sessions/{sid}/approvals` & `DELETE /v1/agent/sessions/{sid}/approvals/{id}` — inspect and revoke session-remembered `always` tool approvals.
- `GET /v1/sandbox/status` — report active `Mode`, `ReadMode`, detected OS launcher, writable roots, and protected read paths.
- `DELETE /v1/plugins/{pluginId}/approval` — revoke an approved plugin directly from Web UI and VS Code (closing the gap where only `POST .../approval` exists).
- **Startup pending-plugin notification**: Surface a non-blocking banner/badge in both frontends whenever installed plugins await declaration approval.
- **VS Code Workspace Trust**: Declare `capabilities.untrustedWorkspaces: { supported: "limited" }` in `deno/maieutics-vscode/package.json` and automatically pin untrusted workspaces to the `Read-Only` preset with plugins disabled until trusted.
