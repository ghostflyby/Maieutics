# Maieutics executable instructions

Use `.agents/skills/maieutics-structured-concurrency/SKILL.md` for async lifetimes, backpressure,
reloads, and shutdown, and `.agents/skills/maieutics-plugins-and-actors/SKILL.md` for plugin
manifests, permissions, approval leases, and Actor relays.

## Monolithic one-to-many host invariants

- One long-lived `maieutics` process serves multiple workspaces, multiple concurrent sessions, and
  multiple frontend clients simultaneously. Never assume a single active session, single workspace,
  or process `cwd` as workspace root.
- Session-addressed routes operate strictly on their addressed session (live, lazily resumed, or
  `404 not_found`). The foreground session exists only as a compatibility alias for singular routes.
- Bound live in-memory sessions with LRU eviction when re-resumable; never evict a session with an
  in-flight run.

## Configuration and provider generations

- Select exactly one active `maieutics.json`: `--config`, then `MAIEUTICS_CONFIG`, then beside the
  executable, otherwise platform user application data. Never implicitly load `cwd`.
- Precedence: defaults -> active JSON -> shortcut env vars -> hierarchical .NET env vars -> CLI.
  Active config path and transcript-persistence mode are startup-only; JSON contents hot-reload.
- Bind with the configuration source generator and validate the full `Maieutics` subtree. Invalid
  reloads or failed client construction must dispose new clients and keep the last-known-good
  snapshot unchanged; a subsequent valid file must recover without restart.
- Reference-count provider generations: reuse unchanged generations, construct every changed
  generation before atomic publication, and retire replaced/removed generations only after their
  last run lease completes. Never hold config locks while waiting on readiness or rollback.
- Manual per-session model overrides are non-persistent, apply on the next run, survive default
  changes while valid, and reset to the new default if removed.
- Never log secrets, authorization headers, bearer tokens, or full candidate configuration.

## Frontend and auth boundaries

- Every `/v1/` request requires constant-time validation of the per-process bearer token (the events
  WebSocket may accept it via query parameter). Never cross the wire with `Microsoft.Extensions.AI`
  types; keep wire DTOs source-generated JSON only.
- `/ui/` serves inert browser assets and an opt-in, one-use bootstrap grant validated against the
  exact loopback listener, Host/Origin, and bounded versioned body; it never relaxes `/v1/`. Treat
  the terminal launch link as deliberate credential delivery, not a diagnostic log.
- `/plugin-ui/` accepts only GET/HEAD with short-lived, dedicated-key signed mount credentials;
  opaque origins may read resources, while writes require authenticated `/v1/` routes. Never log
  signed resource URLs or forward browser credentials.
- Direct concurrent turns on the same session fail with `agent_busy`; queueing composes on top via
  the `/queue` routes.
- Event and relay streams never silently drop frames: backpressure terminates the socket and the
  client resumes from sequence state.

## Plugins, permissions, workspaces, and packaged assets

- Plugins (including MCP data entrypoints) are declared solely by `maieutics.json`; never pick up
  undeclared config or script files implicitly.
- Enforce positive-only permission grants, approval fingerprints/leases, workspace-root path
  confinement (rejecting traversal/escape), and process environment allowlists.
- Runtime assets (`Browser/`, `Deno/`, `Skills/`) are resolved exclusively through `BundledAssets`
  so both `AssetPackagingMode=Embedded` (default) and `AssetPackagingMode=External`
  (`share/maieutics/`) work identically; keep `OpenRead` and `List` fallback semantics aligned.
- Keep `SqliteProviderMode` (`System` on macOS/Windows and Homebrew Linux; `Bundled` default on
  Linux) self-contained and initialized via `SqliteProviderInit`.
