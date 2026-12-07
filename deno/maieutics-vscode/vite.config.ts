import { assetOutput, browserConfig } from "../vite.ts";
import type { UserConfig } from "vite";

const config = browserConfig(new URL("./", import.meta.url));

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
} satisfies UserConfig;
