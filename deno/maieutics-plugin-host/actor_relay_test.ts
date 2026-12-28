import { assertEquals, assertRejects } from "@std/assert";
import { type PluginConfig, PluginHost } from "./host.ts";
import {
  createActorConnection,
  DEFAULT_PEER_LIMITS,
  messageTransport,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { createBinaryGraphCodec } from "../maieutics-plugin-sdk/actor-runtime/binary_graph.ts";
import {
  ACTOR_RELAY_CLOSE_WIRE_TYPE,
  ACTOR_RELAY_FRAME_WIRE_TYPE,
  ACTOR_WIRE_VERSION,
  decodeActorWireFrame,
} from "../maieutics-plugin-sdk/actor_wire.ts";

const SDK_URL = new URL("../maieutics-plugin-sdk/entry.ts", import.meta.url).href;
const WORKER_ENTRY_URL = new URL("./worker_entry.ts", import.meta.url).href;
const STORAGE_DATA_ROOT = Deno.makeTempDirSync();

function pathToFileUrl(path: string): string {
  return new URL(`file://${path}`).href;
}

function makeActorPlugin(dir: string, id = "relay-demo"): PluginConfig {
  const entryPath = `${dir}/mod.ts`;
  Deno.writeTextFileSync(
    entryPath,
    `import { defineActor } from ${JSON.stringify(SDK_URL)};
export const math = defineActor({
  add(a: number, b: number): number {
    return a + b;
  },
  echoBytes(input: Uint8Array): Uint8Array {
    const out = new Uint8Array(input.length);
    for (let i = 0; i < input.length; i++) out[i] = input[i] ^ 0xff;
    return out;
  },
  async *ticks(count: number): AsyncIterable<number> {
    for (let i = 1; i <= count; i++) {
      yield i * 10;
    }
  },
});
`,
  );
  return {
    id,
    rootDir: dir,
    permissions: { read: [dir] },
    workers: [{
      exportName: "./main",
      entryUrl: pathToFileUrl(entryPath),
      specifier: `@maieutics/${id}/main`,
    }],
  };
}

interface MathActor {
  [method: string]: (...args: never[]) => unknown;
  add(a: number, b: number): number;
  echoBytes(input: Uint8Array): Uint8Array;
  ticks(count: number): AsyncIterable<number>;
}

Deno.test("PluginHost relays binary Actor frames for RPC, native Uint8Array, AsyncIterable, and tears down on worker stop", async () => {
  const dir = Deno.makeTempDirSync();
  const host = new PluginHost({
    sdkUrl: SDK_URL,
    workerEntryUrl: WORKER_ENTRY_URL,
    plugins: [makeActorPlugin(dir)],
    storageDataRoot: STORAGE_DATA_ROOT,
  });

  const codec = createBinaryGraphCodec({ maxBytes: DEFAULT_PEER_LIMITS.maxFrameBytes });
  const relayId = "relay-1";
  const closeNotices = new Map<
    string,
    PromiseWithResolvers<{ code?: string; message?: string }>
  >();
  const waitClose = (id: string) => {
    let entry = closeNotices.get(id);
    if (!entry) {
      entry = Promise.withResolvers();
      closeNotices.set(id, entry);
    }
    return entry.promise;
  };

  try {
    await host.startAll();

    const transport = messageTransport({
      peerLimits: DEFAULT_PEER_LIMITS,
      send(value) {
        const bytes = codec.encode(value);
        host.forwardActorRelayFrame(relayId, bytes);
      },
      decode(message, signal) {
        return codec.decode(message as Uint8Array, signal);
      },
    });

    host.setActorRelaySender((wireBytes) => {
      const { header, payload } = decodeActorWireFrame(wireBytes);
      assertEquals(header.version, ACTOR_WIRE_VERSION);
      if (header.type === ACTOR_RELAY_FRAME_WIRE_TYPE && header.relayId === relayId) {
        transport.deliver(payload);
      } else if (header.type === ACTOR_RELAY_CLOSE_WIRE_TYPE) {
        const id = typeof header.relayId === "string" ? header.relayId : "";
        let entry = closeNotices.get(id);
        if (!entry) {
          entry = Promise.withResolvers();
          closeNotices.set(id, entry);
        }
        entry.resolve({
          code: typeof header.code === "string" ? header.code : undefined,
          message: typeof header.message === "string" ? header.message : undefined,
        });
        if (id === relayId) {
          transport.close(new Error(String(header.code ?? "relay_closed")));
        }
      }
    });

    await host.openActorRelay(relayId, "relay-demo", "./main", "math");
    const connection = createActorConnection<{ math: MathActor }>(transport, {
      maxPendingCalls: DEFAULT_PEER_LIMITS.maxConcurrentCalls,
    });
    await connection.ready;
    const math = connection.actor("math");

    // 1. Typed RPC
    assertEquals(await math.add(17, 25), 42);

    // 2. Native binary Uint8Array round-trip (zero Base64)
    const input = new Uint8Array([0x00, 0x01, 0x7f, 0x80, 0xff]);
    const echoed = await math.echoBytes(input);
    assertEquals(echoed instanceof Uint8Array, true);
    assertEquals(Array.from(echoed), [0xff, 0xfe, 0x80, 0x7f, 0x00]);

    // 3. AsyncIterable streaming over relayed binary frames
    const received: number[] = [];
    for await (const value of await math.ticks(3)) {
      received.push(value);
    }
    assertEquals(received, [10, 20, 30]);

    // 4. Requesting a non-exported actor name fails closed with actor_not_found
    const missingClose = waitClose("relay-missing");
    await host.openActorRelay("relay-missing", "relay-demo", "./main", "notExported");
    assertEquals((await missingClose).code, "actor_not_found");

    // 5. Stopping the plugin worker immediately closes active relays
    const liveClose = waitClose(relayId);
    await host.stop("relay-demo", "./main");
    await connection.closed;
    assertEquals((await liveClose).code, "worker_stopped");
    await assertRejects(() => math.add(1, 2));
  } finally {
    host.dispose();
    try {
      Deno.removeSync(dir, { recursive: true });
    } catch {
      /* ignore cleanup errors */
    }
  }
});

Deno.test("PluginHost buffers early frames during cold-worker open and cancels opening relays on early close", async () => {
  const dir = Deno.makeTempDirSync();
  const host = new PluginHost({
    sdkUrl: SDK_URL,
    workerEntryUrl: WORKER_ENTRY_URL,
    plugins: [makeActorPlugin(dir, "relay-cold")],
    storageDataRoot: STORAGE_DATA_ROOT,
    idleGraceMs: 1,
  });

  const codec = createBinaryGraphCodec({ maxBytes: DEFAULT_PEER_LIMITS.maxFrameBytes });
  const relayId = "relay-cold-1";
  const unexpectedCloses: string[] = [];

  try {
    // Do NOT call startAll(): worker starts cold on demand during openActorRelay.
    const transport = messageTransport({
      peerLimits: DEFAULT_PEER_LIMITS,
      send(value) {
        host.forwardActorRelayFrame(relayId, codec.encode(value));
      },
      decode(message, signal) {
        return codec.decode(message as Uint8Array, signal);
      },
    });

    host.setActorRelaySender((wireBytes) => {
      const { header, payload } = decodeActorWireFrame(wireBytes);
      if (header.type === ACTOR_RELAY_FRAME_WIRE_TYPE && header.relayId === relayId) {
        transport.deliver(payload);
      } else if (header.type === ACTOR_RELAY_CLOSE_WIRE_TYPE) {
        unexpectedCloses.push(`${String(header.relayId)}:${String(header.code)}`);
        if (header.relayId === relayId) {
          transport.close(new Error(String(header.code ?? "relay_closed")));
        }
      }
    });

    // Fire openActorRelay WITHOUT awaiting (production mod.ts path) and immediately
    // open ActorConnection so actor:hello lands while the relay is still "opening".
    const openPromise = host.openActorRelay(relayId, "relay-cold", "./main", "math");
    const connection = createActorConnection<{ math: MathActor }>(transport, {
      maxPendingCalls: DEFAULT_PEER_LIMITS.maxConcurrentCalls,
    });
    await openPromise;
    await connection.ready;
    const math = connection.actor("math");
    assertEquals(await math.add(11, 31), 42);
    assertEquals(unexpectedCloses, []);
    connection.close();
    host.closeActorRelay(relayId, false);

    // Reclaim worker back to stopped, then test early close while "opening"
    await host.reclaimIdleWorkers(Date.now() + 10_000);
    await host.reclaimIdleWorkers(Date.now() + 20_000);
    assertEquals(host.states()[0]?.state, "stopped");

    const cancelId = "relay-cancel-opening";
    const cancelOpen = host.openActorRelay(cancelId, "relay-cold", "./main", "math");
    host.closeActorRelay(cancelId, false);
    await cancelOpen;
    // Worker must not remain pinned by a leaked #openChannels count
    await host.reclaimIdleWorkers(Date.now() + 30_000);
    await host.reclaimIdleWorkers(Date.now() + 40_000);
    assertEquals(host.states()[0]?.state, "stopped");
  } finally {
    host.dispose();
    try {
      Deno.removeSync(dir, { recursive: true });
    } catch {
      /* ignore cleanup errors */
    }
  }
});
