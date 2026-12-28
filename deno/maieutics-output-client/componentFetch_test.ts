/// <reference lib="dom" />
import { assertEquals, assertRejects } from "@std/assert";
import {
  createActorConnection,
  fromMessagePort,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { componentFetch, serveComponentFetch } from "./componentFetch.ts";
import {
  COMPONENT_PEER_LIMITS,
  type ComponentFetchRequest,
  type ComponentFetchResponse,
} from "./componentProtocol.ts";
import type { PluginHttpClient } from "./types.d.ts";

interface FetchHostRpc {
  host: {
    fetch(request: ComponentFetchRequest, signal?: AbortSignal): Promise<ComponentFetchResponse>;
  };
}

Deno.test("componentFetch streams 3 MiB binary request and response bodies under COMPONENT_PEER_LIMITS", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  let observedBytes = 0;

  const http: PluginHttpClient = {
    async fetch(_path, init = {}) {
      const body = init.body instanceof Uint8Array
        ? init.body
        : init.body
        ? new Uint8Array(await new Response(init.body).arrayBuffer())
        : new Uint8Array(0);
      observedBytes = body.byteLength;
      // Return a single 3 MiB chunk to also verify response chunking uses slice() rather than subarray()
      const echoed = new Uint8Array(body.byteLength);
      for (let i = 0; i < body.byteLength; i++) echoed[i] = body[i] ^ 0xa5;
      const stream = new ReadableStream<Uint8Array>({
        start(controller) {
          controller.enqueue(echoed);
          controller.close();
        },
      });
      return new Response(stream, {
        status: 200,
        headers: { "content-type": "application/octet-stream" },
      });
    },
    install() {},
    dispose() {},
  };

  const hostTransport = fromMessagePort(port1, { peerLimits: COMPONENT_PEER_LIMITS });
  const workerTransport = fromMessagePort(port2, { peerLimits: COMPONENT_PEER_LIMITS });
  const serve = serveComponentFetch(http, lifetime.signal);
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serve } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");
    const fetchFn = componentFetch((req, sig) => hostActor.fetch(req, sig), lifetime.signal);

    // 3 MiB binary payload (exceeds 2 MiB single-frame limit, within 8 MiB component limit)
    const size = 3 * 1024 * 1024;
    const payload = new Uint8Array(size);
    for (let i = 0; i < size; i++) payload[i] = i & 0xff;

    const response = await fetchFn("/upload", {
      method: "POST",
      headers: { "content-type": "application/octet-stream" },
      body: payload,
    });
    assertEquals(response.status, 200);
    assertEquals(observedBytes, size);

    const received = new Uint8Array(await response.arrayBuffer());
    assertEquals(received.byteLength, size);
    assertEquals(received[0], 0x00 ^ 0xa5);
    assertEquals(received[size - 1], ((size - 1) & 0xff) ^ 0xa5);

    // Over 8 MiB is rejected with RangeError("plugin_body_limit")
    const tooLarge = new Uint8Array(8 * 1024 * 1024 + 1);
    await assertRejects(
      () => fetchFn("/upload", { method: "POST", body: tooLarge }),
      RangeError,
      "plugin_body_limit",
    );
  } finally {
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});
