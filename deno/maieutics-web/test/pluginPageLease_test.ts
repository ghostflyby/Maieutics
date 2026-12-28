import { assertEquals } from "@std/assert";
import { pluginPagePath } from "../../maieutics-frontend/pluginPage.ts";
import { type ConfirmedPluginPageLease, watchPluginPageLease } from "../pluginPageLease.ts";

const validGrantUrl = `/plugin-ui/demo-plugin/123-${"a".repeat(64)}/`;
const workspaceGrantUrl = `/plugin-ui/demo-plugin/123-${"0123456789abcdef"}-${"b".repeat(64)}/`;

function createControlledSse() {
  const encoder = new TextEncoder();
  let controller: ReadableStreamDefaultController<Uint8Array> | undefined;
  const ready = Promise.withResolvers<void>();
  const stream = new ReadableStream<Uint8Array>({
    start(ctrl) {
      controller = ctrl;
      ready.resolve();
    },
  });
  return {
    stream,
    async send(event: string, data: unknown) {
      await ready.promise;
      controller?.enqueue(encoder.encode(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`));
    },
    async close() {
      await ready.promise;
      controller?.close();
    },
  };
}

Deno.test("pluginPagePath accepts both standard and workspace-tagged signed grants", () => {
  assertEquals(pluginPagePath(validGrantUrl, "demo-plugin"), validGrantUrl);
  assertEquals(pluginPagePath(workspaceGrantUrl, "demo-plugin"), workspaceGrantUrl);
  assertEquals(pluginPagePath(workspaceGrantUrl, "other-plugin"), undefined);
});

Deno.test("watchPluginPageLease delays activation until active event is confirmed, then revokes cleanly", async () => {
  const sse = createControlledSse();
  const lifetime = new AbortController();
  const activated: ConfirmedPluginPageLease[] = [];
  const revoked: string[] = [];
  const fetched = Promise.withResolvers<void>();
  const activeReceived = Promise.withResolvers<void>();

  const task = watchPluginPageLease({
    fetchLease: () => {
      fetched.resolve();
      return Promise.resolve(
        new Response(sse.stream, {
          status: 200,
          headers: { "content-type": "text/event-stream" },
        }),
      );
    },
    pluginId: "demo-plugin",
    sessionId: "s1",
    workspaceRoot: "/ws/alpha",
    expectedFingerprint: "fp-1",
    timeoutMs: 5_000,
    signal: lifetime.signal,
    onActive: (lease) => {
      activated.push(lease);
      activeReceived.resolve();
    },
    onRevoked: (reason) => revoked.push(reason),
  });

  await fetched.promise;
  // Before event: active arrives, activation must not occur.
  assertEquals(activated.length, 0);
  assertEquals(revoked.length, 0);

  await sse.send("active", {
    pluginId: "demo-plugin",
    workspaceRoot: "/ws/alpha",
    fingerprint: "fp-1",
    pageUrl: workspaceGrantUrl,
  });
  await activeReceived.promise;
  assertEquals(activated.length, 1);
  assertEquals(activated[0], {
    pluginId: "demo-plugin",
    workspaceRoot: "/ws/alpha",
    fingerprint: "fp-1",
    pageUrl: workspaceGrantUrl,
  });

  await sse.send("revoked", { reason: "approval_revoked" });
  await task;
  assertEquals(revoked, ["plugin_approval_revoked"]);
});

Deno.test("watchPluginPageLease rejects HTTP denials, init revocations, mismatches, and establishment timeouts without activating", async () => {
  // 1. Denied HTTP response
  {
    const lifetime = new AbortController();
    let activeCalls = 0;
    const revoked: string[] = [];
    await watchPluginPageLease({
      fetchLease: () => Promise.resolve(new Response(null, { status: 404 })),
      pluginId: "demo-plugin",
      sessionId: "s1",
      signal: lifetime.signal,
      onActive: () => activeCalls++,
      onRevoked: (reason) => revoked.push(reason),
    });
    assertEquals(activeCalls, 0);
    assertEquals(revoked, ["plugin_approval_revoked"]);
  }

  // 2. Revoked before active event during initialization
  {
    const sse = createControlledSse();
    const lifetime = new AbortController();
    let activeCalls = 0;
    const revoked: string[] = [];
    const task = watchPluginPageLease({
      fetchLease: () =>
        Promise.resolve(
          new Response(sse.stream, {
            status: 200,
            headers: { "content-type": "text/event-stream" },
          }),
        ),
      pluginId: "demo-plugin",
      sessionId: "s1",
      signal: lifetime.signal,
      onActive: () => activeCalls++,
      onRevoked: (reason) => revoked.push(reason),
    });
    await sse.send("revoked", { reason: "approval_revoked" });
    await task;
    assertEquals(activeCalls, 0);
    assertEquals(revoked, ["plugin_approval_revoked"]);
  }

  // 3. Fingerprint / workspace mismatch and missing required workspaceRoot or pageUrl
  for (
    const invalidPayload of [
      {
        pluginId: "demo-plugin",
        workspaceRoot: "/ws/alpha",
        fingerprint: "fp-stale",
        pageUrl: validGrantUrl,
      },
      // Missing workspaceRoot when caller requested a workspace
      {
        pluginId: "demo-plugin",
        fingerprint: "fp-expected",
        pageUrl: validGrantUrl,
      },
      // Missing pageUrl
      {
        pluginId: "demo-plugin",
        workspaceRoot: "/ws/alpha",
        fingerprint: "fp-expected",
      },
      // Missing both workspaceRoot and pageUrl
      {
        pluginId: "demo-plugin",
        fingerprint: "fp-expected",
      },
    ]
  ) {
    const sse = createControlledSse();
    const lifetime = new AbortController();
    let activeCalls = 0;
    const revoked: string[] = [];
    const task = watchPluginPageLease({
      fetchLease: () =>
        Promise.resolve(
          new Response(sse.stream, {
            status: 200,
            headers: { "content-type": "text/event-stream" },
          }),
        ),
      pluginId: "demo-plugin",
      sessionId: "s1",
      workspaceRoot: "/ws/alpha",
      expectedFingerprint: "fp-expected",
      signal: lifetime.signal,
      onActive: () => activeCalls++,
      onRevoked: (reason) => revoked.push(reason),
    });
    await sse.send("active", invalidPayload);
    await task;
    assertEquals(activeCalls, 0);
    assertEquals(revoked, ["plugin_lease_mismatch"]);
  }

  // 4. Lease establishment timeout
  {
    const sse = createControlledSse();
    const lifetime = new AbortController();
    let activeCalls = 0;
    const revoked: string[] = [];
    await watchPluginPageLease({
      fetchLease: () =>
        Promise.resolve(
          new Response(sse.stream, {
            status: 200,
            headers: { "content-type": "text/event-stream" },
          }),
        ),
      pluginId: "demo-plugin",
      sessionId: "s1",
      timeoutMs: 30,
      signal: lifetime.signal,
      onActive: () => activeCalls++,
      onRevoked: (reason) => revoked.push(reason),
    });
    assertEquals(activeCalls, 0);
    assertEquals(revoked, ["plugin_lease_timeout"]);
  }
});
