import { builtinModules } from "node:module";
import { basename, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import deno from "@deno/vite-plugin";
import vue from "@vitejs/plugin-vue";
import { build, type UserConfig } from "vite";

const nodeBuiltins = new Set([
  ...builtinModules,
  ...builtinModules.map((name) => `node:${name}`),
]);

function isExternal(
  id: string,
  extra: readonly (string | RegExp)[] = [],
): boolean {
  if (nodeBuiltins.has(id) || id.startsWith("node:")) return true;
  for (const pattern of extra) {
    if (typeof pattern === "string" ? id === pattern : pattern.test(id)) return true;
  }
  return false;
}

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

/** Vite config for self-contained Deno runtime ESM bundles (Node built-ins stay external). */
export function denoConfig(directory: URL): UserConfig {
  return {
    root: fileURLToPath(directory),
    cacheDir: "node_modules/.vite",
    envDir: false,
    publicDir: false,
    plugins: [deno()],
    define: {
      "process.env.NODE_ENV": JSON.stringify("production"),
    },
    ssr: {
      noExternal: true,
    },
    build: {
      target: "esnext",
      modulePreload: false,
      assetsInlineLimit: 0,
      ssr: true,
      minify: true,
    },
  };
}

/** Vite config for CommonJS Node / VS Code extension-host bundles. */
export function nodeCjsConfig(
  directory: URL,
  entry: string,
  outFile: string,
  options?: { readonly external?: readonly (string | RegExp)[]; readonly minify?: boolean },
): UserConfig {
  const outPath = fileURLToPath(new URL(outFile, directory));
  const extraExternal = options?.external ?? [];
  return {
    root: fileURLToPath(directory),
    cacheDir: "node_modules/.vite",
    envDir: false,
    publicDir: false,
    plugins: [deno()],
    resolve: {
      conditions: ["node", "import", "module", "default"],
    },
    define: {
      "process.env.NODE_ENV": JSON.stringify("production"),
    },
    ssr: {
      noExternal: true,
      external: extraExternal.filter((item): item is string => typeof item === "string"),
    },
    build: {
      target: "es2022",
      outDir: dirname(outPath),
      emptyOutDir: false,
      modulePreload: false,
      assetsInlineLimit: 0,
      ssr: true,
      minify: options?.minify ?? true,
      rolldownOptions: {
        preserveEntrySignatures: "strict",
        input: { entry: fileURLToPath(new URL(entry, directory)) },
        external: (id: string) => isExternal(id, extraExternal),
        output: {
          format: "cjs",
          exports: "named",
          entryFileNames: basename(outPath),
          codeSplitting: false,
        },
      },
    },
  };
}

/** Build a self-contained browser module with its public exports intact. */
export async function buildModule(
  directory: URL,
  entry: string,
  name: string,
  outDir?: string,
  options?: {
    readonly define?: Record<string, string>;
    readonly external?: readonly (string | RegExp)[];
  },
): Promise<void> {
  const config = browserConfig(directory);
  await build({
    ...config,
    configFile: false,
    // Keep standalone browser builds independent of caller NODE_ENV or custom Vite modes.
    define: {
      ...config.define,
      "process.env.NODE_ENV": JSON.stringify("production"),
      ...options?.define,
    },
    build: {
      ...config.build,
      ...(outDir ? { outDir } : {}),
      emptyOutDir: false,
      // Avoid Vite's ES library mode so Oxc minifies whitespace and strips bundler comments.
      rolldownOptions: {
        preserveEntrySignatures: "strict",
        input: { [name]: fileURLToPath(new URL(entry, directory)) },
        ...(options?.external ? { external: [...options.external] } : {}),
        output: { ...assetOutput, codeSplitting: false },
      },
    },
  });
}

/** Build a self-contained Deno runtime ESM bundle to a single output file. */
export async function buildDenoModule(
  directory: URL,
  entry: string,
  outFile: string,
  options?: {
    readonly alias?: Record<string, string>;
    readonly external?: readonly (string | RegExp)[];
  },
): Promise<void> {
  const config = denoConfig(directory);
  const outPath = fileURLToPath(new URL(outFile, directory));
  const extraExternal = options?.external ?? [];
  await build({
    ...config,
    configFile: false,
    resolve: {
      conditions: ["deno", "node", "import", "module", "default"],
      ...(options?.alias ? { alias: options.alias } : {}),
    },
    build: {
      ...config.build,
      outDir: dirname(outPath),
      emptyOutDir: false,
      rolldownOptions: {
        preserveEntrySignatures: "strict",
        input: { entry: fileURLToPath(new URL(entry, directory)) },
        external: (id: string) => isExternal(id, extraExternal),
        output: {
          format: "es",
          entryFileNames: basename(outPath),
          codeSplitting: false,
        },
      },
    },
  });
}

/** Build a self-contained Node/VS Code CJS bundle to a single output file. */
export async function buildNodeCjsModule(
  directory: URL,
  entry: string,
  outFile: string,
  options?: { readonly external?: readonly (string | RegExp)[]; readonly minify?: boolean },
): Promise<void> {
  const config = nodeCjsConfig(directory, entry, outFile, options);
  await build({
    ...config,
    configFile: false,
  });
}
