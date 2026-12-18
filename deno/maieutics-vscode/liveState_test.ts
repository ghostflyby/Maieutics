/// <reference lib="deno.ns" />
import { assertEquals, assertThrows } from "@std/assert";
import { liveState, viewSnapshots } from "./liveState.ts";

Deno.test("view snapshots reject lossy values without calling user code", () => {
  let calls = 0;
  const custom = {
    toJSON() {
      calls++;
      return "wrong";
    },
  };
  const getter = Object.defineProperty({}, "value", {
    get() {
      calls++;
      return 1;
    },
    enumerable: true,
  });
  for (
    const value of [
      new Date(),
      custom,
      getter,
      new Map(),
      new Set(),
      new Blob(),
      new File([], "x"),
      new Uint8Array(1),
      new ArrayBuffer(1),
      new SharedArrayBuffer(1),
      undefined,
      () => 1,
      1n,
      Symbol(),
      NaN,
      Infinity,
      Array(1),
      new class {}(),
    ]
  ) {
    assertThrows(() => viewSnapshots.encode({ nested: [value] }), TypeError);
  }
  assertEquals(calls, 0);
  const state = liveState(new AbortController().signal);
  try {
    state.sources.draft.value = Object.assign({ text: "", items: [] }, custom);
    assertEquals(state.subscribe().draft.status.value.kind, "closed");
    assertEquals(calls, 0);
  } finally {
    state.dispose();
  }
});

Deno.test("view snapshots bound UTF-8 and preserve JSON records", () => {
  const value = { text: "中文", items: [false, null, 1] };
  assertEquals(viewSnapshots.decode(viewSnapshots.encode(value)), value);
  assertThrows(() => viewSnapshots.encode("界".repeat(1500000)), RangeError);
  assertThrows(() => viewSnapshots.decode(new Uint8Array(4194305)), RangeError);
  assertThrows(() => viewSnapshots.decode(new Uint8Array([34, 255, 34])), TypeError);
});
