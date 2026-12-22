/// <reference lib="deno.window" />

import { assert, assertEquals, assertThrows } from "@std/assert";
import { FrontendClient } from "./client.ts";
import type { QueueState } from "./protocol.ts";
import { FrontendError, ProtocolVersion } from "./protocol.ts";
import {
  CommKind,
  type CommMessage,
  decodeCommEnvelope,
  encodeCommEnvelope,
} from "../shared/comm_codec.ts";

/** One events connection observed by the mock: its requested resume offset, a
 * sender for scripted frames, and a server-side close. */
interface MockEventsConnection {
  sinceSequence: number;
  resumeRunId: string | null;
  send(frame: unknown): void;
  close(): void;
}

/** Polls until the predicate holds or the deadline passes (frames and REST
 * answers race the test's assertions). */
async function waitFor(predicate: () => boolean, timeoutMs = 5000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!predicate()) {
    if (Date.now() > deadline) throw new Error("waitFor timed out");
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
}

/** A stand-in for the Maieutics frontend API: discovery + REST + one events
 * WebSocket session, implemented over `Deno.serve`. */
function startMockServer(): Promise<{
  url: string;
  discovery: unknown;
  shutdown(): Promise<void>;
  /** Sends a downlink comm frame to every open comms socket. */
  sendComm(message: CommMessage, sequence: number): void;
  /** The uplink comm frames clients sent, decoded. */
  receivedComms(): Promise<{ sequence: number; message: CommMessage }[]>;
  /** The events connections so far, in accept order. */
  eventConnections(): MockEventsConnection[];
  /** Scripts each events connection (invoked on open, after the hello). */
  onEventsConnection(handler: (connection: MockEventsConnection) => void): void;
  /** The input answers the mock received, in arrival order. */
  inputAnswers(): { requestId: string; body: { value: unknown; action?: unknown } }[];
  /** The JSON bodies posted to session creation and workspace assignment. */
  sessionBodies(): unknown[];
  /** The JSON bodies sent when deleting sessions. */
  deletedSessionBodies(): unknown[];
}> {
  let sockets: WebSocket[] = [];
  let broadcast: ((frame: unknown) => void) | null = null;
  let commsSockets: WebSocket[] = [];
  const commsReceived: { sequence: number; message: CommMessage }[] = [];
  const eventConnections: MockEventsConnection[] = [];
  let onEventsConnection: ((connection: MockEventsConnection) => void) | undefined;
  const inputAnswers: { requestId: string; body: { value: unknown; action?: unknown } }[] = [];
  const sessionBodies: unknown[] = [];
  const deletedSessionBodies: unknown[] = [];
  const abort = new AbortController();

  // The session task plane's fixture list: a full agent snapshot (working),
  // a settled one-shot terminal, and a catalog-identity entry of an unknown
  // authority with no status — the three shapes the list must tolerate.
  const agentSession = "a".repeat(32);
  const foreignTaskUri = `task://agent/${"f".repeat(32)}/0123456789abcdef0123456789abcdef`;
  const stuckTaskUri = `task://future/${agentSession}/task-stuck`;
  const mockTaskList = [
    {
      uri: `task://agent/${agentSession}/0123456789abcdef0123456789abcdef`,
      kind: "agent",
      status: "working",
      agent: {
        agentSessionId: agentSession,
        runId: "0123456789abcdef0123456789abcdef",
      },
    },
    {
      uri: `task://terminal/${agentSession}/ts-9e58c0d2`,
      kind: "terminal",
      status: "fail",
      terminal: {
        agentSessionId: agentSession,
        sessionId: "ts-9e58c0d2",
        state: "completed",
        exitCode: 2,
      },
    },
    {
      uri: stuckTaskUri,
      kind: "future",
      description: "A running future task.",
    },
  ];
  const server = Deno.serve(
    { port: 0, hostname: "127.0.0.1", signal: abort.signal },
    async (request) => {
      const url = new URL(request.url);
      const authorization = request.headers.get("Authorization");
      const tokenInQuery = url.searchParams.get("token");
      const authorized = authorization === "Bearer test-token" || tokenInQuery === "test-token";
      if (!authorized) return json(401, { code: "unauthorized", message: "no" });

      if (url.pathname === "/v1/agent/capabilities") {
        return json(200, {
          protocolVersion: ProtocolVersion,
          serverVersion: "0.0.0-test",
          session: { id: "a".repeat(32), turns: 0, persistenceEnabled: false },
          workspaceRoot: "/repos/alpha",
        });
      }

      if (
        url.pathname === "/v1/model/sources/vendor%2Fcustom/probe" && request.method === "POST"
      ) {
        const body = await request.json() as { model?: string };
        return json(200, { model: body.model ?? "default", functionCalling: true });
      }

      if (url.pathname === "/v1/model/probes") {
        if (request.method === "GET") return json(200, [{ model: "chosen" }]);
        if (request.method === "DELETE") return new Response(null, { status: 204 });
      }

      if (
        url.pathname.startsWith("/v1/agent/sessions/") &&
        url.pathname.endsWith("/workspace") && request.method === "POST"
      ) {
        const body = await request.json() as Record<string, unknown>;
        sessionBodies.push(body);
        return json(200, {
          id: url.pathname.split("/")[4],
          turns: 0,
          persistenceEnabled: true,
          ...body,
        });
      }

      if (
        /^\/v1\/agent\/sessions\/[^/]+$/.test(url.pathname) && request.method === "DELETE"
      ) {
        const body = request.headers.get("content-type")?.includes("application/json")
          ? await request.json() as Record<string, unknown>
          : undefined;
        deletedSessionBodies.push(body);
        return json(200, {
          deletedId: url.pathname.split("/").pop(),
          session: {
            id: "c".repeat(32),
            turns: 0,
            persistenceEnabled: true,
            ...body,
          },
        });
      }

      if (url.pathname === "/v1/agent/sessions") {
        if (request.method === "POST") {
          const body = await request.json() as Record<string, unknown>;
          sessionBodies.push(body);
          return json(200, {
            id: "a".repeat(32),
            turns: 0,
            persistenceEnabled: true,
            ...body,
          });
        }
        return json(200, [{
          id: "a".repeat(32),
          turns: 2,
          createdAt: "2026-09-08T09:00:00Z",
          lastActivityAt: "2026-09-08T10:00:00Z",
          title: "Design review",
          preview: "First question",
          workspaceRoot: "/repos/alpha",
        }]);
      }

      if (url.pathname.endsWith("/rename") && request.method === "POST") {
        const body = await request.json() as { title: string };
        if (body.title.length > 200) {
          return json(400, { code: "invalid_request", message: "too long" });
        }
        const cleared = body.title.trim() === "";
        // The real server omits null fields on write, so a cleared answer
        // carries no title key at all.
        return json(
          200,
          cleared ? { id: "a".repeat(32) } : { id: "a".repeat(32), title: body.title },
        );
      }

      if (url.pathname.endsWith("/gc")) {
        return json(200, { markdown: "**GC** removed 3 unreferenced object(s)" });
      }

      if (url.pathname.endsWith("/repair")) {
        return json(200, { markdown: "**View** ensured 4 object link(s)" });
      }

      if (url.pathname === "/v1/agent/sessions/session%2Fmemory/memory") {
        if (request.method === "GET") return json(200, { notes: [] });
        if (request.method === "POST") {
          const note = await request.json();
          return json(200, { note: { ...note, id: note.id ?? "note-id" } });
        }
      }
      if (
        url.pathname === "/v1/agent/sessions/session%2Fmemory/memory/note-id" &&
        request.method === "DELETE"
      ) {
        return json(200, { deleted: url.searchParams.get("scope") === "project" });
      }

      // The session task plane: list, single read, cancel by URI. The mock
      // mirrors the planned Frontend routes (`/v1/agent/sessions/{sid}/tasks…`)
      // and the control channel's error mapping (task_forbidden → 403).
      const tasksMatch = url.pathname.match(
        /^\/v1\/agent\/sessions\/([^/]+)\/tasks(?:\/cancel|(?:\/([^/]+)\/([^/]+)))?$/,
      );
      if (tasksMatch !== null) {
        if (request.method === "POST") {
          const body = await request.json() as { uri?: string };
          if (typeof body.uri !== "string" || !body.uri.startsWith("task://")) {
            return json(400, { code: "resource_invalid_uri", message: "not a task URI" });
          }
          if (body.uri === foreignTaskUri) {
            return json(403, { code: "task_forbidden", message: "not your session's task" });
          }
          if (body.uri === stuckTaskUri) {
            return json(502, { code: "task_cancel_failed", message: "the source refused" });
          }
          const found = mockTaskList.find((task) => task.uri === body.uri);
          if (found === undefined) {
            return json(404, { code: "resource_not_found", message: body.uri });
          }
          return json(200, { ...found, status: "cancel" });
        }
        if (request.method === "GET" && tasksMatch[2] === undefined) {
          return json(200, mockTaskList);
        }
        if (request.method === "GET") {
          const [kind, id] = [tasksMatch[2], tasksMatch[3]];
          const found = mockTaskList.find((task) =>
            task.kind === kind && (task.uri.endsWith(id ?? "") || task.terminal?.sessionId === id)
          );
          if (found === undefined) {
            return json(404, { code: "resource_not_found", message: url.pathname });
          }
          return json(200, { ...found, status: found.status ?? "working" });
        }
      }

      if (url.pathname.startsWith("/v1/agent/sessions/") && url.pathname.includes("/terminals")) {
        const terminalFrame = {
          type: "terminal.snapshot",
          sessionId: "ts-1",
          state: "idle",
          version: 3,
          columns: 120,
          rows: 30,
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
        };
        if (url.pathname.endsWith("/stream")) {
          const { response, socket } = Deno.upgradeWebSocket(request);
          socket.onopen = () => {
            socket.send(JSON.stringify(terminalFrame));
            socket.send(JSON.stringify({ ...terminalFrame, type: "terminal.closed" }));
          };
          return response;
        }
        if (request.method === "POST") {
          const body = await request.json().catch(() => undefined) as
            | { columns?: number; rows?: number }
            | undefined;
          if (url.pathname.endsWith("/resize")) {
            assertEquals(body?.columns, 100);
            assertEquals(body?.rows, 40);
            return json(200, { ...terminalFrame, columns: 100, rows: 40 });
          }
          return json(200, terminalFrame);
        }
        return json(200, {
          terminals: [{ sessionId: "ts-1", state: "idle", kind: "persistent" }],
        });
      }

      if (url.pathname.startsWith("/v1/agent/inputs/")) {
        // Captures the answer body verbatim. The action's presence is load-bearing: the
        // elicitation consumer treats an absent action as accept, but the approval vocabulary
        // deliberately denies on absence, so a client that omits "accept" turns "allow once"
        // into a denial.
        const body = await request.json() as { value: unknown; action?: unknown };
        inputAnswers.push({ requestId: url.pathname.slice("/v1/agent/inputs/".length), body });
        return json(200, {});
      }

      if (url.pathname === "/v1/agent/sessions/turns" || url.pathname.endsWith("/turns")) {
        const body = await request.json() as { text: string };
        if (body.text.startsWith("%")) {
          return json(200, { markdown: "### status", sessionId: "a".repeat(32) });
        }
        return new Response(JSON.stringify({ runId: "b".repeat(32) }), {
          status: 202,
          headers: { "content-type": "application/json" },
        });
      }

      if (url.pathname.endsWith("/comms") && request.headers.get("upgrade") === "websocket") {
        const { response, socket } = Deno.upgradeWebSocket(request);
        socket.binaryType = "arraybuffer";
        socket.onopen = () => {
          commsSockets.push(socket);
          socket.send(JSON.stringify({ live: [], replayed: false, truncated: false }));
        };
        socket.onclose = () => {
          commsSockets = commsSockets.filter((target) => target !== socket);
        };
        socket.onmessage = (event) => {
          if (typeof event.data === "string") return;
          const decoded = decodeCommEnvelope(new Uint8Array(event.data));
          commsReceived.push(decoded);
        };
        return response;
      }

      if (url.pathname.endsWith("/events") && request.headers.get("upgrade") === "websocket") {
        const { response, socket } = Deno.upgradeWebSocket(request);
        const sinceSequence = Number(url.searchParams.get("sinceSequence") ?? "0");
        socket.onopen = () => {
          sockets.push(socket);
          broadcast ??= (frame) => {
            for (const target of sockets) target.send(JSON.stringify(frame));
          };
          broadcast({ type: "hello", session: { id: "a".repeat(32), turns: 0 } });
          const connection: MockEventsConnection = {
            sinceSequence,
            resumeRunId: url.searchParams.get("resumeRunId"),
            send: (frame) => socket.send(JSON.stringify(frame)),
            close: () => socket.close(),
          };
          eventConnections.push(connection);
          onEventsConnection?.(connection);
        };
        socket.onclose = () => {
          sockets = sockets.filter((target) => target !== socket);
        };
        return response;
      }

      return json(404, { code: "not_found", message: url.pathname });
    },
  );

  const url = `http://127.0.0.1:${server.addr.port}`;
  return Promise.resolve({
    url,
    discovery: { version: 1, url, token: "test-token", pid: 1234 },
    sendComm: (message, sequence) => {
      const payload = encodeCommEnvelope(sequence, message);
      for (const target of commsSockets) target.send(payload);
    },
    receivedComms: () => Promise.resolve(commsReceived),
    eventConnections: () => [...eventConnections],
    onEventsConnection: (handler) => {
      onEventsConnection = handler;
    },
    inputAnswers: () => inputAnswers.map((entry) => ({ ...entry })),
    sessionBodies: () => sessionBodies,
    deletedSessionBodies: () => deletedSessionBodies,
    shutdown: async () => {
      // Upgraded WebSocket requests and keep-alive connections are long-lived: on Linux,
      // shutdown() waits for them. Close every open socket and abort the serve signal so
      // the shutdown is forced instead of waiting.
      for (const socket of [...sockets, ...commsSockets]) {
        try {
          socket.close();
        } catch {
          // Already closed.
        }
      }

      sockets = [];
      commsSockets = [];
      abort.abort();
      await server.shutdown();
    },
  });
}

function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json" },
  });
}

Deno.test("client builds from a discovery object", async () => {
  const { url, discovery, shutdown } = await startMockServer();
  try {
    const client = FrontendClient.fromDiscovery(discovery);
    assertEquals(client.baseUrl, url);
    const capabilities = await client.capabilities();
    assertEquals(capabilities.protocolVersion, ProtocolVersion);
  } finally {
    await shutdown();
  }
});

Deno.test("model endpoint probes encode source IDs, forward model selection, and manage the cache", async () => {
  const { discovery, shutdown } = await startMockServer();
  try {
    const client = FrontendClient.fromDiscovery(discovery);
    assertEquals((await client.probeModelEndpoint("vendor/custom")).model, "default");
    const result = await client.probeModelEndpoint("vendor/custom", "chosen");
    assertEquals(result.model, "chosen");
    assert(result.functionCalling);
    assertEquals((await client.endpointProbes()).map((probe) => probe.model), ["chosen"]);
    await client.clearEndpointProbes();
  } finally {
    await shutdown();
  }
});

Deno.test("client rejects foreign discovery versions", () => {
  assertThrows(() =>
    FrontendClient.fromDiscovery({ version: 99, url: "http://127.0.0.1:1", token: "x" })
  );
});

Deno.test("turn submission distinguishes commands from runs", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const command = await client.submitTurn("a".repeat(32), "%status");
    assertEquals(command, { kind: "command", markdown: "### status", sessionId: "a".repeat(32) });
    const turn = await client.submitTurn("a".repeat(32), "hello");
    assertEquals(turn, { kind: "turn", runId: "b".repeat(32) });
  } finally {
    await shutdown();
  }
});

Deno.test("stored sessions carry display metadata and capabilities carry the workspace", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const capabilities = await client.capabilities();
    assertEquals(capabilities.workspaceRoot, "/repos/alpha");

    const [session] = await client.listSessions();
    assertEquals(session.title, "Design review");
    assertEquals(session.preview, "First question");
    assertEquals(session.workspaceRoot, "/repos/alpha");
  } finally {
    await shutdown();
  }
});

Deno.test("session creation and assignment send and return workspace ownership", async () => {
  const { discovery, shutdown, sessionBodies, deletedSessionBodies } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const created = await client.newSession(undefined, {
      id: "file:///repos/alpha",
      label: "Alpha",
    });
    assertEquals(created.workspaceId, "file:///repos/alpha");
    assertEquals(created.workspaceLabel, "Alpha");

    const assigned = await client.assignWorkspace("b".repeat(32), {
      id: "file:///repos/beta",
      label: "Beta",
    });
    assertEquals(assigned.workspaceId, "file:///repos/beta");
    assertEquals(assigned.workspaceLabel, "Beta");
    assertEquals(sessionBodies(), [
      { workspaceId: "file:///repos/alpha", workspaceLabel: "Alpha" },
      { workspaceId: "file:///repos/beta", workspaceLabel: "Beta" },
    ]);

    const deleted = await client.deleteSession("b".repeat(32), undefined, {
      id: "file:///repos/beta",
      label: "Beta",
    });
    assertEquals(deleted.deletedId, "b".repeat(32));
    assertEquals(deleted.session?.workspaceId, "file:///repos/beta");
    assertEquals(deleted.session?.workspaceLabel, "Beta");
    assertEquals(deletedSessionBodies(), [
      { workspaceId: "file:///repos/beta", workspaceLabel: "Beta" },
    ]);
  } finally {
    await shutdown();
  }
});

Deno.test("rename and maintenance endpoints answer with typed shapes", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const title = await client.renameSession("a".repeat(32), "Design review");
    assertEquals(title, "Design review");
    // An empty title clears; the server answers with an omitted (undefined) title.
    const cleared = await client.renameSession("a".repeat(32), " ");
    assertEquals(cleared, undefined);

    const gc = await client.pruneObjects("a".repeat(32), 12);
    assert(gc.includes("GC"));
    const view = await client.repairObjectView("a".repeat(32));
    assert(view.includes("View"));
  } finally {
    await shutdown();
  }
});

Deno.test("rename over the cap surfaces the typed invalid request", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const failure = await client.renameSession("a".repeat(32), "x".repeat(201))
      .then(() => null, (error: unknown) => error);
    assert(failure instanceof FrontendError);
    assertEquals(failure.code, "invalid_request");
  } finally {
    await shutdown();
  }
});

Deno.test("memory reads and mutates notes in the addressed session and scope", async () => {
  const { discovery, shutdown } = await startMockServer();
  try {
    const client = FrontendClient.fromDiscovery(discovery);
    const memory = client.memory("session/memory", AbortSignal.timeout(5000));
    assertEquals((await memory.list()).notes, []);
    const { note } = await memory.write({ scope: "project", text: "one\ntwo" });
    assertEquals(note.text, "one\ntwo");
    const edited = await memory.write({ scope: note.scope, id: note.id, text: "edited" });
    assertEquals(edited.note.id, note.id);
    assertEquals((await memory.remove(edited.note)).deleted, true);
  } finally {
    await shutdown();
  }
});

Deno.test("events stream yields frames and requires the bearer token", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const controller = new AbortController();
    const iterator = client.events("a".repeat(32), { signal: controller.signal })
      [Symbol.asyncIterator]();
    const first = await iterator.next();
    assertEquals(first.value?.type, "hello");
    controller.abort();
    const rest = await iterator.next();
    assert(rest.done ?? true);
  } finally {
    await shutdown();
  }
});

Deno.test("events resume passes the live run's last sequence, not an earlier run's", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const controller = new AbortController();
    const iterator = client.events("a".repeat(32), { signal: controller.signal })
      [Symbol.asyncIterator]();
    assertEquals((await iterator.next()).value?.type, "hello");

    // Run A streamed to sequence 60 and settled (its terminal frame retires
    // its sequence space — wire order puts it before the next run starts);
    // run B replaced it and is at sequence 5 (the session's single-run gate
    // keeps one run in flight).
    const runA = "1".repeat(32);
    const runB = "2".repeat(32);
    eventConnections()[0].send({ type: "run.started", runId: runA });
    for (let sequence = 58; sequence <= 60; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: runA, sequence, text: "x" });
    }
    eventConnections()[0].send({ type: "run.completed", runId: runA, sequence: 61 });
    eventConnections()[0].send({ type: "run.started", runId: runB });
    for (let sequence = 1; sequence <= 5; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: runB, sequence, text: "y" });
    }
    for (let i = 0; i < 11; i++) await iterator.next();

    // The server drops the connection; pulling drives the reconnect and the
    // next frame is the new connection's hello.
    eventConnections()[0].close();
    assertEquals((await iterator.next()).value?.type, "hello");
    assertEquals(eventConnections().length, 2);
    // The offset is run B's mark (5), never run A's high-water (60): one
    // monotonic offset would filter every remaining frame of the live run.
    assertEquals(eventConnections()[1].sinceSequence, 5);
    assertEquals(eventConnections()[1].resumeRunId, runB);
    controller.abort();
    await iterator.next();
  } finally {
    await shutdown();
  }
});

Deno.test("events resume starts from zero when no run is still live", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const controller = new AbortController();
    const iterator = client.events("a".repeat(32), { signal: controller.signal })
      [Symbol.asyncIterator]();
    assertEquals((await iterator.next()).value?.type, "hello");

    // Run A settled: its terminal frame ends its sequence space, so nothing
    // observed for it is a meaningful offset for the next connection.
    const runA = "1".repeat(32);
    eventConnections()[0].send({ type: "run.started", runId: runA });
    eventConnections()[0].send({ type: "text.delta", runId: runA, sequence: 1, text: "x" });
    eventConnections()[0].send({ type: "text.delta", runId: runA, sequence: 2, text: "y" });
    eventConnections()[0].send({ type: "run.completed", runId: runA, sequence: 3 });
    for (let i = 0; i < 4; i++) await iterator.next();

    eventConnections()[0].close();
    assertEquals((await iterator.next()).value?.type, "hello");
    assertEquals(eventConnections().length, 2);
    assertEquals(eventConnections()[1].sinceSequence, 0);
    assertEquals(eventConnections()[1].resumeRunId, null);
    controller.abort();
    await iterator.next();
  } finally {
    await shutdown();
  }
});

for (const observed of ["projection", "native start"] as const) {
  Deno.test(`events resume identifies a run observed by the ${observed} before any delta`, async () => {
    const { discovery, shutdown, eventConnections } = await startMockServer();
    const client = FrontendClient.fromDiscovery(discovery);
    const controller = new AbortController();
    const runId = "1".repeat(32);
    const iterator = client.events("a".repeat(32), {
      signal: AbortSignal.any([controller.signal, AbortSignal.timeout(5000)]),
      observedRunId: () => observed === "projection" ? runId : undefined,
    });
    try {
      await iterator.next();
      if (observed === "native start") {
        eventConnections()[0].send({ type: "run.started", runId, runActive: true });
        assertEquals((await iterator.next()).value?.runId, runId);
      }
      eventConnections()[0].close();
      assertEquals((await iterator.next()).value?.type, "hello");
      assertEquals(eventConnections()[1].sinceSequence, 0);
      assertEquals(eventConnections()[1].resumeRunId, runId);
    } finally {
      controller.abort();
      await iterator.return(undefined);
      await shutdown();
    }
  });
}

Deno.test("replayed frames within a run are delivered exactly once", async () => {
  const { discovery, shutdown, onEventsConnection } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const runB = "2".repeat(32);
    // The first connection streams the run to sequence 3 and drops; the
    // reconnect's replay window overlaps (2 and 3 again) before continuing.
    onEventsConnection((connection) => {
      if (connection.sinceSequence === 0) {
        connection.send({ type: "run.started", runId: runB });
        for (let sequence = 1; sequence <= 3; sequence++) {
          connection.send({ type: "text.delta", runId: runB, sequence, text: "x" });
        }
        setTimeout(() => connection.close(), 25);
        return;
      }
      for (let sequence = 2; sequence <= 4; sequence++) {
        connection.send({ type: "text.delta", runId: runB, sequence, text: "x" });
      }
    });

    const sequences: number[] = [];
    for await (const frame of client.events("a".repeat(32))) {
      if (typeof frame.sequence !== "number") continue;
      sequences.push(frame.sequence);
      if (frame.sequence === 4) break;
    }
    // The overlap (2, 3) is deduplicated against the run's high-water mark.
    assertEquals(sequences, [1, 2, 3, 4]);
  } finally {
    await shutdown();
  }
});

Deno.test("child run frames never raise the reconnect offset", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const controller = new AbortController();
    const iterator = client.events("a".repeat(32), { signal: controller.signal })
      [Symbol.asyncIterator]();
    assertEquals((await iterator.next()).value?.type, "hello");

    // The parent run is live at mark 5 while its subagent child (ADR 0030)
    // streams its own run-local sequence space up to 30. The child's
    // run-local numbers must never claim the reconnect offset: the offset
    // feeds the server's sinceSequence filter, and a raised offset would
    // silently drop every remaining parent frame.
    const parent = "1".repeat(32);
    const child = "3".repeat(32);
    eventConnections()[0].send({ type: "run.started", runId: parent });
    for (let sequence = 1; sequence <= 5; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: parent, sequence, text: "p" });
    }
    eventConnections()[0].send({ type: "run.started", runId: child });
    for (let sequence = 1; sequence <= 30; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: child, sequence, text: "c" });
    }
    for (let i = 0; i < 37; i++) await iterator.next();

    eventConnections()[0].close();
    assertEquals((await iterator.next()).value?.type, "hello");
    assertEquals(eventConnections().length, 2);
    // The offset is the live PARENT's mark (5), never the child's 30.
    assertEquals(eventConnections()[1].sinceSequence, 5);
    controller.abort();
    await iterator.next();
  } finally {
    await shutdown();
  }
});

Deno.test("child run.started keeps the parent's dedupe mark across reconnects", async () => {
  const { discovery, shutdown, onEventsConnection } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const parent = "1".repeat(32);
    const child = "3".repeat(32);
    onEventsConnection((connection) => {
      if (connection.sinceSequence === 0) {
        connection.send({ type: "run.started", runId: parent });
        for (let sequence = 1; sequence <= 3; sequence++) {
          connection.send({ type: "text.delta", runId: parent, sequence, text: "x" });
        }
        // The child announces itself mid-parent: this frame must not wipe
        // the parent's high-water mark.
        connection.send({ type: "run.started", runId: child });
        setTimeout(() => connection.close(), 25);
        return;
      }
      // The reconnect replays the parent's whole window and continues.
      for (let sequence = 1; sequence <= 5; sequence++) {
        connection.send({ type: "text.delta", runId: parent, sequence, text: "x" });
      }
    });

    const sequences: number[] = [];
    for await (const frame of client.events("a".repeat(32))) {
      if (frame.runId !== parent || typeof frame.sequence !== "number") continue;
      sequences.push(frame.sequence);
      if (frame.sequence === 5) break;
    }
    // A wiped mark would re-deliver 1..3 on every reconnect (the parent
    // answer text rendering three times over).
    assertEquals(sequences, [1, 2, 3, 4, 5]);
  } finally {
    await shutdown();
  }
});

Deno.test("zero-offset parent replay keeps the child's own dedupe mark", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  const controller = new AbortController();
  const iterator = client.events("a".repeat(32), {
    signal: AbortSignal.any([controller.signal, AbortSignal.timeout(5000)]),
  });
  try {
    assertEquals((await iterator.next()).value?.type, "hello");
    const parent = "1".repeat(32);
    const child = "3".repeat(32);
    const parentStart = { type: "run.started", runId: parent, runActive: true };
    const childStart = { type: "run.started", runId: child };
    eventConnections()[0].send(parentStart);
    eventConnections()[0].send(childStart);
    for (let sequence = 1; sequence <= 3; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: child, sequence, text: "c" });
    }
    assertEquals((await iterator.next()).value?.runId, parent);
    assertEquals((await iterator.next()).value?.runId, child);
    for (let sequence = 1; sequence <= 3; sequence++) {
      assertEquals((await iterator.next()).value?.sequence, sequence);
    }

    eventConnections()[0].close();
    assertEquals((await iterator.next()).value?.type, "hello");
    assertEquals(eventConnections()[1].resumeRunId, parent);
    assertEquals(eventConnections()[1].sinceSequence, 0);
    eventConnections()[1].send(parentStart);
    eventConnections()[1].send(childStart);
    for (let sequence = 2; sequence <= 4; sequence++) {
      eventConnections()[1].send({ type: "text.delta", runId: child, sequence, text: "c" });
    }
    assertEquals((await iterator.next()).value?.runId, parent);
    assertEquals((await iterator.next()).value?.runId, child);
    assertEquals((await iterator.next()).value?.sequence, 4);
  } finally {
    controller.abort();
    await iterator.return(undefined);
    await shutdown();
  }
});

Deno.test("child terminal frames retire the child; the next run starts clean", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    const controller = new AbortController();
    const iterator = client.events("a".repeat(32), { signal: controller.signal })
      [Symbol.asyncIterator]();
    assertEquals((await iterator.next()).value?.type, "hello");

    const parent = "1".repeat(32);
    const child = "3".repeat(32);
    const next = "4".repeat(32);
    eventConnections()[0].send({ type: "run.started", runId: parent });
    eventConnections()[0].send({ type: "text.delta", runId: parent, sequence: 1, text: "p" });
    eventConnections()[0].send({ type: "run.started", runId: child });
    for (let sequence = 1; sequence <= 30; sequence++) {
      eventConnections()[0].send({ type: "text.delta", runId: child, sequence, text: "c" });
    }
    eventConnections()[0].send({ type: "run.completed", runId: child });
    eventConnections()[0].send({ type: "run.completed", runId: parent, sequence: 2 });
    // The next TOP-LEVEL run starts: it must be classified as top-level
    // (not as a child of the retired parent) and the child's high-water 30
    // must not leak into its resume request.
    eventConnections()[0].send({ type: "run.started", runId: next });
    eventConnections()[0].send({ type: "text.delta", runId: next, sequence: 1, text: "n" });
    eventConnections()[0].send({ type: "text.delta", runId: next, sequence: 2, text: "n" });
    for (let i = 0; i < 38; i++) await iterator.next();

    eventConnections()[0].close();
    assertEquals((await iterator.next()).value?.type, "hello");
    assertEquals(eventConnections().length, 2);
    assertEquals(eventConnections()[1].sinceSequence, 2);
    controller.abort();
    await iterator.next();
  } finally {
    await shutdown();
  }
});

Deno.test("events tolerate a failed open without unhandled rejections", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  // The server is gone: every open attempt fails. The open promise's
  // rejection is consumed by the generator (reconnect is driven by the
  // message loop ending), so nothing escapes as an unhandled rejection.
  await shutdown();
  const controller = new AbortController();
  const iterator = client.events("a".repeat(32), { signal: controller.signal })
    [Symbol.asyncIterator]();
  await new Promise((resolve) => setTimeout(resolve, 400));
  controller.abort();
  const rest = await iterator.next();
  assert(rest.done ?? true);
});

Deno.test("comm socket negotiates the hello and relays frames both ways", async () => {
  const { discovery, shutdown, sendComm, receivedComms } = await startMockServer();
  try {
    const client = FrontendClient.fromDiscovery(discovery);
    const comms = await client.commSocket("a".repeat(32));
    try {
      assertEquals(comms.hello.live.length, 0);
      assertEquals(comms.hello.replayed, false);

      // Downlink: the server's envelope sequence reaches the consumer decoded.
      const frames: { sequence: number; commId: string }[] = [];
      const pump = (async () => {
        for await (const frame of comms.messages) {
          if (frame.kind === "comm") {
            frames.push({ sequence: frame.sequence, commId: frame.message.commId });
            return;
          }
        }
      })();
      sendComm({
        kind: CommKind.Open,
        commId: "w1",
        targetName: "anywidget",
        data: { ready: true },
        buffers: [],
      }, 1);
      await pump;

      // Uplink: the codec frame the server receives carries buffers natively.
      comms.send({
        kind: CommKind.Message,
        commId: "w1",
        data: { click: 1 },
        buffers: [new Uint8Array([0xEF])],
      });
      let received = await receivedComms();
      const deadline = Date.now() + 5000;
      while (received.length === 0 && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 25));
        received = await receivedComms();
      }
      assertEquals(received.length, 1);
      assertEquals(received[0].message.commId, "w1");
      assertEquals(received[0].message.data, { click: 1 });
      assertEquals(
        received[0].message.buffers[0],
        new Uint8Array([0xEF]),
      );
    } finally {
      comms.close();
    }
  } finally {
    await shutdown();
  }
});

Deno.test("task list, single read, and cancel round-trip the task plane", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  const sessionId = "a".repeat(32);
  try {
    const tasks = await client.listTasks(sessionId);
    assertEquals(tasks.length, 3);
    // The full snapshot shape parses through; the unknown authority's
    // catalog-identity entry has no status and the type leaves it optional.
    assertEquals(tasks[0].kind, "agent");
    assertEquals(tasks[0].status, "working");
    assertEquals(tasks[0].agent?.runId, "0123456789abcdef0123456789abcdef");
    assertEquals(tasks[1].terminal?.exitCode, 2);
    assertEquals(tasks[2].kind, "future");
    assertEquals(tasks[2].status, undefined);

    // Single read by authority and path id; a missed one is the typed 404.
    const terminal = await client.readTask(sessionId, "terminal", "ts-9e58c0d2");
    assertEquals(terminal.status, "fail");
    const missing = await client.readTask(sessionId, "agent", "e".repeat(32))
      .then(() => null, (error: unknown) => error);
    assert(missing instanceof FrontendError);
    assertEquals(missing.code, "resource_not_found");
    assertEquals(missing.status, 404);

    // Cancel posts the URI and answers the terminal snapshot.
    const cancelled = await client.cancelTask(sessionId, tasks[1].uri);
    assertEquals(cancelled.status, "cancel");
    const gone = await client.cancelTask(sessionId, "task://agent/x/not-here")
      .then(() => null, (error: unknown) => error);
    assert(gone instanceof FrontendError);
    assertEquals(gone.code, "resource_not_found");
  } finally {
    await shutdown();
  }
});

Deno.test("task cancel maps ownership and source failures to typed errors", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  const sessionId = "a".repeat(32);
  try {
    // Another session's task: denial wins, always 403 task_forbidden.
    const foreign = await client.cancelTask(
      sessionId,
      `task://agent/${"f".repeat(32)}/0123456789abcdef0123456789abcdef`,
    )
      .then(() => null, (error: unknown) => error);
    assert(foreign instanceof FrontendError);
    assertEquals(foreign.code, "task_forbidden");
    assertEquals(foreign.status, 403);

    // A source that could not settle its task: 502, still typed.
    const failed = await client.cancelTask(sessionId, `task://future/${sessionId}/task-stuck`)
      .then(() => null, (error: unknown) => error);
    assert(failed instanceof FrontendError);
    assertEquals(failed.code, "task_cancel_failed");
    assertEquals(failed.status, 502);

    // A body that is not a task URI: 400.
    const invalid = await client.cancelTask(sessionId, "https://example.invalid/not-a-task")
      .then(() => null, (error: unknown) => error);
    assert(invalid instanceof FrontendError);
    assertEquals(invalid.code, "resource_invalid_uri");
    assertEquals(invalid.status, 400);
  } finally {
    await shutdown();
  }
});

Deno.test("terminal view client lists, streams, inputs, interrupts, and resizes", async () => {
  const { discovery, shutdown } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  const sessionId = "a".repeat(32);
  const owner = new AbortController();
  try {
    const terminals = await client.listTerminals(sessionId);
    assertEquals(terminals.length, 1);
    assertEquals(terminals[0].sessionId, "ts-1");

    const frames = [];
    for await (const frame of client.terminalFrames(sessionId, "ts-1", owner.signal)) {
      frames.push(frame);
    }
    assertEquals(frames.map((frame) => frame.type), ["terminal.snapshot", "terminal.closed"]);
    assertEquals(frames[0].lines[0].text, "ready");

    assertEquals(
      (await client.terminalInput(sessionId, "ts-1", "echo hi\n")).type,
      "terminal.snapshot",
    );
    assertEquals((await client.terminalInterrupt(sessionId, "ts-1")).type, "terminal.snapshot");
    const resized = await client.terminalResize(sessionId, "ts-1", 100, 40);
    assertEquals([resized.columns, resized.rows], [100, 40]);
  } finally {
    owner.abort();
    await shutdown();
  }
});

Deno.test("queue.updated frames flow through the events stream unfiltered", async () => {
  const { discovery, shutdown, eventConnections } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  const sessionId = "a".repeat(32);
  try {
    const controller = new AbortController();
    const frames: { type: string; queue?: QueueState }[] = [];
    const pump = (async () => {
      for await (const frame of client.events(sessionId, { signal: controller.signal })) {
        frames.push(frame);
        if (frame.type === "queue.updated") return;
      }
    })();
    await waitFor(() => eventConnections().length === 1);
    // Unknown fields on the frame and inside the queue payload are tolerated
    // and pass through untouched.
    eventConnections()[0].send({
      type: "queue.updated",
      future: "field",
      queue: {
        sessionId,
        running: null,
        items: [{ id: "item-1", future: 7 }],
        capacity: 8,
        futureCapacity: "x",
      },
    });
    await pump;
    const frame = frames.find((candidate) => candidate.type === "queue.updated");
    assertEquals(frame?.queue?.sessionId, sessionId);
    assertEquals(frame?.queue?.capacity, 8);
    // The unknown fields ride the raw parsed value untouched (tolerated, not
    // stripped): compare the untyped items value the wire delivered.
    assertEquals(frame?.queue?.items as unknown, [{ id: "item-1", future: 7 }]);
    controller.abort();
    await new Promise((resolve) => setTimeout(resolve, 25));
  } finally {
    await shutdown();
  }
});

Deno.test("an approval answer sends its action explicitly, including accept", async () => {
  // The elicitation and REPL consumers treat an absent action as accept, and the client's
  // submitInput follows that convention by omitting it. The approval vocabulary deliberately
  // has no such default (an absent action denies), so "allow once" must be sent explicitly —
  // otherwise choosing Allow once silently denies the call.
  const { discovery, shutdown, inputAnswers } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    for (const action of ["accept", "always", "decline", "cancel"] as const) {
      await client.submitInput(`approve-${action}`, "", { action, alwaysSendAction: true });
    }

    const sent = inputAnswers();
    assertEquals(sent.length, 4);
    assertEquals(sent.map((entry) => entry.body.action), ["accept", "always", "decline", "cancel"]);
    for (const entry of sent) assertEquals(entry.body.value, "");
  } finally {
    await shutdown();
  }
});

Deno.test("an elicitation answer still omits accept to preserve its default", async () => {
  // The opt-in flag must not change the other consumers: their wire shape is unchanged.
  const { discovery, shutdown, inputAnswers } = await startMockServer();
  const client = FrontendClient.fromDiscovery(discovery);
  try {
    await client.submitInput("elicit-1", { field: "value" }, { action: "accept" });
    await client.submitInput("elicit-2", "", { action: "decline" });

    const sent = inputAnswers();
    assertEquals(sent[0].body.action, undefined);
    assertEquals(sent[1].body.action, "decline");
  } finally {
    await shutdown();
  }
});

Deno.test("a scoped schema answer includes the session and encoded values", async () => {
  const client = FrontendClient.fromDiscovery({
    version: ProtocolVersion,
    url: "http://127.0.0.1:1",
    token: "test-token",
  });
  const fetch = globalThis.fetch;
  const requests: { url: string; body: unknown }[] = [];
  globalThis.fetch = (input, init) => {
    requests.push({ url: String(input), body: JSON.parse(String(init?.body)) });
    return Promise.resolve(new Response("{}"));
  };
  try {
    await client.submitInput("request-1", { name: "Ada" }, { action: "accept", sessionId: "sid" });
    await client.submitInput("request-2", "", { action: "cancel", sessionId: "sid" });
    assertEquals(requests, [
      {
        url: "http://127.0.0.1:1/v1/agent/sessions/sid/inputs/request-1",
        body: { action: "accept", value: '{"name":"Ada"}' },
      },
      {
        url: "http://127.0.0.1:1/v1/agent/sessions/sid/inputs/request-2",
        body: { action: "cancel", value: "" },
      },
    ]);
  } finally {
    globalThis.fetch = fetch;
  }
});

Deno.test("openImage streams authenticated object bytes from the kernel", async () => {
  const fetch = globalThis.fetch;
  const digest = "a".repeat(64);
  const bytes = new Uint8Array([137, 80, 78, 71]);
  globalThis.fetch = (input, init) => {
    assertEquals(input, `http://127.0.0.1:1234/v1/objects/${digest}`);
    assertEquals(new Headers(init?.headers).get("Authorization"), "Bearer fixture");
    return Promise.resolve(new Response(bytes, { headers: { "Content-Type": "image/png" } }));
  };
  try {
    const client = FrontendClient.fromDiscovery({
      version: ProtocolVersion,
      url: "http://127.0.0.1:1234",
      token: "fixture",
    });
    assertEquals(
      new Uint8Array(await new Response(await client.openImage(digest)).arrayBuffer()),
      bytes,
    );
  } finally {
    globalThis.fetch = fetch;
  }
});

Deno.test("run-scoped replay includes the accepted run id in the events URL", async () => {
  let requested: string | null = null;
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0 }, (request) => {
    requested = new URL(request.url).searchParams.get("runId");
    const { socket, response } = Deno.upgradeWebSocket(request);
    socket.onopen = () => {
      socket.send(JSON.stringify({ type: "hello" }));
      socket.send(JSON.stringify({ type: "run.completed", runId: "accepted-run" }));
    };
    socket.onmessage = () => {};
    return response;
  });
  const client = FrontendClient.fromDiscovery({
    version: 1,
    url: `http://127.0.0.1:${server.addr.port}`,
    token: "t",
    pid: 0,
  });
  const controller = new AbortController();
  try {
    for await (
      const frame of client.events("s", { runId: "accepted-run", signal: controller.signal })
    ) {
      if (frame.type === "run.completed") break;
    }
    assertEquals(requested, "accepted-run");
  } finally {
    controller.abort();
    await server.shutdown();
  }
});
