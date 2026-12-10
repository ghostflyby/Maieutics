/// <reference lib="deno.ns" />
import { assertEquals } from "@std/assert";
import type { Connection } from "./connection.ts";
import { trustedPermissionUpdate, untrustedPermissionUpdate } from "./managementViews.ts";
import { applyWorkspaceTrustPolicy, attachTrustedConnection } from "./workspaceTrust.ts";

interface ManagementCall {
  method: "setPluginsEnabled" | "updatePermissions";
  argument: unknown;
}

interface FakeConnectionOptions {
  disposed?: boolean;
  /** Holds the permission update open until it resolves. */
  pendingUpdate?: Promise<unknown>;
}

function fakeConnection(
  calls: ManagementCall[],
  options: FakeConnectionOptions = {},
): Connection {
  const management = {
    setPluginsEnabled: (enabled: boolean) => {
      calls.push({ method: "setPluginsEnabled", argument: enabled });
      return Promise.resolve([]);
    },
    updatePermissions: (update: unknown) => {
      calls.push({ method: "updatePermissions", argument: update });
      return options.pendingUpdate ?? Promise.resolve({});
    },
  };
  return {
    isDisposed: options.disposed ?? false,
    client: {
      session: () => Promise.resolve({ id: "session-1" }),
      management: () => management,
    },
  } as unknown as Connection;
}

Deno.test("an untrusted workspace pins Read-Only and disables plugins", async () => {
  const calls: ManagementCall[] = [];
  await applyWorkspaceTrustPolicy(fakeConnection(calls), () => false);
  assertEquals(calls, [
    { method: "setPluginsEnabled", argument: false },
    { method: "updatePermissions", argument: untrustedPermissionUpdate() },
  ]);
});

Deno.test("a trusted workspace restores the configured preset and plugins", async () => {
  const calls: ManagementCall[] = [];
  await applyWorkspaceTrustPolicy(fakeConnection(calls), () => true);
  assertEquals(calls, [
    { method: "setPluginsEnabled", argument: true },
    { method: "updatePermissions", argument: trustedPermissionUpdate() },
  ]);
});

Deno.test("the trust policy applies once per connection", async () => {
  const calls: ManagementCall[] = [];
  const handle = fakeConnection(calls);
  await applyWorkspaceTrustPolicy(handle, () => true);
  await applyWorkspaceTrustPolicy(handle, () => false);
  assertEquals(calls.length, 2);
});

Deno.test("a disposed connection skips the trust policy", async () => {
  const calls: ManagementCall[] = [];
  await applyWorkspaceTrustPolicy(fakeConnection(calls, { disposed: true }), () => false);
  assertEquals(calls, []);
});

Deno.test("a connection is exposed only after its permission update settles", async () => {
  const calls: ManagementCall[] = [];
  const update = Promise.withResolvers<void>();
  const handle = fakeConnection(calls, { pendingUpdate: update.promise });
  const badges: Connection[] = [];
  const attaching = attachTrustedConnection(handle, () => true, (value) => badges.push(value));
  assertEquals(
    await Promise.race([attaching.then(() => "attached"), Promise.resolve("pending")]),
    "pending",
  );
  assertEquals(badges, []);
  update.resolve();
  assertEquals(await attaching, handle);
  assertEquals(badges, [handle]);
});
