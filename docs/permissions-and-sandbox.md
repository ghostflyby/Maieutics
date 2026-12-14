# Permissions & Sandbox Model

This document defines the target permission, approval, and sandboxing architecture so that Maieutics provides safe defaults without crippling everyday GUI Agent workflows.

## 1. Authorization Layers

Effective permissions combine the consumer baseline, `Maieutics:Permissions`, `permissions.json`, and session rules in `PermissionOverrideRegistry`. Explicit denials take precedence. The preset supplies the workspace and network baseline, including grants for mounted project roots.

`AgentToolApprovalGate` applies approval policy to classified tools, and `AgentToolApprovalMemory` stores session allowances. `PolicyProcessSandboxPolicy` governs process launches in `Off`, `Prefer`, or `Require` mode. The kernel applies sandbox rules to the scope the launcher supports and reports the effective launcher and policy.

The plugin declaration fingerprint in `PluginApprovalStore` governs plugin grants. The kernel checks approved capabilities when serving workers. VS Code Workspace Trust constrains the session's preset and plugin availability.

## 2. Default-On Persistence & Tiered Permission Presets

### 2.1 Enable Persistence by Default

- `MaieuticsAgentPersistenceOptions.Enabled` defaults to `true` and is read at startup. The explicit opt-out flag `--ephemeral` / `Maieutics:Agent:Persistence:Enabled = false` keeps disposable CLI runs and isolated tests ephemeral.
- Default-on persistence guarantees that session history, branching, `ObjectStore` multimodal attachments, `read_image`, and persistent workspace checkpoints work immediately on first launch.

### 2.2 Tiered Workspace Permission Presets

Three permission presets govern workspace tools and the process sandbox. The Deno REPL inherits the workspace read and write grants. Configuration and session overrides layer on top of the selected preset.

| Preset                        | Workspace & Mounted Projects                                                                  | Shell / Process Execution                                                                                   | Workspace and process network                                             | Mutating / External Approvals                                                                                                                                                               |
| ----------------------------- | --------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Read-Only**                 | Read `<DataRoot>/workspaces` + mounted `projects/<name>`; all writes denied                   | Read-only / inspection commands sandboxed; writes denied                                                    | Denied                                                                    | Prompt for any write, destructive action, or outside-sandbox execution                                                                                                                      |
| **Workspace-Write (Default)** | Read & write `<DataRoot>/workspaces` + mounted `projects/<name>`                              | Sandboxed with writable mounts for `<DataRoot>/workspaces`, mounted `projects/<name>`, and private temp dir | Off in sandbox by default; interactive prompt or explicit grant to enable | Prompt for destructive/high-risk operations (deletes, outside-workspace writes, outside-sandbox commands, destructive MCP/plugin tools)                                                     |
| **Full-Access**               | Read & write workspace + mounted projects; configured host paths only when explicitly granted | Unsandboxed or full-write sandbox according to platform setting                                             | Allowed by default, subject to explicit deny rules                        | Destructive tools still prompt (`RequireForDestructive` defaults `true`); explicit `ToolApproval:Require` globs and plugin declaration approvals add prompts; read-only tools remain exempt |

`WorkspaceWrite` and `FullAccess` permit sandboxed Git commands to update repository metadata. The model file tools protect `.git`. Instruction surfaces such as `AGENTS.md` and `.agents/**` require explicit instruction-surface permission. The Deno REPL applies the derived instruction write policy.

The REPL broker maintains a separate network baseline for every preset, including `FullAccess`. It permits `jsr.io:443` for module loading and the local control transport (the configured loopback endpoint or the Unix socket and `localhost:80`). Other destinations require a separate REPL network grant.

`FullAccess` grants network access to workspace tools, including `web_fetch`, and terminal processes by default. Explicit `net` denials take precedence. Access to a host path outside the workspace and its mounted projects requires an explicit `permissions.json` rule or session allowance.

## 3. Unified Tool Approval Classification

1. **Classify every built-in and MCP tool**:
   - Assign explicit `AgentToolClassification` (`ReadOnly`, `Mutating`, `Destructive`) to all built-in tools:
     - Read-only: `list_directory`, `read_text`, `search_text`, `read_image`, `list_resources`, `object_fetch`, read-only `ide_*`.
     - Mutating: `write_text`, `edit_text`, `ide_apply_edit`, `ide_save_all`, `ide_rename`, `ide_format_document`, `repl_execute`, sandboxed `terminal_*`; `web_fetch` is non-read-only so an approval rule can name the only built-in egress the model initiates; the effective `net` policy must grant access to its host.
     - Destructive: `apply_patch` file deletions, outside-workspace operations, `outsideSandbox` execution, `ide_debug_*` state-mutating calls.
   - Map MCP `ToolAnnotations` (`readOnlyHint`, `destructiveHint`) in `McpServerGeneration` directly onto `AgentToolClassification` (defaulting unannotated MCP tools conservatively to `Destructive: true`, matching plugin tools).
   - The approval gate applies the read-only exemption before any name rule: a tool declaring `ReadOnly: true, Destructive: false` never prompts, even when an explicit `ToolApproval:Require` glob matches. `Maieutics:Agent:ToolApproval:ExemptReadOnly` defaults to `true`; set it to `false` to make explicit `Require` rules apply to read-only tools as well. `RequireForDestructive` defaults to `true` and `RequireForMutating` to `false`.
2. **Scoped "Allow for session" rules**:
   - Extend `AgentToolApprovalMemory` beyond bare `(session, toolName, classification)` to support safe scoped keys (e.g., command prefix or target path prefix for process approvals) and expose inspection/revocation of remembered allowances.
3. **Pause turn duration clock during human wait**:
   - Suspend `MaxTurnDuration` accounting while `AgentSession` is blocked in `IAgentToolApprovalGate` or `request_input`, with a separately configurable and hot-reloadable approval wait timeout.
4. **Hot-reload consistency**:
   - Make `ToolApproval` policy, `WaitTimeout`, and preset selection hot-reloadable via `MaieuticsRuntimeConfiguration` and watch `plugin-approvals.json` for external edits.

## 4. Cross-Platform Process Sandbox Ergonomics

- **Mounted project mounts**: Automatically include mounted `projects/<name>` physical roots in sandbox writable paths under `Workspace-Write`, alongside optional opt-in build cache paths (e.g. NuGet/npm/Deno/Cargo caches) via declarative sandbox policy profiles.
- **macOS (Seatbelt) & Linux (Bubblewrap)**:
  - Surface launcher availability and runtime diagnostics (such as Ubuntu 24.04+ AppArmor userns blocks) in `/v1/management` and UI banners.
  - When explicit deny rules exist, enforce them by default. A user can confirm a scoped exception through the permission controls.
- **Windows**:
  - When an OS launcher is unavailable, show the platform status. In `Prefer` mode, route shell commands through the unified approval gate with session-scoped command-prefix approvals.
- **REPL `Deno.Command` ergonomics**:
  - Support controlled `cwd` (restricted to authorized workspace/project directories) in `process_bridge.ts` so scripts inside `repl_execute` can run tools inside mounted repositories cleanly.

## 5. GUI Inspection & Management Surface

Expose full permission, sandbox, and approval lifecycle controls over REST and render them in both Web UI and VS Code:

- `GET /v1/agent/sessions/{sid}/permissions` & `PUT /v1/agent/sessions/{sid}/permissions` — inspect effective rules with provenance (preset vs `maieutics.json` vs `permissions.json` vs session override), switch active preset, and add/remove/clear session overrides.
- `GET /v1/agent/sessions/{sid}/approvals` & `DELETE /v1/agent/sessions/{sid}/approvals/{id}` — inspect and revoke session-remembered `always` tool approvals.
- `GET /v1/sandbox/status` — report active `Mode`, `ReadMode`, detected OS launcher, writable roots, and protected read paths.
- `DELETE /v1/plugins/{pluginId}/approval` — revoke an approved plugin directly from Web UI and VS Code.
- **Startup pending-plugin notification**: Surface a non-blocking banner/badge in both frontends whenever installed plugins await declaration approval.
- **VS Code Workspace Trust**: Declare `capabilities.untrustedWorkspaces: { supported: "limited" }` in `deno/maieutics-vscode/package.json` and automatically pin untrusted workspaces to the `Read-Only` preset with plugins disabled until trusted.
