# Permissions & Sandbox Model

Permissions define which operations are available. Approval policy determines when a permitted operation also requires user consent.

## 1. Authorization Layers

Effective permissions combine the consumer baseline, approved plugin profiles visible to the addressed workspace, `Maieutics:Permissions`, host and workspace `permissions.json` files, and session rules in `PermissionOverrideRegistry`. Explicit denials take precedence. The preset supplies the workspace and network baseline, including grants for mounted project roots.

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

Under `WorkspaceWrite` and `FullAccess`, both sandboxed commands and the Deno REPL receive read and write access to the platform's system temporary directories (`/tmp` and `/private/tmp` on macOS, `/tmp` on Linux, and `%TEMP%` on Windows), with explicit denials taking precedence (applying to both `/tmp` and `/private/tmp` spellings on macOS). The per-command `TMPDIR` remains private. When environment policy permits, sandboxed terminals use a private `XDG_STATE_HOME` under that directory until the session is released.

`WorkspaceWrite` and `FullAccess` permit sandboxed Git commands to update repository metadata. The model file tools protect `.git`. Instruction surfaces such as `AGENTS.md` and `.agents/**` require explicit instruction-surface permission. The Deno REPL applies the derived instruction write policy.

The REPL broker maintains a separate network baseline for every preset, including `FullAccess`. It permits `jsr.io:443` for module loading and the local control transport (the configured loopback endpoint or the Unix socket and `localhost:80`). Other destinations require a separate REPL network grant.

`FullAccess` grants network access to workspace tools, including `web_fetch`, and terminal processes by default. Explicit `net` denials take precedence. Access beyond the applicable baseline requires an explicit `permissions.json` rule or session allowance.

## 3. Unified Tool Approval Classification

1. **Classify every built-in and MCP tool**:
   - Assign explicit `AgentToolClassification` (`ReadOnly`, `Mutating`, `Destructive`) to all built-in tools:
     - Read-only: `list_directory`, `read_text`, `search_text`, `read_image`, `list_resources`, `object_fetch`, read-only `ide_*`.
     - Mutating: `write_text`, `edit_text`, `ide_apply_edit`, `ide_save_all`, `ide_rename`, `ide_format_document`, `repl_execute`, sandboxed `terminal_*`; `web_fetch` is non-read-only so an approval rule can name the only built-in egress the model initiates; the effective `net` policy must grant access to its host.
     - Destructive: `apply_patch` file deletions, outside-workspace operations, `outsideSandbox` execution, `ide_debug_*` state-mutating calls.
   - Map MCP `ToolAnnotations` (`readOnlyHint`, `destructiveHint`) in `McpServerGeneration` directly onto `AgentToolClassification` (defaulting unannotated MCP tools conservatively to `Destructive: true`, matching plugin tools).
   - The approval gate applies the read-only exemption before any name rule: a tool declaring `ReadOnly: true, Destructive: false` never prompts, even when an explicit `ToolApproval:Require` glob matches. `Maieutics:Agent:ToolApproval:ExemptReadOnly` defaults to `true`; set it to `false` to make explicit `Require` rules apply to read-only tools as well. `RequireForDestructive` defaults to `true` and `RequireForMutating` to `false`.

### Session allowances

An allowance binds a session, tool, risk classification and resolved target.
File writes and edits bind the physical file and workspace. A single-file patch
can use the same scope unless it moves the file. Multi-file patches, moves
and tools without a verifiable target require a fresh decision on each call
that needs approval. Revocation takes effect for subsequent calls.

A process allowance matches the complete argument vector, absolute working
directory and interactive state. The management surface identifies the executable
and displays a digest instead of storing raw arguments in the allowance.
Changing an argument, working directory or interaction mode requires a new decision.
Custom environment selection requires single-use approval. An interactive terminal
can accept further input after approval. A one-shot approval does not grant that access.

### Waiting and configuration

Human waits in the tool gate, process approval and `request_input` pause
`MaxTurnDuration`. Approval waits use a separate `WaitTimeout` and honor cancellation.
Accepted configuration changes update the preset, tool policy, timeout and launch
settings. New launches use a consistent set of launcher, read mode and cache paths.
Switching between `Prefer` and `Require` applies on reload. Entering or leaving
`Off` requires a restart because the REPL's native execution grants are fixed
at startup. External changes to `plugin-approvals.json` update plugin access.

## 4. Cross-Platform Process Sandbox

Seatbelt on macOS and Bubblewrap on Linux enforce filesystem restrictions.
The management surface reports the detected launcher and Linux user namespace
and AppArmor restrictions. A missing launcher in `Prefer` mode requires approval
for eligible process and terminal launches, including on Windows. `Require`
refuses unconfined launches. A launch that would discard explicit read, write
or network denials is refused. A user can inspect and revise individual rules
in the permission controls.

Sandbox networking requires an unrestricted network allow and no matching
denial. A host allowlist alone cannot enable unrestricted process networking.
Brokered REPL requests and built-in network tools check individual destinations.
`Deno.Command` accepts a working directory within authorized workspace or
mounted project roots.

### Permission profiles

`Maieutics:Permissions` and each named set support an inline object, one relative
JSON file or an ordered array of files and inline objects. The `sets` map itself
can also come from relative files. Each file has the shape of the value it replaces.
The following `permissions.json` selects the combined set.

```json
{
  "default": "combined",
  "sets": {
    "inline": { "env": { "deny": ["TOKEN"] } },
    "single": "./rules/common.json",
    "combined": ["./rules/common.json", "./rules/process.json"]
  }
}
```

Each reference resolves from its declaring file. Parent traversal, absolute
references, symbolic links and cycles fail the entire load. Limits are 1 MiB
per file, 256 references, 256 rule objects and 32 levels. Relative resource paths
use the workspace root for workspace profiles, the plugin root for plugin profiles
and the configuration directory for host profile files. Inline app defaults
require absolute or variable-based resource paths. Reloads retain the last
accepted configuration when a referenced file is invalid.

Plugins declare the same named map in `extensions.PermissionProfile`. Static sets
apply whenever their plugin is approved, enabled and visible. A matching boolean
setting can disable a set. Sets marked `dynamic: true` additionally require the
worker to publish their names with `permissions.publish` for that workspace.
All fragments of one set share the same activation mode. Sets with no resolved
rules or applicable environment defaults drop out of the active list.
The approval fingerprint covers
the resolved declarations and their order. Worker permissions in `deno.json`
govern the plugin worker separately.

Each rule object can select `platforms` (`macos`, `linux`, `windows`) and
`scopes` (`workspace`, `process`, `repl`, `web`). Configuration defaults to all
scopes and plugins default to `process`. Each kind accepts `allow` and `deny`
arrays. A sole `"*"` selects all. Grants accumulate and denials win across
all layers. Plugins cannot grant an entire filesystem or override the read-only
preset with write, network, Unix socket, FFI, or instruction allow grants. Literal plugin paths must exist unless limited by
platform. Missing interpolated grants are skipped. Unresolved denials block
acquisition. Linux masks optional plugin denial targets when present.

`env` controls access to variable names. Without an explicit non-plugin `env.allow`
allowlist, child processes inherit the host environment minus a built-in blocklist of
secrets (name/value heuristics), host-internal `MAIEUTICS_*` settings, ambient capability
handles (`SSH_AUTH_SOCK`, `DOCKER_HOST`, `KUBECONFIG`), and dangerous loader/hook
variables; explicit `env.allow` narrows to the listed names, and explicit `env.deny` or
`denyAll` always takes precedence. `environment` supplies sandboxed process
defaults. Later defaults override earlier ones. Existing child values and explicit
denials take precedence. Protected names such as `PATH`, loader and proxy settings
are rejected. Templates support `${env.NAME}`, `${var.workspace}`, healthy project
mounts, platform roots, custom variables and nested `${env.NAME:-fallback}` values.
Environment defaults see only admitted child variables and resolve `${var.tempDir}`
to the launch-private directory.

On macOS, the process read allowlist includes system time zone data, the APFS
firmlink map, the Xcode license record (`/Library/Preferences/com.apple.dt.Xcode.plist`)
and the developer frameworks used by Apple's command-line launchers. In
`Allowlist` mode, reads outside the grants return `EACCES` so tools such as Git
can skip inaccessible optional configuration files. Explicit denials take
precedence over the system grants.
Seatbelt allows named Mach lookups for local account information
(`com.apple.system.opendirectoryd.libinfo`), filesystem watches
(`com.apple.FSEvents`), per-user directory discovery (`com.apple.bsd.dirhelper`)
and the System Configuration dynamic store (`com.apple.SystemConfiguration.configd`)
even when process networking is disabled. Directory discovery does not grant
access to the directories it returns. Seatbelt also allows Unix-domain sockets
under the launch's private `TMPDIR` when writable.
`machLookup` selects exact global service names. `unixSocket` selects paths
independently of `net`. Explicit denials override both defaults. On Linux,
Bubblewrap supports denying all Unix sockets and refuses path-specific rules.
Use a macOS platform filter for path-specific grants.
The built-in `builtin:sandbox-profiles` plugin enables its static profiles by
default. On macOS its `git` profile allows `${var.workspace}/.git/fsmonitor--daemon.ipc`
through `unixSocket`. Git keeps its own fsmonitor configuration. For repositories
whose daemon uses another location, grant its actual socket path separately.
Explicit socket denials still take precedence. The plugin also ships
toolchain presets (`swift`, `dotnet`, `deno`, `node`, `rust`, `go`, `python`)
with per-toolchain boolean settings. The Rust, Node and .NET presets
grant writes to existing caches and cache bookkeeping files, leaving tool
installation directories outside their write grants. On macOS, `swift build` still
requires `--disable-sandbox` because Seatbelt disallows nested `sandbox-exec`.

### Runtime state notifications

The host registers independent `IAgentRuntimeStateSource` implementations. Before
each conversational model request, the agent samples them in registration order
for the current session. A source reports a revision and model-visible text,
or returns no update. A changed revision appends a labeled `user` message after
the current input, continuation feedback, or complete batch of tool results.
Earlier messages keep their positions. Changes between samples can coalesce.
Sampling never interrupts a response or starts a turn. A failed sample reports
the source as unavailable without exposing exception details. Other sources
continue independently. The next sample for that source starts without a
prior revision so recovery is visible even if the state returns to its old value.

The private transcript stores each revision with its message. Replay restores
the latest retained revision per source. Rollback discards uncommitted updates.
When trimming or summarization removes the last notice for a source, the next
request can include its current state again. Providers receive only the text.

The sandbox source compares the current launch rules, active plugin profiles
and live terminals owned by the session. Changes to resolved rules can trigger
a notice even when profile names stay the same. Notices expose up to eight
active profile names and eight affected terminal IDs, with counts for the rest.
Paths and environment values stay local. Running processes keep their launch
permissions. A new terminal picks up the current rules. Linux comparisons
include the resolved targets and existence of profile denial masks. When the
workspace, launcher or rules become unavailable, the notice describes the
constraint and omits terminal restart advice.

## 5. GUI Inspection & Management Surface

Web and VS Code share the following management endpoints.

- `GET /v1/agent/sessions/{sid}/permissions` & `PUT /v1/agent/sessions/{sid}/permissions` — inspect rules by scope and source, including `plugin:<id>/<name>`, switch active preset, and add/remove/clear session overrides. REPL rules omit private worker bootstrap resources.
- `GET /v1/agent/sessions/{sid}/approvals` & `DELETE /v1/agent/sessions/{sid}/approvals/{id}` — inspect and revoke session-remembered `always` tool approvals.
- `GET /v1/sandbox/status` — report active `Mode`, `ReadMode`, detected OS launcher, writable roots, and protected read paths.
- `DELETE /v1/plugins/{pluginId}/approval` — revoke an approved plugin directly from Web UI and VS Code.
- **Startup pending-plugin notification**: Surface a non-blocking banner/badge in both frontends whenever installed plugins await declaration approval.
- **VS Code Workspace Trust**: Declare `capabilities.untrustedWorkspaces: { supported: "limited" }` in `deno/maieutics-vscode/package.json` and automatically pin untrusted workspaces to the `Read-Only` preset with plugins disabled until trusted.
