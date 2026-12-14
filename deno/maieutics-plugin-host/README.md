# Maieutics plugin host

Out-of-process host for Maieutics script plugins. The kernel spawns this process with the control
channel address and a plugin configuration file; the host creates one permission-scoped worker per
plugin export subpath, scans each worker for extension point marker symbols, and routes extension
point calls over the spawned worker-actor surfaces.

The plugin SDK lives in `../maieutics-plugin-sdk`; the SDK and host are embedded in the kernel and
materialized per process, so versions are lockstep.

The host process runs with a materialized root `deno.json`. Its reserved Actor aliases
(`@maieutics/plugin-sdk/actor` and legacy `@ghostflyby/worker-actor`, each with the base, `/codec`,
`/codecs`, and `/browser` entry, plus `@maieutics/plugin-sdk/actor/binary-graph`) map to the local
SDK's `actor-runtime/` sources (ADR 0052). Its `links` entry maps `jsr:@maieutics/plugin-sdk` to
that same materialized SDK package. Plugins therefore import the SDK with a stable specifier
(`import "@maieutics/plugin-sdk"` or `import "jsr:@maieutics/plugin-sdk@^0.3"`) and Deno resolves it
to the kernel-provided local copy; this keeps JSR-distributed plugins working without a registry
round trip.

## Deno permissions

The host process launches with **every** Deno permission kind granted (`--allow-read`,
`--allow-write`, `--allow-net`, `--allow-env`, `--allow-run`, `--allow-ffi`, `--allow-sys`,
`--allow-import`) and `--no-prompt`. It is trusted orchestration code that only spawns and
supervises workers; it never runs plugin code itself. No permission broker is attached to the host,
and no per-plugin grant union is computed — the host process is the ceiling, and each worker is the
actual isolation boundary.

Each worker's `deno.permissions` is mapped from the plugin's positive grants with the plugin
directory, SDK module, and worker entry paths injected into read access. Worker grants can never
exceed the host process grants (Deno rejects escalation at spawn). A kind the plugin does not
declare is denied inside the worker, so two plugins sharing a host cannot read each other's paths
unless each declares them.

### Plugin storage (ADR 0022)

Each plugin gets its own `localStorage` (persistent) and `sessionStorage` (per realm), available
with **zero** Deno permissions — the storage channel never touches the worker's grant surface. The
authoritative store is one SQLite database per plugin (`local-storage.db`, node:sqlite
`DatabaseSync`) in the kernel-assigned data directory: the database IS the store, with no in-memory
shadow copy and no flush step. Ops are synchronous indexed point queries and WAL appends
(`synchronous=NORMAL`, no per-commit fsync), so an op completes in microseconds-to-sub-millisecond
and every committed write survives host crashes. Every worker of a plugin (each entrypoint and every
nested worker) shares its plugin's `localStorage` like a browser origin, while `sessionStorage`
stays per realm. The kernel assigns each plugin a data directory under the platform application-data
root and ships it in the plugin config. Schema changes are versioned via `PRAGMA user_version`; a
store written by a newer host fails with a typed error. The per-store quota is 5 MiB (UTF-16 code
units) and a single request must fit the 1 MiB mailbox payload; overflows surface as
`QuotaExceededError`.

Storage executes on a bounded pool of dedicated workers, not on the host main isolate. The main
isolate is a pure router: it resolves the sending worker to its owning plugin, binds mailboxes on
first sight (a mailbox handed across plugins through an actor port is rejected), and forwards the
frame to the plugin's bound pool worker, which replies by writing the mailbox directly. Each plugin
database is owned by exactly one pool worker at a time (sticky first-op assignment, pool capped at
4), which keeps the ordinal counter and quota accounting single-writer without any locks; pool
workers hold read+write on the plugin-data root (plus read on the materialized modules) — plugin
workers themselves need nothing. A crashed pool worker fails its unacknowledged ops with typed
errors and its plugins rebind to a fresh worker on the next op (WAL recovery replays committed
writes); a crash after the acknowledgement leaves the parked realm on its own bounded wait timeout.
The transport follows the admission handshake pattern (request direction `postMessage`, reply
direction a per-realm SharedArrayBuffer mailbox, bounded `Atomics.wait`). Internal storage frames
(`type: "maieutics-storage"`) are visible on a nested worker's parent-side message surface, like the
admission frames; plugin code that inspects child messages must skip them by frame type.

### Broker forwarding for derived REPL processes

When the kernel runs with a permission broker, it hands the host the broker address under the
`MAIEUTICS_PERMISSION_BROKER` environment variable. The host itself never consults the broker — it
launches with every permission kind granted and no policy is ever registered for its pid, so it must
not carry `DENO_PERMISSION_BROKER_PATH` itself. When the host derives a REPL process
(`host.repl.derive` / `ReplManager.spawnRepl`), it appends that address to the child's environment
as `DENO_PERMISSION_BROKER_PATH`; the kernel already registered the child's effective policy with
the broker for the reported pid (ADR 0020 decision 1), so the REPL's permission checks resolve
against the kernel authority rather than the host's full grants. A host launched without a broker
carries no `MAIEUTICS_PERMISSION_BROKER` and forwards nothing; the derived child then runs against
its static permission shell only.

Permission, manifest, or source changes under the plugins root are detected by a kernel-side
`FileSystemWatcher`; the kernel ships the owning plugin's full replacement config over the
`plugin.reload` control message and the host rebuilds that worker (and its transitive dependents)
with the new grants. No host-process restart is needed for a permission change.

Validation: `deno task check` and `deno task test`.

## Plugin HTTP component transport

The existing loopback gateway is the primary data/action transport for new Vue plugin components
(ADR 0051). Each registration has a random plugin-scoped URL credential, reported only through the
authenticated registry. The kernel exposes scoped URLs for approved live mounts; it never
substitutes the host-wide entrance credential when a scoped one is absent. Requests/preflights
validate the credential against the addressed plugin before credentialless CORS is enabled. HTML
retains the existing restrictive CSP. Component hosts explicitly supply a connection policy or a
streaming Fetch adapter; this does not grant network permission to plugin workers.

Collection ports are bound to actual worker identity. Stop, revocation and reload withdraw their
mounts, revoke credentials, cancel/join owned subscription pumps and close ports; a restarted worker
receives a fresh credential. Handler refresh within a live registration retains its token. Live HTTP
roots pin their workers against automatic idle reclamation until withdrawn. Request and response
bodies retain native binary streams, backpressure and cancellation. HTTP delivery completion crosses
workers through callable Promise observation methods instead of cloning a Promise. No new listener
or Deno permission kind is added by this integration.

One root is reserved per plugin at admission, including while its value is `undefined`. That value
pauses serving but retains ownership; only unprovide, stream termination or worker withdrawal
releases the registration. A competing provide fails at the caller rather than terminating an
existing owner's change stream. Unexpected stream failures emit a fixed diagnostic. Shutdown retains
a single original error or aggregates several resource failures, and repeated disposal does not
start another teardown. The resource-injection constructor seam transfers ownership to the host and
permits isolated failure tests.
