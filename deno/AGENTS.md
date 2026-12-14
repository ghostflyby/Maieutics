# Deno workspace instructions

## Domains

- `maieutics-repl-client/` — Deno-side client for the REPL control channel. It is the single source
  of truth for the client; the kernel embeds and materializes it per process and binds it as the
  `maieutics` namespace. Domains: unix socket HTTP/WS transport, the versioned message bus
  (`control.*` / `comm.*` / `event.*` / `tool.*`), script tool invocation, comm channels, and
  AbortSignal-based cancellation.
- `maieutics-plugin-sdk/` — SDK for writing Maieutics script plugins. A plugin is a standard Deno
  package whose deno.json carries a `maieutics` marker; extension points are identified by versioned
  `Symbol.for` markers (`maieutics/extensionPoint/v1/...`), and implementations are objects with a
  `handler` method or callable functions. Domains: extension point markers, per-extension-point
  context and result types, `defineExtensionPoint`, discovery descriptors. `actor-runtime/` is the
  product-owned lower-level Actor implementation (ADR 0052). It must not depend on SDK discovery,
  plugin Host, kernel, frontend, or Agent code. Its sources ship in the SDK package and executable;
  its tests and fixtures run only in the workspace. Browser connections use the explicit owner in
  `actor-runtime/core/connection.ts`; keep host-only V8 adapters out of the browser entry. Browser
  conformance must exercise a real browser and keep its server, process, profile, and sockets owned
  by the test runner (ADR 0053).
- `maieutics-plugin-host/` — Out-of-process plugin host. The kernel spawns this process with a
  plugin configuration file and control channel address; it creates one permission-scoped worker per
  plugin export subpath, scans workers for extension points, and bridges `extension.*` bus messages
  between the kernel and the workers. Domains: worker lifecycle, permission grant mapping (positive
  grants only), postMessage invoke protocol, crash/restart policy.
- `maieutics-frontend/` — host-neutral frontend wire contracts, structured input validation, history
  search/export, portable `.maieuticsnb` codec, and passive turn/snapshot projections shared by the
  browser and VS Code hosts. May depend on the shared comm codec and output-client protocol helpers;
  must never import a host package. These browser/extension modules are not embedded as runtime
  scripts in the kernel. Persisted and wire formats keep their existing versions.
- `maieutics-vscode/` — VS Code conversation frontend over the custom web protocol (ADR 0023,
  `docs/archive/web-frontend-protocol.md`). Owns the readonly snapshot editor, and launches or
  attaches to the kernel through the discovery file. The extension host bundles for Node and must
  stay self-contained. The conversation webview compiles the shared output client and conversation
  components into `dist/webview/conversation.js` with one Vue runtime. `package.json` is the
  extension manifest. Dependencies live in `deno.json`.
- `maieutics-output-client/` — shared browser output renderer source module. Owns timeline DOM, SSR
  snapshot application, progressive Vue hydration/state, built-in data-only Vue forms and disposal.
  Hosts supply message delivery, optional Markdown and action handling. The browser application and
  VS Code conversation webview compile its source directly into their own bundles, and the VS Code
  extension host compiles its form bridge and upload gateway from source; no standalone `dist/`
  build is maintained. Never commit generated files.
- `maieutics-output-renderer/` — executable-owned passive Markdown, explicit data-template and Vue
  SSR primitives for `docs/archive/streaming-output-rendering-design.md`. Owns offline content
  rendering and highlighter lifetime. MSBuild generates `dist/runtime/service.js` and
  `dist/runtime/styles.css` before the executable collects embedded resources. CI exercises clean
  builds and offline smoke; generated files are ignored. Worker permissions constrain I/O but do not
  prevent a self-signal from terminating the shared renderer; the kernel owns generation recovery
  (see the design). Update the design document as integration lands.
- `maieutics-ui/` — shared Vue conversation frontend source module and demo prototype. Owns its
  framework-neutral projection/cache/request core, bounded virtual viewport, per-view
  drafts/selection, passive text surfaces, and Vite dev-server demo. The shell supplies addressed
  source/host capabilities; this module contains no VS Code API or kernel credentials. The browser
  application and VS Code webview compile its source directly; it emits no standalone `dist/` build
  and is not embedded as a REPL/plugin module. Keep design status explicit until the proposed
  backend conversation projection, rich renderer integration, and iframe/native adapters are
  implemented.
- `maieutics-web/` — local browser application over the executable's existing frontend APIs (ADR
  0058). Owns the authorized transport, bounded session observers, routes and independently exported
  page regions. Reuse `maieutics-ui` history/composer and the shared output-client presentation
  adapter. Keep credentials out of component bindings and workers, and IDE capabilities unannounced.
  Authored browser logic runs only through the owned network-denied component worker (ADR 0059),
  never in the credential-bearing page; snapshots remain passive. Preserve direct termination and
  bounds. One inherited `--mui-*` theme styles every region; do not add binding wrappers or private
  themes. MSBuild generates the allowlisted `dist/` resource set before embedding it. Keep generated
  files out of Git. Real browser tests must cover isolated mounts and composed addressed
  interactions.
- `shared/` — Control channel contracts and binary comm codec. The control bus serves the REPL
  client and plugin host; the comm codec also serves the output client and VS Code frontend.
  `protocol.ts` carries the versioned envelope and version constant; `bus.ts` opens the `/ws`
  connection, sends the hello handshake, and dispatches envelopes. The plugin SDK must stay
  self-contained and must not import `shared/`.
- Future Deno modules (for example out-of-process extensions and hooks from ADR 0004) live here as
  separate submodules with their own `deno.json`.

## API and TypeScript conventions

- Prefer Web platform standards first for both the surface exposed to scripts and internal
  implementations: `fetch`, `WebSocket`, `EventTarget`/`CustomEvent`,
  `AbortController`/`AbortSignal`, `Uint8Array` built-ins. Use Deno-specific APIs (`Deno.env`,
  `Deno.createHttpClient`) only where the standard has no equivalent, and node-compat
  (`node:module`, etc.) only as a last-resort fallback.
- Named exports are the public contract because scripts interact through the bound namespace; keep
  them stable and documented. `connect()` returns the same client shape for standalone use.
- The bus protocol is versioned with `correlationId`; unknown envelope fields are tolerated;
  failures are typed. Comm payloads use the channel's own vocabulary — any mapping onto a foreign
  wire protocol is a host-side concern, not a bus property.
- Keep modules self-contained and offline: no runtime package downloads, no external dependencies
  without review. The module is embedded in the kernel, so versions are lockstep and no capability
  negotiation exists.
- Any change that alters environment, network, or filesystem behavior must update the affected
  module README's Deno permissions section in the same change, so the future permission system can
  derive the required grant set instead of guessing.

## Kernel contract

The kernel injects `MAIEUTICS_REPL_IPC` (socket address), `MAIEUTICS_REPL_CLIENT` (module URL), and
`MAIEUTICS_REPL_SESSION` (session id). The bootstrap binds `globalThis.maieutics` to the module
namespace; explicit `import` via `MAIEUTICS_REPL_CLIENT` must keep working.

## Embedding in the .NET host

The `Maieutics` executable embeds the Deno module graph as resources and materializes it into a
per-process temporary directory before launching the REPL child
(`Maieutics/DenoRepl/DenoReplModule.cs` writes each embedded resource to the materialized root). A
Deno-side file that is imported by another embedded file but is not itself embedded fails at child
startup with `Module not found`, breaking every real-Deno integration test.

REPL/client/host/SDK TypeScript sources are embedded through the `DenoRuntimeModule` globs in
`Maieutics.csproj`; DenoReplModule and PluginHostModule materialize the matching package resources.
Keep package config/import mappings and those globs aligned when adding or retiring modules. Do not
add a second hand-maintained file table. Source deletion must remove bootstrap/import references and
pass real-child startup coverage as well as source type checks.

The output renderer ships as the generated `maieutics-output-renderer/dist/runtime/service.js`
resource. Each artifact module declares its source inputs and resources in its own `.proj`,
importing `build/Deno.Build.targets`. `build/Frontend.proj` only discovers and aggregates those
projects; `Maieutics.csproj` references only the browser and renderer projects for resource
collection. Deno build/check/test/package tasks run natively and must not call MSBuild or require
the .NET SDK. MSBuild generation defaults to auto detection of Deno; `BuildFrontend=false` skips it
for C# analysis and `true` requires Deno. Existing `dist/` resources remain eligible for embedding
when generation is skipped. Run its offline smoke; do not add those source files to
`DenoReplModule.Entries`. The self-contained VS Code extension likewise ships through its own bundle
rather than the kernel's REPL resources.

## Validation

Each submodule runs `deno task check`, `deno fmt`, and `deno task test`. Run `deno fmt` before
submitting: the workspace enforces formatting (CI runs `deno fmt --check`), so an unformatted file
fails review. A change that adds a Deno-side file also requires the embedding steps above before the
.NET integration tests can pass.
