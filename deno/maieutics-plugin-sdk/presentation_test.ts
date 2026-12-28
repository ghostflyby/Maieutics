import { assertEquals, assertThrows } from "@std/assert";
import { defineTool, schema, toolResult } from "./entry.ts";

Deno.test("defineTool carries static and per-call inline presentations separately from value", async () => {
  const staticTool = defineTool({
    name: "metrics",
    description: "Return metric cards.",
    input: schema.object({ count: schema.integer() }),
    presentation: {
      summary: "Metrics",
      badge: { label: "live", tone: "info" },
      blocks: [{ kind: "keyValue", items: [{ key: "count", value: "2" }] }],
    },
    handler: ({ count }) => ({ count }),
  });
  const staticResponse = await staticTool({
    phase: "call",
    callId: "c1",
    sessionId: "s1",
    arguments: { count: 2 },
  });
  assertEquals(staticResponse, {
    outcome: "ok",
    value: { count: 2 },
    presentation: {
      summary: "Metrics",
      badge: { label: "live", tone: "info" },
      blocks: [{ kind: "keyValue", items: [{ key: "count", value: "2" }] }],
    },
  });

  const dynamicTool = defineTool({
    name: "dynamic",
    description: "Per-call presentation.",
    input: schema.object({}),
    handler: () =>
      toolResult({ ok: true }, {
        summary: "Done",
        badge: { label: "ok", tone: "success" },
        blocks: [{ kind: "code", language: "json", code: "{}" }],
      }),
  });
  const dynamicResponse = await dynamicTool({
    phase: "call",
    callId: "c2",
    sessionId: "s1",
    arguments: {},
  });
  assertEquals(dynamicResponse, {
    outcome: "ok",
    value: { ok: true },
    presentation: {
      summary: "Done",
      badge: { label: "ok", tone: "success" },
      blocks: [{ kind: "code", language: "json", code: "{}" }],
    },
  });
});

Deno.test("inline presentations reject summaries beyond the bounded contract", () => {
  assertThrows(
    () =>
      defineTool({
        name: "oversized",
        description: "Too long summary.",
        input: schema.object({}),
        presentation: { summary: "x".repeat(201) },
        handler: () => 1,
      }),
    TypeError,
  );
});
