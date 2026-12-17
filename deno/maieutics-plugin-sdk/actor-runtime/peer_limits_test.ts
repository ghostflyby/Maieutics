import { assert, assertEquals, assertInstanceOf, assertThrows } from "@std/assert";
import {
  type ActorPeerLimits,
  ActorTransportError,
  createActorConnection,
  createMux,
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

function pair(native: boolean, peerLimits: ActorPeerLimits): [Transport, Transport] {
  if (native) {
    const { port1, port2 } = new MessageChannel();
    return [fromMessagePort(port1, { peerLimits }), fromMessagePort(port2, { peerLimits: limits })];
  }
  const a = messageTransport({ peerLimits, send: (frame) => b.deliver(frame) });
  const b = messageTransport({ peerLimits: limits, send: (frame) => a.deliver(frame) });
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
