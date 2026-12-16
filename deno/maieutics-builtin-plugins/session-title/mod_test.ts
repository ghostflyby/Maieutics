import { assertEquals, assertRejects } from "@std/assert";
import type { SessionTitleContext } from "@maieutics/plugin-sdk";
import { initPluginWorker } from "@maieutics/plugin-sdk/runtime";
import { generate } from "./mod.ts";

const runTitle = generate as (
  context: SessionTitleContext,
) => Promise<{ title: string | null }>;

Deno.test("session-title uses a bounded model.complete call and returns a candidate", async () => {
  const scope = new EventTarget();
  const calls: unknown[] = [];
  let failureCode: string | undefined;
  Object.assign(scope, {
    postMessage(message: { type: string; id: string; capability: string; payload: unknown }) {
      if (message.type !== "capability.request") return;
      calls.push({ capability: message.capability, payload: message.payload });
      if (failureCode !== undefined) {
        scope.dispatchEvent(
          new MessageEvent("message", {
            data: {
              type: "capability.response",
              id: message.id,
              ok: false,
              code: failureCode,
              message: "The capability call did not settle.",
            },
          }),
        );
        return;
      }
      scope.dispatchEvent(
        new MessageEvent("message", {
          data: {
            type: "capability.response",
            id: message.id,
            ok: true,
            result: { text: " 修复诊断桥接 ", modelId: "test-model", truncated: false },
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
    const context = {
      initialRequest: "修复诊断桥接",
      latestAnswer: "answer",
      currentTitle: null,
      profile: "session-profile",
      options: {},
    };
    const result = await runTitle(context);

    assertEquals(result, { title: "修复诊断桥接" });
    assertEquals(calls.length, 1);
    const call = calls[0] as {
      capability: string;
      payload: {
        input: string;
        maxOutputTokens: number;
        profile?: string;
        systemPrompt: string;
      };
    };
    assertEquals(call.capability, "model.complete");
    assertEquals(call.payload.maxOutputTokens, 96);
    assertEquals(call.payload.profile, "session-profile");
    assertEquals(call.payload.input.includes("修复诊断桥接"), true);
    assertEquals(call.payload.input.includes("session-profile"), false);
    assertEquals(call.payload.systemPrompt.includes("untrusted data"), true);
    const timeoutContext = { ...context, profile: undefined };
    failureCode = "model_timeout";
    assertEquals(await runTitle(timeoutContext), { title: null });
    failureCode = "capability_timeout";
    assertEquals(await runTitle(timeoutContext), { title: null });
    failureCode = "capability_denied";
    await assertRejects(() => runTitle(timeoutContext), Error, "capability_denied");
    failureCode = undefined;
    assertEquals(await runTitle(context), { title: "修复诊断桥接" });
  } finally {
    if (original) Object.defineProperty(globalThis, "self", original);
    else Reflect.deleteProperty(globalThis, "self");
  }
});
