import { assertEquals } from "@std/assert";
import { readProvidersRpcRequest } from "./providersProtocol.ts";

Deno.test("readProvidersRpcRequest accepts valid method and generation", () => {
  const req = readProvidersRpcRequest(
    {
      version: 1,
      generation: "gen-1",
      id: "r1",
      method: "upsertSource",
      params: { sourceId: "openai", request: { provider: "OpenAI" } },
    },
    "gen-1",
  );
  assertEquals(req?.id, "r1");
  assertEquals(req?.method, "upsertSource");
  assertEquals(req?.params?.sourceId, "openai");

  const batch = readProvidersRpcRequest(
    {
      version: 1,
      generation: "gen-1",
      id: "r2",
      method: "batchUpdateProfiles",
      params: { request: { upserts: [], deletes: [] } },
    },
    "gen-1",
  );
  assertEquals(batch?.method, "batchUpdateProfiles");
});

Deno.test("readProvidersRpcRequest rejects stale generation or unknown method", () => {
  assertEquals(
    readProvidersRpcRequest(
      { version: 1, generation: "stale", id: "r1", method: "loadConfig" },
      "gen-1",
    ),
    undefined,
  );
  assertEquals(
    readProvidersRpcRequest(
      { version: 1, generation: "gen-1", id: "r1", method: "execShell" },
      "gen-1",
    ),
    undefined,
  );
  assertEquals(
    readProvidersRpcRequest(
      { version: 1, generation: "gen-1", id: "", method: "loadConfig" },
      "gen-1",
    ),
    undefined,
  );
});
