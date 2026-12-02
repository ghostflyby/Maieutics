import { assertEquals, assertRejects, assertStringIncludes } from "@std/assert";
import { boundedBytes, boundedJson, BrowserConnection, BrowserError } from "../transport.ts";
import { attachmentMarker } from "../attachments.ts";

Deno.test("browser transport retains bearer auth, bounds reads, and never announces IDE", async () => {
  const closed = Promise.withResolvers<void>();
  const requests: string[] = [];
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, (request) => {
    const url = new URL(request.url);
    requests.push(url.pathname);
    if (url.pathname.endsWith("/events")) {
      assertEquals(url.searchParams.get("ide"), null);
      assertEquals(url.searchParams.get("token"), "a".repeat(64));
      const { socket, response } = Deno.upgradeWebSocket(request);
      socket.onopen = () => socket.send(JSON.stringify({ type: "hello" }));
      socket.onclose = () => closed.resolve();
      return response;
    }
    assertEquals(request.headers.get("Authorization"), `Bearer ${"a".repeat(64)}`);
    return Response.json({ ok: true });
  });
  const owner = new AbortController();
  const connection = new BrowserConnection(`http://127.0.0.1:${server.addr.port}`, "a".repeat(64));
  const stream = connection.frames("session", "events", owner.signal);
  try {
    assertEquals(await connection.request("/v1/agent/capabilities", owner.signal), { ok: true });
    assertEquals((await stream.next()).value, { type: "hello" });
    owner.abort();
    await assertRejects(() => stream.next());
    await closed.promise;
    assertEquals(requests, ["/v1/agent/capabilities", "/v1/agent/sessions/session/events"]);
    await assertRejects(
      () => boundedBytes(new Response(new Uint8Array(8)), 4, new AbortController().signal),
      BrowserError,
      "上限",
    );
  } finally {
    owner.abort();
    await stream.return(undefined);
    await server.shutdown();
  }
});

Deno.test("bootstrap JSON is bounded and malformed replies retain typed protocol errors", async () => {
  const owner = new AbortController();
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    const { grant } = await request.json();
    if (grant === "malformed") return new Response("{");
    return Response.json({
      version: 1,
      url: new URL(request.url).origin,
      token: "a".repeat(64),
      futureField: grant === "oversized" ? "x".repeat(64_000) : "tolerated",
    });
  });
  const origin = `http://127.0.0.1:${server.addr.port}`;
  try {
    await assertRejects(
      () => BrowserConnection.authorize(origin, "oversized", owner.signal),
      BrowserError,
      "上限",
    );
    await assertRejects(
      () => BrowserConnection.authorize(origin, "malformed", owner.signal),
      BrowserError,
      "无效的 JSON",
    );
    assertEquals((await BrowserConnection.authorize(origin, "valid", owner.signal)).origin, origin);
  } finally {
    owner.abort();
    await server.shutdown();
  }
});

Deno.test("bounded JSON cancels overflow streams before parsing and accepts in-bound values", async () => {
  const owner = new AbortController();
  let cancelled = false;
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(new TextEncoder().encode('{"value":"overflow"}'));
    },
    cancel() {
      cancelled = true;
    },
  });
  await assertRejects(
    () => boundedJson(new Response(stream), 8, owner.signal),
    BrowserError,
    "上限",
  );
  assertEquals(cancelled, true);
  assertEquals(await boundedJson(new Response('{"ok":true}'), 32, owner.signal), { ok: true });
});

Deno.test("paused browser event consumers close rather than silently dropping frames", async () => {
  let peer: WebSocket | undefined;
  const closed = Promise.withResolvers<void>();
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, (request) => {
    const { socket, response } = Deno.upgradeWebSocket(request);
    peer = socket;
    socket.onopen = () => socket.send('{"type":"hello"}');
    socket.onclose = () => closed.resolve();
    return response;
  });
  const owner = new AbortController();
  const stream = new BrowserConnection(`http://127.0.0.1:${server.addr.port}`, "a".repeat(64))
    .frames("session", "events", owner.signal);
  try {
    await stream.next();
    for (let n = 0; n < 258; n++) peer?.send(JSON.stringify({ type: "text.delta", sequence: n }));
    await Promise.race([
      closed.promise,
      new Promise<never>((_, reject) => {
        const timeout = setTimeout(
          () => reject(new Error("bounded event queue failed to close its socket")),
          5000,
        );
        closed.promise.finally(() => clearTimeout(timeout));
      }),
    ]);
    await assertRejects(() => stream.next(), BrowserError, "容量");
  } finally {
    owner.abort();
    peer?.close();
    await stream.return(undefined);
    await server.shutdown();
  }
});

Deno.test("attachment marker uses the canonical grammar and discovery never crosses origins", () => {
  assertEquals(
    attachmentMarker("b".repeat(64), "image/png", 'a"\\\n.png'),
    `[[maieutics:object sha256=${"b".repeat(64)} mime=image/png name="a\\"\\\\ .png"]]`,
  );
  let rejected = false;
  try {
    BrowserConnection.fromDiscovery({
      version: 1,
      url: "http://127.0.0.1:2",
      token: "a".repeat(64),
    }, "http://127.0.0.1:1");
  } catch (error) {
    rejected = error instanceof BrowserError;
  }
  assertEquals(rejected, true);
  assertStringIncludes(
    attachmentMarker("b".repeat(64), "text/plain", "file.txt"),
    "mime=text/plain",
  );
});
