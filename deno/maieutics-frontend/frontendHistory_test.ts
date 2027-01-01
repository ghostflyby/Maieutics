import { assertEquals, assertRejects } from "@std/assert";
import { parseNotebook } from "./notebookFormat.ts";
import { SnapshotConversation } from "./snapshotConversation.ts";
import {
  exportHistory,
  HistoryExportCapacityError,
  type HistoryReader,
  MaximumPortableHistoryTurns,
  mergeHistorySearchPage,
} from "./frontendHistory.ts";
import type { HistoryHit, HistoryPage, HistorySearchPage } from "./frontendConversation.ts";
import type { TranscriptTurn } from "./frontendProtocol.ts";

const id = "1".repeat(32);
const sha256 = "a".repeat(64);
const turns: TranscriptTurn[] = [
  {
    runId: "2".repeat(32),
    truncated: false,
    authoredInput: {
      text: "authored",
      context: [
        { kind: "skill", name: "reference" },
        { kind: "object", name: "attachment", sha256, mediaType: "text/plain" },
      ],
    },
    messages: [
      { role: "user", parts: [{ kind: "text", text: "expanded context" }] },
      { role: "assistant", parts: [{ kind: "text", text: "reply" }] },
    ],
  },
  {
    runId: "3".repeat(32),
    truncated: false,
    authoredInput: { text: "", context: [{ kind: "skill", name: "context-only" }] },
    messages: [{ role: "user", parts: [{ kind: "text", text: "expanded reference" }] }],
  },
];

const read: HistoryReader = <T>(path: string): Promise<T> => {
  const params = new URL(path, "http://localhost").searchParams;
  const start = Number(params.get("start") ?? params.get("cursor") ?? "0");
  const page: HistoryPage = { coverage: "durable", total: 2, offset: start, turns: [turns[start]] };
  if (start === 0) page.cursor = "1";
  return Promise.resolve(page as T);
};

Deno.test("portable history keeps runtime notices in order around a tool call", async () => {
  const turn: TranscriptTurn = {
    runId: "4".repeat(32),
    truncated: false,
    messages: [
      { role: "user", parts: [{ kind: "text", text: "Question" }] },
      { role: "runtime", parts: [{ kind: "text", text: "Before" }] },
      { role: "assistant", parts: [{ kind: "tool_call", callId: "1", name: "write" }] },
      { role: "tool", parts: [{ kind: "tool_result", callId: "1", value: "ok" }] },
      { role: "runtime", parts: [{ kind: "text", text: "After" }] },
      { role: "assistant", parts: [{ kind: "text", text: "Answer" }] },
    ],
  };
  const page: HistoryPage = { coverage: "durable", total: 1, offset: 0, turns: [turn] };
  const reader: HistoryReader = <T>() => Promise.resolve(page as T);
  const result = await exportHistory(reader, id, new AbortController().signal);
  const view = new SnapshotConversation(id, parseNotebook(result.bytes));
  const entries = view.page(0, 10).entries;
  assertEquals(entries.map((row) => row.kind), ["input", "display", "tool", "display", "message"]);
  assertEquals(entries[1].preview, "Before");
  assertEquals(entries[3].preview, "After");
});

Deno.test("portable history keeps authored context, reopens offline, and exports explicit ranges", async () => {
  const owner = new AbortController();
  const result = await exportHistory(read, id, owner.signal);
  const notebook = parseNotebook(result.bytes);
  assertEquals(notebook.cells.map(({ text }) => text), ["authored", ""]);
  assertEquals(
    notebook.cells.map((cell) => cell.recorded?.messages),
    turns.map((turn) => turn.messages),
  );
  assertEquals(result.summary, {
    coverage: "durable",
    turns: 2,
    omittedObjects: 1,
    liveOnlyOmitted: true,
  });
  const view = new SnapshotConversation(id, notebook);
  assertEquals(
    view.page(0, 40).entries.some((entry) => entry.preview.includes("context-only")),
    true,
  );
  const limited = await exportHistory(read, id, owner.signal, { start: 1, count: 1 });
  assertEquals(
    parseNotebook(limited.bytes).cells[0].recorded?.authoredInput,
    turns[1].authoredInput,
  );
  const remaining = await exportHistory(read, id, owner.signal, { start: 1 });
  assertEquals(parseNotebook(remaining.bytes).cells.map((cell) => cell.text), [""]);
  const countOnly = await exportHistory(read, id, owner.signal, { start: 0, count: 1 });
  assertEquals(parseNotebook(countOnly.bytes).cells.map((cell) => cell.text), ["authored"]);
  await assertRejects(() => exportHistory(read, id, owner.signal, { start: 0, count: 0 }));
});

Deno.test("portable history requires an explicit range when its reader limit would be exceeded", async () => {
  const read: HistoryReader = <T>(): Promise<T> =>
    Promise.resolve(
      { coverage: "durable", total: MaximumPortableHistoryTurns + 1, offset: 0, turns: [] } as T,
    );
  await assertRejects(
    () => exportHistory(read, id, new AbortController().signal),
    HistoryExportCapacityError,
  );
});

Deno.test("history search pagination preserves projection quality while applying a hit cap", () => {
  const hit: HistoryHit = {
    runId: "2".repeat(32),
    messageIndex: 0,
    role: "assistant",
    excerpt: "first",
    query: "needle",
    occurrence: 0,
    occurrenceCount: 2,
  };
  const first: HistorySearchPage = {
    coverage: "durable",
    hits: [hit],
    cursor: "next",
    incomplete: true,
  };
  const second: HistorySearchPage = {
    coverage: "durable",
    hits: [{ ...hit, occurrence: 1 }],
    cursor: "next",
  };
  const merged = mergeHistorySearchPage(first, second, 1);
  assertEquals(merged.hits.map((item) => item.occurrence), [1]);
  assertEquals(merged.incomplete, true);
  assertEquals(merged.cursor, "next");
  const complete = mergeHistorySearchPage(undefined, {
    coverage: "durable",
    hits: [hit],
  }, 128);
  assertEquals(complete.incomplete, false);
});
