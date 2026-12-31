import { fileURLToPath } from "node:url";
import { browserConfig, buildDenoModule, denoConfig } from "../vite.ts";
import type { ConfigEnv, UserConfig } from "vite";

const directory = new URL("./", import.meta.url);
// Match deno.json's browser SFC compiler mapping so Rolldown never pulls in consolidate/velocityjs.
const sfcBrowserAlias = {
  "@vue/compiler-sfc": "@vue/compiler-sfc/dist/compiler-sfc.esm-browser.js",
};

export default ({ mode }: ConfigEnv): UserConfig => {
  if (mode === "worker") {
    const config = browserConfig(directory);
    return {
      ...config,
      define: {
        ...config.define,
        "process.env.NODE_ENV": JSON.stringify("production"),
      },
      build: {
        ...config.build,
        outDir: fileURLToPath(new URL("./dist/build", directory)),
        emptyOutDir: false,
        rolldownOptions: {
          preserveEntrySignatures: "strict",
          input: { vue_worker: fileURLToPath(new URL("./vue_worker.ts", directory)) },
          output: { entryFileNames: "[name].js", codeSplitting: false },
        },
      },
    };
  }

  const config = denoConfig(directory);
  return {
    ...config,
    resolve: {
      conditions: ["deno", "node", "import", "module", "default"],
      alias: sfcBrowserAlias,
    },
    build: {
      ...config.build,
      outDir: fileURLToPath(new URL("./dist/runtime", directory)),
      emptyOutDir: true,
      rolldownOptions: {
        preserveEntrySignatures: "strict",
        input: { service: fileURLToPath(new URL("./service_main.ts", directory)) },
        external: [/^node:/],
        output: {
          format: "es",
          entryFileNames: "service.js",
          chunkFileNames: "chunk-[hash].js",
          codeSplitting: true,
        },
      },
    },
    builder: {
      async buildApp(builder) {
        await builder.build(builder.environments.ssr);
        await buildDenoModule(directory, "./smoke.ts", "./dist/test/smoke.js", {
          alias: sfcBrowserAlias,
        });
      },
    },
  };
};
