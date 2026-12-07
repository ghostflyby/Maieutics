import { assetOutput, browserConfig, buildModule } from "../vite.ts";

const directory = new URL("./", import.meta.url);
const config = browserConfig(directory);

export default {
  ...config,
  base: "/ui/",
  build: {
    ...config.build,
    rolldownOptions: {
      input: {
        app: "index.html",
        conversation: "conversation.css",
        styles: "styles.css",
        output: "output.css",
      },
      output: assetOutput,
    },
  },
  builder: {
    async buildApp(builder) {
      await builder.build(builder.environments.client);
      await buildModule(directory, "mod.ts", "components");
      await buildModule(directory, "componentWorker.ts", "component-worker");
    },
  },
} satisfies import("vite").UserConfig;
