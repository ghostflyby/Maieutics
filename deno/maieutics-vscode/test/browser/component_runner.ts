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
