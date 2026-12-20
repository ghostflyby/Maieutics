import {
  assert,
  assertEquals,
  assertRejects,
  assertStringIncludes,
  assertThrows,
} from "@std/assert";
import { compileVueComponent, VueComponentError } from "./vueComponent.ts";
import { renderVueComponent, VueWorkerPool } from "./vueSsr.ts";
import {
  decodeActorArguments,
  encodeActorResultGraph,
} from "../maieutics-plugin-sdk/actor_values.ts";

export const CounterSfc = `<script setup lang="ts">
import { ref } from 'vue';
const count = ref<number>(0);
</script>
<template><button class="counter-btn" @click="count++">Count</button><span class="counter-display">{{ count }}</span></template>
<style scoped>.counter-btn { padding: 6px 14px; color: red; }</style>`;

Deno.test("Vue Fetch import is explicit and SSR cannot acquire a plugin HTTP transport", async () => {
  const component = compileVueComponent(
    "http",
    `<script setup>
    import { useFetch as usePluginFetch } from '@maieutics/output-client';
    import {onMounted} from 'vue';
    const fetch = usePluginFetch();
    onMounted(() => fetch('/api/items'));
    </script><template><p>Client HTTP</p></template>`,
  );
  assertStringIncludes(await renderVueComponent(component), ">Client HTTP</p>");
  const denied = compileVueComponent(
    "httpdenied",
    `<script setup>
    import {useFetch} from '@maieutics/output-client';
    let denied = false;
    try { await useFetch()('/api/items'); } catch(error) { denied = error.message === 'plugin_fetch_unavailable'; }
    </script><template><p>{{denied}}</p></template>`,
  );
  assertStringIncludes(await renderVueComponent(denied), ">true</p>");
  assertThrows(() =>
    compileVueComponent(
      "badhttp",
      `<script setup>
    import {createPluginHttpClient} from '@maieutics/output-client';
    </script><template/>`,
    ), VueComponentError);
});

Deno.test("official Vue compilers preserve setup, TS, events and scoped CSS", () => {
  const component = compileVueComponent("counter", CounterSfc);
  assertStringIncludes(component.code, 'Vue["ref"]');
  assertStringIncludes(component.css, "[data-v-counter]");
  assertEquals(compileVueComponent("counter", CounterSfc), component);
  assertThrows(
    () => compileVueComponent("bad", '<script setup>import x from "node:fs"</script><template/>'),
    VueComponentError,
  );
  assertThrows(
    () =>
      compileVueComponent(
        "bad",
        '<script setup>import("https://example.test/x")</script><template/>',
      ),
    VueComponentError,
  );
  assertThrows(() => compileVueComponent("bad", "<script setup>const x = "), VueComponentError);
});

Deno.test("isolated worker renders the actual Vue counter without filesystem or network permissions", async () => {
  const result = await renderVueComponent(compileVueComponent("counter", CounterSfc));
  assertStringIncludes(result, "data-v-counter");
  assertStringIncludes(result, ">0</span>");
  assertStringIncludes(result, "counter-btn");
  for (
    const source of [
      'Deno.readTextFileSync("/etc/passwd")',
      'Deno.env.get("HOME")',
      'await fetch("https://example.test")',
    ]
  ) {
    const component = compileVueComponent(
      "denied",
      `<script setup>${source}</script><template><p>denied</p></template>`,
    );
    await assertRejects(() => renderVueComponent(component), VueComponentError);
  }
});

Deno.test("cancellation terminates an owned component worker and a later request remains usable", async () => {
  const cancellation = new AbortController();
  const component = compileVueComponent(
    "loop",
    "<script setup>while (true) {}</script><template/>",
  );
  const pending = renderVueComponent(component, cancellation.signal);
  cancellation.abort(new DOMException("Cancelled", "AbortError"));
  await assertRejects(() => pending, DOMException);
  assertStringIncludes(
    await renderVueComponent(compileVueComponent("next", CounterSfc)),
    ">0</span>",
  );
});

Deno.test("authored worker postMessage cannot forge the private SSR reply channel", async () => {
  const component = compileVueComponent(
    "private",
    '<script setup>postMessage({html:"forged"});</script><template><p>actual</p></template>',
  );
  const html = await renderVueComponent(component);
  assertStringIncludes(html, ">actual</p>");
  assertEquals(html.includes("forged"), false);
});

Deno.test("the SSR deadline terminates non-cooperative setup without poisoning later renders", async () => {
  const component = compileVueComponent(
    "deadline",
    "<script setup>while (true) {}</script><template/>",
  );
  const error = await assertRejects(() => renderVueComponent(component), VueComponentError);
  assertEquals(error.code, "component_timeout");
  assertStringIncludes(
    await renderVueComponent(compileVueComponent("afterTimeout", CounterSfc)),
    ">0</span>",
  );
});

Deno.test("ClientOnly keeps browser-only child setup and slot expressions out of isolated SSR", async () => {
  const component = compileVueComponent(
    "clientonly",
    `<script setup>
import {defineComponent,h} from 'vue';
const browserText=()=>window.location.protocol;
const Browser=defineComponent({setup(){throw new Error("browser child setup reached SSR");return()=>h('p','client')}});
</script><template><p>Server-visible</p><ClientOnly><Browser/><span>{{ browserText() }}</span></ClientOnly></template>`,
  );
  const html = await renderVueComponent(component);
  assertStringIncludes(html, "Server-visible");
  assertEquals(html.includes("<span"), false);
  assertStringIncludes(html, "<!---->");
  const parent = compileVueComponent(
    "parent",
    "<script setup>const location=window.location;</script><template><ClientOnly>{{location}}</ClientOnly></template>",
  );
  await assertRejects(() => renderVueComponent(parent), VueComponentError);
});

Deno.test("SSR environment flag is target-specific in setup while strings stay literal", async () => {
  const component = compileVueComponent(
    "environment",
    `<script setup>
const server=import.meta.env.SSR; const stage=server?'server':'client';
if(!import.meta.env.SSR)window.__clientOnlyFlag=true;
const literal='import.meta.env.SSR';
</script><template><p>{{ stage }}</p><span>{{ server }}</span><code>{{ literal }}</code></template>`,
  );
  const html = await renderVueComponent(component);
  assertStringIncludes(html, ">server</p>");
  assertStringIncludes(html, ">true</span>");
  assertStringIncludes(html, ">import.meta.env.SSR</code>");
  const client = new Function("Vue", component.code);
  assertEquals(typeof client, "function");
  assertStringIncludes(component.code, "false");
  for (
    const expression of [
      "import.meta.url",
      "import.meta.env",
      "import.meta.env.SECRET",
      'import.meta["env"].SSR',
      "import.meta.env.SSR = false",
      "import.meta.env.SSR++",
      'import("vue")',
    ]
  ) {
    assertThrows(
      () => compileVueComponent("invalid", `<script setup>${expression}</script><template/>`),
      VueComponentError,
    );
  }
});

Deno.test("reply server hooks run in SSR and honor completed reply keys", async () => {
  const component = compileVueComponent(
    "replyonce",
    `<script setup>
import { ref } from 'vue';
import { onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
onReplyServerOnce('init', async () => { await Promise.resolve(); count.value++; });
</script><template><p>Reply {{ count }}</p></template>`,
  );
  using pool = new VueWorkerPool();
  const first = await pool.renderDetailed(component, { id: "reply1", completed: [] });
  assertEquals(first.replyOnceExecuted, ["init"]);
  assertStringIncludes(first.html, "Reply 1");
  const second = await pool.renderDetailed(component, { id: "reply1", completed: ["init"] });
  assertEquals(second.replyOnceExecuted, []);
  assertStringIncludes(second.html, "Reply 0");
  await assertRejects(() => pool.render(component), VueComponentError);
});

Deno.test("importActor delegates typed actor methods to the host access scope", async () => {
  const component = compileVueComponent(
    "actorimport",
    `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const result = ref('idle');
const card = importActor('@acme/card#card');
onReplyServerOnce('load', async () => { result.value = String(await card.double(21)); });
</script><template><p>{{ result }}</p></template>`,
  );
  using pool = new VueWorkerPool();
  const calls: unknown[] = [];
  const result = await pool.renderDetailed(component, { id: "actor1", completed: [] }, undefined, {
    call: (request) => {
      const args = decodeActorArguments(request.argumentsGraph);
      calls.push({
        specifier: request.specifier,
        actor: request.actor,
        method: request.method,
        args,
      });
      return Promise.resolve(encodeActorResultGraph((args[0] as number) * 2));
    },
  });
  assertEquals(calls, [{
    specifier: "@acme/card",
    actor: "card",
    method: "double",
    args: [21],
  }]);
  assertStringIncludes(result.html, ">42</p>");
});

Deno.test("importActor preserves Error properties and shared references through the SSR worker", async () => {
  const component = compileVueComponent(
    "actorgraph",
    `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const result = ref('idle');
const card = importActor('@acme/error#card');
onReplyServerOnce('load', async () => {
  const cause = { marker: 'shared' };
  const error = new Error('outer', { cause });
  error.code = 'ssr_specific';
  const echoed = await card.echo({ error, cause });
  result.value = String(
    echoed.valid && echoed.error.code === 'ssr_specific' &&
      echoed.error.cause === echoed.cause
  );
});
</script><template><p>{{ result }}</p></template>`,
  );
  using pool = new VueWorkerPool();
  const result = await pool.renderDetailed(
    component,
    { id: "actor-graph", completed: [] },
    undefined,
    {
      call: (request) => {
        const input = decodeActorArguments(request.argumentsGraph)[0] as {
          error: Error & { code?: string };
          cause: unknown;
        };
        return Promise.resolve(encodeActorResultGraph({
          valid: input.error.code === "ssr_specific" && input.error.cause === input.cause,
          error: input.error,
          cause: input.cause,
        }));
      },
    },
  );
  assertStringIncludes(result.html, ">true</p>");
});

Deno.test("SSR Actor admission rejects the ninth call before encoding its arguments", async () => {
  const component = compileVueComponent(
    "actoradmission",
    `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const result = ref('idle');
const card = importActor('@acme/limit#card');
onReplyServerOnce('load', async () => {
  let readNinth = false;
  const ninth = { get value() { readNinth = true; return 1; } };
  const requests = [];
  for (let i = 0; i < 9; i++) requests.push(card.ping(i === 8 ? ninth : i));
  const results = await Promise.allSettled(requests);
  const last = results[8];
  const limited = last.status === 'rejected' && last.reason && last.reason.code === 'actor_call_limit';
  result.value = String(limited && !readNinth);
});
</script><template><p>{{ result }}</p></template>`,
  );
  using pool = new VueWorkerPool();
  let calls = 0;
  const result = await pool.renderDetailed(
    component,
    { id: "actor-admission", completed: [] },
    undefined,
    {
      call: () => {
        calls++;
        return Promise.resolve(encodeActorResultGraph(null));
      },
    },
  );
  assertEquals(calls, 8);
  assertStringIncludes(result.html, ">true</p>");
});

Deno.test("SSR Actor rate limits fail promptly and cancel in-flight calls", async () => {
  const component = compileVueComponent(
    "actorrate",
    `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const result = ref('idle');
const card = importActor('@acme/rate#card');
onReplyServerOnce('load', async () => {
  const waiting = card.wait().catch(() => {});
  for (let i = 0; i < 200; i++) await card.ping(i);
  await waiting;
  result.value = 'complete';
});
</script><template><p>{{ result }}</p></template>`,
  );
  using pool = new VueWorkerPool();
  let calls = 0;
  let aborted = false;
  const started = performance.now();
  const error = await assertRejects(
    () =>
      pool.renderDetailed(component, { id: "actor-rate", completed: [] }, undefined, {
        call: (request, signal) => {
          if (request.method === "wait") {
            return new Promise((_, reject) => {
              signal?.addEventListener("abort", () => {
                aborted = true;
                reject(signal.reason);
              }, { once: true });
            });
          }
          calls++;
          return Promise.resolve(encodeActorResultGraph(null));
        },
      }),
    VueComponentError,
  );
  assertEquals(error.code, "component_failed");
  assert(calls < 200);
  assert(aborted);
  assert(performance.now() - started < 2000);
});

Deno.test("concurrent SSR isolates globals, cancellation and waiting documents", async () => {
  using pool = new VueWorkerPool();
  const base = compileVueComponent("isolate", CounterSfc);
  const cancellation = new AbortController();
  const stuck = pool.render({ ...base, ssrCode: "while (true) {}" }, cancellation.signal);
  const write = pool.render({
    ...base,
    ssrCode: "globalThis.seen = 42; return { render: () => Vue.h('p', 'first') };",
  });
  const read = pool.render({
    ...base,
    ssrCode: "return { render: () => Vue.h('p', String(globalThis.seen)) };",
  });
  assertEquals(await write, "<p>first</p>");
  assertEquals(await read, "<p>undefined</p>");
  cancellation.abort();
  await assertRejects(() => stuck, DOMException);
  assertStringIncludes(await pool.render(base), "Count");
});
