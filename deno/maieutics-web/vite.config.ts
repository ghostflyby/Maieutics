import { assetOutput, browserConfig, buildModule } from "../vite.ts";

const directory = new URL("./", import.meta.url);
const config = browserConfig(directory);

export default ({ mode }: import("vite").ConfigEnv) => ({
  ...config,
  base: "/ui/",
  build: {
    ...config.build,
    rolldownOptions: {
      preserveEntrySignatures: "strict",
      input: {
        ...(mode === "components" ? { components: "mod.ts" } : {}),
        app: "index.html",
        conversation: "conversation.css",
        styles: "styles.css",
        output: "output.css",
      },
      output: { ...assetOutput, chunkFileNames: "shared-[hash].js" },
    },
  },
  builder: {
    async buildApp(builder) {
      await builder.build(builder.environments.client);
      await buildModule(
        directory,
        "../maieutics-output-client/componentWorker.ts",
        "component-worker",
      );
    },
  },
} satisfies import("vite").UserConfig);
