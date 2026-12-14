# Future JS Actor Boundaries

This document reserves architectural space for additional JS-to-JS bidirectional `actor-runtime` boundaries that are intentionally deferred outside the trusted-runtime refactoring in [Actor Runtime & Host Refactoring](actor-and-host-refactoring.md). Across all reserved boundaries below, Base64-encoding binary byte streams inside JSON or text frames is forbidden—binary data must travel over native binary channels (structured-clone `ArrayBuffer`/`Uint8Array` or transferable `ReadableStream`, or binary WebSocket frames).

## 1. Protected Component Worker (Host Page ↔ Untrusted Vue Worker)

- **Current state (kept as-is)**: `deno/maieutics-output-client/protectedComponent.ts`, `componentWorker.ts`, `componentFetch.ts`, and `deno/maieutics-vscode/webview/componentChannel.ts` run untrusted compiled Vue code behind a thin, specialized wire protocol: 4 host operations (`mount`, `update`, `event`, `ping` with a 1500 ms watchdog), batched DOM tuple commands (`dom`), and a 95-line `componentFetch` helper that transfers a native `ReadableStream` over a per-request `MessageChannel`.
- **Why it stays unchanged for now**: The protocol surface is small and flat, making strict host-side anti-DoS enforcement (128 messages per turn, 4096 nodes, 1 MB text, 512 KB command batch, 4 concurrent fetches, 8 MiB body limit, immediate `worker.terminate()` on any violation) straightforward to audit.
- **Trigger to adopt `actor-runtime`**: Revisit only when components require richer bidirectional host capabilities beyond static `{ sessionId, theme }` context and `useFetch` (for example, live `ReactiveRef<T>` subscriptions or typed host/plugin action calls).
- **Prerequisites before adoption**:
  - Add untrusted-peer guardrails to the `actor-runtime` transport/connection layer: hard caps on open `__mux` sub-channels, inbound message rate, frame byte size, and concurrent inbound RPCs.
  - Disable arbitrary `callbackCodec` registration from the untrusted peer (keep only `abortSignalCodec`, `iterableCodec`, and `errorCodec` as needed).
  - Preserve the 1500 ms liveness watchdog and keep DOM mutations as batched tuple payloads rather than per-node actor references.

## 2. Sandboxed Plugin Page `iframe` (Host Page ↔ `/plugin-ui/{pluginId}/...`)

- **Current state**: Plugin UI pages render inside an opaque-origin `iframe` (`sandbox="allow-scripts"`, `Origin: null`) backed by signed read-only `/plugin-ui/...` routes with no typed host bridge.
- **Reserved Actor design**: After the `iframe` loads, the host page injects a private `MessagePort` via `postMessage`, and both ends run `createActorConnection(fromMessagePort(port))`. The host exposes only a minimal, capability-scoped actor (such as theme/session `ReactiveRef<T>` and explicitly permitted actions).
- **Security benefit**: Delivers strongly typed bidirectional capabilities to plugin pages without exposing bearer tokens, ambient cookies, or `Origin: null` write permissions.
- **Prerequisites before adoption**: Apply the same untrusted-peer transport quotas as the component worker, and bind port teardown strictly to plugin unmount, reload, and approval revocation.

## 3. Relayed Plugin Worker ↔ Frontend Channel (via Kestrel Frame Relay)

- **Current state**: Deno plugin workers and frontend views communicate only indirectly through HTTP/SSE endpoints or tool/form invocations.
- **Reserved Actor design**: Because both endpoints already run JS `actor-runtime`, a plugin worker can expose typed services or `ReactiveRef<T>` streams directly to its own frontend surface over a Kestrel binary WebSocket frame relay (carrying binary payloads on native binary frames rather than Base64-in-JSON)—without introducing a C# Actor runtime.
- **Prerequisites before adoption**:
  - Enforce authentication, plugin identity binding, approval fingerprinting, and per-connection revocation/teardown inside the Kestrel relay.
  - Enforce frame size, message rate, and concurrent channel quotas at the relay boundary.
  - Define explicit manifest declaration and approval rules for plugin-exposed frontend actor endpoints.
