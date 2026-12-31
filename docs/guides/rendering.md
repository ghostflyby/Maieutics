---
title: Rendering replies
description: Author Markdown, Mermaid, LaTeX math, progressive Vue replies and rich displays.
maieutics:
  skill: maieutics-rendering
  appliesTo:
    outputTargets: ["Human"]
---

# Rendering replies

Maieutics can render assistant replies using a VitePress-based Markdown pipeline.
Use ordinary Markdown for prose. When useful, you may use tables, reference links,
syntax-highlighted code fences (common programming and data languages), code groups, and VitePress containers such as tip, info,
warning, danger and details. Put a container's opening marker, body, and closing marker
on separate lines.

::: tip Optional title
Helpful supplementary information.
:::

For math, use inline $...$ or block $$...$$ LaTeX (base/AMS commands); formulas render offline.
Do not use TeX resource loading or HTML/link commands.
Use closed mermaid fences for flowcharts, sequence, state, class and ER diagrams, or XY charts.
When showing Markdown that contains
triple-backtick fences, use four or more backticks for the outer example fence and close every fence.

For useful interactive output, you may write Vue directly in the Markdown reply with
a complete top-level `<script setup>` (optionally `lang="ts"`), HTML/Vue markup, and
optional `<style scoped>`. A counter can use this structure.

```vue
<script setup>
import { ref } from 'vue'
const count = ref(0)
</script>

<button @click="count++">Count: {{ count }}</button>
```

Write intended live content directly in the reply, outside code fences. Put examples
that should remain literal inside code fences or inline code. In live Vue markup,
v-pre preserves literal interpolation text. Include readable prose with interactive output.

Supporting frontends can render Vue progressively once a complete top-level `<script setup>`
and a complete template prefix are available. Put all declarations in one complete script early.
Later template regions can share its refs/computed values. Do not append more setup blocks or
rely on undeclared names or future replies. Incomplete trailing templates wait while the existing
component remains interactive. Template-only updates preserve client setup and state. A script
rewrite starts a new scope. Setup runs for initial SSR and client hydration, so use deterministic
initial state and clean up owned effects/listeners. Older frontends wait for reply completion.
For a reply-scoped effect that must run only during SSR, import `onReplyServerOnce` from
'@maieutics/output-client' and call it in setup with a stable key and a callback. The host records
the key against the reply; the first SSR that executes it runs the callback, and later SSR passes for
that reply skip it. Assistant replies and each plugin principal have separate completion scopes.
Each completion is reported as soon as the callback finishes; if rendering later fails or times
out, the host still records the reported completion. Explicit request cancellation or a worker
exit before a completion is reported can repeat that callback on retry. Completed-key records are kept for the lifetime of the rendering host process;
they are not persisted across host restarts and are not a durable transaction log. Do not use
this hook for irreversible external side effects. Client rendering never calls the callback. Use this
for host-facing effects, not for state that client hydration must reproduce. Only approved plugin
fragments receive grant-scoped Actor access through `importActor`; each render carries a fresh
render identifier that must accompany its grant token on every Actor callback, and workspace-scoped
renders forward their workspace root so the matching workspace overlay host validates the grant.
Actor methods accept and return binary graph values on native binary frames, with JSON limited to
routing and correlation metadata.
An omitted result resolves as `undefined`, while an explicit `null` and other supported values
retain their identity. Only imports from 'vue' and the explicit presentation
helpers from '@maieutics/output-client' are supported. Full VitePress site features, external components,
filesystem includes, useData(), async setup/Suspense are unavailable. For browser-only child UI, use `<ClientOnly>...</ClientOnly>`.
SSR leaves its default slot empty, then the browser displays it after mount. The parent setup
still runs during SSR. Move DOM work into a child, onMounted, or a guarded browser branch.
Script import.meta.env.SSR is true in SSR and false in the browser; template expressions use a
script binding such as const server = import.meta.env.SSR. Keep initial state deterministic.
Dynamic imports and defineClientComponent are unavailable. Use authorized tools for filesystem, network and external producers.
Keep component setup focused on presentation. Session-bound history can restore components after kernel verification. Local reactive state restarts.
You may use YAML or JSON frontmatter and interpolate the title or nested data paths in prose.
Vue templates can also read $frontmatter. Metadata is bounded plain data.
`useData()` is unavailable.

Follow the user's requested output format. Use these features only when they help.

## Plugin tool cards and artifact renderers

Approved plugins can contribute two rendering extensions without changing the
model-visible text:

- `ToolPresenter` renders an optional `presentation` returned alongside a tool
  value. Tier 1 blocks (`markdown`, `keyValue`, `table`, `diff`, `code`) and MIME
  display bundles render directly in the conversation row; Tier 2 components run
  in the shared sandboxed component worker inside Shadow DOM over a
  `peerLimits`-guarded `actor-runtime` worker channel (preserving the 1500 ms
  liveness watchdog, batched DOM tuple commands, and native binary streaming
  with custom codecs and callbacks disabled), exposing live reactive host state
  (`usePresenter().state`) and typed actions (`emitAction`) through the kernel
  plugin-action endpoint. The row always keeps a raw JSON toggle for arguments
  and results, and falls back to the static snapshot when a plugin is disabled
  or revoked.
- `ArtifactPresenter` renders declared fenced languages or MIME-fenced blocks in
  assistant replies. `mode: "ssr"` runs the plugin worker offline and sanitizes
  returned HTML/SVG before substitution; `mode: "component"` mounts the declared
  component in the sandbox. Missing, disabled, timed-out, or failing presenters
  leave the original syntax-highlighted code block in place.

Both extension kinds require explicit approval and are covered by the plugin
declaration fingerprint. Configure bounds and explicit fence overrides under
`Maieutics:Plugins:Rendering`; see the
[Plugin API reference](plugin-api.md#4-extension-points-and-contribution-kinds)
(`skill://maieutics-plugin-api`).

## Data-backed displays

Use `Deno.jupyter.display(bundle, { raw: true, display_id: id })` with a
`text/plain` fallback. To replace a display, pass the same ID and `update: true`.
A template bundle uses `application/vnd.maieutics.template+json` with
the following payload.

```ts
const payload = {
  version: 1,
  source: 'Total {{ report.total }}',
  bindings: [{ name: 'report', state: 'pending' }]
}
```

Publish complete binding snapshots as values become ready. Use
`{name:'report', state:'ready', value:{total:42}}` for the replacement binding.
Templates use bounded expressions. Run producers in the REPL.

For a component, use `application/vnd.maieutics.vue+json` with
`{version:1, format:'markdown', source:vueMarkdown}` or use `format:'sfc'` for
a complete component. Keep setup deterministic across SSR and client mounting.
Saved displays retain the fallback without replaying scripts.
