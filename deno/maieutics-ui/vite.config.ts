import { assetOutput, browserConfig, buildModule } from "../vite.ts";

const directory = new URL("./", import.meta.url);
const config = browserConfig(directory);

export default {
  ...config,
  build: {
    ...config.build,
    rolldownOptions: {
      input: { page: "index.html", styles: "styles.css", demo: "demo.css" },
      output: { ...assetOutput, entryFileNames: "demo.js" },
    },
  },
  builder: {
    async buildApp(builder) {
      await builder.build(builder.environments.client);
      await buildModule(directory, "mod.ts", "conversation");
    },
  },
} satisfies import("vite").UserConfig;
