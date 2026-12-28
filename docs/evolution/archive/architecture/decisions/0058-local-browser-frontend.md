# ADR 0058: Local Browser Frontend and One-Use Authorization

Status: Implemented

Date: 2026-12-01

Related: ADR 0023 (frontend protocol), ADR 0032 (provenance), ADR 0047/0048 (authored output),
ADR 0057 (requests and output targets).

## Context

The reusable conversation components have a VS Code host and a fixture page, but neither provides
a browser application connected to a real kernel. A browser cannot automatically read an extension's
private discovery file, inherit IDE authority or put an Authorization header on page navigation.

## Decision

1. `maieutics --web` enables bundled `/ui/` assets on the existing loopback frontend listener.
   There is no second HTTP server, UI child, CDN or runtime package download. The CLI prints a link;
   it does not bypass process policy by starting a browser through a separate launch path.
2. Public static assets contain no process credentials or session data. They are separate from the
   existing bearer-gated `/v1` operation group. Resource names are an allowlist, never filesystem
   paths. CSP prohibits framing and page script eval; requests use no referrer. ADR 0059 subsequently adds
   separately governed, network-denied component workers.
3. A 256-bit, five-minute, single-use process grant travels in the launch URL fragment. The page
   removes it before asynchronous work, then posts `{version:1,grant}` to `/ui/bootstrap`. Redemption
   requires the frontend port, exact Host/Origin, a 1 KiB body bound, attempt budget and constant-time
   digest comparison. Atomic consumption has one winner; issuing a new link replaces the prior grant.
4. Redemption returns the existing discovery shape. All `/v1` operations retain their bearer gate;
   browser WebSockets use the existing query-token exception. In browser mode, requests carrying
   Origin must match the exact launched origin. Native bearer clients without Origin keep working.
   The browser never announces IDE capabilities.
5. Credentials stay in the transport, outside component props, rendered data and persistent storage.
   A refresh/new tab requires authorization. Browser mode creates an owner-only discovery file when
   no path was supplied, prints its path and retires it on shutdown. Explicit selection of that file
   reconnects the existing process without a restart; a foreign discovery origin is rejected.
6. The one-use launch link is deliberate local credential delivery, not an ILogger diagnostic.
   Do not copy that terminal line to shared diagnostic sinks. Bearers, grants and complete WebSocket
   URLs never enter application error logs. Closing a page releases observers, not accepted runs.
7. `deno/maieutics-web` composes independently exported regions over the existing conversation core
   and shared output client. Regions have explicit bindings, shallow semantic roots, owned mount
   lifetimes and one inherited `--mui-*` theme. No router, sibling DOM or connection singleton is
   required to use an individual component.
8. Keep session observers, socket queues and retained presentation bounded. Projection snapshots and
   run/request/queue events have distinct identities/cursors. Reconnect installs current snapshots
   without replaying mutations. Unknown admission retains the draft and requires explicit user
   reconciliation. Queue execution and request settlement remain server-owned.
   A top-level `run.started` retains its identity when `runActive` is false during completed replay;
   replay for an older root cannot contaminate a newer active projection's child reports. A command's
   returned `sessionId` repins the page only if the caller has not navigated elsewhere. Newer routes,
   including local snapshots, supersede outstanding session reads.

## Consequences and verification

This adds a browser authorization entry, not another identity model for existing frontend APIs.
Public application code grants no session authority. The mode is a local attach client, not a remote
multi-user service. ADR 0059 subsequently connects shared rich rendering, protected Vue workers and live data-only
forms. Human questions still use the existing scoped schema/answer contract.

Verification covers assets, bearer preservation, wrong Host/Origin, expiry, concurrent replay and
payload limits; bounded transport; standalone mounts/global style overrides; typed answers; queueing;
reconnect and uncertain admission. Real Chromium tests use deterministic local protocol services.
A real kernel plus local fake provider exercises the browser without VS Code or external models.
Executable tests, NativeAOT publish and published-process smoke remain required.

Build ownership: MSBuild generates the resource set in ignored `dist/` directories before
embedding it. Generated bundles and copied assets are not repository inputs.
