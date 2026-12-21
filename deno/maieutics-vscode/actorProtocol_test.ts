/// <reference lib="deno.ns" />
import { assertEquals } from "@std/assert";
import { readCancellationRunId } from "./actorProtocol.ts";

Deno.test("cancellation targets only the displayed run that is still current", () => {
  assertEquals(readCancellationRunId("run-a", "run-a"), "run-a");
  assertEquals(readCancellationRunId("run-b", "run-a"), undefined);
  assertEquals(readCancellationRunId(undefined, "run-a"), undefined);
});

Deno.test("cancellation falls back to the current run without a displayed identity", () => {
  assertEquals(readCancellationRunId("run-a", undefined), "run-a");
  assertEquals(readCancellationRunId(undefined, undefined), undefined);
});

Deno.test("cancellation rejects malformed displayed identities", () => {
  assertEquals(readCancellationRunId("run-a", ""), undefined);
  assertEquals(readCancellationRunId("run-a", null), undefined);
  assertEquals(readCancellationRunId("run-a", 42), undefined);
  assertEquals(readCancellationRunId("run-a", "x".repeat(257)), undefined);
});
