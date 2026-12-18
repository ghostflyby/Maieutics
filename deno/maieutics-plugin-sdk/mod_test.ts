import * as AuthorAPI from "./entry.ts";
import { assert, assertEquals, assertThrows } from "@std/assert";
import {
  defineChatProvider,
  defineExtensionPoint,
  ExtensionPoint,
  type McpAdjustedTool,
} from "./entry.ts";

Deno.test("global symbols are shared across any module instance", () => {
  assertEquals(
    Symbol.for("maieutics/extensionPoint/v1/tools.preInvoke"),
    ExtensionPoint.ToolPreInvoke,
  );
});

Deno.test("defineExtensionPoint accepts an object with a handler", () => {
  const impl = defineExtensionPoint("McpDiscover", {
    handler: () => [],
  });
  assertEquals(
    (impl as Record<symbol, unknown>)[ExtensionPoint.McpDiscover],
    true,
  );
  assertEquals(typeof (impl as { handler(): unknown }).handler, "function");
});

Deno.test("defineExtensionPoint marks McpAdjust as a known extension point", () => {
  const impl = defineExtensionPoint("McpAdjust", {
    handler(): McpAdjustedTool[] {
      return [];
    },
  });
  assertEquals(
    (impl as Record<symbol, unknown>)[ExtensionPoint.McpAdjust],
    true,
  );
});

Deno.test("defineExtensionPoint accepts a callable function", () => {
  const fn = () => [];
  const impl = defineExtensionPoint("McpDiscover", fn);
  assertEquals(
    (impl as Record<symbol, unknown>)[ExtensionPoint.McpDiscover],
    true,
  );
  assertEquals(typeof impl, "function");
});

Deno.test("SystemPrompt supports typed callable and object hooks with the shared marker", async () => {
  const context = {
    workspaceRoot: "/workspace",
    runKind: "root" as const,
    outputTarget: null,
    tools: [],
    mcpServers: [],
    capabilities: ["functionCalling"],
    options: {},
  };
  const fn = defineExtensionPoint("SystemPrompt", ({ workspaceRoot }) => [
    { name: "project", content: `Workspace: ${workspaceRoot}` },
  ]);
  const object = defineExtensionPoint("SystemPrompt", {
    handler: async () => await Promise.resolve([{ name: "style", content: "Use concise prose." }]),
  });
  assertEquals(
    ExtensionPoint.SystemPrompt,
    Symbol.for("maieutics/extensionPoint/v1/system.prompt"),
  );
  assertEquals((fn as Record<symbol, unknown>)[ExtensionPoint.SystemPrompt], true);
  assertEquals((object as Record<symbol, unknown>)[ExtensionPoint.SystemPrompt], true);
  assert(typeof fn === "function");
  assert(typeof object !== "function");
  assertEquals(await fn(context), [
    { name: "project", content: "Workspace: /workspace" },
  ]);
  assertEquals(await object.handler({ ...context, workspaceRoot: null }), [
    { name: "style", content: "Use concise prose." },
  ]);
});

Deno.test("defineExtensionPoint rejects a bare object without a handler", () => {
  assertThrows(
    () => defineExtensionPoint("ToolPreInvoke", { marker: true } as never),
    TypeError,
    "handler",
  );
});

Deno.test("the sdk module imports only its local runtime, Vue reactivity and its local modules", async () => {
  const entries = [
    "mod",
    "extension_points",
    "service_proxies",
    "capabilities",
    "dependency_stubs",
    "worker_init",
  ];
  for (const entry of entries) {
    const source = await Deno.readTextFile(new URL(`./${entry}.ts`, import.meta.url));
    const imports = [
      ...source.matchAll(
        /^(?:import|export)\s+(?:type\s+)?(?:\{[^}]*\}|\*|\w+)\s+from\s+"([^"]+)"/gm,
      ),
    ];
    assert(imports.length > 0, `expected dependencies in ${entry}`);
    for (const [, specifier] of imports) {
      assert(
        (specifier.startsWith("./") && !specifier.includes("../")) ||
          specifier === "@vue/reactivity",
        `unexpected import '${specifier}' in ${entry}`,
      );
    }
  }
});

Deno.test("SDK 0.2 exposes native Vue refs and watchers without Preact compatibility aliases", () => {
  assertEquals(typeof AuthorAPI.shallowRef, "function");
  assertEquals(typeof AuthorAPI.computed, "function");
  assertEquals(typeof AuthorAPI.watch, "function");
  assertEquals(typeof AuthorAPI.effectScope, "function");
  assertEquals("signal" in AuthorAPI, false);
  assertEquals("effect" in AuthorAPI, false);
});

Deno.test("defineChatProvider streams chunks through the pull protocol", async () => {
  const provider = defineChatProvider(async function* () {
    yield { type: "text", text: "hello" } as const;
    yield { type: "finish", finishReason: "stop" } as const;
  }) as unknown as (
    request: { phase: "open" | "next" | "close"; streamId?: string },
  ) => Promise<{
    streamId?: string;
    chunk?: { type: string; text?: string };
    done?: boolean;
  }>;

  assertEquals(
    (provider as unknown as Record<symbol, unknown>)[
      ExtensionPoint.ChatProvider
    ],
    true,
  );
  const opened = await provider({ phase: "open" });
  assertEquals(typeof opened.streamId, "string");
  const first = await provider({ phase: "next", streamId: opened.streamId });
  assertEquals(first.done, false);
  assertEquals(first.chunk, { type: "text", text: "hello" });
  const second = await provider({ phase: "next", streamId: opened.streamId });
  assertEquals(second.chunk?.type, "finish");
  const closed = await provider({ phase: "next", streamId: opened.streamId });
  assertEquals(closed.done, true);
});

Deno.test("Agent events have distinct typed markers from REPL tools", () => {
  const before = defineExtensionPoint(
    "AgentToolPreInvoke",
    (context) => ({ allow: context.tool !== "blocked" }),
  );
  const after = defineExtensionPoint("AgentToolPostInvoke", {
    handler(context) {
      assertEquals(context.event, "tool.after");
    },
  });
  const session = defineExtensionPoint("SessionLifecycle", (context) => {
    if (context.event === "turn.completed") assert(context.status);
  });
  assert(ExtensionPoint.AgentToolPreInvoke in before);
  assert(!(ExtensionPoint.ToolPreInvoke in before));
  assert(ExtensionPoint.AgentToolPostInvoke in after);
  assert(ExtensionPoint.SessionLifecycle in session);
});

Deno.test("UserPromptSubmit, TurnStop and PromptTemplate expose typed markers", () => {
  const submit = defineExtensionPoint("UserPromptSubmit", (context) => ({
    decision: "deny" as const,
    reason: context.submissionId,
  }));
  const stop = defineExtensionPoint("TurnStop", (context) => ({
    decision: "continue" as const,
    feedback: context.runKind,
  }));
  const template = defineExtensionPoint("PromptTemplate", (context) => ({
    text: `${context.name}:${context.arguments.base ?? "main"}`,
  }));
  assert(ExtensionPoint.UserPromptSubmit in submit);
  assert(ExtensionPoint.TurnStop in stop);
  assert(ExtensionPoint.PromptTemplate in template);
});

Deno.test("command, context and resource handlers have distinct worker markers", () => {
  const command = defineExtensionPoint(
    "Command",
    (request) =>
      request.operation === "execute" ? { markdown: request.input } : { matches: ["one"] },
  );
  const context = defineExtensionPoint(
    "ContextProvider",
    (request) =>
      request.operation === "resolve" ? { text: request.sessionId } : { matches: ["item"] },
  );
  const resource = defineExtensionPoint(
    "ResourceProvider",
    (request) => request.operation === "read" ? { text: request.input } : { resources: [] },
  );
  assert(ExtensionPoint.Command in command);
  assert(ExtensionPoint.ContextProvider in context);
  assert(ExtensionPoint.ResourceProvider in resource);
});
