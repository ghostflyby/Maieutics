# Host-neutral frontend modules

Shared frontend v1 wire contracts, authored input validation, committed-history search/export,
portable `.maieuticsnb` codecs, and passive turn/snapshot projections used by the browser and VS
Code. The hosts own credentials, native dialogs, filesystem access, sockets and view lifetimes.

These modules may use the shared binary comm codec and output-client protocol helpers. They must not
import either host package. Host builds bundle them as needed; the kernel does not materialize them
as REPL or plugin-host scripts. The extraction changes no wire or persisted-format versions.

Run `deno task check` and `deno task test` here, or run workspace validation from `deno/`.

## Permissions

The modules request no Deno grants and perform no native filesystem or process operations. History
operations use an explicitly supplied, abortable request adapter. Portable snapshots remain passive.
