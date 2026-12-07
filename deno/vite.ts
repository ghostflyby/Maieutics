import { fileURLToPath } from "node:url";
import deno from "@deno/vite-plugin";
import { build, type BuildOptions, type UserConfig } from "vite";

/** Stable URLs for assets loaded directly by a host or a standalone consumer. */
export const assetOutput = { entryFileNames: "[name].js", assetFileNames: "[name][extname]" };

export function browserConfig(directory: URL): UserConfig {
  return {
    root: fileURLToPath(directory),
    cacheDir: "node_modules/.vite",
    envDir: false,
    publicDir: false,
    plugins: [deno({ workspaceOptions: { platform: "browser" } })],
    define: {
      __VUE_OPTIONS_API__: true,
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

/** Keep independent browser entries self-contained, with their public exports intact. */
export function moduleConfig(
  directory: URL,
  entry: string,
  name: string,
  options: BuildOptions = {},
): UserConfig {
  const config = browserConfig(directory);
  return {
    ...config,
    // Vite leaves NODE_ENV dynamic in library mode. These libraries run in browsers.
    define: { ...config.define, "process.env.NODE_ENV": JSON.stringify("production") },
    build: {
      ...config.build,
      emptyOutDir: false,
      lib: {
        entry: fileURLToPath(new URL(entry, directory)),
        formats: ["es"],
        fileName: () => `${name}.js`,
      },
      rolldownOptions: { output: { codeSplitting: false } },
      ...options,
    },
  };
}

export async function buildModule(directory: URL, entry: string, name: string): Promise<void> {
  await build({ ...moduleConfig(directory, entry, name), configFile: false });
}
