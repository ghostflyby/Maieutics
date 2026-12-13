import { bundleBrowserEntry, runInBrowser } from "../../test/browser_runner.ts";

const passed = await runInBrowser({
  executable: Deno.env.get("MAIEUTICS_UI_BROWSER"),
  async prepare(directory, signal) {
    const code = await bundleBrowserEntry(
      new URL("./plugin_composer.ts", import.meta.url),
      directory + "/test.js",
      signal,
    );
    return { code };
  },
});
console.log(passed);
