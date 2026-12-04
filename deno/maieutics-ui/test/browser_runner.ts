import { bundleBrowserEntry, runInBrowser } from "../../test/browser_runner.ts";

/** Exercise the standalone component artifact and its complete browser suite. */
const passed = await runInBrowser({
  executable: Deno.env.get("MAIEUTICS_UI_BROWSER"),
  async prepare(directory, signal) {
    const bundle = (entry: string, output: string) =>
      bundleBrowserEntry(
        new URL(entry, import.meta.url),
        `${directory}/${output}`,
        signal,
      );
    const code = await bundle("browser_conformance.ts", "test.js");
    const conversationCode = await bundle("../mod.ts", "conversation.js");
    const demoCode = await bundle("../demo/main.ts", "demo.js");
    const style = await Deno.readFile(new URL("../styles.css", import.meta.url));
    const demoStyle = await Deno.readFile(new URL("../demo/styles.css", import.meta.url));
    return {
      code,
      head: '<link rel="stylesheet" href="/styles.css">',
      route(request) {
        const path = new URL(request.url).pathname;
        if (path === "/conversation.js") {
          return new Response(conversationCode, {
            headers: { "content-type": "text/javascript" },
          });
        }
        if (path === "/demo.js") {
          return new Response(demoCode, { headers: { "content-type": "text/javascript" } });
        }
        if (path === "/demo") {
          return new Response(
            '<!doctype html><html><head><link rel="stylesheet" href="/styles.css"><link rel="stylesheet" href="/demo.css"></head><body><div id="app"></div><script type="module" src="/demo.js"></script></body></html>',
            {
              headers: { "content-type": "text/html" },
            },
          );
        }
        if (path === "/styles.css") {
          return new Response(style, { headers: { "content-type": "text/css" } });
        }
        if (path === "/demo.css") {
          return new Response(demoStyle, { headers: { "content-type": "text/css" } });
        }
        return new Response("not found", { status: 404 });
      },
    };
  },
});

for (const scenario of passed) console.log(`ok - ${scenario}`);
console.log(`${passed.length} real browser conversation scenarios passed.`);
