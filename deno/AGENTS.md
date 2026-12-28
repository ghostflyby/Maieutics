# Deno workspace instructions

Use `.agents/skills/maieutics-ui/SKILL.md` for shared UI architecture, shallow DOM, external CSS
theming, localization, and Web/VS Code target composition.

## Domains

- `maieutics-repl-client/` — Deno-side client for the REPL control channel. It is the single source
  of truth for the client; the kernel embeds and materializes it per process and binds it as the
  `maieutics` namespace. Domains: unix socket HTTP/WS transport, the versioned message bus
  (`control.*` / `comm.*` / `event.*` / `tool.*`), script tool invocation, comm channels, and
  AbortSignal-based cancellation.
- `maieutics-plugin-sdk/` — SDK for writing Maieutics script plugins. Extension points are
  identified by versioned `Symbol.for` markers (`maieutics/extensionPoint/v1/...`). Domains:
  extension point markers, per-extension-point context and result types, `defineExtensionPoint`,
  discovery descriptors. `actor-runtime/` is the product-owned lower-level Actor implementation. It
  must not depend on SDK discovery, plugin Host, kernel, frontend, or Agent code. Its sources ship
  in the SDK package and executable; its tests and fixtures run only in the workspace. Browser
  connections use the explicit owner in `actor-runtime/core/connection.ts`; keep host-only V8
  adapters out of the browser entry. Browser conformance must exercise a real browser and keep its
  server, process, profile, and sockets owned by the test runner.
- `maieutics-plugin-host/` — Out-of-process plugin host. The kernel spawns this process with a
  plugin configuration file and control channel address; it runs permission-scoped workers for
  declared `maieutics.json` entrypoints and bridges plugin Actor connections with the kernel.
  Domains: worker lifecycle, permission grant mapping (positive grants only), Actor transport
  bridging, crash/restart policy.
- `maieutics-frontend/` — host-neutral frontend wire contracts, structured input validation, history
  search/export, portable `.maieuticsnb` codec, and passive projections shared by frontend hosts.
  Never import a host package; not embedded as runtime scripts in the kernel. Persisted and wire
  formats keep their existing versions.
- `maieutics-vscode/` — VS Code frontend over the custom web protocol. Owns the readonly snapshot
  editor, discovery-file attachment/launch, and extension-host bundles for Node. `package.json` is
  the extension manifest; dependencies live in `deno.json`. Follow
  `.agents/skills/maieutics-ui/SKILL.md` for webview UI.
- `maieutics-output-client/` — shared browser output renderer source module. Owns timeline DOM, SSR
  snapshot application, progressive Vue hydration/state, built-in data-only Vue forms and disposal.
  Compiled directly from source by frontend hosts; no standalone `dist/` build. Never commit
  generated files.
- `maieutics-output-renderer/` — executable-owned passive Markdown, explicit data-template and Vue
  SSR renderer. Owns offline content rendering and highlighter lifetime. MSBuild generates
  `dist/runtime/service.js` and `dist/runtime/styles.css` before the executable collects packaged
  resources. CI exercises clean builds and offline smoke; generated files are ignored. Worker
  permissions constrain I/O but do not prevent a self-signal from terminating the shared renderer;
  the kernel owns generation recovery.
- `maieutics-ui/` — shared Vue UI source module (cores, components, `locales/`, and `styles.css`).
  Compiled directly from source by hosts; emits no standalone `dist/` build and is not embedded as a
  REPL/plugin module. Follow `.agents/skills/maieutics-ui/SKILL.md`.
- `maieutics-web/` — local browser frontend. Owns browser routes, authorized transport, bounded
  session observers, and the network-denied component worker. MSBuild generates the allowlisted
  `dist/` resource set before packaging it; keep generated files out of Git. Real browser tests
  cover isolated mounts and composed interactions. Follow `.agents/skills/maieutics-ui/SKILL.md`.
- `shared/` — Control channel contracts and binary comm codec. The control bus serves the REPL
  client and plugin host; the comm codec also serves the output client and VS Code frontend.
  `protocol.ts` carries the versioned envelope and version constant; `bus.ts` opens the `/ws`
  connection, sends the hello handshake, and dispatches envelopes. The plugin SDK must stay
  self-contained and must not import `shared/`.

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
  without review. Modules are packaged lockstep with the kernel and no capability negotiation
  exists.

## Kernel contract

The kernel injects `MAIEUTICS_REPL_IPC` (socket address), `MAIEUTICS_REPL_CLIENT` (module URL), and
`MAIEUTICS_REPL_SESSION` (session id). The bootstrap binds `globalThis.maieutics` to the module
namespace; explicit `import` via `MAIEUTICS_REPL_CLIENT` must keep working.

## Packaging in the .NET host

The `Maieutics` executable packages the Deno module graph (embedded by default, or under
`share/maieutics/` when `AssetPackagingMode=External`) and `DenoModuleCache` materializes it before
launching Deno children. A Deno-side file that is imported by another packaged file but is not
itself packaged fails at child startup with `Module not found`, breaking every real-Deno integration
test.

REPL/client/host/SDK TypeScript sources are packaged through the `DenoRuntimeModule` globs in
`Maieutics.csproj`; `DenoReplModule` and `PluginHostModule` materialize the matching package
resources. Keep package config/import mappings and those globs aligned when adding or retiring
modules. Do not add a second hand-maintained file table. Source deletion must remove
bootstrap/import references and pass real-child startup coverage as well as source type checks.

The output renderer ships as the generated `maieutics-output-renderer/dist/runtime/service.js`
resource. Each artifact module declares its source inputs and resources in its own `.proj`,
importing `build/Deno.Build.targets`. `build/Frontend.proj` only discovers and aggregates those
projects; `Maieutics.csproj` references only the browser and renderer projects for resource
collection. Deno build/check/test/package tasks run natively and must not call MSBuild or require
the .NET SDK. MSBuild generation defaults to auto detection of Deno; `BuildFrontend=false` skips it
for C# analysis and `true` requires Deno. Existing `dist/` resources remain eligible for packaging
when generation is skipped. Run `deno task test:offline` for the renderer; the self-contained VS
Code extension likewise ships through its own bundle rather than the kernel's REPL resources.

## Validation

Each submodule runs `deno task check`, `deno fmt`, and `deno task test`. Run `deno fmt` before
submitting: the workspace enforces formatting (CI runs `deno fmt --check`), so an unformatted file
fails review. A change that adds a Deno-side file also requires the embedding steps above before the
.NET integration tests can pass.
