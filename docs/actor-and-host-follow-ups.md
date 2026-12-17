# Actor Runtime & Host Deferred Follow-Ups

This short note tracks the optional refinements intentionally deferred from the completed [Actor Runtime & Host Refactoring](archive/actor-and-host-refactoring.md). Untrusted and Kestrel-relayed JS Actor adoption boundaries remain tracked separately in [Deferred JS Actor Boundaries](deferred-js-actor-boundaries.md).

## 1. VS Code Webview Live State via `ReactiveRef<T>`

- **Current state**: Live conversation state (`profile`, `context`, `usage`, `plan`, `draft`) travels from the VS Code Extension Host to the Webview via typed Actor view callbacks over the trusted `postMessage` `createActorConnection`.
- **Deferred refinement**: Replace the per-field callback set with `actor-runtime`'s `ReactiveRef<T>` streams over the same connection so Webview state composes reactively without manual push handlers.
- **Constraints**: Bind subscription teardown strictly to view/session generation `AbortSignal`s, keep `binary_graph.ts` out of browser/Webview bundles, and never Base64-encode binary payloads inside reactive state snapshots.

## 2. Kestrel-Proxied Scoped Binary Attachment Uploads

- **Current state**: `maieutics-vscode` streams attachment bytes through `AttachmentUploadGateway`, a dedicated one-use loopback HTTP gateway with byte bounds and revocation, avoiding Base64-over-`postMessage`.
- **Deferred refinement**: Once plugin/frontend upload proxy routes are unified on Kestrel, retire the loopback gateway in favor of a scoped, single-use Kestrel binary upload endpoint.
- **Constraints**: Preserve native binary streaming (no Base64 in JSON or Actor frames), explicit size ceilings, single-use token revocation, and zero bearer-token leakage into Webview scripts.

## 3. Storage Pool & `actor-runtime/pool.ts` Alignment

- **Current state**: [storage_pool.ts](../deno/maieutics-plugin-host/storage_pool.ts) intentionally retains its own bounded worker router rather than adopting `actor-runtime/pool.ts`, because SQLite storage requires strict per-plugin worker affinity (one worker per database at a time) and explicit receipt acknowledgements to separate router-owned failures from worker-owned operations on crash.
- **Deferred refinement**: Revisit only if `actor-runtime/pool.ts` adds generic keyed-affinity routing and receipt/in-flight crash semantics without introducing Maieutics domain coupling into `actor-runtime/`.

## 4. Remaining `PluginHostManager` Read-Path & Surface Cleanup

- **Current state**: `PluginHostManager.cs` now delegates connections, capability dispatch, approval state, file watching/reloads, and contribution orchestration to dedicated coordinators, while two read paths still inspect `_descriptors` directly (`PluginHostManager.Views.cs` `UiForm` lookup and `PluginHostManager.SystemPrompts.cs` descriptor presence/enumeration checks) and `PluginHostManager.cs` still hosts discovery, process supervision, and host-config generation.
- **Deferred refinement**:
  - Route the remaining `Views.cs` and `SystemPrompts.cs` read paths through `ContributionCoordinator.ActiveDescriptors` so every contribution read observes the same reconciled snapshot.
  - Extract plugin discovery/materialization or process supervision out of `PluginHostManager.cs` only when upcoming plugin features (such as external agent adapters or distribution) require independent testing or ownership boundaries.
