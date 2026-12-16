import { assertEquals } from "@std/assert";
import { capabilities } from "./entry.ts";
import { initPluginWorker } from "./runtime.ts";

Deno.test("workspace errors preserve kernel codes and timeout budgets", async () => {
  const scope = new EventTarget();
  let mode: "error" | "silent" = "error";
  Object.assign(scope, {
    postMessage(message: { type: string; id: string; capability: string; payload: unknown }) {
      if (message.type !== "capability.request") return;
      if (mode === "error") {
        scope.dispatchEvent(
          new MessageEvent("message", {
            data: {
              type: "capability.response",
              id: message.id,
              ok: false,
              code: "workspace_read_forbidden",
              message: "The kernel policy denies this read.",
            },
          }),
        );
      }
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

    let failure: unknown;
    try {
      await capabilities.workspace.stat("workspace://local/secret.txt");
    } catch (error) {
      failure = error;
    }
    assertEquals((failure as Error & { code?: string }).code, "workspace_read_forbidden");
    assertEquals(
      (failure as Error).message,
      "workspace_read_forbidden: The kernel policy denies this read.",
    );

    mode = "silent";
    let timeout: unknown;
    try {
      await capabilities.workspace.getRoots({ timeoutMs: 10 });
    } catch (error) {
      timeout = error;
    }
    assertEquals(
      (timeout as Error).message.includes("did not settle within its budget"),
      true,
    );
    assertEquals((timeout as Error & { code?: string }).code, "capability_timeout");
    let modelTimeout: unknown;
    try {
      await capabilities.model.complete({ input: "hello" }, { timeoutMs: 10 });
    } catch (error) {
      modelTimeout = error;
    }
    assertEquals((modelTimeout as Error & { code?: string }).code, "capability_timeout");
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
