/// <reference lib="deno.window" />

import { assert, assertEquals, assertThrows } from "@std/assert";
import {
  emptyNotebook,
  FormOutputMime,
  freezeOutputDisplays,
  NativeViewMime,
  NotebookFormatError,
  type OutputSnapshot,
  parseNotebook,
  serializeNotebook,
} from "./notebookFormat.ts";

Deno.test("freezeOutputDisplays removes executable sources, keeps the frozen state", () => {
  const output: OutputSnapshot = {
    repl: [
      { displayId: "d1", data: { "text/html": "<b>t</b>" } },
      {
        displayId: "d2",
        data: {
          [NativeViewMime]: {
            modelId: "m1",
            viewFamily: "acme/panel",
            version: "1.0",
            state: { title: "frozen" },
            esmSource: "throw new Error('retired source must stay inert');",
            cssSource: ".acme { color: red; }",
          },
        },
      },
    ],
  };

  const stripped = freezeOutputDisplays(output);

  assertEquals(stripped.repl?.[1].data[NativeViewMime], undefined);
  assertEquals(stripped.repl?.[1].data["application/json"], {
    retiredView: "acme/panel",
    state: { title: "frozen" },
  });
  // Untouched displays pass through by reference.
  assertEquals(stripped.repl?.[0].data, { "text/html": "<b>t</b>" });
  // Outputs without bundled sources return unchanged (same reference).
  const plain: OutputSnapshot = { repl: [{ displayId: "d1", data: {} }] };
  assertEquals(freezeOutputDisplays(plain) === plain, true);
});

Deno.test("empty notebook round-trips", () => {
  const notebook = emptyNotebook();
  const parsed = parseNotebook(serializeNotebook(notebook));
  assertEquals(parsed.maieutics, "maieutics-notebook");
  assertEquals(parsed.version, 1);
  assertEquals(parsed.cells.length, 1);
  assertEquals(parsed.cells[0].kind, "agent");
});

Deno.test("structured outputs survive the round trip", () => {
  const notebook = emptyNotebook();
  notebook.cells.push({
    kind: "agent",
    text: "list files",
    output: {
      text: "here they are",
      truncated: true,
      tools: [{ tool: "workspace_list", status: "ok" }],
      repl: [{ displayId: "d1", data: { "text/html": "<b>t</b>" } }],
    },
  });
  notebook.cells.push({ kind: "markdown", text: "# notes" });

  const parsed = parseNotebook(serializeNotebook(notebook));
  assertEquals(parsed.cells[1].output?.text, "here they are");
  assertEquals(parsed.cells[1].output?.truncated, true);
  assertEquals(parsed.cells[1].output?.tools?.[0].tool, "workspace_list");
  assertEquals(parsed.cells[1].output?.repl?.[0].data, { "text/html": "<b>t</b>" });
  assertEquals(parsed.cells[2].kind, "markdown");
});

Deno.test("foreign documents are rejected with a typed error", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({ cells: [] }));
  assertThrows(() => parseNotebook(bytes), NotebookFormatError);
});

Deno.test("newer documents are rejected instead of misread", () => {
  const bytes = new TextEncoder().encode(
    JSON.stringify({ maieutics: "maieutics-notebook", version: 99, cells: [] }),
  );
  assertThrows(() => parseNotebook(bytes), NotebookFormatError);
});

Deno.test("broken JSON is rejected with a typed error", () => {
  const bytes = new TextEncoder().encode("{ not json");
  assertThrows(() => parseNotebook(bytes), NotebookFormatError);
});

Deno.test("unknown fields and missing output fields are tolerated", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    futureField: { arbitrary: true },
    cells: [
      { kind: "agent", text: "hi", unknownCellField: 1 },
      { text: "no kind" },
    ],
  }));
  const parsed = parseNotebook(bytes);
  assertEquals(parsed.cells.length, 2);
  assertEquals(parsed.cells[0].text, "hi");
  assertEquals(parsed.cells[0].output, undefined);
  assertEquals(parsed.cells[1].kind, "agent");
  assertEquals(parsed.cells[1].text, "no kind");
});

Deno.test("turn bindings survive the round trip", () => {
  const notebook = emptyNotebook();
  notebook.cells.push({
    kind: "agent",
    text: "edited body",
    turn: { runId: "b".repeat(32), input: "original body" },
  });

  const parsed = parseNotebook(serializeNotebook(notebook));
  assertEquals(parsed.cells[1].turn, { runId: "b".repeat(32), input: "original body" });
});

Deno.test("subagent reports survive the round trip instead of vanishing", () => {
  const notebook = emptyNotebook();
  notebook.cells.push({
    kind: "agent",
    text: "delegate",
    output: {
      text: "done",
      truncated: false,
      tools: [{ tool: "agent_spawn", status: "ok" }],
      subagents: [
        {
          status: "ok",
          text: "child report",
          tools: [{ tool: "workspace_search", status: "ok" }],
        },
        { status: "cancelled", text: "", tools: [], code: "cancelled" },
      ],
    },
  });

  const parsed = parseNotebook(serializeNotebook(notebook));
  const output = parsed.cells[1].output;
  assertEquals(output?.subagents, [
    { status: "ok", text: "child report", tools: [{ tool: "workspace_search", status: "ok" }] },
    { status: "cancelled", text: "", tools: [], code: "cancelled" },
  ]);
});

Deno.test("malformed subagent entries degrade field by field", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    cells: [{
      kind: "agent",
      text: "a",
      output: {
        text: "t",
        subagents: [
          "not-an-object",
          { status: "weird", text: 9, tools: "nope" },
          { status: "failed", text: "partial", code: "task_failed", truncated: true },
        ],
      },
    }],
  }));
  const parsed = parseNotebook(bytes);
  assertEquals(parsed.cells[0].output?.subagents, [
    { status: "running", text: "", tools: [] },
    { status: "failed", text: "partial", tools: [], code: "task_failed", truncated: true },
  ]);
});

Deno.test("outputs without subagents parse without the field", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    cells: [{ kind: "agent", text: "a", output: { text: "t" } }],
  }));
  const parsed = parseNotebook(bytes);
  assertEquals(parsed.cells[0].output?.subagents, undefined);
});

Deno.test("malformed turn bindings degrade to absent", () => {
  const bytes = new TextEncoder().encode(JSON.stringify({
    maieutics: "maieutics-notebook",
    version: 1,
    cells: [
      { kind: "agent", text: "a", turn: { runId: 7, input: "x" } },
      { kind: "agent", text: "b", turn: "stale" },
      { kind: "agent", text: "c" },
    ],
  }));
  const parsed = parseNotebook(bytes);
  assertEquals(parsed.cells[0].turn, undefined);
  assertEquals(parsed.cells[1].turn, undefined);
  assertEquals(parsed.cells[2].turn, undefined);
});

Deno.test("display reasoning round-trips separately from the answer and child report", () => {
  const notebook = emptyNotebook();
  notebook.cells[0].output = {
    text: "Answer",
    reasoning: [{ messageId: "m1", text: "Review evidence." }],
    subagents: [{
      status: "ok",
      text: "Report",
      tools: [],
      reasoning: [{ messageId: "m2", text: "Compare sources." }],
    }],
  };
  const restored = parseNotebook(serializeNotebook(notebook));
  assertEquals(restored.cells[0].output?.reasoning, notebook.cells[0].output.reasoning);
  assertEquals(
    restored.cells[0].output?.subagents?.[0].reasoning,
    notebook.cells[0].output.subagents?.[0].reasoning,
  );
});

Deno.test("ordered timeline and tool detail survive notebook save and reopen", () => {
  const notebook = emptyNotebook();
  notebook.cells[0].output = {
    text: "Final answer",
    timeline: [
      { kind: "text", messageId: "m1", text: "Checking files" },
      { kind: "tool", index: 0 },
      { kind: "reasoning", messageId: "m2" },
      { kind: "text", messageId: "m2", text: "Final answer" },
    ],
    timelineTruncated: true,
    reasoning: [{ messageId: "m2", text: "Compare results" }],
    tools: [{
      tool: "edit_file",
      status: "ok",
      argsSummary: "a.ts",
      durationMs: 12,
      diff: { unified: "+new\n", additions: 1, deletions: 0, truncated: false },
    }],
  };
  const restored = parseNotebook(serializeNotebook(notebook)).cells[0].output;
  assertEquals(restored?.timeline, notebook.cells[0].output.timeline);
  assertEquals(restored?.timelineTruncated, true);
  assertEquals(restored?.tools, notebook.cells[0].output.tools);
});

Deno.test("reading oversized timeline entries or text preserves a truncation marker on resave", () => {
  for (
    const timeline of [
      Array.from({ length: 2049 }, (_, index) => ({ kind: "tool" as const, index })),
      [{ kind: "text" as const, messageId: "m", text: "x".repeat(200_001) }],
    ]
  ) {
    const notebook = emptyNotebook();
    notebook.cells[0].output = { timeline };
    const parsed = parseNotebook(serializeNotebook(notebook));
    assertEquals(parsed.cells[0].output?.timelineTruncated, true);
    assertEquals(parseNotebook(serializeNotebook(parsed)).cells[0].output?.timelineTruncated, true);
  }
});

Deno.test("untrusted notebook Vue sources are stripped on read and live sources are stripped on save", () => {
  const output: OutputSnapshot = {
    repl: [{
      displayId: "vue",
      data: {
        "application/vnd.maieutics.vue+json": {
          version: 1,
          format: "markdown",
          source: '<script setup>throw new Error("must not run")</script>',
        },
        "text/plain": "Frozen counter",
      },
    }],
  };
  const notebook = emptyNotebook();
  notebook.cells[0].output = output;
  const restored = parseNotebook(serializeNotebook(notebook));
  assertEquals(restored.cells[0].output?.repl?.[0].data, { "text/plain": "Frozen counter" });
  assertEquals(freezeOutputDisplays(output).repl?.[0].data, {
    "text/plain": "Frozen counter",
  });
  assertEquals(output.repl?.[0].data["application/vnd.maieutics.vue+json"] !== undefined, true);
});

Deno.test("a combined Vue/native bundle cannot preserve executable sources through either snapshot boundary", () => {
  const output: OutputSnapshot = {
    repl: [{
      displayId: "both",
      data: {
        "application/vnd.maieutics.vue+json": { source: "script" },
        [NativeViewMime]: {
          viewFamily: "test",
          state: { count: 0 },
          esmSource: "script",
          cssSource: "css",
        },
        "text/plain": "Frozen",
      },
    }],
  };
  const expected = {
    "application/json": { retiredView: "test", state: { count: 0 } },
    "text/plain": "Frozen",
  };
  assertEquals(freezeOutputDisplays(output).repl?.[0].data, expected);
  const notebook = emptyNotebook();
  notebook.cells[0].output = output;
  assertEquals(
    parseNotebook(serializeNotebook(notebook)).cells[0].output?.repl?.[0].data,
    expected,
  );
});

Deno.test("saved forms and legacy form inputs restore as readonly data without live attachment", () => {
  for (
    const data of [
      {
        [FormOutputMime]: {
          version: 1,
          modelId: "m1",
          state: { fields: [] },
          esmSource: "must not survive",
        },
      },
      {
        [NativeViewMime]: {
          version: "1.0",
          modelId: "m1",
          viewFamily: "maieutics/form",
          state: { fields: [] },
          esmSource: "must not survive",
        },
      },
    ]
  ) {
    const notebook = emptyNotebook();
    notebook.cells[0].output = { repl: [{ displayId: "form", data }] };
    assertEquals(parseNotebook(serializeNotebook(notebook)).cells[0].output?.repl?.[0].data, {
      [FormOutputMime]: { version: 1, modelId: "m1", state: { fields: [] }, snapshot: true },
    });
  }
});

Deno.test("tool notes and continuation feedback metadata survive notebook round trips", () => {
  const notebook = emptyNotebook();
  notebook.cells[0].output = {
    tools: [{ tool: "read_file", status: "ok", note: "Removed personal data." }],
    continuations: [{
      attempt: 2,
      maxContinuations: 3,
      feedback: "Add a test.",
      reason: "coverage",
    }],
  };
  notebook.cells[0].recorded = {
    messages: [{
      role: "continuation",
      parts: [{ kind: "text", text: "Please verify." }],
      continuationAttempt: 2,
      continuationMax: 3,
      continuationReason: "coverage",
    }],
  };
  const parsed = parseNotebook(serializeNotebook(notebook));
  assertEquals(parsed.cells[0].output?.tools?.[0].note, "Removed personal data.");
  assertEquals(parsed.cells[0].output?.continuations, [{
    attempt: 2,
    maxContinuations: 3,
    feedback: "Add a test.",
    reason: "coverage",
  }]);
  const message = parsed.cells[0].recorded?.messages?.[0];
  assert(message);
  assertEquals(message.role, "continuation");
  assertEquals(message.continuationAttempt, 2);
  assertEquals(message.continuationMax, 3);
  assertEquals(message.continuationReason, "coverage");
});
