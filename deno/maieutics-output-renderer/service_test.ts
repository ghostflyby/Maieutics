import { assert, assertEquals, assertStringIncludes } from "@std/assert";
import { createOutputRenderer } from "./mod.ts";
import { createRenderHandler, MaximumRequestBytes } from "./service.ts";
import { createBinaryGraphCodec } from "../maieutics-plugin-sdk/actor-runtime/binary_graph.ts";
import { decodeActorArguments } from "../maieutics-plugin-sdk/actor_values.ts";
import {
  ACTOR_CALL_CONTENT_TYPE,
  ACTOR_CALL_WIRE_TYPE,
  ACTOR_RESULT_CONTENT_TYPE,
  ACTOR_RESULT_WIRE_TYPE,
  ACTOR_WIRE_VERSION,
  decodeActorWireFrame,
  encodeActorWireFrame,
} from "../maieutics-plugin-sdk/actor_wire.ts";

const actorValueCodec = createBinaryGraphCodec();

interface ActorCall {
  readonly header: Record<string, unknown>;
  readonly args: unknown[];
}

function readActorCall(init: RequestInit | undefined): ActorCall {
  const body = init?.body;
  assert(body instanceof Uint8Array, "Actor call requests use a binary frame body.");
  const headers = new Headers(init?.headers);
  assertEquals(headers.get("content-type"), ACTOR_CALL_CONTENT_TYPE);
  assertEquals(headers.get("accept"), ACTOR_RESULT_CONTENT_TYPE);
  const frame = decodeActorWireFrame(body);
  assertEquals(frame.header.version, ACTOR_WIRE_VERSION);
  assertEquals(frame.header.type, ACTOR_CALL_WIRE_TYPE);
  return { header: frame.header, args: decodeActorArguments(frame.payload) };
}

function actorValueResult(value: unknown): Response {
  return new Response(
    encodeActorWireFrame({
      version: ACTOR_WIRE_VERSION,
      type: ACTOR_RESULT_WIRE_TYPE,
      kind: "value",
    }, actorValueCodec.encode(value)),
    { headers: { "content-type": ACTOR_RESULT_CONTENT_TYPE } },
  );
}

function actorVoidResult(): Response {
  return new Response(
    encodeActorWireFrame({
      version: ACTOR_WIRE_VERSION,
      type: ACTOR_RESULT_WIRE_TYPE,
      kind: "void",
    }),
    { headers: { "content-type": ACTOR_RESULT_CONTENT_TYPE } },
  );
}

Deno.test("internal render API authenticates, validates versions and renders without retaining documents", async () => {
  using renderer = await createOutputRenderer();
  const handle = createRenderHandler(renderer, "secret");
  const request = (body: unknown, token = "secret") =>
    new Request("http://localhost/v1/markdown", {
      method: "POST",
      headers: { authorization: `Bearer ${token}` },
      body: JSON.stringify(body),
    });
  assertEquals((await handle(request({}, "wrong"))).status, 401);
  assertEquals((await handle(request({ version: 2, documentId: "d", source: "x" }))).status, 400);
  assertEquals((await handle(request({ version: 1, documentId: "d", source: null }))).status, 400);
  const response = await handle(
    request({ version: 1, documentId: "d", source: "# Demo", future: true }),
  );
  assertEquals(response.status, 200);
  const body = await response.json();
  assertEquals(body.version, 1);
  assertEquals(body.documentId, "d");
  assertStringIncludes(body.html, 'id="d-demo"');
  const oversized = await handle(
    new Request("http://localhost/v1/markdown", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: "x".repeat(MaximumRequestBytes + 1),
    }),
  );
  assertEquals(oversized.status, 413);
});

Deno.test("internal search text endpoint projects a validated Markdown batch", async () => {
  using renderer = await createOutputRenderer();
  const handle = createRenderHandler(renderer, "secret");
  const request = (body: unknown) =>
    new Request("http://localhost/v1/search-text", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify(body),
    });
  const response = await handle(request({
    version: 1,
    sources: ["Hello **world**", "    **code**", "matrix[row][column]"],
  }));
  assertEquals(response.status, 200);
  assertEquals(await response.json(), {
    version: 1,
    results: [
      { kind: "projected", text: "Hello world" },
      { kind: "projected", text: "**code**" },
      { kind: "projected", text: "matrix[row][column]" },
    ],
  });
  assertEquals((await handle(request({ version: 2, sources: ["x"] }))).status, 400);
  const oversized = await handle(request({ version: 1, sources: ["x".repeat(200_001)] }));
  assertEquals(oversized.status, 200);
  assertEquals(await oversized.json(), {
    version: 1,
    results: [{ kind: "fallback", text: "x".repeat(200_001), reason: "source_too_large" }],
  });
  const mixed = await handle(request({
    version: 1,
    sources: ["Hello **world**", "---\nfoo: [\n---\nbody"],
  }));
  assertEquals(mixed.status, 200);
  const mixedBody = await mixed.json();
  assertEquals(mixedBody.results[0], { kind: "projected", text: "Hello world" });
  assertEquals(mixedBody.results[1], {
    kind: "fallback",
    text: "---\nfoo: [\n---\nbody",
    reason: "invalid_frontmatter",
  });
  const expanding = "---\nvalue: " + "中".repeat(4000) + "\n---\n\n" +
    "{{ $frontmatter.value }}".repeat(256);
  const projectedFallback = await handle(request({
    version: 1,
    sources: ["Hello **world**", expanding],
  }));
  assertEquals(projectedFallback.status, 200);
  const fallbackBody = await projectedFallback.json();
  assertEquals(fallbackBody.results[0], { kind: "projected", text: "Hello world" });
  assertEquals(fallbackBody.results[1], {
    kind: "fallback",
    text: expanding,
    reason: "output_too_large",
  });
  const nearLimit = "---\nvalue: " + "中".repeat(2000) + "\n---\n\n" +
    "{{ $frontmatter.value }}".repeat(256);
  const tooLarge = await handle(request({ version: 1, sources: Array(6).fill(nearLimit) }));
  assertEquals(tooLarge.status, 413);
  assertEquals(
    (await handle(request({ version: 1, sources: Array(65).fill("x") }))).status,
    400,
  );
});

Deno.test("the explicit template endpoint validates bindings and leaves Markdown expressions passive", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const request = (path: string, template: unknown) =>
    new Request(`http://localhost/v1/${path}`, {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "doc",
        source: "{{ report.total * 2 }}",
        template,
      }),
    });
  const template = {
    version: 1,
    bindings: [{ name: "report", state: "ready", value: { total: 21 } }],
  };
  const ready = await (await handler(request("template", template))).json();
  assertStringIncludes(ready.html, ">42</span>");
  assertEquals(ready.expressions, [{ state: "ready", dependencies: ["report"] }]);
  const passive = await (await handler(request("markdown", template))).json();
  assertStringIncludes(passive.html, "{{ report.total * 2 }}");
  assertEquals(passive.expressions, undefined);
  for (
    const invalid of [undefined, { version: 2, bindings: [] }, {
      version: 1,
      bindings: [{ name: "report", state: "ready" }],
    }]
  ) {
    assertEquals((await handler(request("template", invalid))).status, 400);
  }
});

Deno.test("Vue evaluation requires the explicit endpoint and a valid versioned mode", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const source =
    '<script setup>import { ref } from "vue"; const count = ref(0)</script><template><p>{{ count }}</p></template>';
  const request = (path: string, vue: unknown) =>
    new Request(`http://localhost/v1/${path}`, {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({ version: 1, documentId: "counter", source, vue }),
    });
  const vue = { version: 1, format: "sfc" };
  const passive = await (await handler(request("markdown", vue))).json();
  assertStringIncludes(passive.html, "&lt;script setup&gt;");
  assertEquals(passive.vue, undefined);
  const response = await handler(request("vue", vue));
  assertEquals(response.status, 200);
  const active = await response.json();
  assertStringIncludes(active.html, ">0</p>");
  assertEquals(active.vue.scopeId, "data-v-counter");
  for (
    const invalid of [undefined, null, { version: 2, format: "sfc" }, {
      version: 1,
      format: "other",
    }]
  ) {
    assertEquals((await handler(request("vue", invalid))).status, 400);
  }
});

Deno.test("plugin-scoped Vue render gets an actor access closure backed by the host route", async () => {
  using renderer = await createOutputRenderer();
  const calls: Array<{
    url: URL;
    authorization: string | null;
    grant: string | null;
    render: string | null;
    call: ActorCall;
  }> = [];
  const fetchImpl: typeof fetch = (input, init) => {
    const url = new URL(
      typeof input === "string" ? input : input instanceof URL ? input.href : input.url,
    );
    const call = readActorCall(init);
    calls.push({
      url,
      authorization: new Headers(init?.headers).get("authorization"),
      grant: new Headers(init?.headers).get("x-maieutics-actor-grant"),
      render: new Headers(init?.headers).get("x-maieutics-actor-render"),
      call,
    });
    return Promise.resolve(actorValueResult(84));
  };
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: fetchImpl,
  });
  const source = `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const value = ref('waiting');
const ui = importActor('@acme/demo#ui');
onReplyServerOnce('load', async () => { value.value = String(await ui.double(21)); });
</script><template><p>{{ value }}</p></template>`;
  const response = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-scope",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        actorWorkspaceRoot: "/workspace/demo",
        replyId: "reply-actor",
        replyOnce: [],
      }),
    }),
  );
  const payload = await response.json();
  assertEquals(response.status, 200);
  assertStringIncludes(payload.html, "84");
  assertEquals(payload.replyOnce, ["load"]);
  assertEquals(calls.length, 1);
  assertEquals(calls[0].url.pathname, "/v1/plugins/demo/actor-calls");
  assertEquals(calls[0].url.searchParams.get("workspaceRoot"), "/workspace/demo");
  assertEquals(calls[0].authorization, "Bearer host-token");
  assertEquals(calls[0].grant, "test-grant");
  assertEquals(calls[0].render, "test-render");
  assertEquals(calls[0].call.header.specifier, "@acme/demo");
  assertEquals(calls[0].call.header.actor, "ui");
  assertEquals(calls[0].call.header.method, "double");
  assertEquals(calls[0].call.header.argumentCount, 1);
  assertEquals(calls[0].call.args, [21]);
  const repeated = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-scope",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-actor",
        replyOnce: ["load"],
      }),
    }),
  );
  const repeatedPayload = await repeated.json();
  assertEquals(repeated.status, 200);
  assertStringIncludes(repeatedPayload.html, "waiting");
  assertEquals(repeatedPayload.replyOnce, undefined);
  assertEquals(calls.length, 1);
});

Deno.test("invalid Actor binding fields are rejected before rendering", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () => Promise.resolve(actorVoidResult()),
  });
  const source = "<template><p>passive</p></template>";
  const request = (overrides: Record<string, unknown>) =>
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-binding",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        ...overrides,
      }),
    });
  for (
    const overrides of [
      { actorRenderId: undefined },
      { actorRenderId: "bad/id" },
      { actorWorkspaceRoot: "/workspace/demo\0bad" },
      { actorPluginId: undefined },
      { actorPluginId: "-bad" },
    ]
  ) {
    assertEquals((await handler(request(overrides))).status, 400);
  }
});

Deno.test("completed reply hooks are reported when template rendering fails", async () => {
  using renderer = await createOutputRenderer();
  let actorCalls = 0;
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () => {
      actorCalls++;
      return Promise.resolve(actorValueResult(84));
    },
  });
  const source = `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
const ui = importActor('@acme/demo#ui');
const boom = () => { throw new Error('boom'); };
onReplyServerOnce('load', async () => { await ui.double(21); count.value++; });
</script><template><p>{{ boom() }}</p></template>`;
  const request = (replyOnce: string[]) =>
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "reply-failure",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-failure",
        replyOnce,
      }),
    });
  const first = await handler(request([]));
  const firstPayload = await first.json();
  assertEquals(first.status, 503);
  assertEquals(firstPayload.replyOnce, ["load"]);
  assertEquals(actorCalls, 1);
  const second = await handler(request(["load"]));
  const secondPayload = await second.json();
  assertEquals(second.status, 503);
  assertEquals(secondPayload.replyOnce, undefined);
  assertEquals(actorCalls, 1);
});

Deno.test("SSR components receive structured Actor error codes", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () =>
      Promise.resolve(Response.json({
        code: "actor_result_encoding",
        message: "The Actor result could not be decoded.",
      }, { status: 400 })),
  });
  const source = `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const summary = ref('pending');
const card = importActor('@acme/demo#card');
onReplyServerOnce('load', async () => {
  try { await card.bad(); } catch (error) { summary.value = error.code + ':' + error.message; }
});
</script><template><p>{{ summary }}</p></template>`;
  const response = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-error-code",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-error-code",
        replyOnce: [],
      }),
    }),
  );
  const payload = await response.json();
  assertEquals(response.status, 200);
  assertStringIncludes(
    payload.html,
    "actor_result_encoding:The Actor result could not be decoded.",
  );
});

Deno.test("plugin-scoped Vue render preserves tagged Actor result values", async () => {
  using renderer = await createOutputRenderer();
  const methods: string[] = [];
  const fetchImpl: typeof fetch = (_input, init) => {
    const method = readActorCall(init).header.method;
    assert(typeof method === "string");
    methods.push(method);
    if (method === "nothing") return Promise.resolve(actorVoidResult());
    if (method === "explicit") return Promise.resolve(actorValueResult(null));
    if (method === "falsy") return Promise.resolve(actorValueResult(false));
    if (method === "zero") return Promise.resolve(actorValueResult(0));
    if (method === "empty") return Promise.resolve(actorValueResult(""));
    if (method === "bytes") return Promise.resolve(actorValueResult(new Uint8Array([0, 255, 128])));
    if (method === "nested") return Promise.resolve(actorValueResult({ value: null }));
    return Promise.resolve(actorValueResult({ kind: "own" }));
  };
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: fetchImpl,
  });
  const source = `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const summary = ref('pending');
const card = importActor('@acme/demo#card');
onReplyServerOnce('load', async () => {
  const nothing = await card.nothing();
  const explicit = await card.explicit();
  let invalidRejected = false;
  try { await card.invalid(() => 1); } catch { invalidRejected = true; }
  summary.value = [
    nothing === undefined,
    explicit === null,
    (await card.falsy()) === false,
    (await card.zero()) === 0,
    (await card.empty()) === '',
    (await card.bytes())[1] === 255,
    (await card.nested()).value === null,
    (await card.own()).kind === 'own',
    invalidRejected,
  ].join(',');
});
</script><template><p>{{ summary }}</p></template>`;
  const response = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-values",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-values",
        replyOnce: [],
      }),
    }),
  );
  const payload = await response.json();
  assertEquals(response.status, 200);
  assertStringIncludes(payload.html, "true,true,true,true,true,true,true,true,true");
  assertEquals(methods, [
    "nothing",
    "explicit",
    "falsy",
    "zero",
    "empty",
    "bytes",
    "nested",
    "own",
  ]);
});

Deno.test("a full reply-once set refuses another hook before adding a key", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () => Promise.resolve(actorValueResult(84)),
  });
  const completed = Array.from({ length: 512 }, (_, index) => `k${index}`);
  const source = `<script setup>
import { ref } from 'vue';
import { onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
onReplyServerOnce('overflow', async () => { count.value++; });
</script><template><p>{{ count }}</p></template>`;
  const request = () =>
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "reply-capacity",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-capacity",
        replyOnce: completed,
      }),
    });
  const first = await handler(request());
  assertEquals(first.status, 503);
  assertEquals((await first.json()).code, "component_failed");
  const second = await handler(request());
  assertEquals(second.status, 503);
  assertEquals((await second.json()).code, "component_failed");
});

Deno.test("nested components cannot exceed the per-render reply-once limit", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () => Promise.resolve(actorValueResult(84)),
  });
  const source = (parentHooks: number) =>
    `<script setup>
import { defineComponent, h, ref } from 'vue';
import { onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
for (let index = 0; index < ${parentHooks}; index++) {
  onReplyServerOnce('parent-' + index, async () => { count.value++; });
}
const Child = defineComponent({
  setup() {
    const child = ref(0);
    onReplyServerOnce('child', async () => { child.value++; });
    return () => h('span', 'child ' + child.value);
  },
});
</script><template><p>parent {{ count }}</p><Child /></template>`;
  const request = (parentHooks: number, replyOnce: string[]) =>
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "reply-nested",
        source: source(parentHooks),
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-nested",
        replyOnce,
      }),
    });
  const allowed = await handler(request(63, []));
  const allowedPayload = await allowed.json();
  assertEquals(allowed.status, 200);
  assertEquals(allowedPayload.replyOnce.length, 64);

  const overflow = await handler(request(64, []));
  const overflowPayload = await overflow.json();
  assertEquals(overflow.status, 503);
  assertEquals(overflowPayload.replyOnce.length, 64);
  assertStringIncludes(overflowPayload.replyOnce[0], "parent-");

  const retry = await handler(request(64, overflowPayload.replyOnce));
  const retryPayload = await retry.json();
  assertEquals(retry.status, 200);
  assertEquals(retryPayload.replyOnce, ["child"]);
});

Deno.test("completed reply hooks are reported when SSR times out", async () => {
  using renderer = await createOutputRenderer();
  let actorCalls = 0;
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: () => {
      actorCalls++;
      return Promise.resolve(actorValueResult(84));
    },
  });
  const source = (hang: boolean) =>
    `<script setup>
import { ref, onServerPrefetch } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
const ui = importActor('@acme/demo#ui');
onReplyServerOnce('load', async () => { await ui.double(21); count.value++; });
${hang ? "onServerPrefetch(() => new Promise(() => {}));" : ""}
</script><template><p>{{ count }}</p></template>`;
  const request = (hang: boolean, replyOnce: string[]) =>
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "reply-timeout",
        source: source(hang),
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-timeout",
        replyOnce,
      }),
    });
  const first = await handler(request(true, []));
  const firstPayload = await first.json();
  assertEquals(first.status, 503);
  assertEquals(firstPayload.code, "component_timeout");
  assertEquals(firstPayload.replyOnce, ["load"]);
  assertEquals(actorCalls, 1);

  const retry = await handler(request(false, ["load"]));
  const retryPayload = await retry.json();
  assertEquals(retry.status, 200);
  assertEquals(retryPayload.replyOnce, undefined);
  assertStringIncludes(retryPayload.html, ">0</p>");
  assertEquals(actorCalls, 1);
});

Deno.test("SSR timeout aborts its outgoing Actor call", async () => {
  using renderer = await createOutputRenderer();
  let aborted = false;
  const handler = createRenderHandler(renderer, "secret", {
    actorBaseUrl: "http://host.invalid",
    hostToken: "host-token",
    fetch: (_input, init) =>
      new Promise<Response>((_resolve, reject) => {
        const signal = init?.signal;
        signal?.addEventListener("abort", () => {
          aborted = true;
          reject(signal.reason ?? new DOMException("Aborted", "AbortError"));
        }, { once: true });
      }),
  });
  const source = `<script setup>
import { ref } from 'vue';
import { importActor, onReplyServerOnce } from '@maieutics/output-client';
const value = ref('waiting');
const ui = importActor('@acme/demo#ui');
onReplyServerOnce('load', async () => { value.value = String(await ui.hold()); });
</script><template><p>{{ value }}</p></template>`;
  const response = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "actor-timeout",
        source,
        vue: { version: 1, format: "sfc" },
        actorPluginId: "demo",
        actorGrant: "test-grant",
        actorRenderId: "test-render",
        replyId: "reply-actor-timeout",
        replyOnce: [],
      }),
    }),
  );
  const payload = await response.json();
  assertEquals(response.status, 503);
  assertEquals(payload.code, "component_timeout");
  assertEquals(aborted, true);
});

Deno.test("sealed assistant API derives component metadata without changing the passive endpoint", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const source =
    "<script setup>import { ref } from 'vue'; const count = ref(0);</script>\n\n<button @click=\"count++\">+</button><span>{{ count }}</span>";
  const request = (path: string, text: string) =>
    new Request(`http://localhost/v1/${path}`, {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({ version: 1, documentId: "assistant", source: text }),
    });
  const live = await (await handler(request("assistant", source))).json();
  assertEquals(live.vue.version, 1);
  assertStringIncludes(live.html, ">0</span>");
  const fenced = await (await handler(request("assistant", "```vue\n" + source + "\n```"))).json();
  assertEquals(fenced.vue, undefined);
  const passive = await (await handler(request("markdown", source))).json();
  assertEquals(passive.vue, undefined);
  assertStringIncludes(passive.html, "&lt;script setup&gt;");
});

Deno.test("render diagnostics locate original fences and component starts without exposing compiler text", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const request = (source: string) =>
    new Request("http://localhost/v1/assistant", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({ version: 1, documentId: "doc", source }),
    });
  const fenced = await (await handler(request("# Example\n\n~~~md\nprivate"))).json();
  assertEquals(fenced.diagnostics, [{ code: "unclosed_code_fence", line: 3, column: 1 }]);
  const invalid = await handler(
    request(
      "~~~vue\n<script setup>example</script>\n~~~\n\n<script setup>const secret = ;</script>\n\n<p>Template</p>",
    ),
  );
  assertEquals(invalid.status, 400);
  const body = await invalid.json();
  assertEquals(body.diagnostics, [{ code: "component_compile_failed", line: 5, column: 1 }]);
  assertEquals(JSON.stringify(body).includes("secret"), false);
});

Deno.test("assistant responses expose client-target code while SSR keeps its target factory private", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const source =
    '<script setup>const stage=import.meta.env.SSR?"server":"client";const browser=()=>window.location.protocol;</script>\n\n<p>{{stage}}</p>\n\n<ClientOnly><span>{{browser()}}</span></ClientOnly>';
  const response = await handler(
    new Request("http://localhost/v1/assistant", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({ version: 1, documentId: "env", source }),
    }),
  );
  assertEquals(response.status, 200);
  const body = await response.json();
  assertStringIncludes(body.html, ">server</p>");
  assertEquals(body.html.includes("<span"), false);
  assertEquals("ssrCode" in body.vue, false);
  assertEquals(body.vue.code.includes("const stage=true"), false);
});

Deno.test("assistant SSR reply-once hooks are scoped to the reply and report completed keys", async () => {
  using renderer = await createOutputRenderer();
  const handler = createRenderHandler(renderer, "secret");
  const source = `<script setup>
import { ref } from 'vue';
import { onReplyServerOnce } from '@maieutics/output-client';
const count = ref(0);
onReplyServerOnce('task-intent', async () => { await Promise.resolve(); count.value++; });
</script>

<template><p>Reply {{ count }}</p></template>`;
  const request = (body: Record<string, unknown>) =>
    new Request("http://localhost/v1/assistant", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({ version: 1, documentId: "replydoc", source, ...body }),
    });
  const first = await (await handler(request({ replyId: "reply1" }))).json();
  assertEquals(first.replyOnce, ["task-intent"]);
  assertStringIncludes(first.html, "Reply 1");
  const second = await (await handler(request({
    replyId: "reply1",
    replyOnce: ["task-intent"],
  }))).json();
  assertEquals(second.replyOnce, undefined);
  assertStringIncludes(second.html, "Reply 0");
  const wrongEndpoint = await handler(
    new Request("http://localhost/v1/vue", {
      method: "POST",
      headers: { authorization: "Bearer secret" },
      body: JSON.stringify({
        version: 1,
        documentId: "replydoc",
        source,
        vue: { version: 1, format: "sfc" },
        replyId: "reply1",
      }),
    }),
  );
  assertEquals(wrongEndpoint.status, 400);
  assertEquals((await handler(request({ replyOnce: ["task-intent"] }))).status, 400);
  assertEquals((await handler(request({ replyId: "reply1", replyOnce: "bad" }))).status, 400);
});
