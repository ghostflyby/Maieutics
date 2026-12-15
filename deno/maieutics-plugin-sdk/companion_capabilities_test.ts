import { assertEquals } from "@std/assert";
import { capabilities } from "./entry.ts";
import { initPluginWorker } from "./runtime.ts";

Deno.test("companion helpers send bounded capability payloads with session options", async () => {
  const scope = new EventTarget();
  const modelAnswer = { text: "summary", modelId: "model-1", truncated: false };
  const metadataAnswer = {
    sessionId: "session-1",
    title: null,
    titleMode: "auto",
    manualTitle: false,
    turnCount: 2,
    modelProfile: null,
    createdAt: null,
    updatedAt: null,
  };
  const turnsAnswer = { sessionId: "session-1", turns: [], truncated: false };
  const noteAnswer = {
    id: "note-1",
    scope: "project" as const,
    text: "remember",
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
  };
  const listAnswer = { notes: [noteAnswer], truncated: false };
  const deleteAnswer = { deleted: true, id: "note-1" };
  const answers = [
    modelAnswer,
    metadataAnswer,
    turnsAnswer,
    listAnswer,
    noteAnswer,
    noteAnswer,
    deleteAnswer,
  ];
  const calls: unknown[] = [];
  Object.assign(scope, {
    postMessage(message: { type: string; id: string; capability: string; payload: unknown }) {
      if (message.type !== "capability.request") return;
      calls.push({ capability: message.capability, payload: message.payload });
      scope.dispatchEvent(
        new MessageEvent("message", {
          data: {
            type: "capability.response",
            id: message.id,
            ok: true,
            result: answers[calls.length - 1],
          },
        }),
      );
    },
  });
  const original = Object.getOwnPropertyDescriptor(globalThis, "self");
  Object.defineProperty(globalThis, "self", { value: scope, configurable: true });
  try {
    const initializing = initPluginWorker();
    scope.dispatchEvent(
      new MessageEvent("message", {
        data: { type: "maieutics-config", payload: { specifier: "test-plugin/main" } },
      }),
    );
    await initializing;
    assertEquals(
      await capabilities.model.complete({ input: "hello", maxOutputTokens: 64 }),
      modelAnswer,
    );
    assertEquals(
      await capabilities.session.getMetadata({ sessionId: "session-1" }),
      metadataAnswer,
    );
    assertEquals(
      await capabilities.session.getRecentTurns({
        sessionId: "session-1",
        maxTurns: 4,
        maxCharacters: 1000,
      }),
      turnsAnswer,
    );
    assertEquals(await capabilities.memory.list("user"), listAnswer);
    assertEquals(await capabilities.memory.find("project", "note-1"), noteAnswer);
    assertEquals(
      await capabilities.memory.write("project", { id: "note-1", text: "remember" }),
      noteAnswer,
    );
    assertEquals(await capabilities.memory.delete("project", "note-1"), deleteAnswer);
    assertEquals(calls, [
      { capability: "model.complete", payload: { input: "hello", maxOutputTokens: 64 } },
      {
        capability: "session.read",
        payload: { method: "getMetadata", sessionId: "session-1" },
      },
      {
        capability: "session.read",
        payload: {
          method: "getRecentTurns",
          sessionId: "session-1",
          maxTurns: 4,
          maxCharacters: 1000,
        },
      },
      { capability: "memory.read", payload: { method: "list", scope: "user" } },
      {
        capability: "memory.read",
        payload: { method: "find", scope: "project", id: "note-1" },
      },
      {
        capability: "memory.write",
        payload: { method: "write", scope: "project", input: { id: "note-1", text: "remember" } },
      },
      {
        capability: "memory.write",
        payload: { method: "delete", scope: "project", id: "note-1" },
      },
    ]);
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
