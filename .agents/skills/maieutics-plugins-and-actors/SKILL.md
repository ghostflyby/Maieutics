---
name: maieutics-plugins-and-actors
description: Use when changing Maieutics plugin manifests, permissions, approval fingerprints/leases, sandboxed plugin pages or components, Actor runtime transports, or Kestrel/Deno Actor relays across C# and Deno.
---

# Maieutics Plugins And Actor Boundaries

## Manifest, Permissions & Approval Leases

- `maieutics.json` is the sole declaration of plugin entrypoints, permissions, MCP configs, UI pages,
  and `frontendActors`. Exports never decide worker startup; never pick up undeclared files.
- Permission grants are positive-only and scoped by plugin identity, workspace, and approval
  fingerprint. Re-validate authorization when opening relays, mounting plugin pages, or switching
  workspaces.
- Plugin page iframes and Actor bridges must bind to an active authorization lease (confirming
  plugin identity, workspace, fingerprint, and signed page URL) before mounting; destroy the iframe
  and close all channels immediately on revocation, manifest drift, or workspace change.

## Actor Runtime & Wire Discipline

- Reuse `maieutics-plugin-sdk/actor-runtime` across workers, sandboxed iframes, and Kestrel relays.
  Never invent parallel RPC/postMessage protocols.
- Disable custom codecs and callbacks on untrusted/sandboxed boundaries (component workers, plugin
  pages, frontend Actor relays).
- Transmit binary payloads natively (`Uint8Array` / `ArrayBuffer` slices with isolated backing
  buffers, never `subarray()` views sharing larger buffers) — never Base64-encode binary frames.
- Keep Actor protocol semantics in JS endpoints; Kestrel performs auth, authorization, quota/size
  enforcement, and transparent binary frame forwarding.

## Backpressure, Quotas & Lifecycle

- Never silently drop Actor or relay frames (`BoundedChannelFullMode.Wait` with non-blocking
  `TryWrite` -> deterministic policy-violation close on saturation, never `DropWrite`).
- Register relay opening state before the first `await` so early frames and concurrent closes cannot
  race or leak ports/channel counts.
- Enforce connection-level traffic budgets across bidirectional requests, streams, and control frames
  without loosening untrusted peer limits.
- Guarantee idempotent cancellation and resource cleanup (HTTP readers, concurrency slots, remote
  iterators) whether cancellation occurs before stream start, during quota wait, or mid-read; never
  treat an aborted stream as normal EOF.

## Sandboxing & CSP

- Plugin pages run in sandboxed opaque-origin iframes over a private `MessagePort` and never receive
  `/v1/` bearer tokens or ambient host globals.
- Keep browser host CSP restrictive (`default-src 'none'`), allowing only the explicit `/plugin-ui/`
  frame source needed for plugin pages.
- Component workers stay network-denied and subject to watchdogs and bounded DOM batching.
