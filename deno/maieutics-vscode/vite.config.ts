import {
  assetOutput,
  browserConfig,
  buildModule,
  buildNodeCjsModule,
  nodeCjsConfig,
} from "../vite.ts";
import type { ConfigEnv, UserConfig } from "vite";

const directory = new URL("./", import.meta.url);
const extensionExternal = ["vscode"] as const;

export default ({ mode }: ConfigEnv): UserConfig => {
  if (mode === "extension") {
    return nodeCjsConfig(directory, "./extension.ts", "./dist/extension.js", {
      external: extensionExternal,
      minify: false,
    });
  }

  if (mode === "test") {
    return nodeCjsConfig(
      directory,
      "./test/extensionHost/main.ts",
      "./dist/test/extensionHost.cjs",
      {
        external: extensionExternal,
        minify: false,
      },
    );
  }

  const config = browserConfig(directory);
  return {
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
        await buildModule(
          directory,
          "webview/pluginSettings.ts",
          "pluginSettings",
          "dist/webview",
        );
        await buildModule(
          directory,
          "../maieutics-output-client/componentWorker.ts",
          "component-worker",
          "dist/webview",
        );
        await buildNodeCjsModule(directory, "./extension.ts", "./dist/extension.js", {
          external: extensionExternal,
          minify: true,
        });
      },
    },
  };
};
