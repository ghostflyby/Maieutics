# Agent Platform Architecture

Status: Accepted

Date: 2026-07-16

> **Historical — partially superseded by ADR 0023**
> (`0023-custom-web-frontend-protocol-and-vscode-notebook.md`). The product frontend is the custom web protocol and
> the VSCode notebook extension; the executable no longer hosts a user-facing Jupyter kernel, and the reusable Jupyter
> libraries were extracted to the standalone JupyterSharp repository. The model, REPL, extension, and execution
> boundaries described here remain. The Jupyter-hosted deployment shape in "System shape" and every `Maieutics.Jupyter*`
> entry in the invariants, module, and dependency sections are historical. This record is otherwise preserved as written.

## Purpose

Maieutics is a notebook-native agent. When this record was written it was hosted as a Jupyter kernel; it is now
fronted by the custom web protocol (ADR 0023). The architecture must support multiple model APIs, a stateful
TypeScript REPL, out-of-process Deno extensions, and execution targets located on other machines or inside containers.

This document records the stable boundaries required before those features are implemented. It does not prescribe
their complete implementation.

## System shape

> **Historical shape.** The `Maieutics Jupyter kernel` node below is the retired deployment shape; the frontend is now
> the custom web protocol. The runtime and model boundaries shown are unchanged.

```mermaid
flowchart LR
    Notebook[Notebook frontend] --> Kernel[Maieutics Jupyter kernel]
    Kernel --> Runtime[Agent runtime and local control plane]

    Runtime --> AgentSession[Maieutics AgentSession]
    AgentSession --> FunctionLoop[MEAI function loop]
    FunctionLoop --> Models[IChatClient model gateway]
    FunctionLoop --> Functions[AIFunction registry]
    Functions --> WorkspaceFunctions[Workspace functions]
    Models --> OpenAIResponses[OpenAI Responses]
    Models --> OpenAIChat[OpenAI Chat Completions]
    Models --> Anthropic[Anthropic Messages]
    Models --> Google[Google model APIs]

    Runtime --> Router[Tool and execution router]
    Router --> DenoRepl[Deno Jupyter REPL]
    Runtime --> ExtensionHost[Deno extension host]
    ExtensionHost --> DenoRepl
    Router --> Workers[Remote workers]

    DenoRepl --> Presentation[Notebook presentation stream]
    ExtensionHost --> Presentation
    Workers --> Presentation
    Presentation --> Kernel
```

The .NET process was the user-facing Jupyter kernel when this record was written. The frontend is now the custom web
protocol, and no Jupyter kernel or client remains in the executable. Model requests, credentials, the canonical
transcript, policy decisions, and notebook output routing stay in the local control plane. Filesystem and process tools
may execute on a selected local or remote execution target.

## Architectural invariants

1. The canonical transcript is provider-neutral and is the authoritative conversation state.
2. Provider continuation identifiers are optional checkpoints, not the only copy of conversation state.
3. Agent Core does not depend on provider SDKs, Jupyter, extension IPC, SSH, containers, or a worker transport.
4. (historical) Jupyter Client and Kernel libraries remain independent and never reference each other.
5. (historical) The executable composition root may reference both Client-backed and Kernel-backed adapters.
6. Rich tool output has separate model-facing and notebook-facing projections.
7. Large or binary values cross boundaries through artifact references rather than repeated base64 payloads.
8. Filesystem paths are scoped to an execution target and are not assumed to be local paths.
9. Every run, tool call, worker operation, artifact, and display has a stable correlation identifier.
10. Cancellation, backpressure, terminal failure, and disposal are explicit parts of every streaming boundary.
11. Raw provider objects, raw Jupyter messages, and raw worker protocol messages do not enter the Agent domain model.
12. Model credentials remain in the control plane and are not forwarded to execution workers.
13. Microsoft.Extensions.AI supplies the model and function primitives, while Maieutics owns run, event, limit, and
    transcript semantics.
14. `IChatClient` is the provider boundary; provider capability negotiation remains Maieutics-owned.

## Target logical modules

> **Historical module map.** The `Maieutics.Agent.Deno` and `Maieutics.Jupyter` entries below predate the extraction;
> the Deno REPL adapter now lives in the executable as `Maieutics.DenoRepl`, and the Jupyter libraries are in
> JupyterSharp. The extraction principle stated here still governs the surviving entries.

The boundaries below are logical ownership boundaries. A logical module starts as a namespace unless it has an
independent consumer, publication or deployment target, target framework, or dependency boundary that requires a
separate assembly. Future worker executables remain separate assemblies; the reusable Jupyter libraries gained such
a publication target and were extracted to JupyterSharp. Product-specific provider wiring currently lives in the
executable.

```text
Maieutics.Agent
    Provider-neutral transcript, content, sessions, runs, events, tools, capabilities, and the internal
    FunctionInvokingChatClient loop. Each run captures an immutable model-client/options profile lease. It is currently
    an internal, non-packable product assembly rather than a supported SDK

Maieutics.Providers.*
    Executable-owned IChatClient construction and configuration for OpenAI Responses, OpenAI Chat Completions,
    Anthropic Messages, and Google APIs. Extract only when an adapter gains an independent consumer

Maieutics.Providers.OpenAI
    Current executable namespace. Selects Responses or Chat Completions while keeping OpenAI SDK types behind
    IChatClient

Maieutics.Providers.Anthropic
    Current executable namespace. Implements an AOT-safe Anthropic Messages IChatClient adapter with explicit JSON and
    SSE mapping

Maieutics.Notebook
    Ordered presentation events, artifacts, display correlation, and component contracts

Maieutics.Agent.Deno (historical — the adapter is now Maieutics.DenoRepl in the executable)
    IReplSession implementation backed by the extracted JupyterSharp client

Maieutics.Jupyter (historical — removed with the extraction)
    Executable-owned user-facing kernel adapter backed by the extracted JupyterSharp kernel

Maieutics.Extensions.Deno
    Out-of-process Deno extension discovery, lifecycle hooks, REPL contributions, and versioned IPC

Maieutics.Execution
    Execution targets, operation contracts, policies, workspace URIs, and artifact references

Maieutics.Execution.Protocol
    Versioned worker wire contract, independent of a concrete transport

Maieutics.Worker
    Local, SSH-launched, or container-hosted execution-plane process

Maieutics
    AOT executable, product-specific adapters, provider registry, last-known-good configuration reload, DI composition,
    process hosting, and lifecycle
```

## Dependency direction

```text
Maieutics.Providers.* ------> Maieutics.Agent through IChatClient
Execution adapters --------> Maieutics.Execution + Maieutics.Agent
Deno REPL adapter ---------> Maieutics.Agent + Maieutics.Notebook (executable-side Maieutics.DenoRepl)
Maieutics executable ------> selected libraries and future independently reusable adapters
```

The historical edges below reflect the pre-extraction layout, in which the Deno REPL adapter was backed by the Jupyter
client library and the executable hosted a Jupyter kernel:

```text
Maieutics.Agent.Deno ------> Maieutics.Agent + Maieutics.Notebook + Jupyter.Client   (historical)
Maieutics.Jupyter ----------> Maieutics.Agent + Maieutics.Notebook + Jupyter.Kernel   (historical)
```

No reverse references are allowed between the surviving layers.

## Relationship to AGENTS.md

`AGENTS.md` summarizes the active implementation constraints from these decisions. ADR 0003 established the stateful
TypeScript REPL boundary; the executable now owns it directly as `Maieutics.DenoRepl`, and the REPL runs as a
supervised `deno run` child rather than through a Jupyter kernel or client (ADR 0023, ADR 0020).

ADR 0004 retains a separate process boundary for independently deployable Deno script extensions. They extend REPL
behavior or observe host lifecycle events through a dedicated IPC protocol. They are not MCP servers and are not exposed
to the model as tools.

ADR 0010 supersedes ADR 0006. `Maieutics.Agent` now uses Microsoft.Extensions.AI directly and owns one-run enforcement,
limits, transactional transcript commit, normalized events, and cancellation without Microsoft Agent Framework.

ADR 0009 keeps the initial canonical transcript process-local while fixing the future durable shape: immutable turn
metadata and session heads reference raw content-addressed blobs rather than embedding binary bodies in JSON.

ADR 0012 supersedes the notebook control cell syntax examples in ADR 0008: the canonical cell forms are `%model` and
`%workspace`, `%maieutics` remains a deprecated alias, and a leading slash only triggers completion discovery.

The current tool loop uses a per-run `FunctionInvokingChatClient` over an immutable `AIFunction` registry. A recording
decorator preserves every provider iteration so canonical history includes assistant function calls, provider call IDs,
function results, and the final assistant response. Maieutics adds bounded invocation context, limits, three-stage tool
events, and stable JSON result envelopes around the standard function contract.

The executable registers `list_directory`, `read_text`, and `search_text` from one cohesive `WorkspaceFunctions`
implementation, `write_text`, `edit_text`, and `apply_patch` (bounded-diff file edits) from `WorkspaceEditFunctions`,
and `repl_execute`, `repl_create`, `repl_list`, `repl_restart`, and `repl_close` from the local Deno
REPL adapter. The OpenAI Responses flavor presents the model-native `apply_patch` tool on the wire and hides the
general edit functions; the provider boundary translates the built-in tool calls, which the OpenAI .NET SDK does not
model yet. The startup root is fixed from configuration, while
`%workspace use` may install a session override for subsequent function invocations and `reset` restores the
startup root. Workspace functions capture one immutable workspace snapshot per call; a Deno REPL captures the selected
root once as its process working directory at session creation. The snapshot owns URI validation,
`.git` denial, symbolic-link and regular-file checks, verified opening, and bounded reads.

Provider-specific tool shapes are normalized at the `IChatClient` adapter boundary:

- JSON-schema `AIFunction` values map to ordinary function tools for OpenAI Responses, Chat Completions, and Anthropic;
- a future free-form tool such as `apply_patch` retains one canonical Maieutics string argument, even when
  a Responses adapter can use a native custom tool before immediately normalizing its call;
- provider-hosted search, file-library, computer, or similar tools are explicit model capabilities. A provider without
  an equivalent returns unsupported rather than silently substituting a different Maieutics tool.

Potential hosted capability compatibility is computed per configured source and model as the intersection of the
source's API format (declared by the provider adapter) with the vendor's served capabilities (built-in catalog or
`Maieutics:Vendors`, narrowed per model); explicit `Maieutics:Endpoints` profiles add on top for the effective set.
Known vendors trust the full potential by default; unknown gateways require explicit profiles. Only the
provider-neutral effective names reach the Agent run profile.

Responses wire items, provider SDK objects, and built-in tool state never enter the public Agent API or canonical
transcript.

## Decisions

- [ADR 0001](decisions/0001-provider-neutral-model-boundary.md): Provider-neutral model boundary
- [ADR 0002](decisions/0002-agent-session-run-content-model.md): Agent sessions, runs, and content
- [ADR 0003](decisions/0003-deno-jupyter-repl-output-bridge.md): Deno Jupyter REPL and notebook output bridge
  (historical — the IOPub output bridge is superseded by ADR 0023; the REPL boundary remains)
- [ADR 0004](decisions/0004-deno-extension-protocol.md): Out-of-process Deno extensions and lifecycle hooks
- [ADR 0005](decisions/0005-distributed-execution.md): Distributed execution control and worker planes
- [ADR 0006](decisions/0006-selective-microsoft-agent-framework-adoption.md): Selective Microsoft Agent Framework
  adoption (superseded by ADR 0010)
- [ADR 0007](decisions/0007-runtime-configuration-and-hot-reload.md): Runtime configuration location and hot reload
- [ADR 0008](decisions/0008-model-profile-catalog-and-session-selection.md): Model profile catalog and session selection
- [ADR 0009](decisions/0009-volatile-transcript-and-durable-storage-shape.md): Volatile transcript and durable storage
  shape
- [ADR 0010](decisions/0010-direct-microsoft-extensions-ai-function-runtime.md): Direct Microsoft.Extensions.AI
  function runtime
- [ADR 0011](decisions/0011-deno-repl-tools-lifecycle-and-output-routing.md): Deno REPL tools, lifecycle, and output
  routing
- [ADR 0012](decisions/0012-flat-notebook-command-syntax-and-slash-completion.md): Flat notebook command syntax and
  slash completion
- [ADR 0013](decisions/0013-mcp-configuration-file.md): Separate MCP configuration file
- [ADR 0014](decisions/0014-deno-repl-ipc-and-http-control.md): Deno REPL sideband IPC and HTTP control channel
- [ADR 0015](decisions/0015-turn-budget-and-truncation.md): Turn budgets and truncated turn commits
- [ADR 0016](decisions/0016-script-plugins-and-extension-points.md): Out-of-process script plugins and
  symbol-identified extension points
- [ADR 0017](decisions/0017-terminal-tool-protocol-and-session-lifecycle.md): Terminal tool protocol and session
  lifecycle
- [ADR 0018](decisions/0018-declarative-permission-store-and-deno-execution-module.md): Declarative permission store,
  variable interpolation, and the internal Deno execution module
- [ADR 0020](decisions/0020-repl-extension-host-actor-boundary.md): Deno REPL under the extension host — process
  ownership, permissions, and call direction
- [ADR 0021](decisions/0021-plugin-http-ui-host-mounted-zero-permission-handlers.md): Plugin HTTP UI —
  host-mounted zero-permission fetch handlers
- [ADR 0022](decisions/0022-plugin-web-storage-and-application-directories.md): Plugin web storage and platform
  application directories
- [ADR 0023](decisions/0023-custom-web-frontend-protocol-and-vscode-notebook.md): Custom web frontend protocol and the
  VSCode notebook frontend
- [ADR 0024](decisions/0024-frontend-comm-plane-and-widgets.md): Frontend comm plane for interactive widgets
- [ADR 0025](decisions/0025-server-owned-session-turn-queue.md): Server-owned session turn queue
- [ADR 0026](decisions/0026-virtual-resource-urls.md): Virtual resource URLs
- [ADR 0027](decisions/0027-fixed-workspace-home-and-managed-project-links.md): Fixed workspace home and managed
  project links
- [ADR 0028](decisions/0028-task-resources.md): Task resources in the virtual resource plane
- [ADR 0029](decisions/0029-mcp-client-reverse-requests.md): MCP client reverse-request surface
- [ADR 0030](decisions/0030-subagent-runs.md): Tool-scoped subagent runs on the task plane
- [ADR 0031](decisions/0031-deno-model-orchestration.md): The Deno model-orchestration surface
- [ADR 0032](decisions/0032-content-provenance.md): Content provenance and the injection-defense pipeline
- [ADR 0033](decisions/0033-plugin-scoped-mcp-data-file.md): Plugin-Scoped MCP Data File
- [ADR 0034](decisions/0034-mcp-adjustment-chain.md): The MCP Adjustment Chain
- [ADR 0035](decisions/0035-service-worker-lifecycle.md): Service-Worker Lifecycle for Plugin Workers
- [ADR 0036](decisions/0036-plugin-triggers.md): Plugin Triggers — Runtime-Held Event Sources
- [ADR 0037](decisions/0037-plugin-declaration-approval.md): Plugin Declaration Approval
- [ADR 0038](decisions/0038-universal-custom-ui-framework.md): Universal Custom UI Framework
- [ADR 0039](decisions/0039-skill-discovery-and-instruction-catalog.md): Skill Discovery and the Skill Instruction Catalog
- [ADR 0040](decisions/0040-plugin-contributions.md): Plugin Contribution Framework
- [ADR 0041](decisions/0041-mcp-prompt-references.md): MCP Prompt References — the Selection Loop Generalized to Server-Defined Prompts
- [ADR 0042](decisions/0042-frontend-ide-capability-bridge.md): Frontend IDE Capability Bridge — Problems and Language Services Through a Generalized Reverse Request
- [ADR 0043](decisions/0043-model-callable-plugin-tools.md): Model-Callable Plugin Tools
- [ADR 0044](decisions/0044-tool-approval-gate.md): The Tool-Approval Gate
- [ADR 0045](decisions/0045-process-sandbox-for-deno-children.md): Kernel-Sandboxed Process Spawns for Deno Children
- [ADR 0046](decisions/0046-automatic-session-titles.md): Task title policies and session display metadata
- [ADR 0047](decisions/0047-live-vue-output-components.md): Explicit live Vue output components
- [ADR 0048](decisions/0048-default-live-assistant-vue.md): Default Vue rendering for completed live assistant answers
- [ADR 0049](decisions/0049-system-prompt-extensions.md): System Prompt Extensions
- [ADR 0050](decisions/0050-retire-custom-component-families.md): 0050 — Retire custom component families and use Vue
- [ADR 0051](decisions/0051-plugin-scoped-http-fetch.md): Plugin-scoped HTTP and Vue Fetch
- [ADR 0052](decisions/0052-product-owned-actor-runtime.md): Product-owned TypeScript Actor runtime
- [ADR 0053](decisions/0053-browser-actor-connections.md): Browser-capable Actor connections
- [ADR 0054](decisions/0054-notebook-form-actor-attachments.md): Notebook form Actor attachments
- [ADR 0055](decisions/0055-binary-actor-graphs.md): Binary Actor graphs and notebook data channels
- [ADR 0056](decisions/0056-actor-reactive-refs.md): Readonly Vue state capabilities across Actors
- [ADR 0057](decisions/0057-agent-interaction-model.md): Agent interaction — schema requests and output-target media capability awareness
- [ADR 0058](decisions/0058-local-browser-frontend.md): Local browser frontend and one-use authorization

## Explicitly deferred

- Exact worker message encoding and network transport
- Exact Deno extension IPC encoding and transport
- Component frontend framework and MIME type
- Artifact-store and durable-transcript implementation
- Provider SDK selection for future non-OpenAI adapters
- Microsoft Agent Framework, including Workflows, hosting, A2A, AG-UI, Durable Task, and MCP integration
- Worker scheduling, pooling, and multi-tenant deployment

These choices must be made behind the boundaries above and must not require changes to Agent Core contracts.
