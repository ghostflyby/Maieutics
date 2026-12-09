# Browser frontend wiring audit

Scope: complete the independently usable browser frontend over the existing kernel contracts.
Native IDE integration, new provider behavior and native windows remain outside this browser host.
Shared presentation semantics must have one implementation; transports and execution isolation are
host capabilities rather than alternate renderers.

| Surface | Observed gap | Acceptance |
| --- | --- | --- |
| Presentation selection | Browser discarded assistant/MIME metadata and used an offline-only host. | Shared interpretation with VS Code; authenticated Markdown/template/assistant compilation; visible failures and retry. |
| Markdown | Missing VitePress fences, code groups, containers, math and Mermaid. | Real compiled output, scoped styles, code copy and local navigation; incomplete output remains readable. |
| Components | No protected browser execution surface. | Compiled code runs only in an owned network-denied worker; bounded DOM operations, execution deadlines, explicit termination and no credentials. |
| Forms | Missing form-state and event connection. | Shared data-only form renderer connected to the addressed binary comm plane, including restoration and deterministic release. |
| Rich media | MIME output fell back to text and live images were only collected in the inspector. | Bounded binary image presentation, owned object URLs, useful fallback and download. |
| Lifecycle | Rendering and form lifetimes were not attached to browser session generations. | Late replies, reconnect, navigation, recycling and disposal cannot resurrect retired output or block Stop. |
| Session state | Effective profile/settings and run errors require a complete round trip. | Read back authoritative settings and profile; preserve typed expected errors and run identity. |
| Shell | Open/recent grouping, language and reduced-motion preferences were incomplete. | Independent components, explicit bindings, shared style tokens and nonsensitive preferences. |
| Snapshots | Must remain independent of live execution and credentials. | Passive offline presentation and source export; no implicit component execution. |

Implemented in this change. The shared selector, render bridge, validation, comm transport and
form state now live in `maieutics-output-client`; VS Code retains compatibility entrypoints. The
browser supplies private authenticated transport, bounded binary resources and an owned
network-denied worker adapter (ADR 0059). Rendering retry never resubmits an Agent turn. Form MIME
replacement removes its old shadow root; progressive content retains its component setup; image
leases survive content revisions and all URLs are revoked on eviction/disposal. Live form controls inherit global accent/radius/spacing
tokens through their shadow boundary. Profile settings
are confirmed by addressed metadata readback, including a session-scoped fork override.

Evidence on macOS arm64, 2026-12-03:

- Browser application suite: 13 scenarios, including independent localized mounts, profile readback,
  language/motion preferences, draft retention, reconnect and cancel races.
- Rich presentation suite: 13 actual-compiler scenarios in Chromium, with the original 12 also
  completed in Safari, including
  VitePress/math/Mermaid, worker input/progressive state, denied network, busy-handler termination,
  diagnostics/retry, native binary image/form transport, cache cleanup and passive snapshot markers.
- Shared output client: 9 browser scenarios; VS Code unit suite: 256; output-client unit suite: 40; 2 additional form-recovery regressions passed separately.
- Browser transport/comm unit tests: 8, including incomplete replay, bounded queue order and abort.
- Full .NET acceptance: 1771 passed, 13 platform-specific skips; zero-warning build; osx-arm64
  NativeAOT publish; 17 published-process smoke tests passed. The added metadata compatibility
  fixture passed separately after that full run.

Safari's first manual run timed out restoring a form baseline; a fresh run completed all 12
scenarios without a functional change between those runs. This remains an unresolved intermittent
observation, not evidence of a Safari-specific fix. Failure diagnostics now include the bounded
form state/notice context in the isolated fixture. This audit does not claim physical trackpad,
IME/mobile coverage, Linux/Windows publication or remote CI results for this worktree.

Intentional boundaries: offline files cannot execute stored source; DOM/layout-dependent authored
libraries, plugin HTTP capabilities, native IDE/windows, generic form checkpoints, durable
presentation journals and cross-view editing do not gain invented browser implementations. These
remain separate design stages. A passing generic component mount is not backend wiring evidence.

Review correction: restored the offline snapshot's localized `h1`, removed a duplicated `await`,
completed four transport-error translations and corrected the shared-code ownership description.
Controlled component-mount tests reproduce the original append cancellation before the fix, then
verify pending append/seal retention, latest-template delivery, rewrite/disposal cancellation and
recovery after a superseded mount fails. The offline snapshot browser scenario now asserts its
English semantic heading. Rebuilt browser and VS Code assets accompany these source corrections.
