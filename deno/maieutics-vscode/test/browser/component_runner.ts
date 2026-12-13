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
