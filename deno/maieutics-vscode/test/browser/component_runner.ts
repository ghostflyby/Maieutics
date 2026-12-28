/// <reference lib="deno.window" />
import { bundleBrowserEntry, runInBrowser } from "../../../test/browser_runner.ts";

const passed = await runInBrowser({
  executable: Deno.env.get("MAIEUTICS_UI_BROWSER"),
  async prepare(directory, signal) {
    const code = await bundleBrowserEntry(
      new URL("./component_fixture.ts", import.meta.url),
      directory + "/test.js",
      signal,
    );
    const source = await bundleBrowserEntry(
      new URL("../../../maieutics-output-client/componentWorker.ts", import.meta.url),
      directory + "/worker.js",
      signal,
    );
    return {
      code,
      policy:
        "default-src 'none'; script-src 'self' 'unsafe-inline' blob:; worker-src 'self' blob:; frame-src 'self'; connect-src 'self'; style-src 'unsafe-inline'",
      route(request) {
        const path = new URL(request.url).pathname;
        if (path === "/plugin-ui/demo-page/grant/") {
          return new Response(
            `<!doctype html><script>
              window.addEventListener("message", (ev) => {
                if (!ev.data || ev.data.type !== "maieutics:plugin-page-init" || ev.ports.length !== 1) return;
                const port = ev.ports[0];
                let step = 0;
                port.onmessage = (m) => {
                  const d = m.data;
                  if (!d) return;
                  if (d.type === "actor:hello") {
                    port.postMessage({ type: "actor:hello", version: d.version, kind: d.kind, codecs: d.codecs, actors: [] });
                    const ch = new MessageChannel();
                    port.postMessage({ type: "__open-actor", name: "host", port: ch.port2 }, [ch.port2]);
                    ch.port1.onmessage = (r) => {
                      if (r.data && r.data.type === "response") {
                        if (step === 0) {
                          step = 1;
                          const state = r.data.value;
                          ch.port1.postMessage({ type: "request", id: 2, method: "invokeAction", args: ["ping", { n: 1 }] });
                          ch.port1.postMessage({ type: "request", id: 3, method: "invokeAction", args: ["blocked", {}] });
                          window.__initialTheme = state.theme;
                        } else if (r.data.id === 2) {
                          window.__allowed = r.data.value && r.data.value.ok ? r.data.value.value : "fail";
                        } else if (r.data.id === 3) {
                          const deniedCode = r.data.value && !r.data.value.ok ? r.data.value.error.code : "allowed";
                          parent.postMessage("bridge:" + window.origin + ":" + window.__initialTheme + ":" + window.__allowed + ":" + deniedCode, "*");
                        }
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
        if (path === "/plugin-ui/test/grant/") {
          return new Response(
            `<script>
            Promise.all([
              fetch("./read").then(r => r.text()),
              fetch("./read", {method:"POST"}).then(() => "open", () => "blocked"),
              fetch("/v1/plugins/test/ui/items", {method:"POST"}).then(() => "open", () => "blocked")
            ]).then(results => parent.postMessage(results.join(","), "*"),
              () => parent.postMessage("failed", "*"));
          </script>`,
            {
              headers: {
                "content-type": "text/html",
                "content-security-policy":
                  "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; connect-src 'self'",
              },
            },
          );
        }
        if (
          path === "/plugin-ui/test/grant/read" && request.method === "GET" &&
          request.headers.get("Origin") === "null" && !request.headers.has("Authorization")
        ) {
          return new Response("scoped", { headers: { "Access-Control-Allow-Origin": "null" } });
        }
        if (new URL(request.url).pathname === "/ui/component-worker.js") {
          return new Response(source.slice(), {
            headers: {
              "content-type": "text/javascript",
              "content-security-policy":
                "default-src 'none'; script-src blob:; worker-src 'none'; connect-src 'none'",
            },
          });
        }
        return new Response("network reachable");
      },
    };
  },
});
console.log(passed);
