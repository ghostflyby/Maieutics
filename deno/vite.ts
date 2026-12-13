import { fileURLToPath } from "node:url";
import deno from "@deno/vite-plugin";
import vue from "@vitejs/plugin-vue";
import { build, type UserConfig } from "vite";

/** Stable URLs for assets loaded directly by a host or a standalone consumer. */
export const assetOutput = { entryFileNames: "[name].js", assetFileNames: "[name][extname]" };

export function browserConfig(directory: URL): UserConfig {
  return {
    root: fileURLToPath(directory),
    cacheDir: "node_modules/.vite",
    envDir: false,
    publicDir: false,
    plugins: [vue(), deno({ workspaceOptions: { platform: "browser" } })],
    define: {
      __VUE_OPTIONS_API__: false,
      __VUE_PROD_DEVTOOLS__: false,
      __VUE_PROD_HYDRATION_MISMATCH_DETAILS__: false,
    },
    build: {
      target: "esnext",
      modulePreload: false,
      assetsInlineLimit: 0,
    },
  };
}

/** Build a self-contained browser module with its public exports intact. */
export async function buildModule(
  directory: URL,
  entry: string,
  name: string,
  outDir?: string,
): Promise<void> {
  const config = browserConfig(directory);
  await build({
    ...config,
    configFile: false,
    // Keep standalone browser builds independent of caller NODE_ENV or custom Vite modes.
    define: { ...config.define, "process.env.NODE_ENV": JSON.stringify("production") },
    build: {
      ...config.build,
      ...(outDir ? { outDir } : {}),
      emptyOutDir: false,
      // Avoid Vite's ES library mode so Oxc minifies whitespace and strips bundler comments.
      rolldownOptions: {
        preserveEntrySignatures: "strict",
        input: { [name]: fileURLToPath(new URL(entry, directory)) },
        output: { ...assetOutput, codeSplitting: false },
      },
    },
  });
}
