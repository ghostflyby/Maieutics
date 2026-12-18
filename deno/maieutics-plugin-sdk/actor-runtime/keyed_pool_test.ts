import { assert, assertEquals } from "@std/assert";
import { KeyedReceiptPool } from "./keyed_pool.ts";

Deno.test("affinity survives load and only unacknowledged work returns on retirement", () => {
  const pool = new KeyedReceiptPool<string, object, string>(2, () => ({}));
  const first = pool.reserve("a", "accepted");
  const second = pool.reserve("b", "other");
  const pending = pool.reserve("a", "pending");
  assert(first && second && pending);
  assert(first.member === pending.member && second.member !== first.member);
  assert(!pool.acknowledge(second.member, first.receipt));
  assert(pool.acknowledge(first.member, first.receipt));
  assertEquals(pool.retire(first.member), ["pending"]);
  const replacement = pool.reserve("a", "replacement");
  assert(replacement && replacement.member !== first.member);
  assert(!pool.acknowledge(first.member, replacement.receipt));
  assertEquals(pool.retire(replacement.member), ["replacement"]);
  assertEquals(pool.retire(second.member), ["other"]);
});
