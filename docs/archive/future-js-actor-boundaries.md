# Future JS Actor Boundaries

This document records the untrusted-peer `actor-runtime` connection-limit architecture alongside the additional JS-to-JS bidirectional boundaries deferred outside [Actor Runtime & Host Refactoring](actor-and-host-refactoring.md). The untrusted-peer `peerLimits` transport and connection controls are implemented; the remaining deferred adoption boundaries are tracked in [Deferred JS Actor Boundaries](../deferred-js-actor-boundaries.md). Across all boundaries below, Base64-encoding binary byte streams inside JSON or text frames is forbidden—binary data must travel over native binary channels (structured-clone `ArrayBuffer`/`Uint8Array` or transferable `ReadableStream`, or binary WebSocket frames).

## Connection limits for untrusted peers

Set `peerLimits` when creating each transport, before either side sends its handshake. The [transport](../../deno/maieutics-plugin-sdk/actor-runtime/core/transport.ts) enforces admission even for frames that arrive before the connection is ready. Both endpoints must use the restricted codec set. Each endpoint chooses its own limits.

```ts
const transport = fromMessagePort(port, {
  peerLimits: {
    maxChannels: 16,
    maxFrameBytes: 512 * 1024,
    maxMessagesPerSecond: 128,
    maxConcurrentCalls: 4,
  },
});
const connection = createActorConnection(transport, { actors: { theme }, signal });
```

- The example values are illustrative. The host selects limits for each surface. Passing `peerLimits: {}` selects the frozen `DEFAULT_PEER_LIMITS` (64 channels, 512 KiB per frame, 128 messages per second, 8 concurrent calls). Partial overrides inherit the other defaults. Explicit limits must be positive safe integers. Omitting `peerLimits` preserves the trusted protocol, including callbacks.
- Actor surfaces, iterable streams and abort signals share the connection's channel capacity in both directions. An unclaimed mux open occupies capacity. A mux reference must follow its open frame. Each transferred native port must be claimed during delivery. A native port buffered before handler registration reserves a slot until delivery or teardown. Closing a channel returns its slot. Undelivered frames share a structural byte budget across the root and all mux channels of 4 MiB or one maximum frame, whichever is larger.
- The [inbound checks](../../deno/maieutics-plugin-sdk/actor-runtime/core/peer_limits.ts) count messages in one-second windows, including control frames. Two adjacent fixed windows can admit twice the configured count in a short burst at their boundary. Encoded messages are measured before decoding. Decoded frames have a separate structural byte budget using UTF-8 strings, key and value overhead, and the full backing buffer of typed views. Use plain records, dense arrays, scalar values and native binary buffers. The depth limit is 64. Structured clone itself runs before JavaScript receives the message, so the host still needs process isolation and a watchdog.
- Restricted connections support the built-in abort signal, iterable and error codecs. Native errors count their name, message, stack, nested cause and engine source locations against the frame budget. Location fields accept strings for `sourceURL` and `fileName`, and safe integers for `line`, `column`, `lineNumber` and `columnNumber`. Custom codecs and callbacks are forbidden. Exceeding a limit closes the connection. The host owns authorization, cancellation of running work and termination of the worker or page.

## 1. Protected Component Worker (Host Page ↔ Untrusted Vue Worker)

- **Current state (kept as-is)**: `deno/maieutics-output-client/protectedComponent.ts`, `componentWorker.ts`, `componentFetch.ts`, and `deno/maieutics-vscode/webview/componentChannel.ts` run untrusted compiled Vue code behind a thin, specialized wire protocol: 4 host operations (`mount`, `update`, `event`, `ping` with a 1500 ms watchdog), batched DOM tuple commands (`dom`), and a 95-line `componentFetch` helper that transfers a native `ReadableStream` over a per-request `MessageChannel`.
- **Why it stays unchanged for now**: The protocol surface is small and flat, making strict host-side anti-DoS enforcement (128 messages per turn, 4096 nodes, 1 MB text, 512 KB command batch, 4 concurrent fetches, 8 MiB body limit, immediate `worker.terminate()` on any violation) straightforward to audit.
- **Trigger to adopt `actor-runtime`**: Revisit only when components require richer bidirectional host capabilities beyond static `{ sessionId, theme }` context and `useFetch` (for example, live `ReactiveRef<T>` subscriptions or typed host/plugin action calls).
- **Prerequisites before adoption**:
  - Apply the [connection limits](#connection-limits-for-untrusted-peers) to the worker transport and terminate the worker on a quota violation.
  - Disable arbitrary `callbackCodec` registration from the untrusted peer (keep only bounded `abortSignalCodec`, `iterableCodec`, and `errorCodec` as needed, with codec-spawned sub-channels charged against the same connection quota).
  - Preserve the 1500 ms liveness watchdog and keep DOM mutations as batched tuple payloads rather than per-node actor references.

## 2. Sandboxed Plugin Page `iframe` (Host Page ↔ `/plugin-ui/{pluginId}/...`)

- **Current state**: Plugin UI pages render inside an opaque-origin `iframe` (`sandbox="allow-scripts"`, `Origin: null`) backed by signed read-only `/plugin-ui/...` routes with no typed host bridge.
- **Reserved Actor design**: After the `iframe` loads, the host page injects a private `MessagePort` via `postMessage`, and both ends run `createActorConnection(fromMessagePort(port))`. The host exposes only a minimal, capability-scoped actor (such as theme/session `ReactiveRef<T>` and explicitly permitted actions).
- **Security benefit**: Delivers strongly typed bidirectional capabilities to plugin pages without exposing bearer tokens, ambient cookies, or `Origin: null` write permissions.
- **Prerequisites before adoption**: Apply the same untrusted-peer connection quotas as the component worker — explicitly accounting for native `MessageChannel`/`MessagePort` sub-channels created by `fromMessagePort` and codecs alongside `__mux` sub-channels — and bind port teardown strictly to plugin unmount, reload, and approval revocation.

## 3. Relayed Plugin Worker ↔ Frontend Channel (via Kestrel Frame Relay)

- **Current state**: Deno plugin workers and frontend views communicate only indirectly through HTTP/SSE endpoints or tool/form invocations.
- **Reserved Actor design**: Because both endpoints already run JS `actor-runtime`, a plugin worker can expose typed services or `ReactiveRef<T>` streams directly to its own frontend surface over a Kestrel binary WebSocket frame relay (carrying binary payloads on native binary frames rather than Base64-in-JSON)—without introducing a C# Actor runtime.
- **Prerequisites before adoption**:
  - Enforce authentication, plugin identity binding, approval fingerprinting, and per-connection revocation/teardown inside the Kestrel relay.
  - Enforce frame size, message rate, and concurrent channel quotas at the relay boundary.
  - Define explicit manifest declaration and approval rules for plugin-exposed frontend actor endpoints.
