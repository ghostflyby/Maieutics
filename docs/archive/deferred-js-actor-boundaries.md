# Deferred JS Actor Boundaries

> **Status: Implemented and archived.** All three untrusted and Kestrel-relayed JS-to-JS `actor-runtime` adoption boundaries tracked in this note are implemented. See the [Plugin API reference](../guides/plugin-api.md) and [Rendering replies](../guides/rendering.md) for current contracts.

This note tracked the untrusted and Kestrel-relayed JS-to-JS `actor-runtime` adoption boundaries originally deferred after implementing the untrusted-peer `peerLimits` transport and connection controls recorded in [Future JS Actor Boundaries](future-js-actor-boundaries.md).

Across every boundary below, Base64-encoding binary byte streams inside JSON or text frames remains forbidden—binary payloads travel over native binary channels (structured-clone `ArrayBuffer`/`Uint8Array`, `AsyncIterable<Uint8Array>`, or binary WebSocket frames).

## 1. Protected Component Worker (Host Page ↔ Untrusted Vue Worker)

- **Implemented architecture**: `deno/maieutics-output-client/componentProtocol.ts`, `protectedComponent.ts`, `componentWorker.ts`, `componentFetch.ts`, and `deno/maieutics-vscode/webview/componentChannel.ts` run untrusted compiled Vue code over `createActorConnection(fromMessagePort(..., { peerLimits: COMPONENT_PEER_LIMITS }))` with custom codecs and `callbackCodec` disabled.
- **Preserved invariants**:
  - Any `peerLimits` quota or protocol violation (including unknown root frames on restricted connections) closes the connection and triggers immediate `worker.terminate()`.
  - The 1500 ms liveness watchdog (`ping` heartbeat + call deadline) and batched DOM tuple commands (`host.dom`) with host-side anti-DoS validation are preserved.
  - `componentFetch` streams both request and response bodies as native `Uint8Array` chunks (`slice()` copies, 8 MiB ceiling) via built-in `iterableCodec` and `abortSignalCodec` with zero Base64 encoding.
  - Both Web (`deno/maieutics-web/presentation.ts`) and VS Code (`deno/maieutics-vscode/webview/conversation.ts`) wire live host theme observation into `usePresenter().state` (`host.subscribeState`) alongside typed host actions (`emitAction` / `host.action`).

## 2. Sandboxed Plugin Page `iframe` (Host Page ↔ `/plugin-ui/{pluginId}/...`)

- **Implemented architecture**: `deno/maieutics-plugin-sdk/page_bridge.ts` (re-exported from `@maieutics/plugin-sdk/ui`), `deno/maieutics-output-client/pluginPageBridge.ts`, `deno/maieutics-web/components/PluginPageHost.vue` (mounted once from `ManagementPanel.vue`), `Maieutics/Frontend/BrowserFrontend.cs` (`frame-src http://127.0.0.1:{port}/plugin-ui/`), and `GET /v1/plugins/{pluginId}/page-lease` (SSE) implement the post-load `MessagePort` injection handshake (`maieutics:plugin-page-init`) into opaque-origin `sandbox="allow-scripts"` (`Origin: null`) iframes without `allow-same-origin`.
- **Preserved invariants**:
  - Both ends run `createActorConnection(fromMessagePort(port, { peerLimits: PLUGIN_PAGE_PEER_LIMITS }))` with custom codecs and callbacks disabled.
  - The host exposes only a minimal capability-scoped actor: live theme/session state (`getState` / `subscribeState`) and deny-by-default explicitly permitted actions (`invokeAction`), with zero bearer tokens, ambient cookies, or `Origin: null` write permissions.
  - Every `load` rotates to a fresh `MessageChannel`; unmount, reload, workspace change, and local or external approval revocation (`%plugin revoke` / manifest change via `page-lease`) immediately send `{ type: "dispose" }`, close connections/ports, and blank `iframe.src = "about:blank"`.

## 3. Relayed Plugin Worker ↔ Frontend Channel (via Kestrel Frame Relay)

- **Implemented architecture**:
  - **Manifest & approval**: `Maieutics/Plugins/PluginManifest.cs` (`frontendActors`) and `Maieutics/Plugins/PluginDeclarationFingerprint.cs` require explicit manifest declaration (max 16 endpoints, validated worker and JS actor export names), surface endpoints in `%plugin review`, and include them in the approval fingerprint.
  - **Kestrel binary relay**: `Maieutics/Frontend/FrontendPluginActorRelay.cs`, `Maieutics/Plugins/PluginHostManager.FrontendActors.cs`, and `Maieutics/Plugins/ActorWireProtocol.cs` expose `GET /v1/plugins/{pluginId}/actors/{endpointName}/ws` under frontend authentication and forward opaque binary Actor frames verbatim (`host.actorRelayOpen`, `host.actorRelayFrame`, `host.actorRelayClose`) without a C# Actor runtime or Base64 encoding.
  - **Boundary quotas & revocation**: Kestrel enforces binary-only WebSocket frames (`PolicyViolation` on text), 512 KiB max frame size (`MessageTooBig`), 128 frames/sec rate limit (`PolicyViolation`), 64-frame bounded outbound backpressure (`PolicyViolation`), and per-plugin (8) / global (32) concurrent relay quotas (`429 relay_quota_exceeded`), plus deterministic per-connection teardown on approval revocation, manifest change, disablement, worker stop/reload, or host detach.
  - **Deno host, worker & frontend client**: `deno/maieutics-plugin-host/host.ts`, `mod.ts`, `deno/maieutics-plugin-sdk/worker_init.ts`, `deno/maieutics-output-client/pluginActorRelay.ts`, `deno/maieutics-web/transport.ts`, and `deno/maieutics-vscode/client.ts` wire `webSocketTransport` / `messageTransport` with `createBinaryGraphCodec()` and `DEFAULT_PEER_LIMITS` end-to-end.
