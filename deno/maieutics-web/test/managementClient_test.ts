import { assertEquals } from "@std/assert";
import { managementClient } from "../../maieutics-frontend/frontendManagement.ts";

Deno.test("management client routes reviewed mutations to the addressed session", async () => {
  const calls: { path: string; method: string; body?: unknown }[] = [];
  const signal = new AbortController().signal;
  const client = managementClient(
    <T>(
      path: string,
      _signal: AbortSignal,
      method?: "POST" | "PUT" | "DELETE",
      body?: unknown,
    ): Promise<T> => {
      calls.push({ path, method: method ?? "GET", body });
      return Promise.resolve(({}) as T);
    },
    "session-1",
    signal,
  );

  await client.permissions();
  await client.updatePermissions({ preset: "read-only", session: { clear: true } });
  await client.approvals();
  await client.revokeApproval("approval-id");
  await client.sandbox();
  await client.revokePlugin("plugin-1");
  await client.setPluginsEnabled(false);
  await client.mountProject("/tmp/project", "alias");
  await client.unmountProject("project name");
  await client.reloadMcp();
  await client.forkCheckpoint({
    id: "checkpoint-id",
    runId: "run-id",
    createdAt: "2026-01-01T00:00:00Z",
    complete: true,
    fileCount: 1,
    totalBytes: 2,
    restored: false,
    revision: "reviewed-revision",
  });

  assertEquals(calls, [
    { path: "/v1/agent/sessions/session-1/permissions", method: "GET", body: undefined },
    {
      path: "/v1/agent/sessions/session-1/permissions",
      method: "PUT",
      body: { preset: "read-only", session: { clear: true } },
    },
    { path: "/v1/agent/sessions/session-1/approvals", method: "GET", body: undefined },
    {
      path: "/v1/agent/sessions/session-1/approvals/approval-id",
      method: "DELETE",
      body: undefined,
    },
    { path: "/v1/sandbox/status", method: "GET", body: undefined },
    { path: "/v1/plugins/plugin-1/approval", method: "DELETE", body: undefined },
    { path: "/v1/plugins/enabled", method: "PUT", body: { enabled: false } },
    {
      path: "/v1/agent/sessions/session-1/projects/mount",
      method: "POST",
      body: { path: "/tmp/project", alias: "alias" },
    },
    {
      path: "/v1/agent/sessions/session-1/projects/project%20name/unmount",
      method: "POST",
      body: undefined,
    },
    { path: "/v1/agent/sessions/session-1/mcp/reload", method: "POST", body: undefined },
    {
      path: "/v1/agent/sessions/session-1/fork",
      method: "POST",
      body: {
        runId: "run-id",
        checkpoint: { id: "checkpoint-id", expectedRevision: "reviewed-revision" },
      },
    },
  ]);
});
