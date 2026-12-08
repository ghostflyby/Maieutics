# ADR 0059: Shared Presentation and Owned Browser Component Workers

Status: Implemented

Date: 2026-12-03

Related: ADR 0047/0048 (authored output), ADR 0054 (form attachments), ADR 0058 (browser host).

## Context

The browser and VS Code shared history/composer and low-level rendering, but separately selected
presentation types. The browser's offline-only selection discarded assistant and MIME capabilities,
so valid VitePress, math, Mermaid, components and live forms were not connected. Shared controls alone
did not establish presentation parity. Executing authored code in the browser's credential-bearing
page would also let an infinite component handler block Stop.

## Decision

1. `maieutics-output-client` owns conversation presentation selection, the render request bridge,
   render response validation, bounded binary comm transport and form-state attachment logic.
   VS Code compatibility entrypoints re-export these implementations. Hosts provide addressed
   transport, clipboard, binary resources and component execution capabilities.
2. The live browser uses the existing authenticated render endpoints and canonical presentation
   descriptors. Offline snapshots stay passive and never acquire a compiler, comm or execution
   capability from file-authored markers. Compiler failures retain readable source and diagnostics;
   transport failures offer local rendering retry without submitting an Agent turn.
3. Authored browser Vue logic runs in an owned module Worker with a bundled pinned Vue custom
   renderer, never in the page realm. Main-page CSP prohibits eval. The worker asset has a separate
   CSP permitting its compiled factories and setting `connect-src 'none'` and `worker-src 'none'`.
   Neither credentials nor unrestricted fetch/plugin capabilities enter the worker. Existing
   compiler provenance and source validation remain necessary. Other worker APIs, including origin
   storage and channels, require separate cross-browser verification.
4. The host applies a positive DOM/attribute/event allowlist to version-one DOM commands. Authored
   HTML is parsed inertly and copied through the same policy. URLs, CSS, node allocation, text,
   messages, event requests and mounting capacity are bounded. Content is clipped and contained
   inside its output region. Unsupported DOM capabilities fail locally to readable SSR rather
   than executing in the page as a fallback. SSR is not a grant of trust.
5. A session owns at most eight workers. Every operation has a host-owned 1.5-second deadline;
   heartbeat probes run every second. Failure terminates the worker directly and restores static
   content with an explicit retry. A generation fence discards retired replies. Row disposal
   terminates its worker; content revisions preserve a compatible progressive setup scope. Stop
   and transport pumps remain outside authored execution. These controls do not promise an OS
   memory quota for arbitrary JavaScript allocations inside the browser engine.
6. The worker surface supports Vue reactive rendering, events, standard data input models and
   progressive template updates. It does not provide browser DOM objects, layout measurement,
   arbitrary browser libraries, plugin fetch, teleport or native IDE authority. Data-only forms
   use the shared trusted renderer and addressed comm plane. An explicit resume fails on a replay
   gap. A fresh attachment can restore individual forms with a retained `open` baseline. Forms
   missing that baseline stay read-only.
7. Binary objects use authenticated streams and a bounded reference-counted Blob cache. URLs are
   never authenticated remote links or base64 payloads. Row retirement releases its leases;
   cache eviction/disposal revokes URLs. Native downloads use the cache's own Blob links.
   Unsupported/oversized objects retain metadata.

## Verification and consequences

The presentation browser conformance runs the actual output compiler, a production-policy worker
and native binary comm/object endpoints. It checks rich content, progressive state, input models,
network denial, busy-handler termination, diagnostics/retry, forms, snapshots and resource cleanup.
The normal browser suite separately checks independent mounts, session settings and shell behavior;
shared bridge/client tests protect VS Code compatibility. Executable tests distinguish the worker
and page CSPs. The new worker is an embedded allowlisted static asset, not an extra server or process.

Full browser DOM compatibility and native surfaces remain separate design work. This decision
supersedes ADR 0058's original passive-only capability restriction; its bootstrap and API
credentials policy is unchanged.
