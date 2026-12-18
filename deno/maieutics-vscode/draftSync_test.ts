/// <reference lib="deno.ns" />
import { assertEquals } from "@std/assert";
import { ConversationDraft } from "../maieutics-ui/core/draft.ts";
import { DraftSync } from "./draftSync.ts";

Deno.test("owner restores stay live and silent until a genuine draft change", () => {
  const writes: string[] = [];
  const sync = new DraftSync((value) => writes.push(value.text));
  const input = new ConversationDraft(new AbortController().signal, () => sync.changed(input));
  sync.attach(input);
  for (const text of ["", "initial", "replacement"]) {
    sync.receive({ text, items: [] }, input);
    sync.changed(input);
    assertEquals(input.text, text);
    assertEquals(writes, []);
  }
  input.setText("local");
  sync.receive({ text: "replacement", items: [] }, input);
  assertEquals(input.text, "local");
  assertEquals(writes, ["local"]);
  sync.receive({ text: "local", items: [] }, input);
  sync.receive({ text: "next", items: [] }, input);
  assertEquals(input.text, "next");
  assertEquals(writes, ["local"]);
});
