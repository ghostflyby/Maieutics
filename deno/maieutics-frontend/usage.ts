import type { UsageSummary } from "./frontendProtocol.ts";

/** Host-supplied wording for the compact usage indicators; English defaults keep the
 * shared shape usable without a localization table. */
export interface UsageLabels {
  /** Renders the input and output token counts, for example "900↑ 1.2k↓". */
  tokens(input: string, output: string): string;
  /** Renders the cached-input subset, when the provider reported one. */
  cache?(cached: string): string;
  /** Renders the display-only cost estimate. */
  cost?(usd: string): string;
}

/** One compact usage indicator: display text plus its full-count description. */
export interface UsageIndicator {
  text: string;
  title: string;
}

const defaults: UsageLabels = {
  tokens: (input, output) => `${input}↑ ${output}↓`,
  cache: (cached) => `cache ${cached}`,
  cost: (usd) => `~$${usd}`,
};

/** Compacts a token count the way every frontend header shows it. */
export function compactTokens(value: number): string {
  if (!Number.isFinite(value) || value < 0) return "";
  if (value < 1_000) return String(value);
  if (value < 1_000_000) return `${(value / 1_000).toFixed(1)}k`;
  return `${(value / 1_000_000).toFixed(1)}M`;
}

/** Formats an estimated cost with more precision for the sub-cent range. */
export function formatCost(usd: number): string {
  if (!Number.isFinite(usd) || usd < 0) return "";
  if (usd === 0) return "0";
  if (usd >= 0.01) return usd.toFixed(2);
  return usd.toFixed(6).replace(/0+$/, "").replace(/\.$/, "");
}

/** Sums two usage reports; absent counters stay absent rather than becoming zero. */
export function addUsage(
  total: UsageSummary | undefined,
  next: UsageSummary | undefined,
): UsageSummary | undefined {
  if (!next) return total;
  if (!total) return next;
  const add = (a?: number, b?: number) =>
    a === undefined && b === undefined ? undefined : (a ?? 0) + (b ?? 0);
  const inputTokens = (total.inputTokens ?? 0) + (next.inputTokens ?? 0);
  const outputTokens = (total.outputTokens ?? 0) + (next.outputTokens ?? 0);
  return {
    inputTokens,
    outputTokens,
    totalTokens: add(total.totalTokens, next.totalTokens),
    cachedInputTokens: add(total.cachedInputTokens, next.cachedInputTokens),
    cacheCreationInputTokens: add(total.cacheCreationInputTokens, next.cacheCreationInputTokens),
    reasoningTokens: add(total.reasoningTokens, next.reasoningTokens),
    estimatedCostUsd: add(total.estimatedCostUsd, next.estimatedCostUsd),
  };
}

function modelText(usage: UsageSummary): string | undefined {
  if (usage.model) {
    return `${usage.model.profileId}: ${usage.model.provider}/${usage.model.model}`;
  }
  if (usage.models?.length) {
    return usage.models.map((model) => `${model.provider}/${model.model}`).join(", ");
  }
  return undefined;
}

/** Builds the compact per-turn or session-total indicator, or undefined without usage. */
export function usageIndicator(
  usage: UsageSummary | undefined,
  labels: Partial<UsageLabels> = {},
): UsageIndicator | undefined {
  if (!usage) return undefined;
  const t: UsageLabels = { ...defaults, ...labels };
  const parts: string[] = [];
  const input = compactTokens(usage.inputTokens);
  const output = compactTokens(usage.outputTokens);
  if (input !== "" || output !== "") parts.push(t.tokens(input, output));
  if (usage.cachedInputTokens !== undefined && t.cache) {
    parts.push(t.cache(compactTokens(usage.cachedInputTokens)));
  }
  if (usage.estimatedCostUsd !== undefined && t.cost) {
    parts.push(t.cost(formatCost(usage.estimatedCostUsd)));
  }
  if (parts.length === 0) return undefined;
  const title = [
    modelText(usage),
    `input ${usage.inputTokens}`,
    `output ${usage.outputTokens}`,
    usage.cachedInputTokens === undefined ? undefined : `cached ${usage.cachedInputTokens}`,
    usage.cacheCreationInputTokens === undefined
      ? undefined
      : `cache write ${usage.cacheCreationInputTokens}`,
    usage.reasoningTokens === undefined ? undefined : `reasoning ${usage.reasoningTokens}`,
    usage.estimatedCostUsd === undefined
      ? undefined
      : `estimated $${formatCost(usage.estimatedCostUsd)}`,
  ].filter((part): part is string => part !== undefined);
  return { text: parts.join(" · "), title: title.join(" · ") };
}
