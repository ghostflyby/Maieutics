# Deno workspace instructions

Load `.agents/skills/maieutics-ui/SKILL.md` for UI/styling/l10n work,
`.agents/skills/maieutics-structured-concurrency/SKILL.md` for async/backpressure/disposal, and
`.agents/skills/maieutics-plugins-and-actors/SKILL.md` for plugin/Actor boundaries.

## Workspace layout

- **Kernel-packaged Deno runtime** (materialized by `DenoModuleCache` via `Maieutics.csproj` globs):
  - `maieutics-repl-client/` — REPL control-channel client bound as `globalThis.maieutics` (keep
    named exports, `connect()`, and `MAIEUTICS_REPL_IPC` / `MAIEUTICS_REPL_CLIENT` /
    `MAIEUTICS_REPL_SESSION` working).
  - `maieutics-deno-repl/` — Deno REPL child runtime and process/fs/input bridges.
  - `maieutics-plugin-sdk/` — plugin authoring SDK (`Symbol.for("maieutics/extensionPoint/v1/...")`)
    and self-contained `actor-runtime/` (must not import `shared/`, plugin host, kernel, or
    frontend; keep host-only V8 adapters out of browser entries).
  - `maieutics-plugin-host/` — out-of-process plugin host for `maieutics.json` entrypoints.
  - `maieutics-runtime/` — shared worker bootstrap and runtime primitives.
  - `maieutics-builtin-plugins/` — built-in plugin packages (`maieutics.json`).
  - `shared/` — control bus (`protocol.ts`, `bus.ts`) and binary comm codec.
- **Node worker compat**: `maieutics-node-runtime/` — Node worker patch runtime and tests.
- **Source-only frontend libraries** (compiled directly by hosts; never emit standalone `dist/`):
  - `maieutics-frontend/` — host-neutral wire contracts, validation, `.maieuticsnb` codec, passive
    projections (never import host packages).
  - `maieutics-ui/` — shared Vue 3 components, state cores, `locales/`, `styles.css`.
  - `maieutics-output-client/` — browser timeline DOM, SSR hydration, sandboxed component bridge.
- **Vite-built artifact packages** (generated `dist/` is gitignored; MSBuild integration is
  documented in `build/README.md`):
  - `maieutics-output-renderer/` — offline Markdown/template/Vue SSR renderer (`dist/runtime/`,
    `dist/embedded/`).
  - `maieutics-web/` — local browser shell and network-denied component worker (`dist/embedded/`).
  - `maieutics-vscode/` — VS Code extension host, webviews, and VSIX packaging (`package.json` is
    the extension manifest; dependencies live in `deno.json`).

## Unified `deno task` structure and Vite rules

- **All JS/TS bundling uses Vite** via thin per-package `vite.config.ts` and shared helpers in
  `deno/vite.ts` (`browserConfig`, `denoConfig`, `nodeCjsConfig`, `buildDenoModule`,
  `buildNodeCjsModule`) running on Deno (`--node-modules-dir=auto`, locked by `deno.lock`). Never
  reintroduce `deno bundle`, esbuild scripts, or separate Node-only build pipelines.
- **Canonical task names** (always pass `--frozen` on Deno commands):
  - Root `deno/deno.json`: `prepare`, `build` (`--members --if-present build:dist`), `check`, `fmt`
    (`deno fmt --check`), `lint`, `test`, `clean`.
  - Artifact members define `build:dist` (invoked by root `build` and MSBuild) and `build` as an
    alias; non-artifact members must NOT define `build:dist`.
  - Specialized tasks follow `<verb>:<scope>`: `build:worker`, `build:styles`, `build:test`,
    `check:webview`, `check:publish`, `test:browser`, `test:offline`, `test:host`, `dev`, `package`.
- Deno tasks run natively without calling MSBuild or requiring the .NET SDK. Never commit `dist/` or
  generated artifacts.

## Hard rules

- Prefer Web platform standards first (`fetch`, `WebSocket`, `EventTarget`, `AbortSignal`,
  `Uint8Array`); use Deno APIs only where no standard exists and `node:*` only as last resort.
- Keep kernel-packaged modules strictly offline and self-contained (lockstep with the executable; no
  runtime package downloads). Keep `Maieutics.csproj` `DenoRuntimeModule` globs and `deno.json`
  import maps aligned whenever adding, moving, or deleting packaged files.
- Real browser conformance tests (`test:browser`) must own their own HTTP server, browser process,
  profile, and sockets deterministically with zero fixed sleeps.
- Format and lint (`deno fmt`, `deno lint`, `deno task check`, `deno task test`) before committing;
  CI enforces `deno fmt --check` and `deno lint`.
