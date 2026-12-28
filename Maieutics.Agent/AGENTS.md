# Maieutics.Agent instructions

Use `.agents/skills/maieutics-structured-concurrency/SKILL.md` for concurrency and lifetime rules.

## Boundaries

- Owns the provider- and host-neutral Agent facade and runtime (sessions, runs, canonical
  transcript, capabilities, limits, tools, cancellation, atomic turn commit).
- `Microsoft.Extensions.AI.IChatClient` is the sole model boundary and `AIFunction` is the sole
  provider-visible tool contract. Never introduce a parallel model abstraction.
- Never reference `Maieutics` (executable), any provider SDK, or Microsoft Agent Framework; never
  expose provider/auth/SDK types or executable config/DI concerns here.
- Public APIs require XML documentation and must remain provider- and host-neutral.

## Hard invariants

- **Single mutating run**: reserve the session atomically, capture one immutable profile lease, and
  start provider work before event enumeration; never hold locks during provider, tool, or channel
  I/O. `Completion` must not resolve before session reservation and profile lease are released.
- **Streams & cancellation**: `IAgentRun.Events` is bounded and single-consumer (producers wait for
  capacity; stopped consumers must cancel/dispose). Cancellation surfaces as
  `OperationCanceledException` and commits submitted user message, completed tool rounds, partial
  assistant output, and cancelled tool results as a truncated turn.
- **Atomic transcript**: local, immutable, provider-neutral, organized by complete turns. Reject
  non-empty provider conversation IDs; validate streaming/function-calling capabilities up front;
  never replay recorded model identity back to providers. Provider/limit/aborting-tool failures roll
  back the turn while keeping already-emitted events. Eviction removes complete turns under both
  turn and UTF-8 byte limits.
- **Tools**: keep tool calls serial unless ordering is redesigned and tested; enforce iteration,
  call, argument, result, response, and progress limits independently; validate unique names and
  object-valued schemas at registration. Return `JsonElement` or `null` (`{"status":"ok","value":...}`
  or expected `AgentToolException` -> `{"status":"error","code":"...","message":"..."}`); publish
  started -> progress* -> finished envelopes. Never leak exception details or private reasoning.
- **NativeAOT**: `AIFunctionFactory` delegates must be statically reachable with source-generated
  `JsonSerializerOptions`; no assembly scanning or name-based reflection.
