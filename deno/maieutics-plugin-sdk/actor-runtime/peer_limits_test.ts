import { createDecoder } from "./core/frame.ts";
import { framedTransport } from "./core/transport_v8.ts";
import { assert, assertEquals, assertInstanceOf, assertRejects, assertThrows } from "@std/assert";
import {
  type ActorPeerLimits,
  ActorTransportError,
  createActorConnection,
  createMux,
  DEFAULT_PEER_LIMITS,
  fromMessagePort,
  messageTransport,
  type Transport,
} from "./browser.ts";
import { callbackCodec } from "./core/codecs/callback.ts";
import { waitWithSignal } from "./core/lifetime.ts";

const limits: ActorPeerLimits = {
  maxChannels: 8,
  maxMessagesPerSecond: 100,
  maxFrameBytes: 1024,
  maxConcurrentCalls: 1,
};

function pair(
  native: boolean,
  peerLimits: ActorPeerLimits,
  clientLimits = limits,
): [Transport, Transport] {
  if (native) {
    const { port1, port2 } = new MessageChannel();
    return [
      fromMessagePort(port1, { peerLimits }),
      fromMessagePort(port2, { peerLimits: clientLimits }),
    ];
  }
  const a = messageTransport({ peerLimits, send: (frame) => b.deliver(frame) });
  const b = messageTransport({
    peerLimits: clientLimits,
    send: (frame) => a.deliver(frame),
  });
  return [a, b];
}

async function exercise(
  native: boolean,
  overrides: Partial<ActorPeerLimits>,
  action: (ctx: {
    actor: { echo(arg: unknown): Promise<unknown>; hold(): Promise<number> };
    closed: Promise<unknown>;
    entered: Promise<void>;
    calls: () => number;
  }) => Promise<void>,
) {
  const [a, b] = pair(native, { ...limits, ...overrides });
  let calls = 0;
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<number>();
  const api = {
    echo(arg: unknown) {
      calls++;
      return arg instanceof AbortSignal ? "signal" : arg;
    },
    hold() {
      calls++;
      entered.resolve();
      return release.promise;
    },
  };
  const server = createActorConnection(a, { actors: { api } });
  const client = createActorConnection<{ api: typeof api }>(b);
  const deadline = AbortSignal.timeout(5000);
  try {
    await waitWithSignal(Promise.all([server.ready, client.ready]), deadline);
    await waitWithSignal(
      action({
        actor: client.actor("api"),
        closed: server.closed,
        entered: entered.promise,
        calls: () => calls,
      }),
      deadline,
    );
  } finally {
    release.resolve(1);
    client.close();
    server.close();
    await Promise.all([server.completion, client.completion]);
  }
}

for (const native of [true, false]) {
  const kind = native ? "MessagePort" : "mux";
  Deno.test(kind + " preserves RPC failures and abort reasons without disconnecting", async () => {
    const [a, b] = pair(native, DEFAULT_PEER_LIMITS, DEFAULT_PEER_LIMITS);
    const api = {
      fail() {
        throw new TypeError("bad argument");
      },
      async *items() {
        yield 1;
        throw new RangeError("stream failed");
      },
      async reason(signal: AbortSignal) {
        if (!signal.aborted) {
          await new Promise<void>((resolve) =>
            signal.addEventListener("abort", () => resolve(), { once: true })
          );
        }
        return signal.reason.message;
      },
      ping() {
        return "pong";
      },
    };
    const server = createActorConnection(a, { actors: { api } });
    const client = createActorConnection<{ api: typeof api & { missing(): void } }>(b);
    const deadline = AbortSignal.timeout(5000);
    try {
      await waitWithSignal(Promise.all([server.ready, client.ready]), deadline);
      const remote = client.actor("api");
      await assertRejects(() => waitWithSignal(remote.fail(), deadline), Error, "bad argument");
      await assertRejects(
        () => waitWithSignal(remote.missing(), deadline),
        Error,
        "No such RPC method",
      );
      const items = await waitWithSignal(remote.items(), deadline);
      const iterator = items[Symbol.asyncIterator]();
      assertEquals((await waitWithSignal(iterator.next(), deadline)).value, 1);
      await assertRejects(() => waitWithSignal(iterator.next(), deadline), Error, "stream failed");
      const controller = new AbortController();
      const reason = remote.reason(controller.signal);
      controller.abort(new Error("cancelled"));
      assertEquals(await waitWithSignal(reason, deadline), "cancelled");
      assertEquals(await waitWithSignal(remote.ping(), deadline), "pong");
    } finally {
      client.close();
      server.close();
      await Promise.all([server.completion, client.completion]);
    }
  });
  Deno.test(kind + " shares the actor channel budget with AbortSignal channels", async () => {
    await exercise(native, { maxChannels: 2 }, async ({ actor, closed, calls }) => {
      const first = new AbortController();
      assertEquals(await actor.echo(first.signal), "signal");
      void actor.echo(new AbortController().signal).catch(() => {});
      assertInstanceOf(await closed, ActorTransportError);
      assertEquals(calls(), 1);
      first.abort();
    });
  });
  Deno.test(kind + " charges iterable endpoints before invoking an actor", async () => {
    await exercise(native, { maxChannels: 1 }, async ({ actor, closed, calls }) => {
      function* numbers() {
        yield 1;
      }
      void actor.echo(numbers()).catch(() => {});
      const reason = await closed;
      assertInstanceOf(reason, ActorTransportError);
      assertEquals(reason.code, "capacity");
      assertEquals(calls(), 0);
    });
  });
  Deno.test(kind + " releases channel capacity on close", () => {
    const [host, peer] = pair(native, { ...limits, maxChannels: 1 });
    try {
      for (let i = 0; i < 3; i++) {
        const { channel, token } = host.openChannel();
        channel.close();
        if (token instanceof MessagePort) token.close();
      }
      assert(!host.closed);
    } finally {
      host.close();
      peer.close();
    }
  });
  Deno.test(kind + " bounds the backing storage of a binary view on an actor channel", async () => {
    await exercise(native, {}, async ({ actor, closed, calls }) => {
      assertEquals(await actor.echo(new Uint8Array([42])), new Uint8Array([42]));
      void actor.echo(new Uint8Array(2048).subarray(0, 1)).catch(() => {});
      const reason = await closed;
      assertInstanceOf(reason, ActorTransportError);
      assertEquals(reason.code, "capacity");
      assertEquals(calls(), 1);
    });
  });
  Deno.test(kind + " limits concurrent inbound calls before dispatch", async () => {
    await exercise(native, {}, async ({ actor, closed, entered, calls }) => {
      void actor.hold().catch(() => {});
      await entered;
      void actor.hold().catch(() => {});
      assertInstanceOf(await closed, ActorTransportError);
      assertEquals(calls(), 1);
    });
  });
}

Deno.test("mux admission includes orphan channels and control traffic", () => {
  for (const key of ["maxChannels", "maxMessagesPerSecond"]) {
    const mux = createMux(() => {}, { peerLimits: { ...limits, [key]: 1 } });
    mux.deliver({ __mux: "open", ch: 1 });
    assert(!mux.closed);
    mux.deliver({ __mux: "open", ch: 2 });
    assertInstanceOf(mux.reason, ActorTransportError);
    assertEquals(mux.reason.code, "capacity");
  }
});

Deno.test("restricted connections reject callback registrations and forged placeholders", () => {
  const mux = createMux(() => {}, { peerLimits: limits });
  assertThrows(() => createActorConnection(mux, { codecs: [callbackCodec] }), ActorTransportError);
  assert(mux.closed);
  const peer = createMux(() => {}, { peerLimits: limits });
  peer.deliver({ type: "request", args: [{ __wCodec: "callback" }] });
  assertInstanceOf(peer.reason, ActorTransportError);
  assertEquals(peer.reason.code, "protocol");
});

Deno.test("encoded messages exceeding the frame budget never enter the decoder", async () => {
  let decoded = false;
  const transport = messageTransport({
    peerLimits: limits,
    send: () => {},
    decode() {
      decoded = true;
      return {};
    },
  });
  transport.deliver(new Uint8Array(limits.maxFrameBytes + 1));
  assertEquals(decoded, false);
  assertInstanceOf(transport.reason, ActorTransportError);
  assertEquals(transport.reason.code, "capacity");
  await transport.completion;
});

Deno.test("unclaimed native transfers terminate the restricted transport", async () => {
  const main = new MessageChannel();
  const side = new MessageChannel();
  const host = fromMessagePort(main.port1, { peerLimits: limits });
  const done = Promise.withResolvers<unknown>();
  host.onClose(done.resolve);
  try {
    main.port2.postMessage({ type: "unknown", port: side.port1 }, [side.port1]);
    const reason = await waitWithSignal(done.promise, AbortSignal.timeout(5000));
    assertInstanceOf(reason, ActorTransportError);
    assertEquals(reason.code, "protocol");
  } finally {
    host.close();
    main.port2.close();
    side.port2.close();
  }
});

Deno.test("restricted native errors accept bounded engine source locations", () => {
  for (
    const fields of [
      { line: 12, column: 3, sourceURL: "app.js" },
      { lineNumber: 12, columnNumber: 3, fileName: "app.js" },
    ]
  ) {
    const mux = createMux(() => {}, { peerLimits: {} });
    const error = new TypeError("failure");
    for (const [key, value] of Object.entries(fields)) {
      Object.defineProperty(error, key, { value });
    }
    mux.deliver(error);
    assert(!mux.closed);
    mux.close();
  }
  for (
    const fields of [
      { line: "12" },
      { column: NaN },
      { lineNumber: 0.5 },
      { columnNumber: {} },
      { sourceURL: 42 },
      { fileName: [] },
      { [Symbol("line")]: 12 },
      { sourceURL: "é".repeat(limits.maxFrameBytes / 2) },
      { fileName: "x".repeat(limits.maxFrameBytes) },
    ]
  ) {
    const mux = createMux(() => {}, { peerLimits: limits });
    mux.deliver(Object.assign(new Error("failure"), { stack: "" }, fields));
    assertInstanceOf(mux.reason, ActorTransportError);
    assertEquals(
      mux.reason.code,
      typeof fields.sourceURL === "string" || typeof fields.fileName === "string"
        ? "capacity"
        : "protocol",
    );
  }
});

Deno.test("restricted errors charge native fields and reject invalid wire shapes", () => {
  const mux = createMux(() => {}, { peerLimits: {} });
  for (
    const ctor of [Error, EvalError, RangeError, ReferenceError, SyntaxError, TypeError, URIError]
  ) {
    mux.deliver(new ctor("failure", { cause: new Error("nested") }));
    assert(!mux.closed);
  }
  mux.deliver({ __wCodec: "error", name: "CustomError", message: "message" });
  assert(!mux.closed);
  mux.close();
  let deep: unknown = null;
  for (let i = 0; i < 65; i++) deep = [deep];
  for (
    const value of [
      deep,
      Array(2),
      new Date(),
      new Map(),
      new Set(),
      new SharedArrayBuffer(1),
      Object.assign(new Error(), { extra: 1 }),
      new Error("large", { cause: new Uint8Array(DEFAULT_PEER_LIMITS.maxFrameBytes) }),
      { __wCodec: "error", name: 1, message: "x" },
      { __wCodec: "error", name: "Error", message: {} },
      { __wCodec: "error", name: "Error", message: "x", stack: 42 },
      { __wCodec: "error", name: "Error", message: "x", props: {} },
    ]
  ) {
    const peer = createMux(() => {}, { peerLimits: {} });
    peer.deliver(value);
    assertInstanceOf(peer.reason, ActorTransportError);
  }
});

Deno.test("framed peers reject oversized prefixes before receiving a body", async () => {
  for (const peerLimits of [{}, { maxChannels: 8 }, { maxFrameBytes: 128 }]) {
    const maximum = peerLimits.maxFrameBytes ?? DEFAULT_PEER_LIMITS.maxFrameBytes;
    const header = new Uint8Array(4);
    new DataView(header.buffer).setUint32(0, maximum + 1, true);
    const transport = framedTransport(
      new ReadableStream({
        start(c) {
          c.enqueue(header);
        },
      }),
      new WritableStream(),
      { peerLimits },
    );
    const done = Promise.withResolvers<unknown>();
    transport.onClose(done.resolve);
    try {
      const reason = await waitWithSignal(done.promise, AbortSignal.timeout(5000));
      assertInstanceOf(reason, Error);
      assert(reason.message.includes("exceeds maxFrame " + maximum));
    } finally {
      transport.close();
      await transport.completion;
    }
  }
  for (const maxFrame of [NaN, 0, -1]) {
    assertThrows(() => createDecoder({ maxFrame }), RangeError);
    assertThrows(
      () =>
        framedTransport(new ReadableStream(), new WritableStream(), {
          peerLimits: { maxFrameBytes: maxFrame },
        }),
      RangeError,
    );
  }
});

Deno.test("restricted native mailboxes reserve offers and replay each exactly once", () => {
  for (const mode of ["claim", "overflow", "extra", "unclaimed"]) {
    const endpoint: import("./core/transport.ts").MessageEndpoint = {
      onmessage: null,
      onmessageerror: null,
      postMessage() {},
    };
    const transport = fromMessagePort(endpoint, { peerLimits: { maxChannels: 1 } });
    const side = new MessageChannel();
    try {
      endpoint.onmessage?.(
        new MessageEvent("message", {
          data: mode === "extra" ? {} : { type: "__open-actor", port: side.port1 },
          ports: [side.port1],
        }),
      );
      if (mode === "extra") {
        assertInstanceOf(transport.reason, ActorTransportError);
        assertEquals(transport.reason.code, "protocol");
        continue;
      }
      assert(!transport.closed);
      if (mode === "overflow") {
        assertThrows(() => transport.openChannel(), ActorTransportError);
        continue;
      }
      let claimed = false;
      transport.onMessage(({ ports }) => {
        if (mode === "claim") claimed = !!transport.acceptPort?.(ports[0]);
      });
      assertEquals(claimed, mode === "claim");
      assertEquals(transport.closed, mode === "unclaimed");
    } finally {
      transport.close();
      side.port2.close();
    }
  }
});

Deno.test("unbound mux channels share a byte budget and release it on drain and close", () => {
  const mux = createMux(() => {}, { peerLimits: {} });
  const value = new Uint8Array(500 * 1024);
  for (const ch of [1, 2, 3]) mux.deliver({ __mux: "open", ch });
  const fill = (ch: number) => {
    for (let i = 0; i < 8; i++) mux.deliver({ __mux: "data", ch, value });
    assert(!mux.closed);
  };
  fill(1);
  mux.claimOrphan(1)?.onMessage(() => {});
  fill(2);
  mux.deliver({ __mux: "close", ch: 2 });
  fill(3);
  mux.deliver(value);
  assertInstanceOf(mux.reason, ActorTransportError);
  assertEquals(mux.reason.code, "capacity");
});
