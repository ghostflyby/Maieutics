import { assertEquals } from "@std/assert";
import { contextUsageIndicator, usageDetails, usagePickerItems } from "./usageDetails.ts";

const sessionId = "a".repeat(32);

Deno.test("context indicator shows tokens and percentage only with a known capacity", () => {
  assertEquals(
    contextUsageIndicator({ usedTokens: 12_300, capacityTokens: 128_000, retainedTurns: 2 }),
    {
      text: "12.3k / 128.0k (9.6%)",
      title: "Current context: 12,300 / 128,000 tokens (9.6%)",
    },
  );
  const unknown = contextUsageIndicator({ usedTokens: 0, retainedTurns: 0 });
  assertEquals(unknown?.text, "0 tokens");
  assertEquals(unknown?.title, "Current context: 0 tokens (capacity unavailable)");
  assertEquals(contextUsageIndicator(null), undefined);
});

Deno.test("usage details keep provider accounting boundaries and distinct zeroes", () => {
  const details = usageDetails({
    sessionId,
    context: { usedTokens: 100, capacityTokens: 1_000, ratio: 0.1, retainedTurns: 1 },
    usage: {
      inputTokens: 1_200,
      outputTokens: 340,
      cachedInputTokens: 900,
      cacheCreationInputTokens: 0,
      reasoningTokens: 0,
      estimatedCostUsd: 0,
    },
  });
  assertEquals(details.sessionId, sessionId);
  assertEquals(details.context, [{
    id: "context.current",
    label: "Current context",
    value: "100 / 1,000 tokens (10%)",
    available: true,
  }]);
  assertEquals(details.session.map(({ id, value, available }) => ({ id, value, available })), [
    { id: "session.inputTokens", value: "1,200", available: true },
    { id: "session.outputTokens", value: "340", available: true },
    { id: "session.cachedInputTokens", value: "900", available: true },
    { id: "session.cacheCreationInputTokens", value: "0", available: true },
    { id: "session.reasoningTokens", value: "0", available: true },
    { id: "session.estimatedCostUsd", value: "~$0 (estimated)", available: true },
  ]);
  assertEquals(
    usagePickerItems(details).map((item) => item.label),
    [
      "Session",
      "Current context: 100 / 1,000 tokens (10%)",
      "Input tokens: 1,200",
      "Output tokens: 340",
      "Cache reads: 900",
      "Cache writes: 0",
      "Reasoning tokens: 0",
      "Estimated cost: ~$0 (estimated)",
    ],
  );
});

Deno.test("usage details distinguish unavailable data from unreported optional counters", () => {
  const missing = usageDetails({ sessionId });
  assertEquals(missing.context[0], {
    id: "context.current",
    label: "Current context",
    value: "Unavailable",
    available: false,
  });
  assertEquals(
    missing.session.map(({ value, available }) => ({ value, available })),
    Array.from({ length: 6 }, () => ({ value: "Unavailable", available: false })),
  );

  const partial = usageDetails({
    sessionId,
    context: { usedTokens: 50, retainedTurns: 0 },
    usage: { inputTokens: 0, outputTokens: 0 },
  });
  assertEquals(partial.context[0].value, "50 tokens (capacity unavailable)");
  assertEquals(
    partial.session.map(({ value, available }) => ({ value, available })),
    [
      { value: "0", available: true },
      { value: "0", available: true },
      { value: "Not reported", available: false },
      { value: "Not reported", available: false },
      { value: "Not reported", available: false },
      { value: "Not reported", available: false },
    ],
  );
});
