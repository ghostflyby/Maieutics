/// <reference lib="dom" />
import { assertEquals, assertRejects } from "@std/assert";
import {
  createActorConnection,
  fromMessagePort,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { componentFetch, serveComponentFetch } from "./componentFetch.ts";
import { createComponentTrafficBudget } from "./componentTraffic.ts";
import {
  COMPONENT_PEER_LIMITS,
  type ComponentFetchRequest,
  type ComponentFetchResponse,
  type ComponentStateSnapshot,
  createHostStateStream,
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

Deno.test("componentFetch coalesces 8 MiB small-chunk responses (64 KiB and 16 KiB) without tripping rate limits", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  const totalSize = 8 * 1024 * 1024;

  const http: PluginHttpClient = {
    fetch(path) {
      const chunkBytes = path === "/chunk-16k" ? 16 * 1024 : 64 * 1024;
      let offset = 0;
      const stream = new ReadableStream<Uint8Array>({
        pull(controller) {
          if (offset >= totalSize) {
            controller.close();
            return;
          }
          const len = Math.min(chunkBytes, totalSize - offset);
          const part = new Uint8Array(len);
          for (let i = 0; i < len; i++) part[i] = (offset + i) & 0xff;
          offset += len;
          controller.enqueue(part);
        },
      });
      return Promise.resolve(
        new Response(stream, {
          status: 200,
          headers: { "content-type": "application/octet-stream" },
        }),
      );
    },
    install() {},
    dispose() {},
  };

  const hostTransport = fromMessagePort(port1, { peerLimits: COMPONENT_PEER_LIMITS });
  const workerTransport = fromMessagePort(port2, { peerLimits: COMPONENT_PEER_LIMITS });
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serveComponentFetch(http, lifetime.signal) } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");
    const fetchFn = componentFetch((req, sig) => hostActor.fetch(req, sig), lifetime.signal);

    for (const path of ["/chunk-64k", "/chunk-16k"]) {
      const response = await fetchFn(path);
      assertEquals(response.status, 200);
      const received = new Uint8Array(await response.arrayBuffer());
      assertEquals(received.byteLength, totalSize);
      assertEquals(received[0], 0);
      assertEquals(received[123_456], 123_456 & 0xff);
      assertEquals(received[totalSize - 1], (totalSize - 1) & 0xff);
    }
  } finally {
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});

Deno.test("componentFetch delivers small streaming chunks promptly and paces concurrent small-chunk streams", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  const secondChunkGate = Promise.withResolvers<void>();
  const concurrentSize = 4 * 1024 * 1024;

  const http: PluginHttpClient = {
    fetch(path) {
      if (path === "/live") {
        const encoder = new TextEncoder();
        const stream = new ReadableStream<Uint8Array>({
          async start(controller) {
            controller.enqueue(encoder.encode("first-event\n"));
            await secondChunkGate.promise;
            controller.enqueue(encoder.encode("second-event\n"));
            controller.close();
          },
        });
        return Promise.resolve(
          new Response(stream, {
            status: 200,
            headers: { "content-type": "text/plain" },
          }),
        );
      }

      const tag = Number(path.slice(1)) & 0xff;
      let offset = 0;
      const stream = new ReadableStream<Uint8Array>({
        pull(controller) {
          if (offset >= concurrentSize) {
            controller.close();
            return;
          }
          const len = Math.min(16 * 1024, concurrentSize - offset);
          const part = new Uint8Array(len);
          part.fill(tag);
          offset += len;
          controller.enqueue(part);
        },
      });
      return Promise.resolve(
        new Response(stream, {
          status: 200,
          headers: { "content-type": "application/octet-stream" },
        }),
      );
    },
    install() {},
    dispose() {},
  };

  const hostTransport = fromMessagePort(port1, { peerLimits: COMPONENT_PEER_LIMITS });
  const workerTransport = fromMessagePort(port2, { peerLimits: COMPONENT_PEER_LIMITS });
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serveComponentFetch(http, lifetime.signal) } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");
    const fetchFn = componentFetch((req, sig) => hostActor.fetch(req, sig), lifetime.signal);

    // 1. Live streaming response delivers first small chunk before the second chunk is produced.
    const liveResponse = await fetchFn("/live");
    if (!liveResponse.body) throw new Error("missing live response body");
    const liveReader = liveResponse.body.getReader();
    const decoder = new TextDecoder();
    const first = await liveReader.read();
    assertEquals(first.done, false);
    assertEquals(decoder.decode(first.value), "first-event\n");
    secondChunkGate.resolve();
    const second = await liveReader.read();
    assertEquals(second.done, false);
    assertEquals(decoder.decode(second.value), "second-event\n");
    const end = await liveReader.read();
    assertEquals(end.done, true);
    liveReader.releaseLock();

    // 2. Four concurrent 4 MiB streams in 16 KiB chunks (1024 upstream chunks total) stay within limits.
    const results = await Promise.all(
      [1, 2, 3, 4].map(async (id) => {
        const res = await fetchFn(`/${id}`);
        assertEquals(res.status, 200);
        const bytes = new Uint8Array(await res.arrayBuffer());
        assertEquals(bytes.byteLength, concurrentSize);
        assertEquals(bytes[0], id);
        assertEquals(bytes[bytes.byteLength - 1], id);
        return bytes.byteLength;
      }),
    );
    assertEquals(results, [concurrentSize, concurrentSize, concurrentSize, concurrentSize]);
  } finally {
    secondChunkGate.resolve();
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});

Deno.test("createHostStateStream installs observer before first yield and cleans up on early return", async () => {
  let theme: ComponentStateSnapshot["theme"] = "light";
  let notify: (() => void) | undefined;
  let observerInstalled = false;
  let observerDisposed = false;

  const stream = createHostStateStream(
    () => ({ theme }),
    (listener) => {
      observerInstalled = true;
      notify = listener;
      return () => {
        observerDisposed = true;
        notify = undefined;
      };
    },
  );

  const iterator = stream[Symbol.asyncIterator]();
  const first = await iterator.next();
  assertEquals(first, { value: { theme: "light" }, done: false });
  assertEquals(observerInstalled, true);

  // Trigger a theme change while the generator is paused right after the first yield.
  theme = "dark";
  notify?.();

  const second = await iterator.next();
  assertEquals(second, { value: { theme: "dark" }, done: false });

  await iterator.return?.();
  assertEquals(observerDisposed, true);

  // Early cancellation immediately after the initial yield must also dispose the observer.
  let earlyDisposed = false;
  const earlyStream = createHostStateStream(
    () => ({ theme: "light" }),
    () => () => {
      earlyDisposed = true;
    },
  );
  const earlyIterator = earlyStream[Symbol.asyncIterator]();
  const initial = await earlyIterator.next();
  assertEquals(initial, { value: { theme: "light" }, done: false });
  await earlyIterator.return?.();
  assertEquals(earlyDisposed, true);
});

Deno.test("componentFetch handles concurrent bidirectional POST and response transfers on shared connection budget", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  const hostTraffic = createComponentTrafficBudget();
  const workerTraffic = createComponentTrafficBudget();

  const http: PluginHttpClient = {
    async fetch(_path, init = {}) {
      const body = init.body instanceof Uint8Array
        ? init.body
        : init.body
        ? new Uint8Array(await new Response(init.body).arrayBuffer())
        : new Uint8Array(0);
      const echoed = new Uint8Array(body.byteLength);
      for (let i = 0; i < body.byteLength; i++) echoed[i] = body[i] ^ 0x5a;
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
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serveComponentFetch(http, lifetime.signal, hostTraffic) } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");

    // Exercise the exact concurrent bidirectional matrix (2x8 MiB, 3x6 MiB, 4x4 MiB, 4x8 MiB),
    // using distinct componentFetch instances sharing one connection-level workerTraffic budget
    // just like multiple useFetch() calls inside a single component worker.
    for (
      const [concurrency, sizeMiB] of [
        [2, 8],
        [3, 6],
        [4, 4],
        [4, 8],
      ] as const
    ) {
      const byteLength = sizeMiB * 1024 * 1024;
      const results = await Promise.all(
        Array.from({ length: concurrency }, async (_, index) => {
          const fetchFn = componentFetch(
            (req, sig) => hostActor.fetch(req, sig),
            lifetime.signal,
            workerTraffic,
          );
          const payload = new Uint8Array(byteLength);
          const tag = (index + 1) & 0xff;
          payload[0] = tag;
          payload[byteLength - 1] = tag ^ 0x33;
          const res = await fetchFn(`/echo-${concurrency}-${sizeMiB}-${index}`, {
            method: "POST",
            headers: { "content-type": "application/octet-stream" },
            body: payload,
          });
          assertEquals(res.status, 200);
          const received = new Uint8Array(await res.arrayBuffer());
          assertEquals(received.byteLength, byteLength);
          assertEquals(received[0], tag ^ 0x5a);
          assertEquals(received[byteLength - 1], (tag ^ 0x33) ^ 0x5a);
          return received.byteLength;
        }),
      );
      assertEquals(results.length, concurrency);
    }
  } finally {
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});

Deno.test("componentFetch releases host concurrency slots when cancelled before first body read under exhausted traffic budget", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  const hostTraffic = createComponentTrafficBudget();
  const workerTraffic = createComponentTrafficBudget();
  let cancelledReaders = 0;
  let followUpHits = 0;
  const allCancelled = Promise.withResolvers<void>();

  const http: PluginHttpClient = {
    fetch(path) {
      if (path.startsWith("/large-")) {
        const total = 6 * 1024 * 1024;
        const payload = new Uint8Array(total);
        payload[0] = 0x11;
        payload[total - 1] = 0x22;
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(payload);
            controller.close();
          },
        });
        return Promise.resolve(
          new Response(stream, {
            status: 200,
            headers: { "content-type": "application/octet-stream" },
          }),
        );
      }
      if (path.startsWith("/cancel-")) {
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(new Uint8Array(1024));
          },
          cancel() {
            cancelledReaders++;
            if (cancelledReaders === 4) allCancelled.resolve();
          },
        });
        return Promise.resolve(
          new Response(stream, {
            status: 200,
            headers: { "content-type": "application/octet-stream" },
          }),
        );
      }
      followUpHits++;
      return Promise.resolve(
        new Response(`ok:${path}`, {
          status: 200,
          headers: { "content-type": "text/plain" },
        }),
      );
    },
    install() {},
    dispose() {},
  };

  const hostTransport = fromMessagePort(port1, { peerLimits: COMPONENT_PEER_LIMITS });
  const workerTransport = fromMessagePort(port2, { peerLimits: COMPONENT_PEER_LIMITS });
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serveComponentFetch(http, lifetime.signal, hostTraffic) } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");
    const fetchFn = componentFetch(
      (req, sig) => hostActor.fetch(req, sig),
      lifetime.signal,
      workerTraffic,
    );

    // 1. Exhaust worker & host traffic budgets with four concurrent 6 MiB responses.
    const drained = await Promise.all(
      [1, 2, 3, 4].map(async (i) => {
        const res = await fetchFn(`/large-${i}`);
        assertEquals(res.status, 200);
        const bytes = new Uint8Array(await res.arrayBuffer());
        return bytes.byteLength;
      }),
    );
    assertEquals(drained, [6 * 1024 * 1024, 6 * 1024 * 1024, 6 * 1024 * 1024, 6 * 1024 * 1024]);

    // 2. Open four new streaming responses, then abort all four while waiting for traffic budget
    //    before the first remote chunk is pulled on the host producer generator.
    const controllers = [0, 1, 2, 3].map(() => new AbortController());
    const responses = await Promise.all(
      controllers.map((ctrl, i) => fetchFn(`/cancel-${i}`, { signal: ctrl.signal })),
    );
    const reads = responses.map((res) => res.arrayBuffer());
    for (const ctrl of controllers) ctrl.abort(new DOMException("aborted", "AbortError"));

    const outcomes = await Promise.allSettled(reads);
    for (const outcome of outcomes) {
      assertEquals(outcome.status, "rejected");
    }
    await allCancelled.promise;
    assertEquals(cancelledReaders, 4);

    // 3. Also verify cancelling response.body directly without aborting request.signal releases its slot.
    const directCancel = await fetchFn("/cancel-direct");
    await directCancel.body?.cancel();

    // 4. Subsequent requests must succeed without hitting active > 4 or dropping the Actor connection.
    for (const i of [1, 2, 3]) {
      const res = await fetchFn(`/after-${i}`);
      assertEquals(res.status, 200);
      assertEquals(await res.text(), `ok:/after-${i}`);
    }
    assertEquals(followUpHits, 3);
  } finally {
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});

Deno.test("componentFetch rejects with abort reason instead of truncated EOF when cancelled mid-stream", async () => {
  const { port1, port2 } = new MessageChannel();
  const lifetime = new AbortController();
  const hostTraffic = createComponentTrafficBudget();
  const workerTraffic = createComponentTrafficBudget();
  const firstChunkSize = 480 * 1024;
  const secondPullStarted = Promise.withResolvers<void>();
  const upstreamCancelled = Promise.withResolvers<void>();

  const http: PluginHttpClient = {
    fetch(path) {
      if (path === "/mid-abort") {
        let pulls = 0;
        const stream = new ReadableStream<Uint8Array>({
          async pull(controller) {
            pulls++;
            if (pulls === 1) {
              const first = new Uint8Array(firstChunkSize);
              first.fill(0x55);
              controller.enqueue(first);
              return;
            }
            secondPullStarted.resolve();
            // Keep the second pull pending until cancellation tears down the upstream stream.
            await upstreamCancelled.promise;
          },
          cancel() {
            upstreamCancelled.resolve();
          },
        });
        return Promise.resolve(
          new Response(stream, {
            status: 200,
            headers: { "content-type": "application/octet-stream" },
          }),
        );
      }
      return Promise.resolve(
        new Response(`ok:${path}`, {
          status: 200,
          headers: { "content-type": "text/plain" },
        }),
      );
    },
    install() {},
    dispose() {},
  };

  const hostTransport = fromMessagePort(port1, { peerLimits: COMPONENT_PEER_LIMITS });
  const workerTransport = fromMessagePort(port2, { peerLimits: COMPONENT_PEER_LIMITS });
  const hostConn = createActorConnection<Record<string, never>>(hostTransport, {
    actors: { host: { fetch: serveComponentFetch(http, lifetime.signal, hostTraffic) } },
    signal: lifetime.signal,
  });
  const workerConn = createActorConnection<FetchHostRpc>(workerTransport, {
    signal: lifetime.signal,
  });

  try {
    await Promise.all([hostConn.ready, workerConn.ready]);
    const hostActor = workerConn.actor("host");
    const fetchFn = componentFetch(
      (req, sig) => hostActor.fetch(req, sig),
      lifetime.signal,
      workerTraffic,
    );

    const abortController = new AbortController();
    const response = await fetchFn("/mid-abort", { signal: abortController.signal });
    assertEquals(response.status, 200);

    const bodyPromise = response.arrayBuffer();
    await secondPullStarted.promise;

    const abortReason = new DOMException("mid-stream abort", "AbortError");
    abortController.abort(abortReason);

    let caught: unknown;
    try {
      await bodyPromise;
    } catch (error) {
      caught = error;
    }
    assertEquals(caught, abortReason);

    // Upstream reader must be cancelled and host concurrency slots must all be available.
    await upstreamCancelled.promise;
    const followUps = await Promise.all(
      [1, 2, 3, 4].map(async (i) => {
        const res = await fetchFn(`/after-mid-abort-${i}`);
        assertEquals(res.status, 200);
        return await res.text();
      }),
    );
    assertEquals(followUps, [
      "ok:/after-mid-abort-1",
      "ok:/after-mid-abort-2",
      "ok:/after-mid-abort-3",
      "ok:/after-mid-abort-4",
    ]);
  } finally {
    upstreamCancelled.resolve();
    lifetime.abort();
    workerConn.close();
    hostConn.close();
    await Promise.allSettled([workerConn.completion, hostConn.completion]);
  }
});
