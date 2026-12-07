import { existsSync } from "node:fs";
import { basename, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { build } from "vite";
import { assetOutput, browserConfig } from "./vite.ts";

/** Bundle a single browser test or probe entry through Vite with Vue SFC and Deno resolution. */
const [entryArg, outputArg, ...flags] = Deno.args;
if (!entryArg || !outputArg) {
  throw new Error("Usage: vite_bundle.ts <entry-url-or-path> <output-path> [--sourcemap]");
}
const entryPath = entryArg.startsWith("file:") ? fileURLToPath(entryArg) : entryArg;
const outputFile = basename(outputArg);
const outDir = dirname(outputArg);
const sourcemap = flags.includes("--sourcemap");
const config = browserConfig(new URL("./", import.meta.url));
await build({
  ...config,
  configFile: false,
  logLevel: "silent",
  define: { ...config.define, "process.env.NODE_ENV": JSON.stringify("production") },
  build: {
    ...config.build,
    outDir,
    emptyOutDir: false,
    sourcemap,
    rolldownOptions: {
      preserveEntrySignatures: "strict",
      input: { entry: entryPath },
      // Keep root-relative runtime browser URLs (e.g. "/outputClient.js") external to the test bundle.
      external: (id: string) =>
        id.startsWith("/") && !id.includes("\0") && !existsSync(id.split("?")[0]),
      output: { ...assetOutput, entryFileNames: outputFile, codeSplitting: false },
    },
  },
});
