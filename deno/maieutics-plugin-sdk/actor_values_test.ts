import { assert, assertEquals, assertThrows } from "@std/assert";
import {
  ACTOR_PROXY_BRAND,
  ActorArgumentError,
  ActorResultDecodingError,
  ActorResultEncodingError,
  assertActorArguments,
  decodeActorArguments,
  decodeActorResult,
  decodeActorResultGraph,
  decodeActorResultValue,
  encodeActorArguments,
  encodeActorResult,
  encodeActorResultGraph,
  encodeActorResultValue,
} from "./actor_values.ts";

Deno.test("actor results distinguish void and explicit null", () => {
  assertEquals(encodeActorResult(undefined), { kind: "void" });
  assertEquals(decodeActorResult(encodeActorResult(undefined)), undefined);
  assertEquals(encodeActorResult(null), { kind: "value", value: null });
  assertEquals(decodeActorResult(encodeActorResult(null)), null);
  for (const value of [false, 0, "", { nested: null }, { kind: "own-tag" }, [1, false, null]]) {
    const encoded = encodeActorResult(value);
    assertEquals(encoded.kind, "value");
    assertEquals(decodeActorResult(encoded), value);
  }
});

Deno.test("actor result decoding rejects malformed envelopes", () => {
  for (
    const value of [
      null,
      {},
      { kind: "unknown" },
      { kind: "value" },
      { kind: "void", value: null },
      [],
    ]
  ) {
    assertThrows(() => decodeActorResult(value), ActorResultDecodingError);
  }
});

Deno.test("Actor argument graphs preserve binary values, cycles, and shared identity", () => {
  const shared = { value: 1 };
  const cyclic: Record<string, unknown> = {};
  cyclic.self = cyclic;
  const backing = new ArrayBuffer(8);
  new Uint8Array(backing).set([1, 2, 3, 4, 5, 6, 7, 8]);
  const view = new DataView(backing, 2, 4);
  const date = new Date("2024-01-02T03:04:05.000Z");
  const expression = /actor/gi;
  const args = [
    new Uint8Array([0, 255, 128]),
    backing,
    view,
    shared,
    shared,
    cyclic,
    new Map([["answer", 42]]),
    new Set<unknown>([1n, "two"]),
    date,
    expression,
    1n,
    NaN,
    -0,
    undefined,
  ];

  const encoded = encodeActorArguments(args);
  assertEquals([...encoded.subarray(0, 4)], [0x4d, 0x41, 0x42, 0x47]);
  const decoded = decodeActorArguments(encoded);

  const decodedBytes = decoded[0];
  assert(decodedBytes instanceof Uint8Array);
  assertEquals([...decodedBytes], [0, 255, 128]);
  const decodedBacking = decoded[1];
  assert(decodedBacking instanceof ArrayBuffer);
  assertEquals([...new Uint8Array(decodedBacking)], [1, 2, 3, 4, 5, 6, 7, 8]);
  const decodedView = decoded[2];
  assert(decodedView instanceof DataView);
  assert(decodedView.buffer === decodedBacking);
  assertEquals(decodedView.byteOffset, 2);
  assertEquals(decodedView.byteLength, 4);
  assert(decoded[3] === decoded[4]);
  const decodedCycle = decoded[5];
  assert(decodedCycle !== null && typeof decodedCycle === "object");
  assert((decodedCycle as { self?: unknown }).self === decodedCycle);
  const decodedMap = decoded[6];
  assert(decodedMap instanceof Map);
  assertEquals(decodedMap.get("answer"), 42);
  const decodedSet = decoded[7];
  assert(decodedSet instanceof Set);
  assertEquals(decodedSet.size, 2);
  assert(decodedSet.has(1n));
  const decodedDate = decoded[8];
  assert(decodedDate instanceof Date);
  assertEquals(decodedDate.getTime(), date.getTime());
  const decodedExpression = decoded[9];
  assert(decodedExpression instanceof RegExp);
  assertEquals(decodedExpression.source, expression.source);
  assertEquals(decodedExpression.flags, expression.flags);
  assertEquals(decoded[10], 1n);
  const decodedNaN = decoded[11];
  assert(typeof decodedNaN === "number" && Number.isNaN(decodedNaN));
  const decodedNegativeZero = decoded[12];
  assert(typeof decodedNegativeZero === "number");
  assert(Object.is(decodedNegativeZero, -0));
  assertEquals(decoded[13], undefined);
  assertEquals(decoded.length, 14);
});

Deno.test("Actor values reject values outside the binary graph contract", () => {
  const branded = { [ACTOR_PROXY_BRAND]: true };
  class Custom {
    value = 1;
  }
  for (
    const args of [
      [() => {}],
      [Symbol("x")],
      [Promise.resolve(1)],
      [new Custom()],
      [branded],
    ]
  ) {
    assertThrows(() => encodeActorArguments(args), ActorArgumentError);
    assertThrows(() => assertActorArguments(args), ActorArgumentError);
  }
  assertThrows(() => encodeActorArguments({}), ActorArgumentError);
  assertThrows(
    () => encodeActorArguments(Array.from({ length: 65 }, (_, index) => index)),
    ActorArgumentError,
  );
  assertThrows(
    () => decodeActorArguments(encodeActorArguments([42]).subarray(0, 7)),
    ActorArgumentError,
  );
  for (const value of [() => {}, Symbol("x"), Promise.resolve(1), new Custom(), branded]) {
    assertThrows(() => encodeActorResultValue(value), ActorResultEncodingError);
  }
  assertThrows(
    () => decodeActorResultValue(new Uint8Array([0, 1, 2])),
    ActorResultDecodingError,
  );
});

Deno.test("actor result graphs preserve binary values", () => {
  const value = {
    bytes: new Uint8Array([0, 255, 128]),
    map: new Map([["answer", 42]]),
    date: new Date("2024-01-02T03:04:05.000Z"),
  };
  const decoded = decodeActorResultValue(encodeActorResultValue(value));
  assert(decoded !== null && typeof decoded === "object");
  const bytes = (decoded as { bytes?: unknown }).bytes;
  assert(bytes instanceof Uint8Array);
  assertEquals([...bytes], [0, 255, 128]);
  const map = (decoded as { map?: unknown }).map;
  assert(map instanceof Map);
  assertEquals(map.get("answer"), 42);
  const date = (decoded as { date?: unknown }).date;
  assert(date instanceof Date);
  assertEquals(date.getTime(), value.date.getTime());
  assertEquals(encodeActorResult(false), { kind: "value", value: false });
  assert(encodeActorResult("").kind === "value");
});

Deno.test("encoded Actor result graphs distinguish void and reject malformed envelopes", () => {
  const voidResult = encodeActorResultGraph(undefined);
  assertEquals(voidResult, { kind: "void" });
  assertEquals(decodeActorResultGraph(voidResult), undefined);
  const nullResult = encodeActorResultGraph(null);
  assertEquals(nullResult.kind, "value");
  assertEquals(decodeActorResultGraph(nullResult), null);
  for (
    const graph of [
      null,
      [],
      {},
      { kind: "void", valueGraph: new Uint8Array([0]) },
      { kind: "void", extra: true },
      { kind: "value" },
      { kind: "value", valueGraph: "not-bytes" },
      { kind: "value", valueGraph: new Uint8Array(0) },
      { kind: "value", value: null },
    ]
  ) {
    assertThrows(() => decodeActorResultGraph(graph), ActorResultDecodingError);
  }
});
