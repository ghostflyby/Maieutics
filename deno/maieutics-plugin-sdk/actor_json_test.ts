import { assert, assertEquals, assertThrows } from "@std/assert";
import {
  ACTOR_PROXY_BRAND,
  ActorArgumentError,
  ActorResultDecodingError,
  ActorResultEncodingError,
  assertActorArguments,
  decodeActorResult,
  encodeActorResult,
} from "./actor_json.ts";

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

Deno.test("Actor arguments reject non-JSON values before dispatch", () => {
  const cyclic: Record<string, unknown> = {};
  cyclic.self = cyclic;
  const branded = { [ACTOR_PROXY_BRAND]: true };
  for (
    const args of [
      [undefined],
      [() => {}],
      [Symbol("x")],
      [1n],
      [NaN],
      [Infinity],
      [cyclic],
      [new Date()],
      [new Map()],
      [Promise.resolve(1)],
      [branded],
    ]
  ) {
    assertThrows(() => assertActorArguments(args), ActorArgumentError);
  }
  assertThrows(
    () => assertActorArguments(Array.from({ length: 65 }, (_, index) => index)),
    ActorArgumentError,
  );
  const shared = { value: 1 };
  assertActorArguments([shared, shared]);
});

Deno.test("actor result encoding rejects unsupported results", () => {
  const cyclic: Record<string, unknown> = {};
  cyclic.self = cyclic;
  for (const value of [() => {}, new Map(), cyclic, { [ACTOR_PROXY_BRAND]: true }]) {
    assertThrows(() => encodeActorResult(value), ActorResultEncodingError);
  }
  assertEquals(encodeActorResult(false), { kind: "value", value: false });
  assert(encodeActorResult("")?.kind === "value");
});
