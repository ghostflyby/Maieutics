import { assertEquals, assertRejects } from "@std/assert";
import {
  CODEC_PLACEHOLDER_KEY,
  connectChannel,
  type ControlFrame,
  type DecodeContext,
  dispatchControlFrame,
  PayloadCodecRegistry,
} from "./actor-runtime/codec.ts";
import { RemoteError } from "./actor-runtime/mod.ts";
import { actorRefCodec, createRefRpc, setSpecifierAcquire } from "./actor_ref.ts";

Deno.test("reference calls correlate out-of-order replies and preserve remote errors", async () => {
  const { port1, port2 } = new MessageChannel();
  const rpc = createRefRpc(connectChannel(port1), new PayloadCodecRegistry());
  const ids: number[] = [];
  port2.onmessage = ({ data }) => {
    if (data.type !== "call") return;
    ids.push(data.id);
    if (ids.length !== 2) return;
    port2.postMessage({ type: "result", id: ids[1], ok: true, value: data.args[0] });
    port2.postMessage({
      type: "result",
      id: ids[0],
      ok: false,
      error: { name: "RangeError", message: "outside range" },
    });
  };
  try {
    const failed = assertRejects(() => rpc.call("fail", []), RemoteError, "outside range");
    assertEquals(await rpc.call("echo", [42]), 42);
    assertEquals((await failed).name, "RangeError");
  } finally {
    rpc.dispose();
    port2.close();
  }
});

Deno.test("registry shutdown rejects outstanding and future reference calls", async () => {
  const { port1, port2 } = new MessageChannel();
  const registry = new PayloadCodecRegistry();
  const channel = connectChannel(port1);
  registry.registerChannel(channel);
  const rpc = createRefRpc(channel, registry);
  try {
    const pending = rpc.call("wait", []);
    registry.failAll();
    await assertRejects(() => pending);
    await assertRejects(() => rpc.call("again", []), Error, "disposed");
    rpc.dispose();
  } finally {
    port2.close();
  }
});

Deno.test("a disconnected reference still closes when sending the release frame fails", () => {
  const { port1, port2 } = new MessageChannel();
  const channel = connectChannel(port1);
  const rpc = createRefRpc(channel, new PayloadCodecRegistry());
  channel.send = () => {
    throw new Error("disconnected");
  };
  try {
    rpc.dispose();
    assertEquals(channel.closed, true);
  } finally {
    port2.close();
  }
});

for (const failure of ["disposed stub", "closed registry"]) {
  Deno.test(`a shared acquire releases the owner and host after a ${failure}`, async () => {
    const code = `
    import { createDependencyStub } from ${
      JSON.stringify(new URL("./dependency_stubs.ts", import.meta.url).href)
    };
    import { dispatchControlFrame, PayloadCodecRegistry, setActiveRegistry } from ${
      JSON.stringify(new URL("./actor-runtime/codec.ts", import.meta.url).href)
    };
    self.onmessage = ({ data }) => {
      dispatchControlFrame(data);
      self.postMessage({ type: "handled" });
    };
    const stub = createDependencyStub("jsr:@example/math");
    const calls = Promise.allSettled([stub.math.add(1, 2), stub.math.add(3, 4)]);
    if (${failure === "disposed stub"}) await stub.dispose();
    else {
      const registry = new PayloadCodecRegistry();
      registry.failAll();
      setActiveRegistry(registry);
    }
    self.postMessage({ type: "settled", results: (await calls).map(call => call.status) });
  `;
    const worker = new Worker(`data:application/javascript,${encodeURIComponent(code)}`, {
      type: "module",
    });
    const { port1, port2 } = new MessageChannel();
    const released = Promise.withResolvers<unknown>();
    port1.onmessage = ({ data }) => released.resolve(data);
    const events: string[] = [];
    const done = Promise.withResolvers<void>();
    worker.onerror = (event) => done.reject(event.error ?? new Error(event.message));
    worker.onmessage = ({ data }) => {
      events.push(data.type);
      try {
        if (data.type === "__acquire-actor") {
          worker.postMessage({ type: "__ref-acquired", refId: data.refId, port: port2 }, [port2]);
        } else if (data.type === "settled") {
          assertEquals(data.results, ["rejected", "rejected"]);
        } else if (data.type === "__ref-released") {
          assertEquals(data.specifier, "jsr:@example/math");
        }
        if (events.includes("settled") && events.includes("handled")) done.resolve();
      } catch (error) {
        done.reject(error);
      }
    };
    try {
      await done.promise;
      assertEquals(events.sort(), ["__acquire-actor", "__ref-released", "handled", "settled"]);
      assertEquals(await released.promise, { type: "released" });
    } finally {
      worker.terminate();
      port1.close();
      port2.close();
    }
  });
}

Deno.test("a denied pending actor reference rejects every later call", async () => {
  const registry = new PayloadCodecRegistry();
  setSpecifierAcquire(() => {});
  try {
    const proxy = actorRefCodec.decode(
      {
        [CODEC_PLACEHOLDER_KEY]: actorRefCodec.tag,
        refId: "denied-ref",
        specifier: "jsr:@example/math",
      } as never,
      { registry } as unknown as DecodeContext,
    ) as unknown as {
      call(): Promise<unknown>;
      dispose(): Promise<void>;
    };
    const first = proxy.call();
    dispatchControlFrame(
      {
        type: "__ref-denied",
        refId: "denied-ref",
        code: "actor_forbidden",
      } as unknown as ControlFrame,
    );
    await assertRejects(() => first, Error, "Actor access is not approved for this plugin.");
    const second = proxy.call();
    const outcome = await Promise.race([
      second.then(() => "resolved", () => "rejected"),
      new Promise<string>((resolve) => setTimeout(() => resolve("pending"), 100)),
    ]);
    assertEquals(outcome, "rejected");
    await proxy.dispose();
  } finally {
    setSpecifierAcquire(undefined);
  }
});
