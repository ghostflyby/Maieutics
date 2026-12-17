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
