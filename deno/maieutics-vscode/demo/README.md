# Rendering examples

Open `ssr.maieuticsnb` in VS Code with the Maieutics extension to see saved Markdown in the
read-only conversation editor. `template.maieuticsnb` shows frozen pending and ready display values.
Both files open offline.

Open a live Maieutics conversation to exercise kernel-rendered VitePress content and Vue.
Real-editor conformance covers the conversation rendering bridge and saved files.

```sh
deno task --config deno/maieutics-vscode/deno.json build:media
deno task --config deno/maieutics-vscode/deno.json test:vscode
```

## Template interpolation and producer updates

To publish a live value, run this code through the explicitly selected `repl_execute` tool. It uses
the existing authorized REPL and display update channel; rendering never evaluates the producer.

```ts
const templateMime = "application/vnd.maieutics.template+json";
const templateSource =
  "## Report {#report}\n\nTotal {{ report.total.toFixed(2) }}\n\nLater independent prose.";
const templateId = "report-demo";
const publishTemplate = async (binding, update = false) => {
  await Deno.jupyter.display({
    [templateMime]: { version: 1, source: templateSource, sourceSealed: true, bindings: [binding] },
    "text/plain": binding.state === "ready"
      ? `Total ${binding.value.total}`
      : `Report: ${binding.state}`,
  }, { raw: true, display_id: templateId, update });
};
await publishTemplate({ name: "report", state: "pending" });
try {
  // Replace this data-producing operation with your authorized calculation or resource request.
  const report = await Promise.resolve({ total: 42 });
  await publishTemplate({ name: "report", state: "ready", value: report }, true);
} catch (error) {
  await publishTemplate({
    name: "report",
    state: error instanceof Error && error.name === "AbortError" ? "cancelled" : "failed",
  }, true);
  throw error;
}
```

Every update contains all bindings, not a partial merge. No fixed delay is needed. A fast producer
may be coalesced directly to ready by the presentation bridge. `undefined:true` without `value`
represents ready undefined; `pending` never substitutes for it and never selects a fallback branch.
Arbitrary scripts, function calls, directives and SFC execution are not enabled by template MIME.
Numeric `.toFixed()` is the initial explicit pure formatting operation.

The live VS Code suite also verifies this MIME through the production notebook serializer, applies a
binding-only update through the actual kernel, and checks that later independent prose remains. The
protocol remains a full-snapshot API; automatic subscriptions, cancellation settlement and local DOM
patching require the later document runtime.

## Live Vue counter

Use the explicitly selected `repl_execute` display API to publish the following live component. A
model can use the same producer pattern. Completed live assistant replies also support direct
Vue-in-Markdown through the default path described below; streaming/restored replies remain passive.
Rebuild both the executable and extension assets (`deno task build:media` as well as
`deno task build`) for this lane.

```ts
await Deno.jupyter.display({
  "application/vnd.maieutics.vue+json": {
    version: 1,
    format: "markdown",
    source: `<script setup lang="ts">
import { ref } from 'vue'
const count = ref<number>(0)
</script>

# Counter

<button class="counter" @click="count++">Count: {{ count }}</button>

::: tip
The button updates the hydrated Vue component locally.
:::

<style scoped>
.counter { padding: 6px 14px; border: 1px solid currentColor; border-radius: 8px; cursor: pointer; }
</style>`,
  },
  "text/plain": "Interactive Vue counter (live output only).",
}, { raw: true, display_id: "vue-counter-demo" });
```

Expect initial count 0 from kernel SSR, then 1 after clicking. The official Vue compiler handles
script setup, TypeScript, template interpolation, event handlers and scoped CSS. Only `vue` imports
are supported; setup must have deterministic initial state because SSR and hydration both run it.
External operations should run in the REPL and publish new snapshots. Changing the displayed source
resets client state and unmounts the old app when the replacement is ready. Identical redelivery
preserves client state; while SSR is pending, the existing app stays visible and interactive. Use
`format:"sfc"` with a complete `<template>` block for ordinary Vue SFC input. Async setup/Suspense
and external resources are not verified.

This MIME intentionally cannot be a frozen executable demo: notebook saving and reading remove its
source and retain the plain-text fallback. Reopening runs no component; redisplay from a live
producer. The live-kernel VS Code suite checks the real notebook MIME route, SSR, click/reactive
updates, scoped CSS and replacement/disposal cleanup. Revisioned source patches and automatic late
producer binding remain later work.

## Direct live assistant counter

With `rendering.assistantVersion:1`, a model can output Vue-in-Markdown directly in its answer;
`vue-counter.md` is a complete authoring example. Script/setup, markup and scoped styles must be
outside code fences. Fenced Vue remains an example. The controller waits for successful run
completion before selecting interactive rendering; partial/failed/cancelled replies remain passive.
No REPL call is needed for this self-contained component. External data producers still use the
explicit tools.

After rebuilding/updating both kernel and extension, reload the window and restart the kernel. A
fresh completed reply should show real buttons, initial zero, computed disabled decrement/reset and
reactive conditional hints. Source frontmatter is omitted; common VitePress color variables follow
the host theme. Opening `vue-counter.md` as an ordinary Markdown file or restoring a saved notebook
does not execute it. Notebook saving preserves answer source, then reopening uses passive rendering;
a new explicit live run/replay can recreate component state. This is not automatic execution of
saved code or progressive evaluation of partial scripts.
