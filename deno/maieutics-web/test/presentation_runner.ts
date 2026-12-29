/// <reference lib="deno.unstable" />
import { bundleBrowserEntry, runInBrowser } from "../../test/browser_runner.ts";
import { readStyles } from "../../maieutics-output-renderer/build_styles.ts";
import { createOutputRenderer } from "../../maieutics-output-renderer/renderer.ts";
import { decodeCommEnvelope, encodeCommEnvelope } from "../../shared/comm_codec.ts";

const css = await readStyles();
const renderer = await createOutputRenderer();
const token = "a".repeat(64);
let canary = 0;
let failedOnce = false;
const objects = new Map<string, { bytes: ArrayBuffer; mediaType: string }>();
const formState = {
  title: "Connected form",
  fields: [{ name: "name", type: "text", label: "Name" }],
  values: {},
  submitLabel: "Send form",
};
try {
  const options = {
    async prepare(directory: string, signal: AbortSignal) {
      const code = await bundleBrowserEntry(
        new URL("presentation_conformance.ts", import.meta.url),
        `${directory}/test.js`,
        signal,
      );
      const worker = await Deno.readFile(new URL("../dist/component-worker.js", import.meta.url));
      const conversationCss = await Deno.readFile(
        new URL("../dist/conversation.css", import.meta.url),
      );
      const webCss = await Deno.readFile(new URL("../dist/styles.css", import.meta.url));
      const outputCss = await Deno.readFile(new URL("../dist/output.css", import.meta.url));
      return {
        code,
        policy:
          "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self' ws://127.0.0.1:*; worker-src 'self'; img-src 'self' blob: data:; object-src 'none'",
        async route(request: Request) {
          const url = new URL(request.url);
          if (url.pathname === "/ui/component-worker.js") {
            return new Response(worker, {
              headers: {
                "content-type": "text/javascript",
                "content-security-policy":
                  "default-src 'none'; script-src blob:; connect-src 'none'; worker-src 'none'",
              },
            });
          }
          if (url.pathname === "/ui/output.css") {
            return new Response(outputCss, { headers: { "content-type": "text/css" } });
          }
          if (url.pathname === "/ui/conversation.css") {
            return new Response(conversationCss, { headers: { "content-type": "text/css" } });
          }
          if (url.pathname === "/ui/styles.css") {
            return new Response(webCss, { headers: { "content-type": "text/css" } });
          }
          if (url.pathname === "/canary") {
            canary++;
            return Response.json({ ok: true });
          }
          if (url.pathname === "/canary-count") return Response.json(canary);
          if (url.pathname === "/fixture/object" && request.method === "POST") {
            const bytes = await request.arrayBuffer();
            const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
            const hash = [...digest].map((byte) => byte.toString(16).padStart(2, "0")).join("");
            const path = `/v1/objects/${hash}`;
            objects.set(path, {
              bytes,
              mediaType: request.headers.get("content-type") ?? "application/octet-stream",
            });
            return Response.json({ $object: path, byteLength: bytes.byteLength });
          }
          if (url.pathname.endsWith("/comms")) {
            if (url.searchParams.get("token") !== token) return new Response(null, { status: 401 });
            const { socket, response } = Deno.upgradeWebSocket(request);
            socket.binaryType = "arraybuffer";
            socket.onopen = () => {
              if (Deno.args.includes("--serve")) console.log("Manual comm: opened");
              socket.send(
                JSON.stringify({
                  live: [{ commId: "form-1", targetName: "maieutics.form" }],
                  replayed: false,
                  truncated: true,
                }),
              );
              socket.send(
                encodeCommEnvelope(4098, {
                  kind: 0,
                  commId: "form-1",
                  targetName: "maieutics.form",
                  data: { state: formState },
                  buffers: [],
                }).slice(),
              );
            };
            socket.onmessage = (event) => {
              if (Deno.args.includes("--serve")) console.log("Manual comm: event");
              const { message } = decodeCommEnvelope(new Uint8Array(event.data));
              const data = message.data as {
                name?: string;
                payload?: { values?: { name?: string } };
              };
              if (data.name === "submit") {
                socket.send(
                  encodeCommEnvelope(4099, {
                    kind: 1,
                    commId: "form-1",
                    data: {
                      method: "update",
                      state: { ...formState, title: `Received ${data.payload?.values?.name}` },
                    },
                    buffers: [],
                  }).slice(),
                );
              }
            };
            return response;
          }
          if (request.headers.get("authorization") !== `Bearer ${token}`) {
            return new Response(null, { status: 401 });
          }
          if (url.pathname.startsWith("/v1/objects/")) {
            const object = objects.get(url.pathname);
            return object
              ? new Response(object.bytes, { headers: { "content-type": object.mediaType } })
              : new Response(null, { status: 404 });
          }
          if (url.pathname === "/v1/agent/capabilities") {
            return Response.json({
              protocolVersion: 1,
              rendering: {
                version: 1,
                templateVersion: 1,
                vueVersion: 1,
                assistantVersion: 1,
                progressiveVersion: 1,
              },
            });
          }
          if (url.pathname.startsWith("/v1/render/")) {
            const input = await request.json();
            if (input.source === "temporary-render-failure" && !failedOnce) {
              failedOnce = true;
              return Response.json(
                { code: "render_unavailable", message: "Renderer unavailable." },
                { status: 503 },
              );
            }
            try {
              const result = url.pathname.endsWith("/assistant")
                ? await renderer.renderAssistant(
                  input.documentId,
                  input.source,
                  request.signal,
                  input.progressive ? { compileOnly: input.compileOnly === true } : undefined,
                )
                : url.pathname.endsWith("/vue")
                ? await renderer.renderVue(
                  input.documentId,
                  input.source,
                  input.vue.format,
                  request.signal,
                )
                : url.pathname.endsWith("/template")
                ? await renderer.renderTemplate(
                  input.documentId,
                  input.source,
                  input.template,
                  request.signal,
                )
                : await renderer.render(input.documentId, input.source, request.signal);
              return Response.json({
                ...result,
                version: 1,
                css: css + (result.vue?.css ?? ""),
                ...(result.vue ? { vue: { ...result.vue, version: 1 } } : {}),
              });
            } catch (error) {
              return Response.json({
                code: "invalid_request",
                message: "Invalid render input.",
                diagnostics: error && typeof error === "object" && "diagnostics" in error
                  ? error.diagnostics
                  : undefined,
              }, { status: 400 });
            }
          }
          return new Response(null, { status: 404 });
        },
      };
    },
  };
  const results = Deno.args.includes("--serve")
    ? await serveManually(options.prepare)
    : await runInBrowser(options);
  for (const name of results) console.log(`ok - ${name}`);
} finally {
  renderer[Symbol.dispose]();
}

/** The same fixture can be opened in Safari; the owner still bounds time and joins cleanup. */
async function serveManually(
  prepare: Parameters<typeof runInBrowser>[0]["prepare"],
): Promise<string[]> {
  const directory = await Deno.makeTempDir({ prefix: "maieutics-presentation-manual-" });
  const owner = new AbortController();
  const finished = Promise.withResolvers<string[]>();
  const timer = setTimeout(
    () => finished.reject(new Error("Manual browser verdict exceeded its five-minute budget")),
    300_000,
  );
  let server: Deno.HttpServer | undefined;
  const stop = () => finished.reject(new Error("Manual browser fixture interrupted"));
  Deno.addSignalListener("SIGINT", stop);
  Deno.addSignalListener("SIGTERM", stop);
  try {
    const fixture = await prepare(directory, owner.signal);
    server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
      const path = new URL(request.url).pathname;
      if (path === "/test.js") {
        return new Response(fixture.code, { headers: { "content-type": "text/javascript" } });
      }
      if (path === "/result" && request.method === "POST") {
        const text = await request.text();
        if (text.length > 32_000) {
          finished.reject(new Error("Manual browser verdict exceeds limit"));
          return new Response(null, { status: 413 });
        }
        const verdict = JSON.parse(text);
        if (Array.isArray(verdict.passed)) finished.resolve(verdict.passed);
        else finished.reject(new Error(String(verdict.error).slice(0, 4000)));
        return new Response(null, { status: 204 });
      }
      if (path === "/") {
        return new Response(
          `<!doctype html><meta charset="utf-8"><title>Presentation conformance</title><pre id="status">Running presentation checks…</pre><script type="module">import {runBrowserConformance} from '/test.js';try{const passed=await runBrowserConformance();document.getElementById('status').textContent='Passed '+passed.length+' checks\\n'+passed.join('\\n');await fetch('/result',{method:'POST',body:JSON.stringify({passed})})}catch(error){document.getElementById('status').textContent=String(error);await fetch('/result',{method:'POST',body:JSON.stringify({error:String(error)})})}</script>`,
          {
            headers: {
              "content-type": "text/html",
              "content-security-policy": fixture.policy ?? "default-src 'self'",
            },
          },
        );
      }
      return await fixture.route?.(request) ?? new Response(null, { status: 404 });
    });
    const address = server.addr;
    if (address.transport !== "tcp") throw new Error("Manual fixture requires TCP");
    console.log(`Manual browser fixture: http://127.0.0.1:${address.port}/`);
    return await finished.promise;
  } finally {
    clearTimeout(timer);
    owner.abort();
    Deno.removeSignalListener("SIGINT", stop);
    Deno.removeSignalListener("SIGTERM", stop);
    await server?.shutdown();
    await Deno.remove(directory, { recursive: true });
  }
}
