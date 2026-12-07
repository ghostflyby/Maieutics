import { bundleBrowserEntry, runInBrowser } from "../../test/browser_runner.ts";

/** Exercise the standalone component artifact and its complete browser suite. */
const passed = await runInBrowser({
  executable: Deno.env.get("MAIEUTICS_UI_BROWSER"),
  async prepare(directory, signal) {
    const code = await bundleBrowserEntry(
      new URL("browser_conformance.ts", import.meta.url),
      `${directory}/test.js`,
      signal,
    );
    const dist = new URL("../dist/", import.meta.url);
    const assets = {
      "/conversation.js": ["conversation.js", "text/javascript"],
      "/demo.js": ["demo.js", "text/javascript"],
      "/demo": ["index.html", "text/html"],
      "/styles.css": ["styles.css", "text/css"],
      "/demo.css": ["demo.css", "text/css"],
    } as const;
    return {
      code,
      head: '<link rel="stylesheet" href="/styles.css">',
      async route(request) {
        const path = new URL(request.url).pathname;
        const asset = Object.hasOwn(assets, path) ? assets[path as keyof typeof assets] : undefined;
        if (!asset) return new Response("not found", { status: 404 });
        return new Response(await Deno.readFile(new URL(asset[0], dist)), {
          headers: { "content-type": asset[1] },
        });
      },
    };
  },
});

for (const scenario of passed) console.log(`ok - ${scenario}`);
console.log(`${passed.length} real browser conversation scenarios passed.`);
