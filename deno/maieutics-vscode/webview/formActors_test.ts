/// <reference lib="deno.ns" />
/// <reference lib="dom" />
import { assertEquals } from "@std/assert";
import type { ActorConnection } from "@maieutics/plugin-sdk/actor/browser";
import type { ConversationActors } from "../actorProtocol.ts";
import { createFormActorActions } from "./formActors.ts";

function fixture() {
  const ready = Promise.withResolvers<void>();
  const calls: unknown[][] = [];
  const forms = {
    mount: (modelId: string, viewId: string) => {
      calls.push(["mount", modelId, viewId]);
      return Promise.resolve();
    },
    unmount: (modelId: string, viewId: string) => {
      calls.push(["unmount", modelId, viewId]);
      return Promise.resolve();
    },
    event: (modelId: string, viewId: string, name: string, payload?: unknown) => {
      calls.push(["event", modelId, viewId, name, payload]);
      return Promise.resolve();
    },
  };
  const connection = {
    ready: ready.promise,
    actor: (name: string) => {
      if (name !== "forms") throw new Error(`Unexpected actor ${name}`);
      return forms;
    },
  } as unknown as ActorConnection<ConversationActors>;
  return { connection, ready, calls };
}

const send = (actions: ReturnType<typeof createFormActorActions>, type: "mount" | "unmount") =>
  actions.send({ source: "maieutics-form", type, modelId: "model-1", viewId: "view-1" });

Deno.test("form Actor actions wait for the connection handshake and keep send order", async () => {
  const f = fixture();
  const actions = createFormActorActions({
    connection: f.connection,
    signal: new AbortController().signal,
    log: () => {},
  });
  try {
    send(actions, "mount");
    actions.send({
      source: "maieutics-form",
      type: "event",
      modelId: "model-1",
      viewId: "view-1",
      name: "submit",
      payload: { values: { a: 1 } },
    });
    assertEquals(actions.activeView("view-1"), true);
    assertEquals(f.calls, [], "No call may run before the handshake");
    f.ready.resolve();
    await Promise.resolve();
    await Promise.resolve();
    assertEquals(f.calls, [
      ["mount", "model-1", "view-1"],
      ["event", "model-1", "view-1", "submit", { values: { a: 1 } }],
    ]);
    send(actions, "unmount");
    await Promise.resolve();
    await Promise.resolve();
    assertEquals(actions.activeView("view-1"), false);
    assertEquals(f.calls.at(-1), ["unmount", "model-1", "view-1"]);
  } finally {
    await actions.dispose();
  }
});

Deno.test("form Actor actions ignore actions for unmounted views", async () => {
  const f = fixture();
  const actions = createFormActorActions({
    connection: f.connection,
    signal: new AbortController().signal,
    log: () => {},
  });
  f.ready.resolve();
  try {
    actions.send({
      source: "maieutics-form",
      type: "event",
      modelId: "model-1",
      viewId: "view-1",
      name: "cancel",
    });
    await Promise.resolve();
    await Promise.resolve();
    assertEquals(f.calls, []);
  } finally {
    await actions.dispose();
  }
});

Deno.test("form Actor actions enforce the attachment budget", async () => {
  const f = fixture();
  const logs: string[] = [];
  const actions = createFormActorActions({
    connection: f.connection,
    signal: new AbortController().signal,
    log: (message) => logs.push(message),
  });
  f.ready.resolve();
  try {
    for (let index = 0; index < 128; index++) {
      actions.send({
        source: "maieutics-form",
        type: "mount",
        modelId: `model-${index}`,
        viewId: `view-${index}`,
      });
    }
    actions.send({
      source: "maieutics-form",
      type: "mount",
      modelId: "model-overflow",
      viewId: "view-overflow",
    });
    assertEquals(actions.activeView("view-overflow"), false);
    assertEquals(logs, ["Form Actor call failed: Form Actor attachment budget exceeded"]);
    await actions.dispose();
  } finally {
    await actions.dispose();
  }
});

Deno.test("form Actor actions terminate without replaying after disposal", async () => {
  const f = fixture();
  const actions = createFormActorActions({
    connection: f.connection,
    signal: new AbortController().signal,
    log: () => {},
  });
  f.ready.resolve();
  send(actions, "mount");
  send(actions, "unmount");
  await actions.dispose();
  send(actions, "unmount");
  await Promise.resolve();
  await Promise.resolve();
  assertEquals(f.calls, [
    ["mount", "model-1", "view-1"],
    ["unmount", "model-1", "view-1"],
  ]);
});
