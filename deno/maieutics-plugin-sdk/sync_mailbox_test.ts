import { assert, assertEquals, assertThrows } from "@std/assert";
import { SyncMailbox } from "./sync_mailbox.ts";

Deno.test("publishing wakes an armed waiter and makes a reply visible to a late waiter", async () => {
  const reader = new SyncMailbox(4);
  const writer = new SyncMailbox(4, reader.sab);
  const wake = Atomics.waitAsync(reader.state, 0, 0, 5000);
  assert(wake.async);
  writer.writeText("🌱");
  writer.publish(2);
  assertEquals(await wake.value, "ok");
  assertEquals(reader.wait(0, 0), 2);
  assertEquals(reader.readText(4), "🌱");
});

Deno.test("timeout preserves the protocol's pending state", () => {
  const mailbox = new SyncMailbox(4);
  Atomics.store(mailbox.state, 0, 1);
  assertEquals(mailbox.wait(1, 0), 1);
  assertEquals(Atomics.load(mailbox.state, 0), 1);
});

Deno.test("a shared buffer cannot shorten or extend the protocol payload region", () => {
  assertThrows(() => new SyncMailbox(4, new SharedArrayBuffer(15)), RangeError);
  const sab = new SharedArrayBuffer(20);
  const mailbox = new SyncMailbox(4, sab);
  assertEquals(mailbox.writeText("a界z"), { read: 2, written: 4 });
  assertEquals(mailbox.readText(3, 1), "界");
  assertEquals([...new Uint8Array(sab, 16)], [0, 0, 0, 0]);
  assertThrows(() => mailbox.readText(-1), RangeError);
  assertThrows(() => mailbox.readText(4, 1), RangeError);
});

Deno.test("invalid mailbox ranges fail before reading or writing", () => {
  const mailbox = new SyncMailbox(4);
  mailbox.writeText("safe");
  for (const [offset, length] of [[-1, 1], [0, -1], [NaN, 1], [1, NaN], [3, 2], [5, 0], [0.5, 1]]) {
    assertThrows(() => mailbox.writeText("x", offset, length), RangeError);
    assertThrows(() => mailbox.readText(length, offset), RangeError);
  }
  assertEquals(mailbox.readText(4), "safe");
});
