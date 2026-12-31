# Maieutics Documentation

The product frontend is the custom web protocol consumed by the VS Code conversation editor and the local
browser application (`maieutics --web`). The reusable
Jupyter libraries were extracted to the standalone JupyterSharp repository and are no longer part of this solution.

## GUI Agent design documents (archived)

- [GUI Agent Core Roadmap](gui-agent-roadmap.md) — shared workspace, conversation, model, tool, and management capabilities across both frontends
- [Context Compaction, Window Visibility, and Persistent Memory](context-compaction-and-memory.md) — canonical replay, workspace instructions, and user and project memory
- [Frontend Task and Terminal Surfaces](frontend-task-and-terminal-surfaces.md) — task-plane and terminal-view routes, frame semantics, ownership, and host surfaces
- [Permissions & Sandbox Model](../../contracts/permissions-and-sandbox.md) — moved to `docs/contracts/` (tiered workspace permission presets, default-on persistence, unified tool approval classification, cross-platform sandbox ergonomics, and GUI permission controls)
- [Plugin Architecture & Frontend Isolation](plugin-architecture-and-frontend-isolation.md) — HTTP/WS frontend communication boundary, Kestrel-proxied plugin UI isolation, shared worker component sandboxing, and core extension points including Model Providers
- [Model Providers, Built-In Tools & Probing](providers-tools-and-probing.md) — provider capability matrix, Gemini/Azure support, three-tier endpoint capability probing and graceful fallback, and Model Provider plugin integration
- [Performance, Dependencies & Documentation Platform](performance-dependencies-and-docs.md) — runtime/startup/SQLite/rendering performance, NativeAOT NuGet dependency policy, and VitePress + built-in Skill + `llms.txt` documentation platform
- [Extensible Prompt Orchestration and Built-in Prompt Extensions](prompt-orchestration.md) — declarative segmented prompt orchestration pipeline, kernel `workspace.read` discovery capability, declarative `InstructionSurface` patterns, and built-in Deno prompt plugins (`builtin:agents-md`, `builtin:output-target`)
- [Plugin Companion Capabilities and Agent Extension Surfaces](plugin-capabilities-and-agent-extensions.md) — companion capability APIs (`model.complete`, `session.read`, `memory.read`/`memory.write`), declarative subagent role presets (`SubagentProfile`), extensible history compaction (`CompactionPrompt` / `builtin:compaction`), pluginized session titling (`SessionTitle` / `builtin:session-title`), and monotonic tool-policy/scoped-approval extensions
- [Actor Runtime & Host Refactoring](actor-and-host-refactoring.md) — unified trusted JS bidirectional Actor bridge (Deno host/workers and VS Code Extension Host ↔ Webview), split `@maieutics/plugin-sdk` modules with shared `SyncMailbox` and `createRpcProxy`, and decomposed `PluginHostManager` coordinators
- [Actor Runtime & Host Follow-Ups](actor-and-host-follow-ups.md) — reactive Webview live state, scoped Kestrel binary attachment uploads with attempt-level revocation, keyed storage-pool routing with receipts, and plugin discovery and contribution-read contracts
- [Future JS Actor Boundaries](future-js-actor-boundaries.md) — untrusted-peer `actor-runtime` admission and quota architecture (`peerLimits`, `DEFAULT_PEER_LIMITS`, `PeerGuard`, unified native port and mux channel budgets, bounded frame/buffer decoding) and original reserved-boundary notes
- [Deferred JS Actor Boundaries](deferred-js-actor-boundaries.md) — completed adoption of `actor-runtime` with `peerLimits` across the protected component worker, sandboxed plugin page `iframe` post-load `MessagePort` bridge, and Kestrel binary WebSocket plugin worker ↔ frontend Actor relay (`frontendActors` manifest/approval, boundary quotas, and revocation teardown)
- [Component Actor Access and Reply-Scoped SSR Hooks](component-actor-access-and-reply-once.md) — binary-graph Actor result envelopes, render admission and `ReplyOnceLedger` cleanup, kernel-issued fragment grants, bounded lifetime and cancellation, and shared restricted Actor connections for SSR and browser components
- [Agent Hooks, User Submission Plane, and Loop Governance](agent-hooks-and-loop-governance.md) — unified content-access permission matrix, `PromptTemplate` & idempotent `UserPromptSubmit`, in-run `TurnStop` verification state machine, expanded `SessionLifecycle` events, pre-spillover `AgentToolPostInvoke` output sanitization, and typed `settingsSchema` / `Maieutics:Plugins:Settings` plumbing
- [Agent Hooks & Loop Governance Follow-Ups](agent-hooks-and-loop-governance-follow-ups.md) — Web and VS Code prompt-template pickers and schema-driven plugin settings forms with write-only secret controls, dedicated `turn.continuation` frames, tool-result transform notes, legacy prompt-option override parity, and real-host extension test coverage; downstream external hook/presenter consumers remain tracked in their own design documents
- [ChatGPT Subscription Provider, Native Secret Storage, and Provider Management](chatgpt-subscription-and-provider-management.md) — zero-config `ChatGpt` subscription provider with dynamic Codex model discovery, platform-native `ISecretStore` (macOS Keychain, Windows DPAPI, Linux Secret Service, and restricted-file fallback) with cross-process ownership and API key storage, `%auth` commands, and shared Web/VS Code provider management with atomic batch profile updates
- [External Agent Plugin and Declarative Asset Compatibility](external-agent-plugin-compatibility.md) — compile-to-native-descriptor adapters for Claude Code and `.agents/` Markdown+frontmatter assets, unified local+hosted tool narrowing (`ToolAliasCatalog`), strict `Sandboxed == true` `ExternalHookCommand`, and plugin distribution / lockfile / workspace recommendations
- [Inline Tool Presenters and Assistant Artifact Rendering](inline-tool-and-artifact-rendering.md) — two-tier inline `ToolPresenter` (declarative zero-JS blocks + sandboxed interactive `component-worker.js` Vue components via dedicated `FrontendPluginActionDispatcher`), atomic snapshot persistence with `TranscriptCallId` correlation, and cached/content-gated `ArtifactPresenter` across Web and VS Code
- [Agent Runtime, Persistence, and Session Lifecycle Optimization](agent-runtime-and-persistence-optimization.md) — `RecordingChatClient` cloning removal, single-pass transcript codec and in-memory representation, SQLite/ObjectStore I/O and schema v16 indexing, lightweight title leases, and unified session lifecycle notifications
- [Provider Transport, Discovery, and Decorator Stack Optimization](provider-transport-and-discovery-optimization.md) — shared `ProviderHttp` pooling with `PooledConnectionLifetime`, disposable `IConfiguredChatClientSource` and fallback disposal, `ResponsesApplyPatchChatClient` fixes, streaming ChatGPT payload normalization, zero-copy Anthropic/Gemini bodies, cached account metadata, and parallel model discovery
- [Workspace Execution, Checkpoints, Permissions, and Compatibility Optimization](workspace-execution-permissions-and-compatibility-optimization.md) — persisted checkpoint `Before` release, `O(1)` per-edit SQLite upserts, ephemeral 64 MiB cap, shared `WorkspaceMutationSnapshot`, zero-allocation candidate path matching, native skill root opt-in, `O(T * N)` MCP template matching, targeted `SKILL.md` enumeration, terminal session cleanup, and concurrent prompt composition
- [Deno REPL, Control Channel, and Permission Broker Optimization](deno-repl-and-control-channel-optimization.md) — globally unique internal REPL instance IDs with owner-session comm routing, type-4 `ExecutionEnd` output framing eliminating the 100 ms tail drain, `ReplCommConnections` writer disposal, pooled `DenoPermissionBroker` and direct `ReplCommCodec`/`ReplOutputProtocol` framing, `EsbuildResolution`/warmup fixes, and Deno REPL/client/shared leak and `comm.off`/`ide` fixes
- [Plugin Host, Multi-Workspace Execution, and Worker Runtime Optimization](plugin-host-multi-workspace-and-worker-optimization.md) — deferred static built-in worker boot, lazy HTTP gateway startup, slim `actor-runtime/worker.ts` entrypoint, lazy 1 MiB storage `SharedArrayBuffer`, `capability_overloaded` backpressure reply, `#reverseWaves` cascade fix, `WeakMap` worker lookup, parallel cross-plugin `SystemPrompt` RPCs, single-pass `PluginEnvelope<T>` control JSON, sliced Actor relay frames, and bounded presenter diagnostics
- [Backend Frontend Plane Streaming, Retention, and Host Decomposition](frontend-backend-streaming-and-host-decomposition.md) — lazy `FrontendConversationView` materialization from replay, cached frame encoding and shared metadata snapshots, pre-encoded `FrontendCommStream` fanout, `FrontendWebSocketPump`, bounded `FrontendRunStreams`/`FrontendTurnQueue` eviction, span-based `FrontendArtifactRenderer`, pooled `WebFetchClient` reads, and batched async `FileLogging`
- [Output Renderer Native MathML Migration, Code Splitting, and DOM Reconciliation Optimization](output-renderer-mathml-and-code-splitting.md) — native MathJax `TeX -> MathML` via `SerializedMmlVisitor` with shared bounded LRU caches for math/Shiki/Mermaid, Vite ES code splitting and multi-chunk staging while retaining the VitePress submodule, idle renderer retirement, progressive Vue prefix memoization, and wrapper-aware `renderDom` reconciliation
- [Frontend Library Decoupling, Streaming UI Performance, and Bundle Optimization](frontend-ui-decoupling-streaming-and-bundling.md) — acyclic frontend package boundaries, shared `presenter.ts` and `sanitize.ts`, decoupled Web `BrowserAppModel` and cached `conversationHistory.host`, `O(1)` incremental `TextCache.append`, background `BrowserSession` LRU eviction, debounced Find and `componentWorker` optimizations, shared VS Code webview chunks, and lazy Web dialogs/locales

## Frontend

- [Stable streaming output and scroll position](conversation-rendering-stability.md) — persistent theme stylesheets, in-place Markdown and SSR updates, streaming table reflow, and history anchoring when earlier rows change height
- [Find and highlight conversation text](vscode-conversation-search.md) — editor-local find widget, committed-history occurrence search and location, accessible DOM ranges and CSS highlights across inline formatting, code, tables and shadow roots
- [Session navigation and grouping](vscode-session-sidebar.md) — VS Code session scope, status, grouping and sorting selectors, pinned results and stable collapsed groups
- [Session ownership by editor workspace](vscode-session-workspace.md) — optional editor workspace identity and label on sessions, write-once ownership, fork inheritance, explicit assignment and Unassigned fallback
- [Conversation commands, shortcuts and editor focus](vscode-conversation-commands.md) — VS Code command routing, keybindings and inactive editor styling
- [Connection status and conversation usage](vscode-status-and-usage.md) — window connection diagnostics, owned reconnect and retry, and per-conversation usage details
- [Equal-height session filters](vscode-filter-row.md) — VS Code sidebar filter wrapping, shared row height and keyboard focus
- [Anchored model and context pickers](vscode-composer-pickers.md) — VS Code composer-anchored searchable lists, shared discovery and selection handlers, native QuickPick palette parity, and scoped opaque selections
- [Agent interaction design](frontend-agent-interaction-design.md) — user workflows, native VS Code surfaces, shared Web components, and proposed contracts
- [Standalone browser application shell](browser-ui-shell-design.md) — implemented passive browser host, component boundaries, interaction states and [design-only page preview](mockups/browser-ui-shell.html)
- [Browser frontend usage and component API](../../../deno/maieutics-web/README.md) — launch, authorization recovery, independent mounts and builds
- [Standalone conversation UI](standalone-conversation-ui-design.md) — shared conversation components, implemented VS Code integration and remaining rendering/projection work
- [Web frontend protocol](../../contracts/web-frontend-protocol.md) — moved to `docs/contracts/` (discovery, REST, and event streams)
- [ADR 0023: Custom web frontend protocol and the VSCode notebook frontend](architecture/decisions/0023-custom-web-frontend-protocol-and-vscode-notebook.md) (protocol decision and historical editor)
- [Frontend migration gaps](frontend-migration-gaps.md) — historical migration record for the retired VS Code Notebook frontend
- [Streaming output rendering with VitePress](streaming-output-rendering-design.md) — kernel-side Deno SSR, live rendering, and proposed presentation updates. [Rendering examples](../../../deno/maieutics-vscode/demo/README.md)
- [Reusing VitePress upstream components](vitepress-upstream-reuse.md) — public packages, source extraction candidates, required policy adapters, and reproducible offline probes

## Operations (moved to `docs/contracts/`)

- [Runtime configuration](../../contracts/configuration.md)
- [Logging](../../contracts/logging.md) — level policy, categories, and the opt-in file sink

## Test execution

Run .NET tests with an external process deadline when investigating hangs:

```bash
dotnet run --file .github/run_test_process.cs -- --timeout-seconds 1200 -- dotnet test Maieutics.slnx -c Release
```

The supervisor is a .NET 10 file-based app with no package dependencies. Run its lifecycle checks with
`dotnet run --file .github/run_test_process.cs -- --self-test`.

CI uses this supervisor for each suite pass (20 minutes) and NativeAOT smoke tests (10 minutes).
It preserves the test exit code, returns 124 on deadline, and reclaims owned descendants after normal exit,
timeout, or interruption. POSIX runs use a dedicated process group; Windows uses an inherited kill-on-close Job.
POSIX descendants that deliberately create a new session leave that group; the supervisor itself cannot clean
up after SIGKILL. This supplements per-test xUnit timeouts and cooperative cancellation, including fixture
disposal and in-process providers that ignore cancellation. Teardown must release test gates in `finally`,
stop frame producers before joining servers, and use cleanup budgets independent of an already-canceled test.
A wait-only timeout on disposal must not release resources still used by the pending operation.

CI also writes xUnit XML reports to `test-results/pass-N` and uploads `test-timing-<OS>` on every run.
The job summary lists the slowest classes and cases. Class sums can overlap when collections run in parallel;
compare assembly wall time as well as individual case durations. To inspect downloaded reports locally:

```bash
dotnet run --file .github/test_timing_summary.cs -- test-results
```

The optional `MAIEUTICS_HANG_DUMP=1` watcher diagnosis requires `dotnet-dump` to be installed before tests.
Its delay, tool processes, and pipe drains belong to the waiting test and are canceled when that wait ends.

## Architecture

- [Agent platform architecture](architecture/README.md)
- [ADR 0001: Provider-neutral model boundary](architecture/decisions/0001-provider-neutral-model-boundary.md)
- [ADR 0002: Agent sessions, runs, and content](architecture/decisions/0002-agent-session-run-content-model.md)
- [ADR 0003: Deno Jupyter REPL and notebook output bridge](architecture/decisions/0003-deno-jupyter-repl-output-bridge.md) (historical — output bridge superseded by ADR 0023)
- [ADR 0004: Out-of-process Deno extensions and lifecycle hooks](architecture/decisions/0004-deno-extension-protocol.md)
- [ADR 0005: Distributed execution control and worker planes](architecture/decisions/0005-distributed-execution.md)
- [ADR 0006: Selective Microsoft Agent Framework adoption (superseded)](architecture/decisions/0006-selective-microsoft-agent-framework-adoption.md)
- [ADR 0007: Runtime configuration location and hot reload](architecture/decisions/0007-runtime-configuration-and-hot-reload.md)
- [ADR 0008: Model profile catalog and session selection](architecture/decisions/0008-model-profile-catalog-and-session-selection.md)
- [ADR 0009: Volatile transcript and durable storage shape](architecture/decisions/0009-volatile-transcript-and-durable-storage-shape.md)
- [ADR 0010: Direct Microsoft.Extensions.AI function runtime](architecture/decisions/0010-direct-microsoft-extensions-ai-function-runtime.md)
- [ADR 0011: Deno REPL tools, lifecycle, and output routing](architecture/decisions/0011-deno-repl-tools-lifecycle-and-output-routing.md)
- [ADR 0012: Flat notebook command syntax and slash completion](architecture/decisions/0012-flat-notebook-command-syntax-and-slash-completion.md)
- [ADR 0013: Separate MCP configuration file](architecture/decisions/0013-mcp-configuration-file.md)
- [ADR 0014: Deno REPL sideband IPC and HTTP control channel](architecture/decisions/0014-deno-repl-ipc-and-http-control.md)
- [ADR 0015: Turn budgets and truncated turn commits](architecture/decisions/0015-turn-budget-and-truncation.md)
- [ADR 0016: Out-of-process script plugins and symbol-identified extension points](architecture/decisions/0016-script-plugins-and-extension-points.md)
- [ADR 0017: Terminal tool protocol and session lifecycle](architecture/decisions/0017-terminal-tool-protocol-and-session-lifecycle.md)
- [ADR 0018: Declarative permission store, variable interpolation, and the internal Deno execution module](architecture/decisions/0018-declarative-permission-store-and-deno-execution-module.md)
- [ADR 0020: Deno REPL under the extension host — process ownership, permissions, and call direction](architecture/decisions/0020-repl-extension-host-actor-boundary.md)
- [ADR 0021: Plugin HTTP UI — host-mounted zero-permission fetch handlers](architecture/decisions/0021-plugin-http-ui-host-mounted-zero-permission-handlers.md)
- [ADR 0022: Plugin web storage and platform application directories](architecture/decisions/0022-plugin-web-storage-and-application-directories.md)
- [ADR 0024: Frontend comm plane for interactive widgets](architecture/decisions/0024-frontend-comm-plane-and-widgets.md)
- [ADR 0025: Server-owned session turn queue](architecture/decisions/0025-server-owned-session-turn-queue.md)
- [ADR 0026: Virtual resource URLs](architecture/decisions/0026-virtual-resource-urls.md)
- [ADR 0027: Fixed workspace home and managed project links](architecture/decisions/0027-fixed-workspace-home-and-managed-project-links.md)
- ADR 0023 is listed under Frontend above; ADR 0019 was never allocated.

## Historical

- [Deno.jupyter compatibility boundary](deno-jupyter-compat.md) — still describes the REPL API surface; the output path it describes is superseded by ADR 0023
- [Deno.jupyter compatibility completion plan](deno-jupyter-compat-plan.md) — one-time execution plan, kept as a record
- [Bidirectional Jupyter comm channel plan](comm-channel-plan.md) — one-time execution plan, kept as a record; the Jupyter wire path it targets was retired with ADR 0023
