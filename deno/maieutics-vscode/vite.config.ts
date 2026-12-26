import { assetOutput, browserConfig, buildModule } from "../vite.ts";
import type { UserConfig } from "vite";

const directory = new URL("./", import.meta.url);
const config = browserConfig(directory);

export default {
  ...config,
  build: {
    ...config.build,
    outDir: "dist/webview",
    rolldownOptions: {
      input: {
        webview: "webview/conversation.ts",
        conversation: "../maieutics-ui/styles.css",
        conversationTheme: "webview/theme.css",
        conversationOutput: "webview/output.css",
      },
      output: { ...assetOutput, entryFileNames: "conversation.js" },
    },
  },
  builder: {
    async buildApp(builder) {
      await builder.build(builder.environments.client);
      await buildModule(directory, "webview/sessions.ts", "sessions", "dist/webview");
      await buildModule(directory, "webview/providers.ts", "providers", "dist/webview");
      await buildModule(directory, "webview/pluginSettings.ts", "pluginSettings", "dist/webview");
      await buildModule(
        directory,
        "../maieutics-output-client/componentWorker.ts",
        "component-worker",
        "dist/webview",
      );
    },
  },
} satisfies UserConfig;
