import { assertEquals } from "@std/assert";
import type { SystemPromptContext } from "@maieutics/plugin-sdk";
import { initPluginWorker } from "@maieutics/plugin-sdk/runtime";
import { instructions, readInstructions } from "./mod.ts";

const runInstructions = instructions as (
  context: SystemPromptContext,
) => Promise<{ name: string; content: string }[]>;

Deno.test("agents-md bounds sections, reads ancestors, and reports missing targets", async () => {
  const files = new Map<string, string>();
  const directories = new Set<string>(["workspace://local", "workspace://local/src"]);
  const scope = new EventTarget();
  Object.assign(scope, {
    postMessage(message: { type: string; id: string; capability: string; payload: unknown }) {
      if (message.type !== "capability.request") return;
      const payload = message.payload as {
        method?: string;
        uri?: string;
        options?: unknown;
      };
      const uri = payload.uri ?? "";
      const path = uri.startsWith("workspace://local")
        ? uri.slice("workspace://local".length).replace(/^\/+/, "")
        : uri;
      let result: unknown;
      let error: { code: string; message: string } | undefined;
      if (payload.method === "getRoots") {
        result = {
          roots: [{ uri: "workspace://local", kind: "workspace", name: "workspace" }],
        };
      } else if (payload.method === "stat") {
        if (path === "" || directories.has(uri)) result = { exists: true, uri, kind: "directory" };
        else if (files.has(uri)) {
          result = {
            exists: true,
            uri,
            kind: "file",
            bytes: new TextEncoder().encode(files.get(uri)).length,
          };
        } else result = { exists: false };
      } else if (payload.method === "readText") {
        const text = files.get(uri);
        if (text === undefined) error = { code: "workspace_path_not_found", message: "missing" };
        else {
          result = {
            uri,
            text,
            bytes: new TextEncoder().encode(text).length,
          };
        }
      } else {
        error = { code: "invalid_capability_invoke", message: "unknown method" };
      }
      scope.dispatchEvent(
        new MessageEvent("message", {
          data: error === undefined
            ? { type: "capability.response", id: message.id, ok: true, result }
            : { type: "capability.response", id: message.id, ok: false, ...error },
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

    const context = (options: Readonly<Record<string, unknown>> = {}): SystemPromptContext => ({
      workspaceRoot: "workspace://local",
      runKind: "root",
      outputTarget: null,
      tools: [],
      mcpServers: [],
      capabilities: [],
      options,
    });

    files.set("workspace://local/AGENTS.md", "a".repeat(20_000));
    const bounded = await runInstructions(context());
    assertEquals(bounded.length, 1);
    assertEquals(bounded[0]?.name, "workspace-01");
    assertEquals(bounded[0]?.content.length, 16_384);
    assertEquals(bounded[0]?.content.endsWith("…"), true);

    files.set("workspace://local/TASKS.md", "x".repeat(100));
    const selected = await runInstructions(context({
      filenames: ["TASKS.md"],
      maxFileCharacters: 200,
      maxTotalCharacters: 200,
    }));
    assertEquals(selected.length, 1);
    assertEquals(selected[0]?.content.length, 200);
    assertEquals(selected[0]?.content.includes("Workspace instructions from TASKS.md"), true);
    assertEquals(selected[0]?.content.endsWith("…"), true);

    files.set("workspace://local/AGENTS.md", "root rules\n");
    files.set("workspace://local/src/AGENTS.md", "source rules\n");
    const call = (arguments_: Record<string, unknown>, callId: string) =>
      readInstructions({
        phase: "call",
        callId,
        sessionId: "session-1",
        arguments: arguments_,
      });
    const read = await call({ uri: "workspace://local/src" }, "call-1");
    assertEquals(read.outcome, "ok");
    assertEquals(
      (read as { value: { files: unknown[]; uri: string } }).value.uri,
      "workspace://local/src",
    );
    assertEquals((read as { value: { files: unknown[] } }).value.files.length, 2);

    const missing = await call({ uri: "workspace://local/missing" }, "call-2");
    assertEquals(missing.outcome, "error");
    assertEquals((missing as { code: string }).code, "instructions_path_not_found");

    const rootPresent = await call({}, "call-3");
    assertEquals(rootPresent.outcome, "ok");
    assertEquals(
      (rootPresent as { value: { uri: string; files: { uri: string }[] } }).value.uri,
      "workspace://local/",
    );
    assertEquals(
      (rootPresent as { value: { files: { uri: string }[] } }).value.files.map((f) => f.uri),
      ["workspace://local/AGENTS.md"],
    );

    files.delete("workspace://local/AGENTS.md");
    const rootWithoutAgents = await call({}, "call-4");
    assertEquals(rootWithoutAgents.outcome, "ok");
    assertEquals(
      (rootWithoutAgents as { value: { uri: string; files: unknown[] } }).value.uri,
      "workspace://local/",
    );
    assertEquals(
      (rootWithoutAgents as { value: { files: unknown[] } }).value.files,
      [],
    );
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
