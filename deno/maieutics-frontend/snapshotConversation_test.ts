import { assert, assertEquals, assertThrows } from "@std/assert";
import { FormOutputMime, NativeViewMime, parseNotebook, VueOutputMime } from "./notebookFormat.ts";
import {
  MaximumSnapshotEntries,
  SnapshotConversation,
  SnapshotEntryCapacityError,
} from "./snapshotConversation.ts";

function snapshot(cells: unknown[]): SnapshotConversation {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    cells,
  }));
  return new SnapshotConversation("saved", parseNotebook(bytes));
}

Deno.test("runtime notices replay as display rows, separate from authored input", () => {
  const view = snapshot([{
    kind: "agent",
    text: "Question",
    recorded: {
      messages: [
        { role: "user", parts: [{ kind: "text", text: "Question" }] },
        { role: "runtime", parts: [{ kind: "text", text: "Changed" }] },
      ],
    },
  }]);
  const rows = view.page(0, 4).entries;
  assertEquals(rows.map((entry) => entry.kind), ["input", "display"]);
  assertEquals(view.content(rows[1].id, "1")?.text, "Changed");
});

Deno.test("older exports recover notice order from the recorded transcript", () => {
  const view = snapshot([{
    kind: "agent",
    text: "Question",
    recorded: {
      messages: [
        { role: "user", parts: [{ kind: "text", text: "Question" }] },
        { role: "assistant", parts: [{ kind: "tool_call", callId: "1", name: "write" }] },
        { role: "tool", parts: [{ kind: "tool_result", callId: "1", value: "ok" }] },
        { role: "runtime", parts: [{ kind: "text", text: "Changed" }] },
        { role: "assistant", parts: [{ kind: "text", text: "Answer" }] },
      ],
    },
    output: { text: "Answer", tools: [{ tool: "write", status: "ok" }] },
  }]);
  const rows = view.page(0, 10).entries;
  assertEquals(rows.map((row) => row.kind), ["input", "tool", "display", "message"]);
  assertEquals(rows[2].preview, "Changed");
});

Deno.test("saved timeline kinds stay ordered across the newest and older pages", () => {
  const view = snapshot([
    { kind: "markdown", text: "# Notes" },
    {
      kind: "agent",
      text: "Question",
      output: {
        text: "Final",
        timeline: [
          { kind: "reasoning", messageId: "m1" },
          { kind: "tool", index: 0 },
          { kind: "subagent", index: 0 },
          { kind: "text", messageId: "m2", text: "Final" },
        ],
        reasoning: [{ messageId: "m1", text: "Summary" }],
        tools: [{ tool: "read_file", status: "ok" }],
        subagents: [{ status: "ok", text: "Child output", tools: [] }],
      },
    },
    { kind: "agent", text: "", output: { error: { code: "failed", message: "Failed" } } },
  ]);
  const latest = view.page(undefined, 3);
  const older = view.page(0, 5);
  assertEquals(latest.total, 8);
  assertEquals(latest.entries.map(({ ordinal, kind }) => [ordinal, kind]), [
    [5, "message"],
    [6, "input"],
    [7, "diagnostic"],
  ]);
  assertEquals(older.entries.map(({ kind }) => kind), [
    "display",
    "input",
    "reasoning-summary",
    "tool",
    "child-run",
  ]);
  assertEquals(view.page(8, 1).entries, []);
  assertEquals(view.content(older.entries[3].id, "1")?.text, "read_file");
  assertEquals(view.content(latest.entries[0].id, "2"), undefined);
});

Deno.test("saved MIME keeps frozen forms and passive fallback within the content budget", () => {
  const view = snapshot([{
    kind: "agent",
    text: "Displays",
    output: {
      repl: [
        {
          displayId: "one",
          data: {
            [VueOutputMime]: { version: 1, source: "script" },
            [NativeViewMime]: {
              viewFamily: "maieutics/form",
              modelId: "m",
              state: { title: "Saved" },
            },
            "text/plain": "Fallback",
          },
        },
        {
          displayId: "two",
          data: { "text/plain": "Large", "application/json": "x".repeat(200_000) },
        },
      ],
    },
  }]);
  const [, form, oversized] = view.page(0, 4).entries;
  assertEquals(form.kind, "display");
  assertEquals(view.content(form.id, form.contentRevision), {
    entryId: form.id,
    revision: form.contentRevision,
    text: "Fallback",
    presentation: {
      version: 1,
      kind: "mime",
      value: {
        "text/plain": "Fallback",
        [FormOutputMime]: {
          version: 1,
          modelId: "m",
          state: { title: "Saved" },
          snapshot: true,
        },
      },
    },
  });
  assertEquals(view.content(oversized.id, oversized.contentRevision)?.text, "Large");
  assertEquals(view.content(oversized.id, oversized.contentRevision)?.presentation, undefined);
});

Deno.test("SnapshotConversation enforces entry capacity during construction and validates session metadata", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    session: ["not-a-record"],
    cells: [{
      kind: "agent",
      text: "many",
      recorded: {
        messages: [{
          role: "assistant",
          parts: Array.from({ length: MaximumSnapshotEntries }, () => ({ kind: "data", value: 1 })),
        }],
      },
    }],
  }));
  const parsed = parseNotebook(bytes);
  assertEquals(parsed.session, undefined);
  assertThrows(() => new SnapshotConversation("overflow", parsed), SnapshotEntryCapacityError);
});

Deno.test("SnapshotConversation sums recorded per-turn usage without inventing optional counters", () => {
  const view = snapshot([
    {
      kind: "agent",
      text: "First",
      output: {
        usage: {
          inputTokens: 100,
          outputTokens: 20,
          cachedInputTokens: 40,
          estimatedCostUsd: 0.001,
        },
      },
    },
    {
      kind: "agent",
      text: "Second",
      output: {
        usage: {
          inputTokens: 50,
          outputTokens: 10,
          cacheCreationInputTokens: 0,
          reasoningTokens: 5,
          estimatedCostUsd: 0.002,
        },
      },
    },
    { kind: "agent", text: "No usage" },
  ]);
  assertEquals(view.usage, {
    inputTokens: 150,
    outputTokens: 30,
    totalTokens: undefined,
    cachedInputTokens: 40,
    cacheCreationInputTokens: 0,
    reasoningTokens: 5,
    estimatedCostUsd: 0.003,
  });
  assertEquals(snapshot([]).usage, undefined);
});

Deno.test("SnapshotConversation keeps the recorded session identity separate from the editor", () => {
  const parsed = parseNotebook(
    new TextEncoder().encode(JSON.stringify({
      maieutics: "maieutics-notebook",
      version: 1,
      session: { serverSessionId: "recorded-session" },
      cells: [],
    })),
  );
  const view = new SnapshotConversation("editor-session", parsed);
  assertEquals(view.recordedSessionId, "recorded-session");
  assertEquals(view.page(undefined, 1).sessionId, "editor-session");
});

Deno.test("recorded continuations and tool notes surface in snapshot rows", () => {
  const view = snapshot([{
    kind: "agent",
    text: "Question",
    recorded: {
      messages: [
        {
          role: "continuation",
          continuationAttempt: 2,
          continuationMax: 3,
          continuationReason: "coverage",
          parts: [{ kind: "text", text: "Add a test." }],
        },
        {
          role: "tool",
          parts: [{ kind: "tool_result", callId: "c", note: "Removed personal data." }],
        },
      ],
    },
  }]);
  const page = view.page(0, 8);
  const continuation = page.entries.find((entry) => entry.kind === "continuation");
  assert(continuation);
  const content = view.content(continuation.id, continuation.contentRevision);
  assertEquals(content?.text, "Add a test.");
  assertEquals(content?.presentation?.kind, "continuation");
  assert(
    page.entries.some((entry) =>
      entry.kind === "display" && entry.preview === "Removed personal data."
    ),
  );
});

Deno.test("recorded and output metadata do not duplicate repeated rows", () => {
  const view = snapshot([{
    kind: "agent",
    text: "Question",
    recorded: {
      messages: [
        {
          role: "continuation",
          continuationAttempt: 1,
          continuationMax: 2,
          parts: [{ kind: "text", text: "Verify." }],
        },
        {
          role: "tool",
          parts: [{ kind: "tool_result", callId: "c", note: "Removed personal data." }],
        },
      ],
    },
    output: {
      runId: "run",
      text: "Final",
      tools: [{ tool: "read_file", status: "ok", note: "Removed personal data." }],
      continuations: [{ attempt: 1, maxContinuations: 2, feedback: "Verify." }],
    },
  }]);
  const page = view.page(0, 12);
  assertEquals(page.entries.filter((entry) => entry.kind === "continuation").length, 0);
  assertEquals(
    page.entries.filter((entry) =>
      entry.kind === "display" &&
      entry.preview === "Removed personal data."
    ).length,
    0,
  );
  assert(page.entries.some((entry) => entry.kind === "message"));
});
