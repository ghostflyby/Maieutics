import { assertEquals, assertRejects } from "@std/assert";
import { connectChannel, PayloadCodecRegistry } from "./actor-runtime/codec.ts";
import { RemoteError } from "./actor-runtime/mod.ts";
import { createRefRpc } from "./actor_ref.ts";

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

Deno.test("disposing a dependency during a shared acquire releases the late port", async () => {
  const code = `
    import { createDependencyStub } from ${
    JSON.stringify(new URL("./dependency_stubs.ts", import.meta.url).href)
  };
    import { dispatchControlFrame } from ${
    JSON.stringify(new URL("./actor-runtime/codec.ts", import.meta.url).href)
  };
    self.onmessage = ({ data }) => {
      dispatchControlFrame(data);
      self.postMessage({ type: "handled" });
    };
    const stub = createDependencyStub("jsr:@example/math");
    const calls = Promise.allSettled([stub.math.add(1, 2), stub.math.add(3, 4)]);
    await stub.dispose();
    self.postMessage({ type: "settled", results: (await calls).map(call => call.status) });
  `;
  const worker = new Worker(`data:application/javascript,${encodeURIComponent(code)}`, {
    type: "module",
  });
  const { port1, port2 } = new MessageChannel();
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
      } else if (data.type === "handled") done.resolve();
    } catch (error) {
      done.reject(error);
    }
  };
  try {
    await done.promise;
    assertEquals(events, ["__acquire-actor", "settled", "__ref-released", "handled"]);
  } finally {
    worker.terminate();
    port1.close();
    port2.close();
  }
});
