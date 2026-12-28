import { bundleBrowserEntry, runInBrowser } from "../../test/browser_runner.ts";

const id = "1".repeat(32);
const token = "a".repeat(64);
const session = {
  profileId: "default",
  id,
  turns: 0,
  persistenceEnabled: false,
  title: "Browser conformance",
};
const secondSession = { ...session, id: "2".repeat(32), title: "Second browser session" };
const page = {
  sessionId: id,
  epoch: "epoch",
  revision: "0",
  total: 0,
  entries: [] as Record<string, unknown>[],
};
const events = new Set<WebSocket>();
const views = new Set<WebSocket>();
const replayEvents = new Map<string, Set<WebSocket>>([
  ["3".repeat(32), new Set()],
  ["4".repeat(32), new Set()],
]);
const cancelCases = [
  { id: "6".repeat(32), runId: "cancel-missing", status: 404 },
  { id: "7".repeat(32), runId: "cancel-invalid", status: 400 },
  { id: "8".repeat(32), runId: "cancel-unavailable", status: 503 },
  { id: "9".repeat(32), runId: "cancel-completed", status: 404 },
].map((value) => ({ ...value, events: new Set<WebSocket>() }));
const cancelResponseReleased = Promise.withResolvers<void>();
let run: string | undefined;
let turns = 0;
let queued: { id: string; text?: string; input?: { text: string; context?: unknown[] } }[] = [];
let nextItem = 0, queueVersion = 0;
let outcomes: { itemId: string; state: string; error?: { code: string; message: string } }[] = [];
let lastInput: unknown;
let completed = 0;
let answers = 0;
let stopped: string | undefined;
let unknown = false;
const routeStarted = Promise.withResolvers<void>();
const routeReleased = Promise.withResolvers<void>();
const pluginPageUrl = `/plugin-ui/demo-plugin/1-${"a".repeat(64)}/`;
const pluginPageLeaseActivators = new Set<() => void>();
const pluginPageLeaseRevokers = new Set<() => void>();
let pluginPageLeaseOpened = Promise.withResolvers<void>();
const send = (sockets: Set<WebSocket>, frame: unknown) => {
  for (const socket of sockets) {
    if (socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(frame));
  }
};
const pending = {
  requestId: "request-name",
  kind: "request",
  scoped: true,
  prompt: "为交付填写姓名",
  schema: {
    type: "object",
    properties: { name: { type: "string", title: "姓名" } },
    required: ["name"],
  },
};
const result = await runInBrowser({
  async prepare(directory, signal) {
    const code = await bundleBrowserEntry(
      new URL("browser_conformance.ts", import.meta.url),
      `${directory}/test.js`,
      signal,
    );
    const dist = new URL("../dist/", import.meta.url);
    return {
      code,
      head:
        '<link rel="stylesheet" href="/styles.css"><link rel="stylesheet" href="/conversation.css">',
      async route(request) {
        const url = new URL(request.url);
        const path = url.pathname;
        if (
          path === "/components.js" || path === "/ui/app.js" ||
          /^\/(?:ui\/)?shared-[\w-]+\.js$/.test(path)
        ) {
          return new Response(await Deno.readFile(new URL(path.split("/").at(-1) ?? "", dist)), {
            headers: { "content-type": "text/javascript" },
          });
        }
        if (path === "/ui/") {
          return new Response(await Deno.readFile(new URL("index.html", dist)), {
            headers: { "content-type": "text/html" },
          });
        }
        if (/^\/(?:ui\/)?(?:styles|conversation|output)\.css$/.test(path)) {
          return new Response(await Deno.readFile(new URL(path.split("/").at(-1) ?? "", dist)), {
            headers: { "content-type": "text/css" },
          });
        }
        if (path === pluginPageUrl) {
          return new Response(
            `<!doctype html><script>
              window.addEventListener("message", (ev) => {
                if (!ev.data || ev.data.type !== "maieutics:plugin-page-init" || ev.ports.length !== 1) return;
                const port = ev.ports[0];
                port.onmessage = (m) => {
                  const d = m.data;
                  if (!d) return;
                  if (d.type === "actor:hello") {
                    port.postMessage({ type: "actor:hello", version: d.version, kind: d.kind, codecs: d.codecs, actors: [] });
                    const ch = new MessageChannel();
                    port.postMessage({ type: "__open-actor", name: "host", port: ch.port2 }, [ch.port2]);
                    ch.port1.onmessage = (r) => {
                      if (r.data && r.data.type === "response" && r.data.id === 1) {
                        const s = r.data.value;
                        parent.postMessage("plugin-page-ready:" + window.origin + ":" + s.pluginId + ":" + s.theme, "*");
                      }
                    };
                    ch.port1.start();
                    ch.port1.postMessage({ type: "request", id: 1, method: "getState", args: [] });
                  }
                };
                port.start();
              });
            </script>`,
            {
              headers: {
                "content-type": "text/html",
                "content-security-policy":
                  "sandbox allow-scripts; default-src 'none'; base-uri 'none'; frame-ancestors 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; form-action 'none'; worker-src 'none'",
              },
            },
          );
        }
        if (path === "/ui/bootstrap") {
          return Response.json({ version: 1, url: url.origin, token, pid: 1 });
        }
        if (path.startsWith("/fixture/")) {
          if (path.endsWith("/release-cancel")) cancelResponseReleased.resolve();
          if (path.endsWith("/cancel-late-events")) {
            const test = cancelCases.find((test) => test.id === url.searchParams.get("id"));
            if (!test) throw new Error("missing cancel peers");
            send(test.events, { type: "run.completed", runId: test.runId });
            send(test.events, {
              type: "input.request",
              requestId: "after-cancel",
              kind: "input",
              prompt: "stream still live",
            });
          }
          if (path.endsWith("/route-started")) await routeStarted.promise;
          if (path.endsWith("/release-route")) routeReleased.resolve();
          if (path.endsWith("/replay-completed") || path.endsWith("/replay-stale")) {
            const stale = path.endsWith("/replay-stale");
            const peers = replayEvents.get((stale ? "4" : "3").repeat(32));
            if (!peers) throw new Error("missing replay peers");
            send(peers, { type: "run.missing", runId: "offline-root" });
            send(peers, {
              type: "run.started",
              runId: "completed-root",
              runActive: false,
              sequence: 1,
            });
            send(peers, { type: "run.started", runId: "replayed-child", sequence: 2 });
            send(peers, {
              type: "text.delta",
              runId: "replayed-child",
              text: "child report",
              sequence: 3,
            });
            send(peers, { type: "run.completed", runId: "replayed-child", sequence: 4 });
            send(peers, { type: "run.completed", runId: "completed-root", sequence: 5 });
            send(peers, {
              type: "session.updated",
              session: { ...session, id: (stale ? "4" : "3").repeat(32), title: "replay-finished" },
            });
          }
          if (path.endsWith("/request")) {
            send(events, { type: "input.request", ...pending });
          }
          if (path.endsWith("/provider-notice")) {
            send(events, {
              type: "provider.notice",
              runId: run,
              sequence: 99,
              message: "The endpoint rejected the native apply_patch tool.",
            });
          }
          if (path.endsWith("/finish")) {
            send(events, { type: "run.completed", runId: run });
            run = undefined;
          }
          if (path.endsWith("/disconnect")) {
            for (const socket of [...events, ...views]) {
              socket.close();
            }
          }
          if (path.endsWith("/fail-queue")) {
            const failed = queued.shift();
            if (failed) {
              outcomes = outcomes.map((item) =>
                item.itemId === failed.id
                  ? {
                    itemId: failed.id,
                    state: "failed",
                    error: { code: "skill_unknown", message: "Skill was removed before admission" },
                  }
                  : item
              );
            }
            queueVersion++;
            send(events, {
              type: "queue.updated",
              queue: {
                sessionId: id,
                running: null,
                items: queued.map((item) => ({ id: item.id })),
                version: queueVersion,
                outcomes,
                capacity: 8,
              },
            });
          }
          if (path.endsWith("/uncertain")) unknown = true;
          if (path.endsWith("/wait-plugin-page-lease")) {
            await pluginPageLeaseOpened.promise;
          }
          if (path.endsWith("/activate-plugin-page")) {
            for (const activate of [...pluginPageLeaseActivators]) activate();
            pluginPageLeaseActivators.clear();
          }
          if (path.endsWith("/revoke-plugin-page")) {
            for (const revoke of [...pluginPageLeaseRevokers]) revoke();
            pluginPageLeaseRevokers.clear();
            pluginPageLeaseOpened = Promise.withResolvers<void>();
          }
          return Response.json({
            turns,
            queued: queued.length,
            answers,
            stopped,
            lastInput,
            completed,
          });
        }
        if (!path.startsWith("/v1/")) return new Response("not found", { status: 404 });
        if (path.endsWith("/events")) {
          if (
            url.searchParams.get("token") !== token || url.searchParams.has("ide")
          ) return new Response("unauthorized", { status: 401 });
          const { socket, response } = Deno.upgradeWebSocket(request);
          const projection = path.endsWith("/view/events");
          const cancelCase = cancelCases.find((test) => path.includes(test.id));
          if (cancelCase) {
            if (!projection) cancelCase.events.add(socket);
            socket.onclose = () => cancelCase.events.delete(socket);
            socket.onopen = () =>
              socket.send(
                JSON.stringify(
                  projection
                    ? {
                      type: "view.snapshot",
                      page: {
                        ...page,
                        sessionId: cancelCase.id,
                        revision: "0",
                        total: 0,
                        entries: [],
                      },
                      activeRunId: cancelCase.runId,
                    }
                    : { type: "hello", session: { ...session, id: cancelCase.id } },
                ),
              );
            return response;
          }
          const replayId = [...replayEvents.keys()].find((id) => path.includes(id));
          if (replayId) {
            const peers = replayEvents.get(replayId);
            if (!peers) throw new Error("missing replay peers");
            if (!projection) peers.add(socket);
            socket.onclose = () => peers.delete(socket);
            socket.onopen = () =>
              socket.send(
                JSON.stringify(
                  projection
                    ? {
                      type: "view.snapshot",
                      page: { ...page, sessionId: replayId, revision: "0", total: 0, entries: [] },
                      activeRunId: replayId.startsWith("4") ? "new-active" : undefined,
                    }
                    : { type: "hello", session: { ...session, id: replayId } },
                ),
              );
            return response;
          }
          const addressed = path.includes(secondSession.id) ? secondSession : session;
          const peers = projection ? views : events;
          peers.add(socket);
          socket.onclose = () => peers.delete(socket);
          socket.onopen = () =>
            socket.send(JSON.stringify(
              projection
                ? {
                  type: "view.snapshot",
                  page: addressed === session
                    ? page
                    : { ...page, sessionId: addressed.id, revision: "0", total: 0, entries: [] },
                  activeRunId: addressed === session ? run : undefined,
                }
                : { type: "hello", session: addressed },
            ));
          return response;
        }
        if (request.headers.get("Authorization") !== `Bearer ${token}`) {
          return new Response("unauthorized", { status: 401 });
        }
        if (path.endsWith("/capabilities")) {
          return Response.json({
            protocolVersion: 1,
            session,
            conversationView: { version: 1 },
            structuredInput: { version: 1, maxContextItems: 64 },
            history: { version: 1 },
            workspaceRoot: "fixture",
            inputRequests: { version: 1 },
            outputMedia: { version: 1 },
            inputMedia: { version: 1, media: ["text", "image", "document"] },
            management: { version: 1 },
          });
        }
        if (path === "/v1/skills") {
          return Response.json({ skills: [{ name: "alpha", description: "" }] });
        }
        if (path === "/v1/plugins") {
          return Response.json({
            plugins: [{
              id: "demo-plugin",
              approvalState: "Approved",
              approvalFingerprint: "fp-1",
              pageUrl: pluginPageUrl,
            }],
          });
        }
        if (path === "/v1/plugins/demo-plugin/page-lease") {
          const encoder = new TextEncoder();
          let activateLease: (() => void) | undefined;
          let revokeLease: (() => void) | undefined;
          const body = new ReadableStream<Uint8Array>({
            start(controller) {
              let closed = false;
              activateLease = () => {
                if (closed) return;
                try {
                  controller.enqueue(
                    encoder.encode(
                      `event: active\ndata: ${
                        JSON.stringify({
                          pluginId: "demo-plugin",
                          workspaceRoot: "fixture",
                          fingerprint: "fp-1",
                          pageUrl: pluginPageUrl,
                        })
                      }\n\n`,
                    ),
                  );
                } catch {
                  // Stream already closed by client abort.
                }
              };
              revokeLease = () => {
                if (closed) return;
                closed = true;
                try {
                  controller.enqueue(
                    encoder.encode('event: revoked\ndata: {"reason":"approval_revoked"}\n\n'),
                  );
                  controller.close();
                } catch {
                  // Stream already closed by client abort.
                }
              };
              pluginPageLeaseActivators.add(activateLease);
              pluginPageLeaseRevokers.add(revokeLease);
              pluginPageLeaseOpened.resolve();
            },
            cancel() {
              if (activateLease) pluginPageLeaseActivators.delete(activateLease);
              if (revokeLease) pluginPageLeaseRevokers.delete(revokeLease);
            },
          });
          return new Response(body, {
            headers: { "content-type": "text/event-stream", "cache-control": "no-store" },
          });
        }
        if (path === "/v1/model/sources") {
          return Response.json([]);
        }
        if (path === "/v1/sandbox/status") {
          return Response.json({
            mode: "off",
            launcherAvailable: false,
            detail: "",
            writableRoots: [],
            protectedReadPaths: [],
          });
        }
        if (path.endsWith("/management")) {
          return Response.json({
            configurationVersion: 1,
            reloadOutcome: "ok",
            reloadAttempt: 0,
            profile: { id: session.profileId, provider: "fixture", model: "fake" },
            workspaceRoot: "fixture",
            projects: [],
            mcp: [],
            permissions: [],
            pluginHostState: "Running",
            plugins: [{
              id: "demo-plugin",
              name: "Demo Plugin",
              state: "Approved",
              source: "local",
              version: "1.0.0",
            }],
            pluginRecommendations: [{
              name: "Recommended Plugin",
              source: "example/recommended",
              installed: false,
              approved: false,
            }],
          });
        }
        if (path.endsWith("/permissions")) {
          return Response.json({
            sessionId: id,
            preset: "default",
            configuredPreset: "default",
            presetOverridden: false,
            hasSessionOverride: false,
            rules: [],
          });
        }
        if (path.endsWith("/approvals")) {
          return Response.json({ approvals: [] });
        }
        if (path === "/v1/prompts") {
          return Response.json({
            prompts: [{
              serverId: "fixture",
              name: "ask",
              referencable: true,
              arguments: ["a", "b", "c", "d"].map((name) => ({ name, required: true })),
            }],
          });
        }
        if (path.endsWith("/history")) {
          const offset = Number(url.searchParams.get("start") ?? 0);
          return Response.json({
            coverage: "durable",
            total: 2,
            offset,
            turns: [{
              runId: "a".repeat(32),
              truncated: false,
              messages: [{ role: "user", parts: [{ kind: "text", text: "exported turn" }] }],
            }],
          });
        }
        if (path === "/v1/agent/complete") {
          completed++;
          return Response.json({ matches: ["%model"], tokenStart: 0, tokenEnd: 2 });
        }
        if (path.endsWith("/profiles")) {
          return Response.json([{ id: "default", provider: "fixture", model: "fake" }, {
            id: "alternate",
            provider: "fixture",
            model: "other",
          }]);
        }
        if (path.endsWith("/cancel")) {
          stopped = path.split("/").at(-2);
          const cancelCase = cancelCases.find((test) => test.runId === stopped);
          if (cancelCase) {
            if (cancelCase.runId === "cancel-completed") {
              send(cancelCase.events, { type: "run.completed", runId: cancelCase.runId });
              await cancelResponseReleased.promise;
            }
            return Response.json({
              code: cancelCase.status === 404 ? "not_found" : "request_failed",
              message: "cancel rejected",
            }, { status: cancelCase.status });
          }
          if (stopped !== run) return new Response(null, { status: 404 });
          send(events, { type: "run.failed", runId: run, code: "agent_cancelled" });
          run = undefined;
          return Response.json({ text: "cancel requested" });
        }
        if (path === "/v1/agent/sessions") {
          return Response.json(request.method === "POST" ? secondSession : []);
        }
        if (path.endsWith("/objects")) {
          const bytes = new Uint8Array(await request.arrayBuffer());
          const isPdf = new TextDecoder().decode(bytes.slice(0, 5)) === "%PDF-";
          if (!isPdf && bytes.join(",") !== "0,255,13") {
            throw new Error("upload did not preserve native bytes");
          }
          return Response.json({
            sha256: "b".repeat(64),
            byteLength: bytes.length,
            futureField: "x".repeat(64_000),
          });
        }
        if (path.endsWith("/interaction")) {
          if (request.method === "POST") {
            const body = await request.json();
            if (!("humanRequests" in body)) {
              return Response.json({
                code: "invalid_request",
                message: "humanRequests is required",
              }, { status: 400 });
            }
          }
          return Response.json({ humanRequests: true, imageOutput: false });
        }
        if (path.endsWith("/queue") && request.method === "POST") {
          const body = await request.json();
          const itemId = String(nextItem++);
          queued.push({ id: itemId, ...body.items[0] });
          outcomes.push({ itemId, state: "queued" });
          queueVersion++;
          send(events, {
            type: "queue.updated",
            queue: {
              items: queued.map((item) => ({ id: item.id })),
              version: queueVersion,
              outcomes,
            },
          });
          return Response.json({ items: [{ id: itemId }] }, { status: 202 });
        }
        if (path.includes("/queue") && request.method === "DELETE") {
          const removed = new Set(queued.map((item) => item.id));
          queued = [];
          outcomes = outcomes.map((item) =>
            removed.has(item.itemId) ? { ...item, state: "cancelled" } : item
          );
          queueVersion++;
          return new Response(null, { status: 204 });
        }
        if (path.endsWith("/queue")) {
          return Response.json({
            sessionId: id,
            running: null,
            items: queued,
            version: queueVersion,
            outcomes,
            capacity: 8,
          });
        }
        if (path.endsWith("/turns")) {
          const body = await request.json();
          lastInput = body.input;
          if (body.input) body.text = body.input.text;
          if (body.text === "%model use alternate") {
            session.profileId = "alternate";
            return Response.json({ markdown: "selected", sessionId: id });
          }
          if (body.text === `%session resume ${id}`) {
            return Response.json({ markdown: "command session resumed", sessionId: id });
          }
          turns++;
          run = "run-" + turns;
          const baseRevision = page.revision;
          page.revision = String(Number(page.revision) + 1);
          page.total++;
          const entry = {
            id: "input-" + turns,
            ordinal: page.total - 1,
            interactionId: run,
            kind: "input",
            contentRevision: "1",
            preview: body.text,
            state: "sealed",
          };
          page.entries.push(entry);
          send(events, { type: "run.started", runId: run, runActive: true });
          send(views, {
            type: "view.change",
            activeRunId: run,
            change: { ...page, baseRevision, operations: [{ type: "upsert", entry }] },
          });
          if (unknown) {
            unknown = false;
            return Response.json({ code: "uncertain", message: "accepted before failure" }, {
              status: 503,
            });
          }
          return Response.json({ runId: run }, { status: 202 });
        }
        if (path.endsWith("/entries")) return Response.json(page);
        if (path.includes("/blocks/")) {
          const entry = page.entries.find((entry) =>
            entry.id === decodeURIComponent(path.split("/").pop() ?? "")
          );
          return Response.json({ entryId: entry?.id, revision: "1", text: entry?.preview ?? "" });
        }
        if (path.includes("/inputs/")) {
          answers++;
          send(events, { type: "input.resolved", requestId: pending.requestId });
          return Response.json({});
        }
        if (path.endsWith(id)) return Response.json(session);
        if (path.endsWith(secondSession.id)) return Response.json(secondSession);
        if (path.endsWith("5".repeat(32))) {
          routeStarted.resolve();
          await routeReleased.promise;
          return Response.json({ ...session, id: "5".repeat(32), title: "Slow session route" });
        }
        return Response.json({});
      },
    };
  },
});
for (const name of result) console.log(`ok - ${name}`);
