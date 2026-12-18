# Actor Runtime & Host Follow-Ups

These contracts extend [Actor Runtime & Host Refactoring](actor-and-host-refactoring.md). Untrusted and relayed Actor connections are covered separately in [Deferred JS Actor Boundaries](../deferred-js-actor-boundaries.md).

## 1. VS Code Webview live state

The Webview subscribes to five readonly [reactive refs](../../deno/maieutics-vscode/liveState.ts) over the trusted Actor connection. Profile, context, usage, plan and draft have independent revisions. A slow consumer pulls the most recent state. Local editing takes precedence over delayed draft echoes. View cancellation releases watches and handles. Connection closure retires the underlying channels.

The SDK and Webview share the [ref protocol](../../deno/maieutics-plugin-sdk/ref_protocol.ts). Plugin peers retain the binary graph codec. Webview peers use a separate codec tag for bounded UTF-8 data records. The Webview bundle excludes the binary graph module. Attachments never enter these snapshots.

## 2. Scoped binary attachment uploads

The Extension Host obtains a grant through authenticated `POST /v1/agent/sessions/{sessionId}/uploads/{viewId}`. The view ID is a fresh UUID for each Webview generation. Only the Extension Host knows the frontend bearer. The Webview sends raw bytes to [Kestrel](../../Maieutics/Frontend/FrontendHost.Uploads.cs) using `POST /attachment-upload`, `Content-Type: application/octet-stream` and a single-use `X-Maieutics-Upload` header. Redirects and ambient credentials are disabled. Only VS Code Webview origins may use this route.

The server binds each grant to a session and view, admits at most 128 outstanding grants and eight simultaneous transfers, and consumes the grant before reading the body. Unused grants expire after 30 seconds. Each transfer has a two-minute deadline and a streaming limit of 24 MiB or the kernel ingest limit, whichever is smaller. Each upload carries a fresh `attempt` UUID on the authenticated issuance route. A matching `DELETE` cancels only that attempt, even if the grant response was lost. Authenticated `DELETE` without the attempt ID revokes the view’s unused grants and cancels its transfers. The Webview receives the content address.

## 3. Storage pool affinity and receipts

The [storage router](../../deno/maieutics-plugin-host/storage_pool.ts) uses the Actor runtime’s [keyed pool](../../deno/maieutics-plugin-sdk/actor-runtime/keyed_pool.ts). Each database has one worker. New keys grow the pool up to its limit and then use the least loaded member. A worker acknowledges a numeric receipt before executing an operation. The router can fail only unacknowledged calls when a member retires. Acknowledged operations remain subject to the calling realm’s bounded wait. Retirement releases the worker slot and its keys for reassignment.

## 4. Plugin discovery and contribution reads

[PluginDiscovery](../../Maieutics/Plugins/PluginDiscovery.cs) owns project initialization, local and built-in scanning, registry inputs, dependency validation and import merging. Discovery runs outside the host gates. The manager owns process supervision and publishes the resulting dependency order with the descriptor set under the state gate.

UI form lookup, system prompt provider discovery and built-in availability checks use the ordered `ContributionCoordinator.ActiveDescriptors` snapshot. Live approval and enablement checks withdraw a contribution immediately. A removed plugin becomes visible again when reconciliation republishes it.
