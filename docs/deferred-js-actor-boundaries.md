# Deferred JS Actor Boundaries

This short note tracks the untrusted and Kestrel-relayed JS-to-JS `actor-runtime` adoption boundaries intentionally deferred after implementing the untrusted-peer `peerLimits` transport and connection controls recorded in [Future JS Actor Boundaries](archive/future-js-actor-boundaries.md).

Across every deferred boundary below, Base64-encoding binary byte streams inside JSON or text frames remains forbidden—binary payloads must travel over native binary channels (structured-clone `ArrayBuffer`/`Uint8Array`, transferable `ReadableStream`, or binary WebSocket frames).

## 1. Protected Component Worker (Host Page ↔ Untrusted Vue Worker)

- **Current state (kept as-is)**: `deno/maieutics-output-client/protectedComponent.ts`, `componentWorker.ts`, `componentFetch.ts`, and `deno/maieutics-vscode/webview/componentChannel.ts` run untrusted compiled Vue code over a small, flat wire protocol (`mount`, `update`, `event`, `ping` with a 1500 ms watchdog, batched `dom` tuples, and a per-request `MessageChannel` transferring a native `ReadableStream` for `componentFetch`).
- **Trigger to adopt `actor-runtime`**: Revisit only when component scripts require richer bidirectional host capabilities beyond static `{ sessionId, theme }` context and `useFetch` (for example, live `ReactiveRef<T>` subscriptions or typed host/plugin action calls).
- **Remaining prerequisites before adoption**:
  - Wire the worker transport with `peerLimits` (already available in `actor-runtime`) and bind any quota or protocol violation to immediate `worker.terminate()`.
  - Keep custom codecs and `callbackCodec` disabled on the untrusted boundary.
  - Preserve the 1500 ms liveness watchdog and keep DOM mutations as batched tuple payloads rather than per-node actor references.

## 2. Sandboxed Plugin Page `iframe` (Host Page ↔ `/plugin-ui/{pluginId}/...`)

- **Current state**: Plugin UI pages render inside an opaque-origin `iframe` (`sandbox="allow-scripts"`, `Origin: null`) served from signed read-only `/plugin-ui/...` routes with no typed host bridge.
- **Deferred design**: After the `iframe` loads, the host page injects a private `MessagePort` via `postMessage`, and both ends run `createActorConnection(fromMessagePort(port, { peerLimits }))` so the host can expose a minimal capability-scoped actor (such as theme/session `ReactiveRef<T>` and explicitly permitted actions) without exposing bearer tokens, ambient cookies, or `Origin: null` write permissions.
- **Remaining prerequisites before adoption**:
  - Define the post-load `MessagePort` injection handshake and capability-scoped host actor surface.
  - Bind `MessagePort` and connection teardown strictly to plugin unmount, reload, and approval revocation.

## 3. Relayed Plugin Worker ↔ Frontend Channel (via Kestrel Frame Relay)

- **Current state**: Deno plugin workers and frontend views communicate indirectly through HTTP/SSE endpoints or tool/form invocations.
- **Deferred design**: Because both endpoints already run JS `actor-runtime`, a plugin worker can expose typed services or `ReactiveRef<T>` streams directly to its own frontend surface over a Kestrel binary WebSocket frame relay (`webSocketTransport(..., { peerLimits })`) without introducing a C# Actor runtime.
- **Remaining prerequisites before adoption**:
  - Enforce authentication, plugin identity binding, approval fingerprinting, and per-connection revocation and teardown inside the Kestrel relay.
  - Enforce frame size, message rate, and concurrent channel quotas at the Kestrel relay boundary in addition to endpoint `peerLimits`.
  - Define explicit manifest declaration and user-approval rules for plugin-exposed frontend actor endpoints.
