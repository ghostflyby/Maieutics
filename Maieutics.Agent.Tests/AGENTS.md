# Maieutics.Agent.Tests instructions

- Deterministic unit tests for `Maieutics.Agent` only (no frontend, socket, process, executable, or
  real-provider tests).
- Use fake `IChatClient` and fake tools; never access external services, sockets, or network.
- Verify session usability after rollback or cancellation (failures leave transcript unchanged;
  cancellation commits a truncated turn and releases session/profile leases before `Completion`).
- Wait on deterministic completion signals/deadlines; never use fixed delays or polling.
