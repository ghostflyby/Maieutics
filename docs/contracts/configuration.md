# Runtime Configuration

Maieutics uses one external `maieutics.json` file together with environment variables and command-line overrides. The
configuration file remains outside the NativeAOT executable so that an installed kernel and a portable deployment can
both be reconfigured without republishing the binary.

## Configuration file

The active file is selected once during process startup:

1. `--config <path>`
2. `MAIEUTICS_CONFIG`
3. `maieutics.json` beside the executable, when present
4. `<ConfigRoot>/maieutics.json` (where `ConfigRoot` itself can be overridden via `--config-dir` /
   `MAIEUTICS_CONFIG_DIR`; see [Storage layout](storage-layout.md))

On macOS the default user path is `~/Library/Application Support/Maieutics/maieutics.json`, on Linux
`$XDG_CONFIG_HOME/Maieutics/maieutics.json` (fallback `~/.config/Maieutics/maieutics.json`), and on
Windows `%APPDATA%\Maieutics\maieutics.json`.

Explicit relative paths are resolved from the startup working directory. An explicit file must exist and contain valid
JSON. The default user file is optional when environment variables and command-line arguments provide all required
values. Maieutics never reads `maieutics.json` implicitly from the notebook working directory and does not create or
rewrite a configuration file.

`Maieutics/maieutics.example.json` is a checked-in example, not an active published configuration.

## Precedence

Configuration sources override each other in this order:

```text
code defaults
< active JSON file
< shortcut environment variables
< standard .NET hierarchical environment variables
< command-line arguments
```

For example, `Maieutics__DefaultProfile` overrides `MAIEUTICS_PROFILE`, while `--profile` overrides both.

## Application data & machine-local storage

Every machine-local storage root (`ConfigRoot`, `PluginsRoot`, `DataRoot`, `CacheRoot`,
`RuntimeRoot`, `TempRoot`, `ShareRoot`, `PluginApprovalsPath`, `UserSkillsRoot`, and `LogDirectory`)
can be relocated via CLI argument (highest precedence) or environment variable (second precedence).
See [Storage layout & filesystem access](storage-layout.md) for the complete cross-platform table,
narrow `ApplicationPaths` interfaces, and encapsulating services.

`Maieutics:DataRoot` (also configurable via `--data-dir` / `MAIEUTICS_DATA_DIR`, or in
`maieutics.json` when neither CLI nor environment overrides it) relocates machine-local persistent
data, including Agent session families, objects, plugin data, `plugins.lock.json`,
`endpoint-probes.json`, credentials/secrets, the default plugin approval registry, and managed
workspaces. Moving `DataRoot` leaves `ConfigRoot`, `PluginsRoot`, `CacheRoot`, `RuntimeRoot`, and
`TempRoot` at their own configured or platform-default locations. The value is captured once at
startup and requires a restart to change.

## Local browser startup

`maieutics --web` enables the bundled local browser host. The equivalent startup-fixed setting is
`Maieutics:Frontend:Browser=true` (or `Maieutics__Frontend__Browser=true` in the environment). The CLI
prints a one-use authorization link and an owner-only discovery file path inside `TempRoot`; it does
not launch a child browser or a UI server. The file permits explicit same-origin authorization
recovery after refresh and is deleted on shutdown. `--frontend-discovery <path>` (or
`MAIEUTICS_FRONTEND_DISCOVERY`) chooses that file explicitly when needed. Changes to browser/listener
settings require a restart. Existing provider configuration and the workspace registry apply
unchanged. See [browser usage](../../deno/maieutics-web/README.md).

## Workspace tools

The executable registers six workspace tools: the read-only `list_directory`, `read_text`, and `search_text`, and the
edit tools `write_text` (create or overwrite a UTF-8 text file), `edit_text` (replace exact unique text, optionally
across every occurrence), and `apply_patch` (apply an OpenAI apply_patch V4A patch document: `*** Add File:`,
`*** Update File:` with `@@` change sections, and `*** Delete File:`, in document order). The edit tools return a
bounded unified diff as structured tool output and enforce the same safety envelope as the read tools. They operate on
one fixed workspace home (ADR 0027) selected when the process begins:

| Setting                    | Environment alias     | Command line  | Default                        |
|----------------------------|-----------------------|---------------|--------------------------------|
| `Maieutics:Workspace:Root` | `MAIEUTICS_WORKSPACE` | `--workspace` | `<data root>/workspaces`       |

The home layout is `projects/` (managed project links), `scratch/` (agent-owned persistent space), and `.maieutics/`
(product state, denied to tools). The default home is created on first boot; an explicitly configured home must already
exist and cannot be a symbolic link. Configuration is not hot reloaded; changing the JSON setting requires a process
restart.

External disk projects are opened as managed links under `projects/` with `%workspace open`; a symbolic link is used on
POSIX and a directory junction on Windows. The link registry at `.maieutics/registry.json` is authoritative: link names
default to the project directory's basename, conflicts get a path-hash suffix, and a retired name is never reused for a
different target. Each open link contributes the `${var.project.<name>}` permission variable for its canonical target.

Tools accept canonical `workspace://local/...` URIs rather than operating-system absolute paths. They reject path
traversal, `.git` and `.maieutics` metadata access, and every symbolic-link traversal except the registered
`projects/<name>` hop. Text reads and searches require regular UTF-8 files and apply explicit line, result, file-count,
directory-entry, byte, and regular-expression limits. Binary and large values remain deferred to the artifact boundary.

## Deno REPL tools

The executable also registers `repl_execute`, `repl_create`, `repl_list`, `repl_restart`, and `repl_close`. The default
REPL starts lazily; each explicitly created REPL starts one independent supervised `deno run` process. A REPL captures
the fixed workspace home as its working directory when the session is created.

The configuration is captured once when the Maieutics host builder is created:

| Setting                                                |    Default |
|--------------------------------------------------------|-----------:|
| `Maieutics:DenoRepl:Executable`                        |     `deno` |
| `Maieutics:DenoRepl:MaxSessions`                       |       `64` |
| `Maieutics:DenoRepl:MaxSessionsPerAgent`               |        `4` |
| `Maieutics:DenoRepl:StartupTimeout`                    | `00:00:30` |
| `Maieutics:DenoRepl:ExecutionTimeout`                  | `00:02:00` |
| `Maieutics:DenoRepl:InterruptGracePeriod`              | `00:00:05` |
| `Maieutics:DenoRepl:ShutdownTimeout`                   | `00:00:10` |
| `Maieutics:DenoRepl:MaxModelOutputBytes`               |   `131072` |
| `Maieutics:DenoRepl:MaxPresentationTextBytes`          |  `1048576` |
| `Maieutics:DenoRepl:MaxPresentationEventsPerExecution` |      `256` |
| `Maieutics:DenoRepl:MaxPresentationBundleBytes`        | `16777216` |

The local Deno control channel also enforces a fixed 1 MiB (1,048,576 byte) limit on each complete inbound HTTP body
or WebSocket message, with a maximum JSON nesting depth of 64. This is a protocol safety bound rather than a runtime
setting. WebSocket fragments count toward the current message only; the count resets after that message completes, so
a long-lived connection may carry any number of separately bounded messages. Large values belong behind the future
artifact or streaming boundary rather than a larger control envelope.

The Deno REPL is privileged local code execution, not an untrusted-code sandbox. The child receives an allowlisted
operational environment rather than the complete Maieutics environment; provider credentials such as
`OPENAI_API_KEY` and `ANTHROPIC_API_KEY` are not inherited.

The terminal tools (`terminal_input`, `terminal_run`, `terminal_snapshot`, `terminal_paste`, `terminal_list`,
`terminal_close`, `terminal_interrupt`) are registered only when the selected model endpoint resolves
the hosted `Shell` capability; see
[ADR 0017](architecture/decisions/0017-terminal-tool-protocol-and-session-lifecycle.md) for the input protocol and
session lifecycle. The default terminal session starts lazily on the first `terminal_input` or `terminal_paste`,
running the configured `Maieutics:Terminal:Shell`. `terminal_run` starts a PTY session running an executable with
arguments; without `timeout` it creates a persistent interactive session, and with a deadline it runs the program as a
one-shot command, returning the final frame and exit code or a live session handle when it is still running at the
deadline. Every child receives an allowlisted environment that never inherits provider credentials.

For IDE-backed builds/tests, use `saveWorkspace: true` on `terminal_run`, `terminal_input`, or
`terminal_paste`. This saves every dirty file-backed text document and notebook across the IDE's
multi-root workspace before starting the command or sending input. Save failure or cancellation
prevents that terminal operation; earlier successful saves remain persisted. `ide_save_all` exposes
the same barrier independently. The flag defaults to false for other operations and headless
compatibility; command strings are not inspected to guess which ones build or test.

The terminal configuration is captured once when the Maieutics host builder is created:

| Setting                                   |         Default |
|-------------------------------------------|----------------:|
| `Maieutics:Terminal:Shell`                | `/bin/sh` (Unix) / `powershell.exe` (Windows) |
| `Maieutics:Terminal:Arguments`            |        (empty) |
| `Maieutics:Terminal:MaxSessionsPerAgent`  |            `4` |
| `Maieutics:Terminal:Columns`              |          `120` |
| `Maieutics:Terminal:Rows`                 |           `30` |
| `Maieutics:Terminal:StartupTimeout`       |     `00:00:15` |
| `Maieutics:Terminal:SettleTimeout`        | `00:00:00.600` |
| `Maieutics:Terminal:GracefulExitTimeout`  |     `00:00:10` |
| `Maieutics:Terminal:MaxSnapshotCharacters`|         `16384` |

Display output types define their audience. stdout and the final expression return only to the Agent; display/update/
clear output goes only to the notebook; stderr and execution errors go to both. Deno input requests are forwarded to the
notebook user. The model can intentionally publish user-visible output with the standard `Deno.jupyter.display`
API; Maieutics does not inject a proprietary Deno API.

Raw MIME bundles must use `{ raw: true }` and should include a `text/plain` fallback. Tracked updates use the same
snake-case `display_id` for the initial display and every replacement:

```ts
const displayId = crypto.randomUUID();
await Deno.jupyter.display(
    {"text/html": "<b>initial</b>", "text/plain": "initial"},
    {raw: true, display_id: displayId},
);
await Deno.jupyter.display(
    {"text/html": "<b>updated</b>", "text/plain": "updated"},
    {raw: true, display_id: displayId, update: true},
);
```

An `update_display_data` message without a usable `transient.display_id` is a non-critical malformed presentation event.
Maieutics preserves its execution order as a skipped output, continues draining the execution, and keeps the REPL
usable. Malformed completion, status, and input messages remain terminal protocol failures because execution cannot be
completed or interacted with safely without them.

## Model sources and profiles

```json
{
  "Maieutics": {
    "Workspace": {
      "Root": null
    },
    "DefaultProfile": "gpt",
    "Sources": {
      "openai": {
        "Provider": "OpenAI",
        "ApiFlavor": "Responses",
        "ApiKey": "",
        "Endpoint": null
      },
      "anthropic": {
        "Provider": "Anthropic",
        "ApiKey": "",
        "Endpoint": null
      }
    },
    "Profiles": {
      "gpt": {
        "Source": "openai",
        "Model": "openai-model-id"
      },
      "claude": {
        "Source": "anthropic",
        "Model": "anthropic-model-id"
      }
    }
  }
}
```

| Setting                                | Environment alias      | Command line   | Default                    |
|----------------------------------------|------------------------|----------------|----------------------------|
| `Maieutics:DefaultProfile`             | `MAIEUTICS_PROFILE`    | `--profile`    | Required                   |
| `Maieutics:Sources:openai:ApiKey`      | `OPENAI_API_KEY`       | -              | Required for OpenAI        |
| `Maieutics:Sources:openai:Endpoint`    | `OPENAI_BASE_URL`      | -              | OpenAI service endpoint    |
| `Maieutics:Sources:openai:ApiFlavor`   | `MAIEUTICS_OPENAI_API` | `--openai-api` | `Responses`                |
| `Maieutics:Sources:anthropic:ApiKey`   | `ANTHROPIC_API_KEY`    | -              | Required for Anthropic     |
| `Maieutics:Sources:anthropic:Endpoint` | `ANTHROPIC_BASE_URL`   | -              | Anthropic service endpoint |

Source and profile identifiers are case-insensitive and must match `[A-Za-z0-9][A-Za-z0-9_-]{0,63}`. A source owns
credentials, endpoint, API flavor, and connection resources. A profile selects one source and one provider model ID.
Multiple profiles may share a source.

OpenAI Responses sources may set `"RequestReasoningSummary": true` when their model
supports reasoning summaries. The default is `false`, preserving compatibility with
models and gateways that reject reasoning options. This requests a concise summary
without changing reasoning effort. The notebook shows returned summaries in a separate,
collapsed **思考摘要** area, streams updates, and saves them with the notebook. Raw
reasoning, encrypted state, and signatures remain private. Chat Completions sources
reject this option when enabled; their reasoning content is not classified as a summary.

The executable registers OpenAI and Anthropic factories. OpenAI supports `Responses` and `ChatCompletions`; both send
`store: false`. Anthropic uses the Messages API. Neither provider owns the canonical conversation history.

The legacy `Model` and `Providers:OpenAI` structure, together with `--provider`, `--model`, and `MAIEUTICS_MODEL`, is
accepted only when the named structure is completely absent. Mixing legacy and named model configuration is rejected.

Credentials may be stored in a protected user configuration file, but environment variables or an external secret
injection mechanism are preferred. Environment variable changes require a process restart.

## Hot reload

The selected JSON file is monitored for changes. Each syntactically and semantically valid update becomes a new
immutable runtime configuration version. Invalid JSON, invalid limits, unsupported providers, and provider-client
construction failures are logged and rejected; the last valid version remains active. Repairing the file triggers a
normal later update.

Each Agent run captures one profile generation and options lease. Therefore these settings apply to the next turn and
never change during an active model/tool loop:

- provider, model, API flavor, endpoint, and API key;
- system prompt;
- Agent limits and event-buffer capacity.

Deno REPL display rate limits are captured at the beginning of each execution; changing them applies to the next
execution, not one already running. The active configuration path and the transcript-persistence flag are captured at
startup; changing either only logs that a restart is required.

Every added or changed profile client is constructed before a candidate catalog is published. One construction failure
rejects the entire candidate. Unchanged profile generations are reused; removed or replaced clients remain alive until
their final active run lease has been released.

## Notebook model commands

The following control cells select the profile used by the next Agent run:

```text
%model
%model list
%model current
%model use <profile>
%model reset
```

Control cells do not call a model and do not enter the Agent transcript. A manual selection lasts for the session's
lifetime while that profile exists. Configuration default changes affect sessions without an override; removing the
selected profile clears the override and falls back to the new default. Commands never display credentials or endpoints.

The frontend provides completion for `%model`, `%workspace`, `%mcp`, and `%status`, their subcommands, and the
currently configured profile IDs accepted by `%model use <profile>`. Typing a leading `/` (for example `/model`) offers
the same canonical `%` commands through completion; accepting a candidate replaces the slash token with the `%` form.
Slash-prefixed text that is not completed remains ordinary input and never executes as a command.

The legacy `%maieutics model ...` form remains accepted for existing notebooks and is deprecated.

## Notebook workspace commands

The following control cells inspect the fixed workspace home and manage its external project links (ADR 0027):

```text
%workspace
%workspace current
%workspace open <path> [as <alias>]
%workspace close <name>
```

`open` accepts an absolute path to an existing directory, including unquoted spaces; a trailing ` as <alias>` chooses
the link name explicitly. Opening the same directory twice is idempotent. `close` removes the link, never the project.
The home root never changes mid-process; links last for the process and are remounted from the registry on restart.
Commands do not edit configuration, call a model, or enter the Agent transcript. Shell execution is serialized, so a
command affects subsequent turns rather than an active turn.

Completion covers the workspace command and its `current`, `open`, and `close` subcommands; filesystem paths are not
enumerated for completion. The legacy `%maieutics workspace ...` form remains accepted and is deprecated.

## Notebook runtime status

`%status` renders an immediate read-only snapshot of the current server process. It reports the selected model
profile/source, active configuration version and last reload outcome, workspace selection, PluginHost lifecycle and
control-channel state, configured MCP server states, and Deno REPL session generations.

The command does not call a model, enter the Agent transcript, refresh discovery, or wait for a subsystem to become
ready. It omits credentials, provider endpoints, connection details, Deno working directories, and the absolute
workspace path. Use the explicit `%workspace current` command when the absolute selected root is needed.

## Permissions

The effective permission of every workspace tool, terminal session, web fetch, and Deno REPL is the
layered overlay of the built-in preset baseline, approved plugin `PermissionProfile` sets visible to
the addressed workspace, app-wide defaults in `Maieutics:Permissions`, the host `permissions.json`
beside `maieutics.json`, the active workspace's `permissions.json`, and per-session overrides;
denials always win over grants (see [permissions-and-sandbox.md](permissions-and-sandbox.md)).

`Maieutics:Permissions` holds app-wide defaults. It accepts an inline rule object, a relative JSON
file path (resolved from the configuration directory), or an ordered array of inline objects and
relative files. Each rule object supports optional `scopes` (`workspace`, `process`, `repl`, `web`),
optional `platforms` (`macos`, `linux`, `windows`), per-kind `allow`/`deny` lists (and `allowAll`/
`denyAll` on inline config objects) across `read`, `write`, `net`, `env`, `run`, `ffi`, `sys`,
`import`, `instructions`, `unixSocket`, and `machLookup`, plus `environment` defaults for sandboxed
processes. Patterns expand `${env.*}`, `${var.*}` (including `${var.workspace}`, `${var.project.*}`,
built-in platform roots, and configured custom variables), and `${...:-fallback}` templates at
acquisition time; an unresolvable required token rejects acquisition instead of silently widening a
grant:

```json
{
  "Maieutics": {
    "Permissions": {
      "Write": { "deny": ["${var.workspace}/.git"] },
      "Net": { "allow": ["localhost:80", "api.example.com:443"] }
    }
  }
}
```

Both the host `permissions.json` beside `maieutics.json` and an optional per-workspace
`permissions.json` use the named-set profile format aligned with Deno's config permissions: `default`
selects the active set from `sets`, and each set (or `sets` itself) may be an inline rule object, a
relative JSON file, or an ordered array of both (up to 1 MiB per file, 256 references, 256 rule
objects, and 32 nesting levels). Relative resource paths resolve against the configuration directory
for the host profile and the workspace root for workspace profiles. Both the host profile and its
referenced files are watched; an invalid file rejects the reload and retains the last-known-good
profile.

### Instruction surfaces

Model-initiated writes to instruction surfaces — `AGENTS.md` at any depth and files under
`.agents/` — require an explicit allow in the kernel-internal `Instructions` permission kind
(ADR 0032, ADR 0045's predecessor fix); any matching deny denies, and with no matching allow
the write fails with `instructions_write_forbidden`. A `Write` grant never loosens this gate —
the workspace-root write posture admits `src/` files but never an instruction file. The
shipped defaults grant no such allow, so the model cannot rewrite the context of future
sessions unless the workspace opts in:

```json
{
  "Maieutics": {
    "Permissions": {
      "Instructions": { "allow": ["${var.workspace}/AGENTS.md"] }
    }
  }
}
```

Patterns are physical workspace paths (the workspace profile resolves relative entries against
its own directory), so `${var.workspace}/AGENTS.md` admits the workspace-root file; a nested
surface needs its own entry (for example `${var.workspace}/.agents/skills`). The same rules
reach a REPL cell's direct Deno write through a derived deny overlay, and the
`%permissions allow instructions <path>` command sets the same grant per session.

Ordinary workspace files are unaffected: they keep the containment-only workspace-root posture.

### Process sandbox

Terminal and REPL commands share the kernel launch policy (ADR 0045). An explicit
`Run` allowlist restricts the requested executable. Direct command launches
check explicit run denials against the requested name, resolved executable path,
and symlink target. Bare deny entries also match the executable they resolve to
using the policy's `PATH`. With an explicit run denial, the kernel resolves bare
commands against that `PATH` before launch and passes the checked absolute path
to the launcher. An absent `PATH` or unresolved name causes the launch to be refused.
On Windows, extensionless executable lookup honors the order of `.COM` and
`.EXE` in the policy's `PATHEXT`, with those two extensions as the default.
Shell scripts require an explicit interpreter.

The sandbox uses the session's read, write, and network rules and
the policy's environment allowlist. Set `Maieutics:ProcessSandbox:Mode` at startup.

- `Prefer` is the default. Commands run in the platform sandbox without an
  additional launch approval. If the launcher is missing or the caller requests
  `outsideSandbox: true`, an eligible command needs one-time approval.
  The approval shows and binds the resolved executable path, argv, and working
  directory. Explicit filesystem or network denials prevent this exception.
- `Require` requires the platform sandbox and refuses requests to run outside it.
- `Off` uses the legacy launch policy. The terminal uses the executable gate and
  environment allowlist. Deno uses the native broker-checked `run` permission.

Set `Maieutics:ProcessSandbox:ReadMode` at startup to choose the read baseline
for sandboxed commands.

- `HostRead` is the default. Commands can read host files
  accessible to the current OS account, subject to explicit read denials and
  the built-in protections for common credential paths and Maieutics
  configuration, session data, and runtime endpoints. Add explicit read
  denials for sensitive data stored elsewhere.
- `Allowlist` limits reads to the workspace, required system paths, private
  temporary storage, and any paths granted by the permission policy. The
  session owner can add a scoped read grant with
  `%permissions allow read /absolute/path`. An effective `Read.AllowAll`
  selects broad host reads.

With either read baseline, the writable presets grant sandboxed commands and the
Deno REPL read and write access to the workspace, mounted projects, and the
platform's system temporary directories (`/tmp` and `/private/tmp` on macOS,
`/tmp` on Linux, `%TEMP%` on Windows), with explicit denials taking precedence
(covering both spellings on macOS). Files written to shared temp can outlive the
command. Use `$TMPDIR` for launch-owned temporary files. A read denial hides the
path and also prevents writes. A write denial alone preserves otherwise granted
read access. The startup read setting applies to subprocesses. Direct Deno
filesystem operations and other tools use their own effective permission policy.
Sandboxed commands in both modes are denied access to the frontend discovery
file, including when its configured path is relative to the startup directory.

An exception is available for one-shot terminal commands with a timeout and
captured REPL commands without stdin. For a terminal command approved outside the
sandbox, `terminal_interrupt` stops the session through the terminal's shutdown
sequence. Input and paste are disallowed for that session.

The REPL bridge supports `Deno.Command.output()`, including the optional timeout
that bounds execution and terminates the process tree. Interactive processes use
the terminal tools. To capture binary output, redirect it to a file.

Linux uses bubblewrap 0.9 or newer with unprivileged user namespaces enabled. The
kernel looks for bubblewrap at system installation paths, including the Nix
system profiles. For a custom installation such as Linuxbrew, set
`Maieutics:ProcessSandbox:BubblewrapPath` to the absolute path of a trusted
bubblewrap executable. On Ubuntu, AppArmor must permit the launcher to create
user namespaces. A launcher that fails to initialize never triggers a retry
outside the sandbox.

Both platforms preserve argv, stdin, exit status, the workspace working directory, explicit
read/write grants, deny-wins rules, and launch-owned temporary storage. Policy-admitted
`TMPDIR`, `TMP`, and `TEMP` point at that temporary tree, which is removed after exit or
cancellation. Linux preserves trusted system symlinks (including merged `/usr` layouts),
keeps synthetic parent directories read-only, and applies denial masks after grants.
An explicit read-deny-all refuses a sandboxed launch on either platform rather than letting
the required runtime mounts override that denial.

In Linux broad-read mode, a denied entry under a read-only host directory is
excluded from that directory's view for the life of the command. This also
hides protected entries created after launch. Other denial masks require an
existing target within an exposed directory. An absent optional built-in path
under a writable grant is omitted for that launch so a workspace such as
`$HOME` remains usable. A credential created there during an active command
can be visible to that command and is protected on subsequent launches.
Missing explicit denials and required runtime paths refuse the launch when an
exposed path cannot be masked.
The kernel creates no mountpoints in the host workspace. Denials also hide
granted descendant mounts when they target an ancestor of the workspace or
private temporary tree. Denying `/` refuses launch.

If a Linux kernel's discovery file or explicitly selected configuration file
is removed from a writable workspace while the kernel is running, subsequent
sandboxed launches are refused until the path is restored. Restarting the
kernel republishes the discovery file.

Linux grants bind paths that exist when planning the launch. A nonexistent allow path is
omitted, so it cannot expose a new tree outside the existing mounts; creating it under an
already writable ancestor remains possible. Seatbelt can grant future paths. Linux also
replaces `/dev` and `/proc` with private synthetic mounts after applying grants, so explicit
allows beneath those paths do not expose the corresponding host entries. Denials are applied
after those synthetic mounts. Both differences can make Linux access stricter than macOS.
Host existence checks do not validate targets in the replacement procfs: an active host
`/proc/<pid>` denial can pass planning and then fail during bwrap setup in the new PID
namespace. This returns a sandboxed process result with a nonzero exit code and bwrap's
diagnostic on stderr, rather than a pre-launch `process_spawn_denied`. The requested command
does not run, no unwrapped retry occurs, and the launch-owned temporary tree is removed.

Only an unqualified network allow-all enables IP networking. Broad-read commands
cannot connect to host Unix sockets, including when IP networking is enabled.
Linux hostname resolution that depends exclusively on a host Unix socket
may fail in this mode.
With the Linux allowlist baseline, a filesystem Unix socket can remain reachable
inside a granted directory. Use explicit path denials to hide it.

## Skills

Skill discovery (ADR 0039) builds a catalog from two filesystem sources and appends it to
every run's system prompt: names and descriptions only, with the body readable on demand
as `skill://{name}` through `read_text`. Sources merge workspace-first; a same-name skill
from a lower source is shadowed, not an error. The root directories are created if missing
and are fixed at startup — catalog refresh is event-driven (per-root watchers), never a
configuration reload.

| Setting                         | Default                       |
|---------------------------------|-------------------------------|
| `Maieutics:Skills:Enabled`      | `true`                        |
| `Maieutics:Skills:WorkspaceRoot`| `<workspace>/.agents/skills`  |
| `Maieutics:Skills:UserRoot`     | `~/.agents/skills`            |

Overrides must be absolute paths. A skill is a directory containing a `SKILL.md` whose
frontmatter carries `name` and `description` (restricted `key: value` lines); within a
root the shallowest `SKILL.md` wins and deeper ones are resources. Model-initiated writes
to these files stay behind the instruction-surface gate above.

## Agent limits

| Setting                                        |    Default |
|------------------------------------------------|-----------:|
| `Maieutics:Agent:MaxRetainedTurns`             |       `50` |
| `Maieutics:Agent:MaxHistoryBytes`              |   `400000` |
| `Maieutics:Agent:MaxInstructionCharacters`    |    `65536` |
| `Maieutics:Agent:MaxInputCharacters`           |    `32000` |
| `Maieutics:Agent:MaxResponseCharacters`        |    `64000` |
| `Maieutics:Agent:MaxModelIterationsPerTurn`    |       `24` |
| `Maieutics:Agent:MaxTurnDuration`              | `00:00:00` |
| `Maieutics:Agent:MaxToolCallsPerTurn`          |       `48` |
| `Maieutics:Agent:MaxToolArgumentsBytes`        |    `65536` |
| `Maieutics:Agent:MaxToolResultBytes`           |   `262144` |
| `Maieutics:Agent:MaxToolProgressEventsPerCall` |      `256` |
| `Maieutics:Agent:EventBufferCapacity`          |      `128` |

### Interaction requests and images

`Maieutics:Agent:Interaction:HumanRequests` defaults to `true`. Set it to `false`
at startup to omit `request_input` from top-level runs and disable new run-scoped human
elicitation and approval prompts. A live session can override
or reset this default through its [interaction endpoint](web-frontend-protocol.md#generic-schema-requests-adr-0057).
An override affects the next run and is held for the lifetime of that live session.
In-turn children can still ask their parent run for input. Runs that can spawn
children expose `list_requests` and `answer_request`. See [ADR 0057](architecture/decisions/0057-agent-interaction-model.md).

Add `ImageInput` to the relevant model's `Capabilities` to enable native image input on
supported OpenAI Chat Completions, OpenAI Responses, and Anthropic Messages adapters.
The provider and model name alone leave image input disabled. For an in-turn child, this
declared capability determines whether its consuming parent model can read image output.
The child receives that target capability in a separate system instruction. `read_image`
stages permitted workspace images and returns object references.

The interaction endpoint's `imageOutput` flag describes the human output target's ability to
read images. It defaults to false, independently of `humanRequests` and the generating
model's own vision support. Run admission captures it, tells the generating agent whether
the human can read images, and enables compatible image delivery. Changes affect subsequent
runs. Frontend connection presence and its events `media` filter do not change this target.

### Tool approval

The approval gate pauses a flagged tool call before it executes and waits for the frontend's
decision (ADR 0044). A denial is a recoverable tool failure: the model receives `tool_denied` and
the turn continues.

| Setting | Default | Meaning |
|---|---|---|
| `Maieutics:Agent:ToolApproval:Require` | `[]` | Tool-name patterns (`*` = any run, `?` = one character; case-insensitive) that always require approval |
| `Maieutics:Agent:ToolApproval:WaitTimeout` | `00:02:00` | How long a pending approval waits before denying itself |

A tool a plugin declared `destructive` requires approval without any pattern; a tool declared
`readOnly` (and not destructive) is exempt even when a pattern matches. The list is empty by
default, so enabling the gate changes nothing for tools that declare nothing.

Waiting consumes turn budget: `MaxTurnDuration` keeps running while a human decides, so a short
duration and an interactive approval policy interact. A turn that expires while the dialog is open
rolls back (like any cancelled turn) rather than committing a `tool_denied` result — the model sees
the cancellation, not a denial. With no frontend connected, the gate denies immediately rather than
executing an unapproved call.

History limits are applied when the next successful turn commits. `MaxHistoryBytes` measures the compact canonical
message JSON as UTF-8 and evicts complete turns. Tool argument and result sizes are also measured as UTF-8 JSON bytes.

`MaxModelIterationsPerTurn` bounds the model/tool round trips inside one turn. When a turn exhausts this budget while
the model still requests tools, the kernel commits the completed partial progress as a truncated turn instead of
discarding it: streamed output stays visible, the transcript records the partial exchange, and replay trims the
unanswered trailing tool call so the next cell continues from clean history. `MaxTurnDuration` optionally bounds the
wall-clock duration of one turn; `00:00:00` disables it. A duration expiry cancels the turn cooperatively and surfaces a
typed error with the already-streamed output preserved; it does not commit a partial turn because the boundary may fall
mid-tool. A recommended starting value for agent-style workloads is 15-30 minutes.

During the configuration compatibility window, `Maieutics:Agent:MaxHistoryCharacters` is still accepted when
`MaxHistoryBytes` is absent and is converted to bytes as `value * 2`. Configuring both fields is invalid. Invalid
reloads retain the last-known-good runtime snapshot.

Example:

```bash
OPENAI_API_KEY=... \
maieutics \
  --config /path/to/maieutics.json \
  --profile gpt
```

## Capability compatibility

Hosted tool capabilities are computed for each configured model source, not configured per endpoint alone. The
potential compatibility of a source and model is what the source's API format and its vendor's served capabilities
allow:

1. **API format** — the ceiling of what the source's API format can express (declared by the provider adapter; for
   example the OpenAI Responses format hosts `WebSearch`, `FileSearch`, `CodeInterpreter`, `ComputerUse`,
   `ImageGeneration`, `ApplyPatch`, and `Mcp`, while Chat Completions hosts none).
2. **Vendor** — what the owning vendor serves for the selected model, intersected with the API format. Vendors are
   declared in `Maieutics:Vendors`; the built-in catalog recognizes `api.openai.com` (OpenAI) and `api.anthropic.com`
   (Anthropic) endpoints. Without vendor knowledge the API format alone is the potential.

The **default** compatibility is the full potential for a vendor with known capability knowledge and nothing for an
unknown gateway. The **effective** compatibility (carried into each run as `AgentRunProfile.HostedCapabilities`) is
the default plus any explicit `Maieutics:Endpoints` profile capabilities, always additive. Only provider-neutral
capability names reach the Agent run profile; API-specific wire details stay inside the executable.

### Hosted web search

`WebSearch` is executable, not just declared. When a run's effective capabilities include it, the executable attaches a
provider-neutral hosted search tool (`HostedWebSearchTool`) to every model request from that run:

- **OpenAI** — the Responses flavor sends `{"type": "web_search"}` and the Chat Completions flavor sends
  `web_search_options`; the Microsoft.Extensions.AI OpenAI bridge performs both mappings, and folds the provider's
  search call and citations back into provider-neutral content.
- **Anthropic** — the Messages adapter declares the versioned server tool
  (`{"type": "web_search_20250305", "name": "web_search"}`) and preserves each server block verbatim, because Anthropic
  validates the blocks it produced on the following turn (`encrypted_content` and citation `encrypted_index` must
  survive unchanged).

Web search is server-executed: the provider runs the search inside the same request, so it is not a local function, no
tool call reaches the runtime, and there is no tool-result round trip. The search that ran, its results (url/title), and
the answer's citations are recorded in the canonical transcript and rendered through the ordinary tool pair the
frontend already understands.

Capability names without a provider-neutral tool type (`FileSearch`, `CodeInterpreter`, `ComputerUse`,
`ImageGeneration`, `ApplyPatch`, `Mcp`) remain declaration-only: they are reported by `%status` but attach no tool.

### Vendors

`Maieutics:Vendors` declares vendor identities, their endpoints, aggregate capabilities, and per-model capability
narrowing. A source joins a vendor through its `Vendor` field, or through endpoint host inference against the catalog
when no explicit vendor is configured. When the source's endpoint is unset, the provider's default host is assumed
(OpenAI → `api.openai.com`, Anthropic → `api.anthropic.com`).

A `Vendor` naming a vendor that is neither configured nor built-in carries no capability knowledge: the source is
treated as an unknown gateway, keeps the API format as its potential, and its default remains empty.

```json
{
  "Maieutics": {
    "Sources": {
      "oc": {
        "Provider": "OpenAI",
        "Vendor": "opencode",
        "Endpoint": "https://opencode.ai/v1",
        "ApiFlavor": "Responses",
        "ApiKey": "..."
      }
    },
    "Vendors": {
      "opencode": {
        "Endpoints": ["https://opencode.ai/v1"],
        "Capabilities": ["WebSearch"],
        "Models": {
          "gpt-5": { "Capabilities": ["WebSearch", "Shell"] }
        }
      }
    }
  }
}
```

Per-model declarations narrow the vendor aggregate: a model with a declaration uses exactly its declared capabilities
(intersected with the source's API format), while a model without one falls back to the vendor aggregate. The API
format is a hard constraint: a capability the format cannot express never appears even if the vendor or model declares
it (an Anthropic-format endpoint serving opencode therefore hosts nothing).

### Endpoints

`Maieutics:Endpoints` is an optional list of explicit capability profiles keyed by API endpoint URL. An endpoint that
appears in the table is matched exactly (after normalization) and its capabilities are always added to the effective
set for every run that uses it:

```json
{
  "Maieutics": {
    "Endpoints": [
      {
        "Url": "https://selfhost.example.com/v1",
        "Capabilities": ["WebSearch", "Responses.FileSearch"],
        "Limits": {
          "MaxBuiltinToolCalls": 20
        }
      }
    ]
  }
}
```

Capability names are case-insensitive identifiers, either a universal name or a single `Format.Name` prefixed name.
Names with known canonical spelling are normalized; unknown names are kept as opaque capability identifiers with their
configured spelling, so novel vendor capabilities need no code change. Grammatically invalid names (spaces, leading
digits, empty segments, more than one dot) reject the configuration and keep the last-known-good snapshot.

URL matching is exact after normalization: scheme and host are case-insensitive, default ports are ignored, and a
trailing slash is insignificant. URLs must be absolute HTTP or HTTPS URIs without user information, query strings, or
fragments, and each normalized URL may appear only once. A provider source endpoint that cannot be normalized (for
example one that carries a query string) is treated as unmatched. The `Limits` section caps the provider-side built-in
tool calls one model request may perform. Anthropic enforces the cap on the wire (`max_uses` on the server tool
block); providers whose wire has no native cap parameter — OpenAI — count the built-in calls the response surfaces
and fail the request with a typed error once the ceiling is exceeded.

`%status` reports each configured model profile's resolved capabilities, hosted capability names, potential
capabilities, and whether the source matched an explicit endpoint profile, is a known vendor, or is a declared baseline
— without printing endpoint URLs. An active automatic session override is reported alongside the configured profiles.

## Automatic task titles

`Maieutics:Agent:Title:Mode` selects the startup default:

| Value | Initial naming | Later changes |
| --- | --- | --- |
| `auto` (default) | One asynchronous request after the first successful turn | Primary Agent may call `set_task_title` when the task changes |
| `initial` | Same one-time request | User changes only |
| `manual` | Request preview | User changes only |

Use `Maieutics__Agent__Title__Mode=initial` or `--Maieutics:Agent:Title:Mode initial`.
Session overrides persist separately. Without the new setting, legacy
`Maieutics:Agent:AutoTitle=false` selects `manual`; an explicit new mode wins.
The startup default requires restart. Invalid modes fail configuration validation.

`auto` is an intentional product default: after each session's first successful turn,
initial naming sends an additional bounded request/answer excerpt to that session's
configured provider. Select `manual` to disable these dedicated naming requests and
model-proposed title changes. `initial` still sends the initial naming request.

Initial generation never blocks run completion or the next queued turn. It uses bounded
request/answer excerpts, no tools, 96 output tokens, and an eight-second cooperative
cancellation budget. The coordinator executes one request at a time with 64 waiting slots.
Failed admission or generation retains the preview/name without per-turn retries; explicit
regeneration can try again. A title tool may require an ordinary tool-continuation request.

Manual names are locked in every mode. Clearing releases the lock and resets eligibility;
`manual` still generates nothing. Regeneration requires an unlocked `auto` or `initial`
title. Automatic titles are capped at 80 UTF-16 units and manual names at 200. See
[ADR 0046](architecture/decisions/0046-automatic-session-titles.md) for schema-v6 migration,
job ownership, and revision rules.

## Native plugin Markdown compatibility

When `Maieutics:Compatibility:MarkdownAssets` is enabled, a native plugin without a declared
Skills extension can expose skill roots from `skills/` and `.claude/skills/`. The generated extension
participates in the plugin declaration fingerprint. Disabling the option limits native skill
discovery to roots explicitly declared in `maieutics.json`.
