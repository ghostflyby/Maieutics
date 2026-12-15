import { assertEquals } from "@std/assert";
import { capabilities } from "./entry.ts";
import type { WorkspaceListing, WorkspaceRoots, WorkspaceStat, WorkspaceText } from "./entry.ts";
import { initPluginWorker } from "./runtime.ts";

Deno.test("the workspace helpers invoke workspace.read with typed payloads", async () => {
  const scope = new EventTarget();
  const rootAnswer: WorkspaceRoots = {
    roots: [{ uri: "workspace://local", kind: "workspace", name: "workspace" }],
  };
  const statAnswer: WorkspaceStat = {
    exists: true,
    uri: "workspace://local/AGENTS.md",
    kind: "file",
    bytes: 4,
  };
  const listAnswer: WorkspaceListing = { uri: "workspace://local", entries: [], truncated: false };
  const textAnswer: WorkspaceText = { uri: "workspace://local/AGENTS.md", text: "rules", bytes: 5 };
  const answers = [rootAnswer, statAnswer, listAnswer, textAnswer];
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
    assertEquals(await capabilities.workspace.getRoots(), rootAnswer);
    assertEquals(await capabilities.workspace.stat("workspace://local/AGENTS.md"), statAnswer);
    assertEquals(
      await capabilities.workspace.listEntries("workspace://local", {
        maxDepth: 2,
        maxEntries: 16,
        sessionId: "session-1",
      }),
      listAnswer,
    );
    assertEquals(
      await capabilities.workspace.readText("workspace://local/AGENTS.md", { maxBytes: 1024 }),
      textAnswer,
    );
    assertEquals(calls, [
      { capability: "workspace.read", payload: { method: "getRoots" } },
      {
        capability: "workspace.read",
        payload: { method: "stat", uri: "workspace://local/AGENTS.md" },
      },
      {
        capability: "workspace.read",
        payload: {
          method: "listEntries",
          uri: "workspace://local",
          maxDepth: 2,
          maxEntries: 16,
          sessionId: "session-1",
        },
      },
      {
        capability: "workspace.read",
        payload: {
          method: "readText",
          uri: "workspace://local/AGENTS.md",
          maxBytes: 1024,
        },
      },
    ]);
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
