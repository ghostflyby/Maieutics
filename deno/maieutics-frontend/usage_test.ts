import { assertEquals } from "@std/assert";
import { addUsage, compactTokens, formatCost, usageIndicator } from "./usage.ts";

Deno.test("usage indicator joins tokens, cache, and cost in compact form", () => {
  const indicator = usageIndicator({
    inputTokens: 1_200,
    outputTokens: 340,
    cachedInputTokens: 900,
    estimatedCostUsd: 0.00042,
  });
  assertEquals(indicator, {
    text: "1.2k↑ 340↓ · cache 900 · ~$0.00042",
    title: "input 1200 · output 340 · cached 900 · estimated $0.00042",
  });
  assertEquals(usageIndicator(undefined), undefined);
  assertEquals(usageIndicator({ inputTokens: 0, outputTokens: 0 })?.text, "0↑ 0↓");
});

Deno.test("usage title carries the model or session model set", () => {
  assertEquals(
    usageIndicator({
      inputTokens: 10,
      outputTokens: 2,
      model: { profileId: "fast", provider: "OpenAI", model: "gpt-4o-mini" },
    })?.title,
    "fast: OpenAI/gpt-4o-mini · input 10 · output 2",
  );
  assertEquals(
    usageIndicator({
      inputTokens: 10,
      outputTokens: 2,
      models: [
        { profileId: "fast", provider: "OpenAI", model: "gpt-4o-mini" },
        { profileId: "local", provider: "Local", model: "unknown" },
      ],
    })?.title,
    "OpenAI/gpt-4o-mini, Local/unknown · input 10 · output 2",
  );
});

Deno.test("usage counters stay absent instead of becoming authoritative zeroes", () => {
  assertEquals(addUsage(undefined, undefined), undefined);
  assertEquals(
    addUsage({ inputTokens: 10, outputTokens: 2 }, { inputTokens: 5, outputTokens: 1 }),
    {
      inputTokens: 15,
      outputTokens: 3,
      totalTokens: undefined,
      cachedInputTokens: undefined,
      cacheCreationInputTokens: undefined,
      reasoningTokens: undefined,
      estimatedCostUsd: undefined,
    },
  );
  assertEquals(
    addUsage({ inputTokens: 1, outputTokens: 1, cachedInputTokens: 4 }, undefined),
    { inputTokens: 1, outputTokens: 1, cachedInputTokens: 4 },
  );
});

Deno.test("compact formatting matches the shared header vocabulary", () => {
  assertEquals(compactTokens(999), "999");
  assertEquals(compactTokens(1_250), "1.3k");
  assertEquals(compactTokens(2_400_000), "2.4M");
  assertEquals(formatCost(0), "0");
  assertEquals(formatCost(0.25), "0.25");
  assertEquals(formatCost(0.00042), "0.00042");
});
