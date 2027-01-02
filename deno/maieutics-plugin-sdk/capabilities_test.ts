import { assertEquals } from "@std/assert";
import { capabilities } from "./entry.ts";
import { initPluginWorker } from "./runtime.ts";

Deno.test("IDE and permission helpers forward bounded capability payloads", async () => {
  const scope = new EventTarget();
  const result = { status: "ok", value: [] };
  const calls: unknown[] = [];
  Object.assign(scope, {
    postMessage(message: { type: string; id: string; capability: string; payload: unknown }) {
      if (message.type !== "capability.request") return;
      calls.push({ capability: message.capability, payload: message.payload });
      scope.dispatchEvent(
        new MessageEvent("message", {
          data: { type: "capability.response", id: message.id, ok: true, result },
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
    assertEquals(await capabilities.ide.query("ide_diagnostics"), result);
    assertEquals(await capabilities.ide.query("ide_workspace_symbols", { query: "Main" }), result);
    await capabilities.permissions.publish(["toolchain"], { sessionId: "s1" });
    await capabilities.permissions.publish([], { workspaceRoot: "/project" });
    assertEquals(calls, [
      { capability: "ide.query", payload: { tool: "ide_diagnostics", arguments: {} } },
      {
        capability: "ide.query",
        payload: { tool: "ide_workspace_symbols", arguments: { query: "Main" } },
      },
      { capability: "permissions.publish", payload: { names: ["toolchain"], sessionId: "s1" } },
      { capability: "permissions.publish", payload: { names: [], workspaceRoot: "/project" } },
    ]);
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
