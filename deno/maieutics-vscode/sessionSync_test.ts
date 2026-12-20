/// <reference lib="deno.ns" />
import { assertEquals, assertRejects } from "@std/assert";
import type { FrontendClient } from "./client.ts";
import type { StoredSession } from "../maieutics-frontend/frontendProtocol.ts";
import { SessionSynchronizer } from "./sessionSync.ts";

function row(id: string): StoredSession {
  return { id, turns: 1, createdAt: "2026-12-20", lastActivityAt: "2026-12-20" };
}

Deno.test("a newer session sync supersedes an older response", async () => {
  const firstStarted = Promise.withResolvers<void>();
  const secondStarted = Promise.withResolvers<void>();
  const firstResult = Promise.withResolvers<StoredSession[]>();
  const secondResult = Promise.withResolvers<StoredSession[]>();
  const signals: AbortSignal[] = [];
  let calls = 0;
  const client = {
    listSessions(signal?: AbortSignal) {
      calls++;
      if (!signal) throw new Error("Session sync requires an abort signal");
      signals.push(signal);
      if (calls === 1) firstStarted.resolve();
      else secondStarted.resolve();
      return calls === 1 ? firstResult.promise : secondResult.promise;
    },
  } as unknown as FrontendClient;
  const applied: string[][] = [];
  const sync = new SessionSynchronizer(
    () => Promise.resolve(client),
    (sessions) => applied.push(sessions.map((session) => session.id)),
  );
  const first = sync.sync(false);
  await firstStarted.promise;
  assertEquals(sync.syncing, true);
  assertEquals(sync.pending(false), first);
  assertEquals(sync.pending(true), undefined);
  const second = sync.sync(true);
  await secondStarted.promise;
  assertEquals(sync.pending(false), second);
  assertEquals(sync.pending(true), second);
  assertEquals(signals[0]?.aborted, true);
  assertEquals(signals[1]?.aborted, false);
  assertEquals(sync.cached(true), undefined);
  firstResult.resolve([row("old")]);
  secondResult.resolve([row("new")]);
  assertEquals((await first).map((session) => session.id), ["new"]);
  assertEquals((await second).map((session) => session.id), ["new"]);
  assertEquals(applied, [["new"]]);
  assertEquals(sync.syncing, false);
  assertEquals(sync.pending(true), undefined);
  assertEquals(sync.cached(true)?.map((session) => session.id), ["new"]);
});

Deno.test("a session sync failure reaches callers and keeps the prior cache", async () => {
  let calls = 0;
  const client = {
    listSessions() {
      calls++;
      return calls === 1
        ? Promise.resolve([row("stable")])
        : Promise.reject(new Error("Session list unavailable"));
    },
  } as unknown as FrontendClient;
  const sync = new SessionSynchronizer(() => Promise.resolve(client), () => {});
  await sync.sync(false);
  assertEquals(sync.cached(false)?.map((session) => session.id), ["stable"]);
  assertEquals(sync.cached(true), undefined);
  await assertRejects(() => sync.sync(false), Error, "Session list unavailable");
  assertEquals(sync.cached(false)?.map((session) => session.id), ["stable"]);
});
