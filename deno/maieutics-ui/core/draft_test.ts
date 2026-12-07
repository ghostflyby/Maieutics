import { assertEquals, assertThrows } from "@std/assert";
import { ConversationDraft, QueueDraftRecovery, readDraftSnapshot } from "./draft.ts";
import { readStructuredInput } from "../../maieutics-frontend/frontendInput.ts";

Deno.test("acknowledging one revision preserves newer text and explicit selections", () => {
  const draft = new ConversationDraft(new AbortController().signal, () => {});
  draft.setText("[literal](skill://absent)");
  draft.select({ kind: "skill", name: "alpha" });
  const revision = draft.revision;
  const captured = draft.input();
  draft.select({ kind: "skill", name: "beta" });
  draft.confirm(revision);
  assertEquals(draft.items.length, 2);
  assertEquals(captured.context, [{ kind: "skill", name: "alpha" }]);
  draft.confirm(draft.revision);
  assertEquals(draft.snapshot(), { text: "", items: [] });
});

Deno.test("removing an upload cancels its owner and excludes late completion", async () => {
  const draft = new ConversationDraft(new AbortController().signal, () => {});
  const started = Promise.withResolvers<AbortSignal>(),
    result = Promise.withResolvers<{ kind: "skill"; name: string }>();
  const task = draft.upload("file", (signal) => {
    started.resolve(signal);
    return result.promise;
  });
  const signal = await started.promise;
  assertEquals(draft.ready, false);
  assertThrows(() => draft.input(), Error, "context_not_ready");
  draft.remove(draft.items[0].id);
  assertEquals(signal.aborted, true);
  result.resolve({ kind: "skill", name: "late" });
  await task;
  assertEquals(draft.items, []);
});

Deno.test("reconnect preserves selections, marks incomplete uploads recoverable, and fences old attempts", async () => {
  const owner = new AbortController(), old = new ConversationDraft(owner.signal, () => {});
  const result = Promise.withResolvers<{ kind: "skill"; name: string }>();
  old.setText("keep me");
  old.select({ kind: "skill", name: "alpha" });
  const task = old.upload("file.txt", () => result.promise);
  const snapshot = old.snapshot();
  owner.abort();
  const current = new ConversationDraft(new AbortController().signal, () => {});
  current.restore(snapshot);
  result.resolve({ kind: "skill", name: "late" });
  await task;
  assertEquals(current.text, "keep me");
  assertEquals(current.items.map((item) => item.state), ["ready", "failed"]);
  assertEquals(current.items[0].context, { kind: "skill", name: "alpha" });
  assertThrows(() => current.input(), Error, "context_not_ready");
  current.remove(current.items[1].id);
  assertEquals(current.ready, true);
});

Deno.test("recovery captures references by identity, stays host-scoped, expires and is bounded", () => {
  let time = 0;
  const store = new QueueDraftRecovery(() => time);
  const args = { value: "original" };
  store.remember("s", "first", {
    text: "draft",
    context: [{ kind: "prompt", serverId: "mcp", name: "ask", arguments: args }],
  });
  args.value = "changed";
  assertEquals(store.get("other", "first"), undefined);
  assertEquals(store.get("s", "first")?.context?.[0], {
    kind: "prompt",
    serverId: "mcp",
    name: "ask",
    arguments: { value: "original" },
  });
  for (let i = 0; i < 128; i++) store.remember("s", String(i), { text: String(i) });
  assertEquals(store.get("s", "first"), undefined);
  assertEquals(store.entries("s").length, 128);
  time = 30 * 60_000;
  assertEquals(store.entries("s"), []);
});

Deno.test("untrusted bridge drafts reject missing identities and malformed context", () => {
  assertThrows(() => readStructuredInput({ text: "", context: [{ kind: "skill" }] }));
  assertThrows(() =>
    readDraftSnapshot({
      text: "x",
      items: [{ id: "x", label: "x", state: "ready", context: { kind: "future" } }],
    })
  );
  assertThrows(() => readDraftSnapshot({ text: "x", items: [null] }));
});

Deno.test("upload failure remains editable and owner abort joins its operation", async () => {
  const owner = new AbortController(), draft = new ConversationDraft(owner.signal, () => {});
  await draft.upload("bad.txt", () => Promise.reject(new Error("upload_failed")));
  assertEquals(draft.items[0].error, "upload_failed");
  const ready = Promise.withResolvers<void>();
  draft.upload("waiting", (signal) => {
    ready.resolve();
    return new Promise((_, reject) =>
      signal.addEventListener("abort", () => reject(signal.reason), { once: true })
    );
  });
  await ready.promise;
  owner.abort();
  await draft.settled();
});

Deno.test("restore is atomic on invalid input and upload truncates long labels safely", async () => {
  const draft = new ConversationDraft(new AbortController().signal, () => {});
  draft.setText("keep");
  draft.select({ kind: "skill", name: "alpha" });
  const uploadSignal = Promise.withResolvers<AbortSignal>();
  const pending = draft.upload("file.txt", (signal) => {
    uploadSignal.resolve(signal);
    return new Promise((_, reject) =>
      signal.addEventListener("abort", () => reject(signal.reason), { once: true })
    );
  });
  const signal = await uploadSignal.promise;
  assertThrows(() =>
    draft.restore({
      text: "bad",
      items: [{ id: "1", label: "x", state: "ready", context: { kind: "future" } as never }],
    })
  );
  assertEquals(draft.text, "keep");
  assertEquals(draft.items.length, 2);
  assertEquals(signal.aborted, false);
  draft.remove(draft.items[1].id);
  await pending;

  await draft.upload("n".repeat(2048), () => Promise.resolve({ kind: "skill", name: "beta" }));
  assertEquals(readDraftSnapshot(draft.snapshot()).items.length, 2);
});
