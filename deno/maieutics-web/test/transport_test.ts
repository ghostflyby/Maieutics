import { RenderStyles } from "../../maieutics-output-client/renderProtocol.ts";
import { assertEquals, assertRejects, assertStringIncludes } from "@std/assert";
import { boundedBytes, boundedJson, BrowserConnection, BrowserError } from "../transport.ts";
import { attachmentMarker } from "../attachments.ts";
import { probeRequest } from "../../maieutics-frontend/modelProbes.ts";

Deno.test("model endpoint probes preserve explicit model IDs and omit blank selections", async () => {
  const server = Deno.serve(
    { hostname: "127.0.0.1", port: 0, onListen() {} },
    async (request) =>
      Response.json([request.method, new URL(request.url).pathname, await request.json()]),
  );
  try {
    const connection = new BrowserConnection(
      `http://127.0.0.1:${server.addr.port}`,
      "a".repeat(64),
    );
    for (const model of ["  ", " vendor/model "]) {
      const { path, body } = probeRequest("a/b", model);
      assertEquals(await connection.request(path, new AbortController().signal, "POST", body), [
        "POST",
        "/v1/model/sources/a%2Fb/probe",
        model.trim() ? { model: "vendor/model" } : {},
      ]);
    }
  } finally {
    await server.shutdown();
  }
});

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

Deno.test("terminal transport lists sessions, streams a bounded snapshot, and posts input", async () => {
  const closed = Promise.withResolvers<void>();
  const requests: string[] = [];
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, (request) => {
    const url = new URL(request.url);
    requests.push(`${request.method} ${url.pathname}`);
    if (url.pathname.endsWith("/stream")) {
      assertEquals(url.searchParams.get("token"), "a".repeat(64));
      const { socket, response } = Deno.upgradeWebSocket(request);
      socket.onopen = () => {
        socket.send(JSON.stringify({
          type: "terminal.snapshot",
          sessionId: "terminal",
          state: "idle",
          version: 1,
          columns: 20,
          rows: 2,
          cursor: {
            row: 0,
            column: 0,
            visible: true,
            style: "block",
            blink: false,
            left: "",
            right: "",
            unambiguous: true,
          },
          alternateBuffer: false,
          lines: [{ row: 0, text: "ready" }],
          full: true,
          truncated: false,
          omittedCharacters: 0,
        }));
      };
      socket.onclose = () => closed.resolve();
      return response;
    }
    assertEquals(request.headers.get("Authorization"), `Bearer ${"a".repeat(64)}`);
    if (url.pathname.endsWith("/input")) return Response.json({ type: "terminal.frame" });
    if (url.pathname.endsWith("/interrupt")) return Response.json({ type: "terminal.frame" });
    if (url.pathname.endsWith("/resize")) {
      return Response.json({ type: "terminal.frame", columns: 100, rows: 40 });
    }
    return Response.json({
      terminals: [{ sessionId: "terminal", state: "idle", kind: "persistent" }],
    });
  });
  const owner = new AbortController();
  const connection = new BrowserConnection(`http://127.0.0.1:${server.addr.port}`, "a".repeat(64));
  try {
    assertEquals((await connection.terminals("session", owner.signal))[0].sessionId, "terminal");
    const stream = connection.terminalFrames("session", "terminal", owner.signal);
    assertEquals((await stream.next()).value?.type, "terminal.snapshot");
    await stream.return(undefined);
    assertEquals(
      (await connection.terminalInput("session", "terminal", "echo hi\n", owner.signal)).type,
      "terminal.frame",
    );
    assertEquals(
      (await connection.terminalInterrupt("session", "terminal", owner.signal)).type,
      "terminal.frame",
    );
    assertEquals(
      (await connection.terminalResize("session", "terminal", 100, 40, owner.signal)).columns,
      100,
    );
    await closed.promise;
    assertEquals(requests, [
      "GET /v1/agent/sessions/session/terminals",
      "GET /v1/agent/sessions/session/terminals/terminal/stream",
      "POST /v1/agent/sessions/session/terminals/terminal/input",
      "POST /v1/agent/sessions/session/terminals/terminal/interrupt",
      "POST /v1/agent/sessions/session/terminals/terminal/resize",
    ]);
  } finally {
    owner.abort();
    await server.shutdown();
  }
});

Deno.test("render snapshots share versioned styles while preserving each component scope", async () => {
  let version = "a".repeat(64);
  const requests: string[] = [];
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    const path = new URL(request.url).pathname;
    if (path === "/v1/render/markdown") {
      const body = await request.json();
      assertEquals(body.externalStyles, true);
      return Response.json({
        version: 1,
        documentId: body.documentId,
        html: "<p/>",
        styleVersion: version,
        css: body.documentId,
      });
    }
    requests.push(path);
    return Response.json({ css: version[0] });
  });
  const connection = new BrowserConnection(`http://127.0.0.1:${server.addr.port}`, "b".repeat(64));
  const signal = new AbortController().signal;
  try {
    assertEquals((await connection.renderMarkdown("one", "", signal)).css, "aone");
    assertEquals((await connection.renderMarkdown("two", "", signal)).css, "atwo");
    assertEquals(requests, [`/v1/render/styles/${version}`]);
    version = "c".repeat(64);
    assertEquals((await connection.renderMarkdown("three", "", signal)).css, "cthree");
    assertEquals(requests.length, 2);
    version = "../agent/session";
    await assertRejects(() => connection.renderMarkdown("four", "", signal), BrowserError);
    assertEquals(requests.length, 2);
  } finally {
    await server.shutdown();
  }
});

Deno.test("two pending renders share one stylesheet fetch and can cancel independently", async () => {
  const styles = new RenderStyles();
  const reply = Promise.withResolvers<unknown>();
  const owner = new AbortController();
  const snapshot = { styleVersion: "a".repeat(64), css: "local" };
  let calls = 0;
  const fetchStyles = (_: string, signal: AbortSignal) => {
    calls++;
    signal.addEventListener("abort", () => reply.reject(signal.reason), { once: true });
    return reply.promise;
  };
  const first = styles.expand(snapshot, fetchStyles, owner.signal);
  const second = styles.expand(snapshot, fetchStyles);
  owner.abort();
  await assertRejects(() => first, DOMException);
  reply.resolve({ css: "base" });
  assertEquals(await second, { ...snapshot, css: "baselocal" });
  assertEquals(calls, 1);
});
