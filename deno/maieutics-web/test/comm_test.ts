import { assertEquals, assertRejects } from "@std/assert";
import { openCommSocket } from "../../maieutics-output-client/commTransport.ts";
import { UiBridge } from "../../maieutics-output-client/formBridge.ts";
import { PresentationError } from "../../maieutics-output-client/renderProtocol.ts";
import { encodeCommEnvelope } from "../../shared/comm_codec.ts";

function fixture(send: (socket: WebSocket) => void) {
  const closed = Promise.withResolvers<void>();
  const owner = new AbortController();
  const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, (request) => {
    const { socket, response } = Deno.upgradeWebSocket(request);
    socket.onopen = () => send(socket);
    socket.onclose = () => closed.resolve();
    return response;
  });
  return {
    url: `ws://127.0.0.1:${server.addr.port}/comms`,
    signal: owner.signal,
    closed: closed.promise,
    async dispose() {
      owner.abort();
      await server.shutdown();
    },
  };
}
Deno.test("comm transport rejects incomplete replay and malformed binary with typed failures", async () => {
  for (const truncated of [true, false]) {
    const host = fixture((socket) => {
      socket.send(JSON.stringify({ live: [], replayed: true, truncated, futureField: 1 }));
      if (!truncated) socket.send(new Uint8Array([1, 2, 3]));
    });
    try {
      if (truncated) {
        const failure = await assertRejects(
          () => openCommSocket(host.url, host.signal),
          PresentationError,
        );
        assertEquals(failure.code, "replay_gap");
      } else {
        const connection = await openCommSocket(host.url, host.signal);
        const failure = await assertRejects(() => connection.messages.next(), PresentationError);
        assertEquals(failure.code, "protocol_error");
        connection.close();
      }
      await host.closed;
    } finally {
      await host.dispose();
    }
  }
});
Deno.test("fresh attachment restores retained forms after eviction and closes without an error log", async () => {
  const host = fixture((socket) => {
    socket.send(JSON.stringify({
      live: ["evicted", "retained"].map((commId) => ({ commId, targetName: "maieutics.form" })),
      replayed: false,
      truncated: true,
    }));
    socket.send(
      encodeCommEnvelope(4097, {
        kind: 1,
        commId: "evicted",
        data: { method: "update", state: { title: "Partial state" } },
        buffers: [],
      }).slice(),
    );
    socket.send(
      encodeCommEnvelope(4098, {
        kind: 0,
        commId: "retained",
        targetName: "maieutics.form",
        data: { state: { title: "Full baseline" } },
        buffers: [],
      }).slice(),
    );
  });
  const restored = Promise.withResolvers<void>();
  const active = new Set<string>();
  const logs: string[] = [];
  const bridge = new UiBridge({
    async connect(signal) {
      const connection = await openCommSocket(host.url, signal);
      assertEquals(connection.hello.truncated, true);
      return connection;
    },
    post(message) {
      const frame = message as { type: string; modelId: string };
      if (frame.type !== "state") return;
      active.add(frame.modelId);
      if (frame.modelId === "retained") restored.resolve();
    },
    log: (message) => logs.push(message),
  });
  try {
    await Promise.all(
      ["evicted", "retained"].map((modelId) =>
        bridge.handleRendererMessage({
          source: "maieutics-form",
          type: "mount",
          modelId,
          viewId: modelId,
        })
      ),
    );
    const timeout = AbortSignal.timeout(5000);
    await Promise.race([
      restored.promise,
      new Promise((_, reject) =>
        timeout.addEventListener(
          "abort",
          () => reject(new Error(`Retained baseline not delivered: ${logs.join(", ")}`)),
          { once: true },
        )
      ),
    ]);
    assertEquals(
      [...active],
      ["retained"],
      "Only forms with a retained baseline become interactive.",
    );
    await bridge.dispose();
    await host.closed;
    assertEquals(logs, [], "Owner cancellation must not be logged as a form failure.");
  } finally {
    await bridge.dispose();
    await host.dispose();
  }
});
Deno.test("comm backpressure retains accepted wire order and fails rather than silently dropping", async () => {
  const host = fixture((socket) => {
    socket.send(JSON.stringify({ live: [], replayed: true, truncated: false }));
    socket.send(JSON.stringify({ type: "future.extension", futureField: true }));
    for (let sequence = 1; sequence <= 257; sequence++) {
      socket.send(
        encodeCommEnvelope(sequence, {
          kind: 1,
          commId: "model",
          data: { sequence },
          buffers: [new Uint8Array([0, 255, 13])],
        }).slice(),
      );
    }
  });
  try {
    const connection = await openCommSocket(host.url, host.signal);
    // Closure is the strict successor of the queue's capacity failure; no consumer races it.
    await host.closed;
    for (let sequence = 1; sequence <= 256; sequence++) {
      const { value } = await connection.messages.next();
      assertEquals(value?.kind, "comm");
      if (value?.kind === "comm") {
        assertEquals(value.sequence, sequence);
        assertEquals(value.message.buffers[0], new Uint8Array([0, 255, 13]));
      }
    }
    const failure = await assertRejects(() => connection.messages.next(), PresentationError);
    assertEquals(failure.code, "backpressure");
    connection.close();
  } finally {
    await host.dispose();
  }
});
Deno.test("comm cancellation settles pending readers and closes its socket", async () => {
  const host = fixture((socket) => socket.send(JSON.stringify({ live: [], replayed: true })));
  const caller = new AbortController();
  try {
    const connection = await openCommSocket(host.url, caller.signal);
    const pending = connection.messages.next();
    caller.abort();
    await assertRejects(() => pending, DOMException);
    await host.closed;
    connection.close();
    connection.close();
  } finally {
    caller.abort();
    await host.dispose();
  }
});
