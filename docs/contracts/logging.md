# Logging

The executable logs through `Microsoft.Extensions.Logging`. Console is the only production sink; a
file sink is opt-in for CI and local diagnostics. The console provider is dropped entirely for
supervised frontend children (their parent owns stdout) unless `MAIEUTICS_CONSOLE_LOG` is set.

## Levels

| Level | Meaning | Default |
|---|---|---|
| Trace | Per-frame / per-message detail | Off |
| Debug | Lifecycle transitions, child-process output lines, diagnostic decisions | Off in production; on for `Maieutics` in CI file logs |
| Information | Operator-relevant state changes | On (default minimum) |
| Warning | Recoverable anomalies: budget exhaustion, race fallbacks, unexpected-but-handled child exits | On |
| Error | Lost work or an aborted subsystem operation | On |

Safe defaults are registered before configuration: minimum `Information`, with `Microsoft` and
`System` capped at `Warning`. Any `Logging` section rule (file, environment, or command line)
overrides them.

## Categories

- One `ILogger<T>` per class; the category is the type's namespace-qualified name.
- MCP surfaces use `Maieutics.Mcp.{id}`.

## Request fields

Frontend request logs retain the HTTP method and the URI-escaped path (without the query
string). Resource-read failure logs retain the requested resource URI and provider id. Control-bus
logs retain peer identities, session and correlation ids, tool names, and received message text. These
external fields pass through `LogText.Escape`: CR, LF, and tab become visible `\r`, `\n`, and
`\t`; other controls and Unicode line separators become `\uXXXX`. Literal backslashes are
doubled so they cannot be confused with those escapes. Encoding applies only to log fields;
resource providers still receive the original URI. This keeps diagnostic fields from inserting
log lines or terminal control sequences in both console and the opt-in plain-text file sink.
Control-bus routing and replies continue to use the original ids.
Windows credential-bootstrap logs apply the same encoding to registered session ids. The
per-message control-bus Debug logs check their level before encoding message text or ping
correlation ids, so disabled Debug logging does not allocate escaped copies of large fields.

This field encoding is not a sink-wide sanitizer: exception messages and `Exception.ToString()`
can still contain external text, and the file sink writes exception text verbatim. Call sites
must avoid passing untrusted diagnostic text through exceptions without suitable encoding.
Windows bootstrap replies likewise retain the original session id in the wire payload;
log encoding does not validate or frame that protocol field.

## Child-process bridging

A deno child's stderr and stdout are never silently dropped: the owning subsystem (for example
`DenoRunProcess`) bridges each output line into its own logger at `Debug`. Raising
`Logging:LogLevel:Maieutics` to `Debug` therefore exposes child-process output.

## Configuration

| Variable | Effect |
|---|---|
| `MAIEUTICS_LOG_DIR` | Opt-in file sink. When set to a writable directory, enabled records are queued for append to `maieutics-{pid}.log` in that directory (`[yyyy-MM-dd HH:mm:ss.fff LEVEL] category: message` plus `Exception.ToString()` on its own line). An unusable directory is reported on stderr and disables the sink. Primarily the CI/diagnostic channel; production stays console-only unless set. |
| `MAIEUTICS_CONSOLE_LOG` | `1`/`true` re-enables the console provider in a supervised frontend child. |
| `Logging__LogLevel__*` | Standard `Microsoft.Extensions.Logging` configuration binding (`Logging:LogLevel:{Category}`); environment variables use the double-underscore form and win over the file via the normal configuration layering. |

The file sink drains up to 128 records per flush. It holds up to 2,048 pending records and
counts new arrivals that exceed that capacity. The next flush reports that count at warning
level. Disposing the host drains accepted records and closes the file.

## CI

The `test` and `native-aot` jobs set `MAIEUTICS_LOG_DIR` to a job-local `test-logs/` directory,
raise `Logging__LogLevel__Maieutics` to `Debug`, and keep `Microsoft`/`System` at `Warning`. On
failure (and on scheduled runs) the directory is uploaded as a workflow artifact with a 14-day
retention; `if-no-files-found: ignore` keeps passing runs clean.

The smoke harness enables Host/Kestrel startup diagnostics for its owned executable children.
On a discovery timeout it includes the final file-existence state and captured output. A manual
CI run with `hang_dump` enabled also captures the child after a 25-second startup wait and writes
`startup-{pid}.dmp` plus managed/async stack reports. Capture has its own 25-second budget, is
cancelled and joined when the readiness wait settles, and leaves the 60-second readiness budget
unchanged. Diagnostic runs retain `test-logs/` even when a slow startup eventually succeeds.

The discovery reader treats filesystem notifications as requests to re-open the authoritative file.
It coalesces them in a bounded channel, rechecks after a notification-buffer overflow, and reports
permanent watcher errors with their original cause. Transient open/parse failures await the next
notification under the same deadline; there is no timer-based retry or lock-release polling.
An overflow before publication keeps waiting for a real notification if the file is still absent. See the platform's
[FileSystemWatcher error contract](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher.error?view=net-10.0).

## Maieutics.Agent

`Maieutics.Agent` deliberately emits no log records: its typed event stream is the observable
surface for runs, turns, and tool activity. Hosts and adapters that compose the Agent log on its
behalf.

## Maieutics.Frontend run failures

Because `Maieutics.Agent` is silent, the frontend adapter is the only place a run's typed cause
becomes observable. `FrontendRunStream` logs every path that produces a terminal `run.failed`
frame, and the frontend logs every rejected request:

| Event | Level | Why |
|---|---|---|
| Run failed with an `AgentException` (with its protocol code) | Warning | A user-visible failure whose cause exists nowhere else; the wire frame carries the code only to clients still attached |
| Run cancelled during execution, or by host shutdown | Information | Names which of the two cancellation sources ended the run |
| Pump stopped with the run still incomplete, so settlement cancels it | Warning | The outcome a caller observes is this cancellation, not the run's own result |
| A direct turn rejected as `agent_busy` | Warning | Records which `agent_busy` cause applied: another run holding the single-run gate, or a previous run still detaching its presentation scope |
| An unwired run's cancellation or disposal failed | Warning | If the gate is not actually released, every retry keeps answering `agent_busy` with no other trace |
| Every rejected frontend request (`FrontendHost.WriteErrorAsync`) | Debug | Blanket coverage for 4xx codes whose decision point does not log. A rejection after the response started is a Warning: the client received a partial response |
| Run settled (outcome, plus code and cause when it failed) | Debug | Lifecycle detail; the failure itself was already logged at Warning above |

Run and session identifiers are correlation ids, never secrets; no record on this path carries a
request body, prompt text, or the bearer token.

## Workspace IDE bridge

`FrontendWorkspaceBridge` logs request sends and typed answers at Debug, and lost authorities or
timeouts at Warning. Records carry the IDE request id, method, session id, and the elected authority
id. Enable the Debug category through the configuration above to correlate the entire round trip.

The VS Code **Maieutics** output channel records IDE request receipt, answers, expired answers,
delivery failures, cancellation, and timeout with the same request id and method. It handles both
standalone `ide.request` frames and requests carried by `tool.progress`, including requests outside
an Agent run. Each answer has one 30-second budget across editor execution and HTTP submission;
stream disposal cancels and joins outstanding answers. A bounded set of owned requests lets queue
and activity frames continue while editor providers are busy.

These records omit request parameters, file contents, results, error details, and authentication
credentials. A recoverable tool error may otherwise exist only in the persisted structured tool
result, since a successfully completed Agent run does not log each recoverable tool failure.
