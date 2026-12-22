/// <reference lib="deno.ns" />
import { assert, assertEquals, assertRejects } from "@std/assert";
import type { ActorConnection } from "@maieutics/plugin-sdk/actor/browser";
import type { ConversationActors, SessionResult } from "../actorProtocol.ts";
import { createManagementClient, createSessionClient } from "./actorClients.ts";

function connectionWith(actors: Record<string, unknown>) {
  return {
    ready: Promise.resolve(),
    actor: (name: string) => {
      if (!(name in actors)) throw new Error(`Unexpected actor ${name}`);
      return actors[name];
    },
  } as unknown as ActorConnection<ConversationActors>;
}

const emptyPage = { sessionId: "session", epoch: "epoch", revision: "0", total: 0, entries: [] };

Deno.test("typed session client unwraps results and preserves structured errors", async () => {
  const connection = connectionWith({
    session: {
      page: () => Promise.resolve({ ok: true, value: emptyPage }),
      content: (): Promise<SessionResult<unknown>> =>
        Promise.resolve({
          ok: false,
          error: { code: "view_closed", status: 409, message: "closed" },
        }),
    },
  });
  const client = createSessionClient(connection);
  assertEquals(await client.page(0, 80), emptyPage);
  const error = await assertRejects(() => client.content("entry", "0"), Error, "closed");
  assertEquals(
    { code: (error as { code?: unknown }).code, status: (error as { status?: unknown }).status },
    { code: "view_closed", status: 409 },
  );
});

Deno.test("typed session client exports per-call cancellation instead of reusing the view signal", async () => {
  let received: AbortSignal | undefined;
  const connection = connectionWith({
    session: {
      page: (_offset: number, _limit: number, signal?: AbortSignal) => {
        received = signal;
        return Promise.resolve({ ok: true, value: emptyPage });
      },
    },
  });
  const caller = new AbortController();
  await createSessionClient(connection).page(0, 80, caller.signal);
  assert(received instanceof AbortSignal);
  assert(received !== caller.signal);
  caller.abort();
  assert(received.aborted);
});

Deno.test("typed management client calls the management actor surface", async () => {
  const connection = connectionWith({
    management: {
      checkpoints: () => Promise.resolve({ ok: true, value: undefined }),
      profileQuickPick: () => Promise.resolve({ ok: true, value: undefined }),
      selectProfile: () => Promise.resolve({ ok: true, value: undefined }),
    },
  });
  const management = createManagementClient(connection);
  await management.checkpoints();
  await management.profileQuickPick();
  await management.selectProfile("operation", "token");
});

Deno.test("pre-aborted session calls never reach the actor", async () => {
  let called = false;
  const connection = connectionWith({
    session: {
      page: () => {
        called = true;
        return Promise.resolve({ ok: true, value: emptyPage });
      },
    },
  });
  const controller = new AbortController();
  const reason = new Error("cancelled before start");
  controller.abort(reason);
  const error = await createSessionClient(connection).page(0, 80, controller.signal)
    .then(() => undefined, (failure) => failure);
  assertEquals(error, reason);
  assertEquals(called, false);
});

Deno.test("mid-call abort surfaces the caller reason after a cancelled host result", async () => {
  const controller = new AbortController();
  const reason = new DOMException("request cancelled", "AbortError");
  const connection = connectionWith({
    session: {
      page: (_offset: number, _limit: number, signal?: AbortSignal) =>
        new Promise((resolve) => {
          const finish = () =>
            resolve({
              ok: false,
              error: { code: "view_error", status: 0, message: "The operation was aborted" },
            });
          if (signal?.aborted) finish();
          else signal?.addEventListener("abort", finish, { once: true });
        }),
    },
  });
  const pending = createSessionClient(connection).page(0, 80, controller.signal);
  await Promise.resolve();
  await Promise.resolve();
  controller.abort(reason);
  const error = await pending.then(() => undefined, (failure) => failure);
  assertEquals(error, reason);
});
