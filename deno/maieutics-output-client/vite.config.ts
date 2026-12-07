import { buildModule, moduleConfig } from "../vite.ts";
import type { ConfigEnv, UserConfig } from "vite";

const directory = new URL("./", import.meta.url);

export default ({ mode }: ConfigEnv): UserConfig => {
  if (mode === "form-host") return moduleConfig(directory, "formActorHost.ts", "formActorHost");
  return {
    ...moduleConfig(directory, "mod.ts", "outputClient", { emptyOutDir: true }),
    builder: {
      async buildApp(builder) {
        await builder.build(builder.environments.client);
        await buildModule(directory, "formActorHost.ts", "formActorHost");
      },
    },
  };
};
