import { assertEquals } from "@std/assert";
import type { SystemPromptContext } from "@maieutics/plugin-sdk";
import { instructions } from "./mod.ts";

const runInstructions = instructions as (
  context: SystemPromptContext,
) => Promise<{ name: string; content: string }[]>;

function context(outputTarget: SystemPromptContext["outputTarget"]): SystemPromptContext {
  return {
    workspaceRoot: null,
    runKind: "root",
    outputTarget,
    tools: [],
    mcpServers: [],
    capabilities: [],
    options: {},
  };
}

Deno.test("output-target emits the consumer capabilities and omits a missing target", async () => {
  assertEquals(await runInstructions(context(null)), []);

  const human = await runInstructions(context({
    kind: "human",
    media: { text: true, structured: false, image: true, document: false },
  }));
  const humanEntry = human[0];
  assertEquals(humanEntry?.name, "output-target");
  assertEquals(humanEntry?.content.includes("Target: human."), true);
  assertEquals(humanEntry?.content.includes("Structured data: not supported."), true);
  assertEquals(humanEntry?.content.includes("Images: supported."), true);
  assertEquals(humanEntry?.content.includes("Documents: not supported."), true);

  const parent = await runInstructions(context({
    kind: "parentAgent",
    media: { text: true, structured: true, image: false, document: true },
  }));
  assertEquals(parent[0]?.content.includes("Target: parent agent model."), true);
  assertEquals(parent[0]?.content.includes("Structured data: supported."), true);
  assertEquals(parent[0]?.content.includes("Documents: supported."), true);
});
