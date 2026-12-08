/// <reference lib="deno.ns" />
/// <reference lib="es2024.promise" />
/// <reference lib="dom" />
import { assert, assertEquals, assertRejects } from "@std/assert";
import { FrontendClient } from "./client.ts";
import { FormActorGateway } from "./formActorGateway.ts";
import { FormActorHost } from "../maieutics-output-client/formActorHost.ts";
import { FormActorClient } from "../maieutics-output-client/formActorClient.ts";
import { createServer, Server } from "node:http";

async function budget<T>(task: Promise<T>): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      task,
      new Promise<never>((_, reject) => {
        timer = setTimeout(
          () => reject(new Error("Binary Actor protocol event did not arrive")),
          5000,
        );
      }),
    ]);
  } finally {
    clearTimeout(timer);
  }
}
function inbox<T>() {
  const values: T[] = [], waiters: Array<(value: T) => void> = [];
  return {
    push(value: T) {
      const waiter = waiters.shift();
      if (waiter) waiter(value);
      else values.push(value);
    },
    next(): Promise<T> {
      return values.length
        ? Promise.resolve(values.shift() as T)
        : new Promise((resolve) => waiters.push(resolve));
    },
  };
}
async function denied(endpoint: string): Promise<void> {
  const socket = new WebSocket(endpoint);
  const closed = new Promise<void>((resolve) =>
    socket.addEventListener("close", () => resolve(), { once: true })
  );
  const verdict = await budget(
    new Promise<string>((resolve) => {
      socket.addEventListener("open", () => resolve("opened"), { once: true });
      socket.addEventListener("error", () => resolve("denied"), { once: true });
    }),
  );
  if (verdict === "opened") socket.close();
  await budget(closed);
  assertEquals(verdict, "denied", "A guessed, consumed or revoked Actor capability cannot connect");
}

Deno.test("binary Actor gateway authenticates a one-use capability and revokes its physical connection", async () => {
  const lifetime = new AbortController();
  const accepted = Promise.withResolvers<WebSocket>();
  const gateway = new FormActorGateway({ log: () => {} });
  try {
    const endpoint = await gateway.listen(lifetime.signal, accepted.resolve);
    const wrong = new URL(endpoint);
    wrong.searchParams.set("actorToken", "0".repeat(64));
    await denied(wrong.href);
    const socket = new WebSocket(endpoint);
    const closed = new Promise<void>((resolve) =>
      socket.addEventListener("close", () => resolve(), { once: true })
    );
    await budget(
      new Promise<void>((resolve, reject) => {
        socket.addEventListener("open", () => resolve(), { once: true });
        socket.addEventListener("error", reject, { once: true });
      }),
    );
    const server = await budget(accepted.promise);
    const serverClosed = new Promise<void>((resolve) =>
      server.addEventListener("close", () => resolve(), { once: true })
    );
    await denied(endpoint);
    lifetime.abort();
    await budget(Promise.all([closed, serverClosed]));
    assertEquals(server.readyState, 3, "Revocation must close the accepted server endpoint");
    await denied(endpoint);
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});

Deno.test("Actor graphs cross actual WebSockets while the notebook bootstrap is forced through JSON", async () => {
  const owner = {};
  const updates = inbox<unknown>(), events = inbox<Record<string, unknown>>();
  const control: Record<string, unknown>[] = [];
  const frames: unknown[] = [];
  const gateway = new FormActorGateway({ log: () => {} });
  const json = (message: unknown) => JSON.parse(JSON.stringify(message));
  const host = new FormActorHost({
    session: () => "session",
    visible: () => true,
    listen: async (_owner, signal, accept) =>
      await gateway.listen(signal, (socket) => {
        const send = socket.send.bind(socket);
        socket.send = (message) => {
          frames.push(message);
          send(message);
        };
        socket.addEventListener("message", (event) => frames.push(event.data));
        accept(socket);
      }),
    handle: (_owner, message) => {
      const value = message as Record<string, unknown>;
      events.push(value);
      if (value.type === "mount") {
        const state: Record<string, unknown> = { bytes: new Uint8Array([0, 255, 128]) };
        state.self = state;
        state.alias = state.bytes;
        state.map = new Map([[state, state.bytes]]);
        host.post(owner, { source: "maieutics-form", type: "state", modelId: "model", state });
      }
      return Promise.resolve();
    },
    release: () => Promise.resolve(),
    post: (_owner, message) => {
      control.push(json(message));
      queueMicrotask(() => client.receive(json(message)));
      return Promise.resolve(true);
    },
    log: () => {},
  });
  const client = new FormActorClient({
    postMessage: (message) => {
      control.push(json(message));
      queueMicrotask(() => host.receive(owner, json(message)));
      return Promise.resolve(true);
    },
    receive: (message) => {
      updates.push(message);
      return Promise.resolve();
    },
    log: () => {},
  });
  try {
    client.send({ source: "maieutics-form", type: "mount", modelId: "model", viewId: "view" });
    assertEquals((await budget(events.next())).type, "mount");
    const update = await budget(updates.next()) as { state: Record<string, unknown> };
    assert(update.state.self === update.state);
    assert(update.state.alias === update.state.bytes);
    assertEquals(update.state.bytes, new Uint8Array([0, 255, 128]));
    assert((update.state.map as Map<unknown, unknown>).get(update.state) === update.state.bytes);
    const values: Record<string, unknown> = { bytes: new Uint8Array([7, 0, 255]) };
    values.self = values;
    client.send({
      source: "maieutics-form",
      type: "event",
      modelId: "model",
      viewId: "view",
      name: "submit",
      payload: { values },
    });
    const action = await budget(events.next()) as { payload: { values: Record<string, unknown> } };
    assert(action.payload.values.self === action.payload.values);
    assertEquals(action.payload.values.bytes, new Uint8Array([7, 0, 255]));
    assert(
      frames.length > 0 &&
        frames.every((value) => value instanceof Uint8Array || value instanceof ArrayBuffer),
      "Every wire data frame must remain binary",
    );
    assert(
      control.every((message) => message.type !== "frame"),
      "Actor data must never pass through notebook JSON messaging",
    );
  } finally {
    const results = await Promise.allSettled([client.dispose(), host.dispose(), gateway.dispose()]);
    assertEquals(
      results.filter((r) => r.status === "rejected"),
      [],
      "All binary channel owners must finish cleanup",
    );
  }
});

Deno.test("gateway disposal cancels pending external-URI resolution and joins the listener", async () => {
  const started = Promise.withResolvers<void>(), external = Promise.withResolvers<string>();
  const lifetime = new AbortController();
  const gateway = new FormActorGateway({
    externalUri: () => {
      started.resolve();
      return external.promise;
    },
    log: () => {},
  });
  const offered = gateway.listen(lifetime.signal, () => {});
  void offered.catch(() => {});
  try {
    await budget(started.promise);
    const disposing = gateway.dispose();
    await assertRejects(() => budget(offered));
    await budget(disposing);
  } finally {
    lifetime.abort();
    external.resolve("http://127.0.0.1/");
    await gateway.dispose();
  }
});

Deno.test("binary gateway preserves external routing prefixes and query parameters", async () => {
  const lifetime = new AbortController();
  const gateway = new FormActorGateway({
    externalUri: (address) => {
      const url = new URL(address);
      url.pathname = "/forwarded/";
      url.searchParams.set("tunnel", "test");
      return Promise.resolve(url.href);
    },
    log: () => {},
  });
  try {
    const endpoint = await gateway.listen(lifetime.signal, () => {});
    const url = new URL(endpoint);
    assert(url.pathname.startsWith("/forwarded/actor/"));
    assertEquals(url.searchParams.get("tunnel"), "test");
    const socket = new WebSocket(endpoint);
    const closed = new Promise<void>((resolve) =>
      socket.addEventListener("close", () => resolve(), { once: true })
    );
    await budget(
      new Promise<void>((resolve, reject) => {
        socket.onopen = () => resolve();
        socket.onerror = reject;
      }),
    );
    lifetime.abort();
    await budget(closed);
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});

Deno.test("throwing admission and log hooks still close the binary peer and report their failures", async () => {
  const lifetime = new AbortController();
  const admission = new Error("admission failed"), logging = new Error("log failed");
  const gateway = new FormActorGateway({
    log: () => {
      throw logging;
    },
  });
  try {
    const endpoint = await gateway.listen(lifetime.signal, () => {
      throw admission;
    });
    const socket = new WebSocket(endpoint);
    socket.onerror = () => {};
    await budget(
      new Promise<void>((resolve) =>
        socket.addEventListener("close", () => resolve(), { once: true })
      ),
    );
    assertEquals(socket.readyState, 3);
    const error = await assertRejects(() => gateway.dispose(), AggregateError);
    assertEquals(error.errors, [admission, logging]);
  } finally {
    lifetime.abort();
    await gateway.dispose().catch(() => {});
  }
});

Deno.test("failed endpoint publication closes the listening socket before reporting startup failure", async () => {
  const lifetime = new AbortController();
  const failed = new Error("port forwarding failed");
  let address = "";
  const gateway = new FormActorGateway({
    externalUri: (url) => {
      address = url;
      return Promise.reject(failed);
    },
    log: () => {},
  });
  try {
    const error = await assertRejects(() => gateway.listen(lifetime.signal, () => {}));
    assert(error === failed, "Startup must preserve its original failure");
    await assertRejects(() => fetch(address), TypeError);
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});

Deno.test("gateway server errors are owned between listening and the startup continuation", async () => {
  const failure = new Error("listener handoff sentinel");
  const injected = Promise.withResolvers<unknown>();
  const original = Server.prototype.listen;
  Server.prototype.listen = function (this: Server, ...args: unknown[]) {
    this.once("listening", () => {
      queueMicrotask(() => {
        try {
          this.emit("error", failure);
          injected.resolve(undefined);
        } catch (error) {
          injected.resolve(error);
        }
      });
    });
    return Reflect.apply(original, this, args);
  } as typeof original;
  const lifetime = new AbortController();
  const gateway = new FormActorGateway({ log: () => {} });
  const offered = gateway.listen(lifetime.signal, () => {});
  void offered.catch(() => {});
  try {
    assertEquals(await budget(injected.promise), undefined, "The error event must retain an owner");
    await assertRejects(() => budget(offered));
    const cleanup = await assertRejects(() => gateway.dispose(), AggregateError);
    assertEquals(cleanup.errors, [failure]);
  } finally {
    Server.prototype.listen = original;
    lifetime.abort();
    await offered.catch(() => {});
    await gateway.dispose().catch(() => {});
  }
});

Deno.test("gateway bind errors preserve the startup cause and finish cleanup before rejecting", async () => {
  const failure = new Error("bind failure sentinel");
  const original = Server.prototype.listen;
  Server.prototype.listen = function (this: Server) {
    queueMicrotask(() => this.emit("error", failure));
    return this;
  } as typeof original;
  const lifetime = new AbortController();
  const gateway = new FormActorGateway({ log: () => {} });
  try {
    assertEquals(await assertRejects(() => gateway.listen(lifetime.signal, () => {})), failure);
    await gateway.dispose();
  } finally {
    Server.prototype.listen = original;
    lifetime.abort();
    await gateway.dispose();
  }
});

async function drainStream(stream: ReadableStream<Uint8Array>): Promise<Uint8Array> {
  const chunks: Uint8Array[] = [];
  let total = 0;
  const reader = stream.getReader();
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      chunks.push(value);
      total += value.byteLength;
    }
  } finally {
    reader.releaseLock();
  }
  const combined = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    combined.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return combined;
}

Deno.test("binary upload gateway streams raw bytes once, supports CORS preflight, and denies reuse", async () => {
  const lifetime = new AbortController();
  const gateway = new FormActorGateway({
    externalUri: (address) => {
      const url = new URL(address);
      url.pathname = "/forwarded/";
      url.searchParams.set("tunnel", "upload");
      return Promise.resolve(url.href);
    },
    log: () => {},
  });
  try {
    const csp = await gateway.connectionSource(lifetime.signal);
    const origins = csp.split(" ");
    assertEquals(origins.length, 2);
    assert(origins[0].startsWith("ws://127.0.0.1:"));
    assert(origins[1].startsWith("http://127.0.0.1:"));

    let received: Uint8Array | undefined;
    const payload = new Uint8Array([0, 137, 80, 78, 71, 13, 10, 26, 10, 255, 128]);
    const endpoint = await gateway.offerUpload(
      lifetime.signal,
      1024,
      async (stream) => {
        received = await drainStream(stream);
        return { kind: "object", sha256: "abc", byteLength: received.byteLength };
      },
    );
    const url = new URL(endpoint);
    assert(url.pathname.startsWith("/forwarded/upload/"));
    assertEquals(url.searchParams.get("tunnel"), "upload");

    // Wrong token receives 403 with no CORS allowance.
    const wrong = new URL(endpoint);
    wrong.searchParams.set("uploadToken", "0".repeat(64));
    const denied = await fetch(wrong, { method: "POST", body: payload });
    assertEquals(denied.status, 403);
    assertEquals(denied.headers.get("access-control-allow-origin"), null);
    await denied.body?.cancel();

    // Preflight OPTIONS succeeds without consuming the one-use lease.
    const preflight = await fetch(endpoint, {
      method: "OPTIONS",
      headers: {
        "Origin": "vscode-webview://test",
        "Access-Control-Request-Method": "POST",
        "Access-Control-Request-Headers": "content-type",
        "Access-Control-Request-Private-Network": "true",
      },
    });
    assertEquals(preflight.status, 204);
    assertEquals(preflight.headers.get("access-control-allow-origin"), "*");
    assertEquals(preflight.headers.get("access-control-allow-private-network"), "true");
    await preflight.body?.cancel();

    // Authenticated POST delivers exact raw binary bytes without base64.
    const uploaded = await fetch(endpoint, {
      method: "POST",
      headers: { "Content-Type": "application/octet-stream" },
      body: payload,
    });
    assertEquals(uploaded.status, 200);
    assertEquals(uploaded.headers.get("access-control-allow-origin"), "*");
    assertEquals(await uploaded.json(), {
      kind: "object",
      sha256: "abc",
      byteLength: payload.byteLength,
    });
    assertEquals(received, payload);

    // Reusing the one-use endpoint is denied.
    const reuse = await fetch(endpoint, { method: "POST", body: payload });
    assertEquals(reuse.status, 403);
    await reuse.body?.cancel();
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});

Deno.test("binary upload gateway streams chunks incrementally to upstream FrontendClient without full buffering", async () => {
  const gateway = new FormActorGateway({ log: () => {} });
  const lifetime = new AbortController();
  const upstreamChunks: Uint8Array[] = [];
  const firstChunkArrived = Promise.withResolvers<void>();
  const upstream = createServer((req, res) => {
    if (req.headers.authorization !== "Bearer test-token") {
      res.writeHead(401);
      res.end();
      return;
    }
    let total = 0;
    req.on("data", (chunk: Buffer) => {
      const copy = new Uint8Array(chunk);
      upstreamChunks.push(copy);
      total += copy.byteLength;
      firstChunkArrived.resolve();
    });
    req.on("end", () => {
      const body = JSON.stringify({ sha256: "a".repeat(64), byteLength: total });
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(body);
    });
  });
  await new Promise<void>((resolve) => upstream.listen(0, "127.0.0.1", resolve));
  const address = upstream.address();
  assert(address && typeof address !== "string");
  const client = FrontendClient.fromDiscovery({
    version: 1,
    url: `http://127.0.0.1:${address.port}`,
    token: "test-token",
  });
  try {
    const endpoint = await gateway.offerUpload(
      lifetime.signal,
      1024,
      (stream, signal) => client.uploadObject("session-1", stream, signal),
    );
    let sourceController: ReadableStreamDefaultController<Uint8Array> | undefined;
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        sourceController = controller;
        controller.enqueue(new Uint8Array([1, 2, 3, 4]));
      },
    });
    const pendingUpload = fetch(endpoint, {
      method: "POST",
      headers: { "Content-Type": "application/octet-stream" },
      body,
    });
    // First chunk reaches the upstream backend BEFORE the client finishes sending chunk 2.
    await budget(firstChunkArrived.promise);
    assertEquals(upstreamChunks[0], new Uint8Array([1, 2, 3, 4]));
    sourceController?.enqueue(new Uint8Array([5, 6, 7]));
    sourceController?.close();
    const response = await budget(pendingUpload);
    assertEquals(response.status, 200);
    assertEquals(await response.json(), { sha256: "a".repeat(64), byteLength: 7 });
    const merged = new Uint8Array(upstreamChunks.reduce((sum, c) => sum + c.byteLength, 0));
    let offset = 0;
    for (const c of upstreamChunks) {
      merged.set(c, offset);
      offset += c.byteLength;
    }
    assertEquals(merged, new Uint8Array([1, 2, 3, 4, 5, 6, 7]));
  } finally {
    lifetime.abort();
    await gateway.dispose();
    await new Promise<void>((resolve) => upstream.close(() => resolve()));
  }
});

Deno.test("binary upload gateway returns an early upstream error and cancels unfinished forwarding", async () => {
  const gateway = new FormActorGateway({ maxConcurrentUploads: 1, log: () => {} });
  const owner = new AbortController();
  const forwardingAborted = Promise.withResolvers<void>();
  const upstream = createServer((request, response) => {
    request.once("data", () => {
      response.writeHead(409, { "Content-Type": "application/json" });
      response.end(JSON.stringify({ code: "upload_rejected", message: "Upload rejected" }));
    });
  });
  await new Promise<void>((resolve) => upstream.listen(0, "127.0.0.1", resolve));
  try {
    const address = upstream.address();
    assert(address && typeof address !== "string");
    const client = FrontendClient.fromDiscovery({
      version: 1,
      url: `http://127.0.0.1:${address.port}`,
      token: "test-token",
    });
    const endpoint = await gateway.offerUpload(owner.signal, 1024, (stream, signal) => {
      signal.addEventListener("abort", () => forwardingAborted.resolve(), { once: true });
      return client.uploadObject("session-1", stream, signal);
    });
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new Uint8Array([1, 2, 3]));
      },
    });
    const response = await budget(fetch(endpoint, { method: "POST", body, signal: owner.signal }));
    assertEquals(response.status, 409);
    assertEquals(await response.json(), { code: "upload_rejected", message: "Upload rejected" });
    await budget(forwardingAborted.promise);

    const next = await gateway.offerUpload(owner.signal, 1024, async (stream) => ({
      size: (await drainStream(stream)).byteLength,
    }));
    const accepted = await budget(fetch(next, { method: "POST", body: new Uint8Array([4]) }));
    assertEquals(accepted.status, 200);
    assertEquals(await accepted.json(), { size: 1 });
  } finally {
    owner.abort();
    await gateway.dispose();
    upstream.closeAllConnections();
    await new Promise<void>((resolve) => upstream.close(() => resolve()));
  }
});

Deno.test("binary upload gateway enforces maximum payload size and revokes leases on abort", async () => {
  const gateway = new FormActorGateway({ log: () => {} });
  const lifetime = new AbortController();
  try {
    let calls = 0;
    const oversizedUrl = await gateway.offerUpload(
      lifetime.signal,
      8,
      async (stream) => {
        calls++;
        await drainStream(stream);
        return { ok: true };
      },
    );
    const rejected = await fetch(oversizedUrl, {
      method: "POST",
      body: new Uint8Array(16),
    });
    assertEquals(rejected.status, 413);
    const body = await rejected.json() as { code: string };
    assertEquals(body.code, "payload_too_large");
    assertEquals(calls, 0);

    // Streaming body without Content-Length is also capped mid-stream.
    let streamedObservedBytes = 0;
    const streamedOversizedUrl = await gateway.offerUpload(
      lifetime.signal,
      8,
      async (stream) => {
        const reader = stream.getReader();
        try {
          for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            streamedObservedBytes += value.byteLength;
          }
        } finally {
          reader.releaseLock();
        }
        return { ok: true };
      },
    );
    const streamBody = new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new Uint8Array([1, 2, 3, 4]));
        controller.enqueue(new Uint8Array([5, 6, 7, 8, 9]));
        controller.close();
      },
    });
    const streamedRejected = await fetch(streamedOversizedUrl, {
      method: "POST",
      body: streamBody,
    });
    assertEquals(streamedRejected.status, 413);
    const streamedBody = await streamedRejected.json() as { code: string };
    assertEquals(streamedBody.code, "payload_too_large");
    assert(streamedObservedBytes <= 8);

    // Revoking an unused lease denies subsequent uploads immediately.
    const revokedController = new AbortController();
    const revokedUrl = await gateway.offerUpload(
      revokedController.signal,
      1024,
      () => Promise.resolve({ ok: true }),
    );
    revokedController.abort();
    const afterRevoke = await fetch(revokedUrl, {
      method: "POST",
      body: new Uint8Array([1, 2, 3]),
    });
    assertEquals(afterRevoke.status, 403);
    await afterRevoke.body?.cancel();

    // Disposing the gateway aborts an in-flight upload handler and joins cleanup.
    const entered = Promise.withResolvers<void>();
    const handlerAborted = Promise.withResolvers<void>();
    const inflightUrl = await gateway.offerUpload(
      lifetime.signal,
      1024,
      (_stream, signal) => {
        entered.resolve();
        return new Promise((_resolve, reject) => {
          signal.addEventListener("abort", () => {
            handlerAborted.resolve();
            reject(signal.reason);
          }, { once: true });
        });
      },
    );
    const pendingFetch = fetch(inflightUrl, {
      method: "POST",
      body: new Uint8Array([9, 8, 7]),
    }).catch(() => undefined);
    await budget(entered.promise);
    await budget(gateway.dispose());
    await budget(handlerAborted.promise);
    await budget(pendingFetch);
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});

Deno.test("binary upload gateway caps concurrent uploads and releases slots on finish", async () => {
  const gateway = new FormActorGateway({ maxConcurrentUploads: 1, log: () => {} });
  const lifetime = new AbortController();
  try {
    const firstEntered = Promise.withResolvers<void>();
    const releaseFirst = Promise.withResolvers<void>();
    const firstUrl = await gateway.offerUpload(
      lifetime.signal,
      1024,
      async (stream) => {
        firstEntered.resolve();
        const bytes = await drainStream(stream);
        await releaseFirst.promise;
        return { size: bytes.byteLength };
      },
    );
    const firstUpload = fetch(firstUrl, {
      method: "POST",
      body: new Uint8Array(8),
    });
    await budget(firstEntered.promise);

    // A second concurrent upload beyond maxConcurrentUploads receives 503.
    const secondUrl = await gateway.offerUpload(
      lifetime.signal,
      1024,
      async (stream) => ({ size: (await drainStream(stream)).byteLength }),
    );
    const second = await fetch(secondUrl, {
      method: "POST",
      body: new Uint8Array(6),
    });
    assertEquals(second.status, 503);
    assertEquals((await second.json() as { code: string }).code, "upload_capacity_exceeded");

    // Once the first upload completes, the slot is released for subsequent uploads.
    releaseFirst.resolve();
    const firstResponse = await budget(firstUpload);
    assertEquals(firstResponse.status, 200);
    assertEquals(await firstResponse.json(), { size: 8 });

    const thirdUrl = await gateway.offerUpload(
      lifetime.signal,
      1024,
      async (stream) => ({ size: (await drainStream(stream)).byteLength }),
    );
    const third = await fetch(thirdUrl, {
      method: "POST",
      body: new Uint8Array(10),
    });
    assertEquals(third.status, 200);
    assertEquals(await third.json(), { size: 10 });
  } finally {
    lifetime.abort();
    await gateway.dispose();
  }
});
