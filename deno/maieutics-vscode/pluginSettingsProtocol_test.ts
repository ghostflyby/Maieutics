import { assertEquals } from "@std/assert";
import { readPluginSettingsRpcRequest } from "./pluginSettingsProtocol.ts";

Deno.test("readPluginSettingsRpcRequest accepts valid methods and rejects stale generations", () => {
  const request = readPluginSettingsRpcRequest(
    {
      version: 1,
      generation: "gen-1",
      id: "r1",
      method: "savePluginSettings",
      params: { pluginId: "plugin", settings: { mode: "fast" } },
    },
    "gen-1",
  );
  assertEquals(request?.id, "r1");
  assertEquals(request?.method, "savePluginSettings");
  assertEquals(request?.params?.pluginId, "plugin");
  assertEquals(
    readPluginSettingsRpcRequest(
      { version: 1, generation: "stale", id: "r1", method: "loadPlugins" },
      "gen-1",
    ),
    undefined,
  );
  assertEquals(
    readPluginSettingsRpcRequest(
      { version: 1, generation: "gen-1", id: "r1", method: "execShell" },
      "gen-1",
    ),
    undefined,
  );
});
