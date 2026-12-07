# AGENTS.md

## Repository purpose

Maieutics is an LLM agent with a conversation frontend. The VS Code extension in `deno/maieutics-vscode`
uses the custom web protocol (HTTP + WebSocket, `docs/web-frontend-protocol.md`). The reusable
Jupyter implementation no longer lives here: it was extracted to the standalone
[JupyterSharp](https://github.com/ghostflyby/JupyterSharp) repository, which owns the wire protocol, client, and kernel
host and publishes them to NuGet (ADR 0023). Nothing in this solution may depend on it.

The user model is:

- one ordinary composer submission submits one Agent turn;
- the executable owns the authoritative live conversation state;
- assistant text, tool activity, rich values, and errors are emitted as typed frontend events (replayable by
  sequence, resumable after disconnects);
- the conversation editor provides composition, execution, history, and rich rendering;
- a `.maieuticsnb` file is a portable interaction snapshot, not the runtime database.

The Agent runtime stays independent of Jupyter. Agent-specific behavior is composed above the frontend protocol, and
the Jupyter libraries in the separate repository consume neither this solution nor the Agent runtime.

## Solution structure

| Path | Role |
|---|---|
| `Maieutics.Product.Tests` | Executable and product integration tests (frontend, providers, configuration, permissions, Deno, plugins, control, persistence, smoke) |
| `Maieutics.Agent` | Jupyter-independent Agent facade, run lifecycle, transcript, and tool runtime |
| `Maieutics.Agent.Tests` | Agent runtime unit tests |
| `Maieutics` | NativeAOT executable composition root, configuration, providers, permissions, process policy, Deno execution, frontend web API, and VSCode extension workspace (`deno/`) |

`Maieutics.Agent` is currently an internal, non-packable product assembly rather than a supported Agent SDK. Its public
boundary stays provider- and host-neutral so independent use can be evaluated later. Product-specific provider
namespaces remain in the executable until they have an independent consumer, publication target, deployment boundary,
target framework, or dependency boundary.

Do not assume that future Provider, Tool, Notebook, Execution, Worker, Extension, or Persistence projects already
exist. Preserve those conceptual boundaries without creating assemblies merely to represent namespaces.

## Dependency direction

The Agent composition direction is:

```text
IChatClient provider adapters
    |
    v
Maieutics.Agent internal orchestration
    |
    v
Maieutics.Agent facade
    ^
    |-- tool adapters
    `-- persistence adapters

Maieutics executable
    |-- product-specific provider wiring
    |-- permission store, process policy, and Deno execution
    |-- frontend web API (Maieutics.Frontend)
    |       |-- Maieutics.Agent
    |       `-- Maieutics.Commands
    `-- shared control surface (Maieutics.Commands)
            |-- Maieutics.Agent
            `-- Configuration
```

The Agent runtime must not depend on Jupyter, and the extracted JupyterSharp libraries must not depend on Agent
concepts, provider types, or this solution. Microsoft.Extensions.AI function orchestration is an internal
implementation dependency of `Maieutics.Agent`; provider-specific types must not cross into frontend contracts,
provider-neutral public contracts, Deno IPC, worker protocols, or persisted formats.

Do not solve a boundary problem with a reverse project reference. Put a small interface in the lower-level owning layer.

## Global invariants

Every change must preserve these invariants:

1. The executable owns the authoritative live conversation history.
2. One ordinary composer submission corresponds to one Agent turn.
3. Protocol requests are correlated by their protocol's correlation identity (run and message ids on the
    frontend wire).
4. Agent turns are serialized by the session's single-run gate unless explicit parallel semantics are designed and tested.
5. Control interrupt and shutdown remain responsive during run execution.
6. Frontend event frames retain wire order and carry run-local sequence numbers.
7. Lifecycle frames lead output (run started/busy before deltas); terminal frames precede idle.
8. Completion follows protocol state, never fixed delays or guessed ordering.
9. Cancellation is cooperative through all layers and may escalate to owned child-process termination.
10. Raw transport frames do not cross transport boundaries.
11. Provider SDK objects do not cross provider adapters.
12. Tool results remain structured until an output adapter renders them.
13. Portable snapshot creation does not mutate the live session it was taken from.
14. Binary data remains binary until its target representation requires encoding.
15. Disposal stops owned loops, closes sockets, completes streams, and fails pending operations exactly once.
16. Backpressure never silently drops protocol messages or Agent events.
17. Unknown protocol messages cannot crash long-running receive loops.
18. Expected tool failures remain typed and recoverable within a turn unless the runtime itself is unusable.
19. Every child process start flows through the permission module: the process's effective policy is captured
    once per owning scope and rendered before launch; no launch path builds its own grant list. The plugin host
    is an exception by design (ADR 0018 decision 8): it is trusted orchestration code that launches with full
    Deno permissions and isolates each plugin worker via its own `deno.permissions` options; it is not a
    sandbox target and never runs plugin handlers itself.
20. The effective permission of a scope is the layered overlay of the built-in baseline, app-wide defaults,
    the project/workspace profile, and the session override; denials always win over grants.
21. Permission path patterns are expressed with the single-source variable table (`${env.*}`, `${var.*}`),
    never with literal duplicated paths.
22. Internal Deno children (REPL, plugin host, output renderer) are privileged by Deno permissions and are not process-sandbox
    targets; process sandboxes apply to general starts (terminal, MCP), never to internal Deno children. The
    REPL's permissions come from the broker against an `EffectivePolicy`; the plugin host's come from full
    launch-time flags with per-worker narrowing (ADR 0018 decision 8).
23. The permission store stays Deno-shaped but is not Deno-only: kinds a process sandbox cannot express (env,
    import) are explicit and enforced by their owning layer.
24. The Deno REPL is derived by the extension host, but its permission authority stays in the kernel: the
    kernel computes the REPL's `EffectivePolicy` and registers it with the permission broker; the host only
    enforces it (ADR 0020). The REPL's static permission shell is a baseline, not a security boundary.
25. Call direction between the REPL and extensions is one-way: the REPL calls extension points through actor
    capabilities; extensions cannot call into the REPL, and the REPL exports no actor surface for them
    (ADR 0020). The reverse-call mechanism stays a library capability reserved for the distributed host.
26. Internal data transfer never carries binary payloads through text, base64, or JSON: binary crosses process
    boundaries as native binary frames or byte streams, and binary transfer and processing are stream-first;
    the only permitted encoding is a target representation that itself requires it (invariant 14).
27. Inter-process communication between the main process and its children is designed as an internal web
    application API surface, not as one or two multiplexed buses: any number of HTTP and WebSocket endpoints,
    each with an explicit direction (simplex, half-duplex, full-duplex) and any number of connections per
    endpoint, is available; every message's endpoint and protocol are deliberate internal API design, following
    the same discipline as a public web API.
28. Plugin declarations take effect only under a persisted approval record whose fingerprint covers the full
    security-relevant declaration surface (permissions, entrypoints, dependencies, isolation, capabilities,
    extensions, data entries, MCP servers, triggers, content observation); any change to that surface revokes
    the effect — workers stop and declarations clear — until re-approved (ADR 0037). The plugin-host exception
    (invariants 19 and 22) is unchanged: approval gates which declarations participate, never the host's own
    permission ceiling.

Use structured concurrency. Every long-lived loop or child process needs an owner, cancellation source, completion task,
and deterministic disposal path. Observe background exceptions. Do not hold locks while awaiting provider streams, tool
calls, stdin, bounded queues, transport sends, or process exit. Multi-stage shutdown uses one total timeout budget.

## Compatibility boundaries

The frontend protocol is versioned (`docs/web-frontend-protocol.md`): the discovery file, REST payloads, and event
frames tolerate unknown fields; the events endpoint accepts `sinceSequence` resume and rejects nothing silently.
Jupyter protocol compatibility (classic messaging 5.5, classic connection files, CurveZMQ rejection) is the extracted
JupyterSharp repository's concern and is out of scope here.

The canonical Agent transcript is local and provider-neutral. Provider-side conversation state must not silently replace
it. Disable provider storage where supported. Do not introduce Agent Framework Workflows, A2A, AG-UI, Durable Task, MCP,
shell tools, or persistence providers without a concrete requirement and architecture review.

The TypeScript runtime is a supervised real `deno run` child (REPL) speaking the versioned eval/output/control IPC;
independent Deno extensions use the same control plane and are not Agent tools or MCP servers. Treat Deno execution as
privileged, allowlist its environment, and do not describe it as an untrusted-code sandbox.

The live in-memory session is authoritative. Portable snapshots and optional runtime state are separate persistence
forms. Version persisted runtime and IPC formats, tolerate unknown fields, and document migrations for breaking changes.

## Namespace domains in the executable

Logical namespaces under the executable are product modules, not independent SDK assemblies. A namespace is a semantic
domain whose files participate in one call tree; it is not a folder mirror. See ADR 0018 for the partition rationale.

| Namespace | Domain |
|---|---|
| `Maieutics.Execution` | Workspace root, workspace://local URI resolution, bounded read/search tools, and the virtual resource URL registry (ADR 0026) |
| `Maieutics.Skills` | Skill discovery primitive, merged skill catalog with per-root watchers, the prompt catalog composer, and the skill:// resource plane (ADR 0039) |
| `Maieutics.Terminal` | PTY sessions, headless VT screen, terminal input encoding, and `terminal_*` tools |
| `Maieutics.Permissions` | Declarative permission layers, variable interpolation, effective policy, and Deno rendering |
| `Maieutics.Processes` | General process start policy: environment allowlist, the run launch gate, and the process-sandbox seam for spawns requested from inside Deno children (ADR 0045) |
| `Maieutics.DenoExecution` | Supervised internal `deno run` children, Deno permission arguments, and the Deno permission broker |
| `Maieutics.DenoRepl` | REPL sessions, eval protocol, execution collector, and presentation above `DenoExecution` |
| `Maieutics.Plugins` | Plugin manifest, host manager, extension points, and MCP coordination |
| `Maieutics.Control` | Control-channel host, credentials, session registry, and peer identity |
| `Maieutics.Configuration` | Configuration discovery, binding, validation, reload, and profile catalogs |
| `Maieutics.Commands` | Shared kernel control surface: command language, command execution, status rendering, session management |
| `Maieutics.Frontend` | Frontend web API: discovery, bearer auth, REST, per-session event streams, REPL presentation routing |

Dependency direction between these domains:

```text
Permissions -> (Execution seam, Agent ids)   <- lower layer
Processes   -> Permissions
DenoExecution -> Permissions, Control
Terminal    -> Permissions, Processes, Agent
DenoRepl    -> DenoExecution, Control, Agent
Skills      -> Execution
Plugins     -> DenoExecution, Control, Mcp, Skills
Control     -> Plugins (host attach), DenoRepl (registry), Commands (agent sessions for the model-orchestration surface), Commands (agent sessions for the model-orchestration surface)
Commands    -> Agent, Configuration, Execution, Mcp, Plugins, Skills
Frontend    -> Agent, Commands, Configuration, DenoRepl, Execution, Persistence, Processes, Skills
Configuration -> Agent, Execution, Mcp, Plugins, Providers, Terminal
```

## Security and errors

- Authenticate every frontend request with the per-process bearer token compared in constant time.
- Never log provider secrets, authorization headers, or the frontend bearer token.
- Treat conversation input, model output, tool arguments, and tool output as untrusted.
- Execute cell text only through an explicitly selected runtime or tool.
- Validate tool arguments and enforce filesystem, workspace, network, process, and environment policy inside tools.
- Every child process gets its environment and permissions from the effective policy of its owning scope. No launch
  path builds its own grant list; the built-in baseline plus the overlay renders one policy. The plugin host is the
  exception by design (ADR 0018 decision 8): it launches with full Deno permissions as trusted orchestration code and
  isolates each plugin worker via the worker's own `deno.permissions` options.
- Allowlist child-process environment variables.
- Bound payloads, queues, retained logs, history, and persisted data.
- Redact secrets before persistence where practical.
- Never treat untrusted HTML as trusted merely because it appears in a MIME bundle.
- Use typed failures at subsystem boundaries. Expected request failures must not kill receive loops; fatal failures must
  cancel the owner, fail dependents consistently, emit protocol-valid errors where possible, and exit non-zero when the
  executable cannot recover.
- Never swallow exceptions from background tasks.

## Public API and coding style

- Enable nullable reference types.
- Prefer immutable records for protocol values, messages, events, and results.
- Prefer `Task` for request/reply and `IAsyncEnumerable<T>` for streams; use `ValueTask` only when justified.
- Accept `CancellationToken` on potentially blocking asynchronous operations.
- Keep constructors side-effect free; use asynchronous factories for asynchronous startup.
- Use `System.Threading.Lock` for gate/lock fields instead of `object`.
- Do not use the null-forgiving operator (`!`). Bind checked values with `is { } local` or restructure
  state so nullability is compiler-provable; document any unavoidable exception.
- Avoid global mutable state and service locators.
- Keep dependency injection in the executable composition root.
- Use explicit registries for dynamic providers and tools instead of mutating DI registrations at runtime.
- Public APIs require XML documentation.
- Use explicit ownership for every disposable resource.
- Use source-generated serialization on NativeAOT and protocol paths.
- Keep `JsonElement` as a compatibility or structured-data escape hatch, not the primary domain model.
- Comment only non-obvious protocol or lifecycle assumptions.
- Keep changes scoped to the owning layer and its tests.

## Frontend UI

- Prefer native VS Code controls. Expose kernel operations through the shared web API and host capabilities through a typed public bridge.
- Export independently mountable Web UI components. Compose them in each host and use the same component in the browser and VS Code webview.
- Use semantic HTML and keep the DOM shallow. Add wrappers only for semantics, layout, or isolation that needs them.
- Make appearance configurable through theme tokens and stable CSS hooks. Load host stylesheets externally and let the browser and VS Code supply their own themes.

## Scoped instructions

Rules apply cumulatively from this file down to the nearest child `AGENTS.md`.

| Scope | Local instructions |
|---|---|
| Agent runtime | `Maieutics.Agent/AGENTS.md` |
| Executable composition | `Maieutics/AGENTS.md` |
| Runtime configuration | `Maieutics/Configuration/AGENTS.md` |
| Provider adapters | `Maieutics/Providers/AGENTS.md` |
| Frontend web API | `Maieutics/Frontend/AGENTS.md` |
| Agent tests | `Maieutics.Agent.Tests/AGENTS.md` |
| Product integration tests | `Maieutics.Product.Tests/AGENTS.md` |

Project-local reusable guidance belongs under `.agents/skills/<skill-name>/SKILL.md`. Skills describe domain practices
that apply across multiple project folders; `AGENTS.md` files describe ownership and constraints for their directory.
When a scoped file references a skill, follow both. Do not duplicate a skill verbatim into multiple `AGENTS.md` files.

| Skill | Use for |
|---|---|
| `.agents/skills/maieutics-agent-runtime/SKILL.md` | Sessions, runs, transcripts, tools, providers, profiles, capabilities, and frontend protocol semantics |
| `.agents/skills/maieutics-structured-concurrency/SKILL.md` | Cancellation, channels, backpressure, owner loops, processes, and shutdown |
| `.agents/skills/maieutics-dotnet-testing/SKILL.md` | xUnit v3 assertions, deterministic integration tests, Deno, process tests, and NativeAOT verification |

## Change workflow

Before editing:

1. Identify the owning layer and read its nearest `AGENTS.md`.
2. Verify dependency direction.
3. Locate existing tests and compatibility fixtures.
4. Determine whether public API, wire, IPC, or persisted-format compatibility changes.

When adding behavior:

1. Change the smallest owning abstraction.
2. Implement behind the correct boundary.
3. Adapt at integration boundaries without leaking lower-level types.
4. Add focused unit tests and externally visible integration or conformance coverage where appropriate.
5. Document non-obvious lifecycle or compatibility decisions.

Do not mix unrelated formatting, dependency upgrades, protocol refactors, provider behavior, persistence migrations, and
tool additions. Do not revert unrelated user changes in a dirty worktree.

For VitePress-based output rendering work, read and update `docs/streaming-output-rendering-design.md` in the same change.
Keep its design decisions, protocol and lifecycle semantics, open questions, and implementation status current; update
normative protocol documentation and compatibility fixtures separately when their contracts change.

## Test principles

1. Wait on completion events, never on time.
2. Time is a budget, never a verdict.
3. Pin a missing event by its strict successor, then assert state synchronously.
4. Control interleavings; never race.
5. Every regression test is provably red on unfixed code.
6. Failure messages name the violated mechanism.
7. Declare platform variance; never suppress a warning.
8. Every resource has one owner; tests share no mutable state.

## Verification

Standard repository acceptance:

```bash
dotnet test Maieutics.slnx
dotnet build Maieutics.slnx --no-restore -warnaserror
git diff --check
```

For transport, process lifetime, cancellation, or timing changes, run focused tests first. For wire, IPC, or persisted
formats, update and inspect representative fixtures. NativeAOT-affecting executable or provider changes also require the
supported RID publish check. Never report completion without naming relevant checks that were skipped.
