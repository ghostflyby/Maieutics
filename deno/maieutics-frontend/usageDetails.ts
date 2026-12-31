import type { ContextUsage, UsageSummary } from "./frontendProtocol.ts";
import { compactTokens, formatCost } from "./usage.ts";

/** One labelled value in the conversation usage details. */
export interface UsageDetailRow {
  id: string;
  label: string;
  value: string;
  available: boolean;
  estimated?: boolean;
}

/** Context occupancy and cumulative session usage for one conversation. */
export interface UsageDetails {
  sessionId: string;
  context: readonly UsageDetailRow[];
  session: readonly UsageDetailRow[];
}

/** Inputs for the shared conversation usage projection. */
export interface ConversationUsageInput {
  sessionId: string;
  context?: ContextUsage | null;
  usage?: UsageSummary | null;
}

/** Compact composer indicator plus its full-count description. */
export interface ContextUsageIndicator {
  text: string;
  title: string;
}

/** A native quick-pick entry carrying one usage detail. */
export interface UsagePickerItem {
  label: string;
  description?: string;
  detail?: string;
}

function validCount(value: unknown): value is number {
  return typeof value === "number" && Number.isFinite(value) && value >= 0;
}

function formatTokenCount(value: number): string {
  const [whole, fraction] = String(value).split(".");
  const grouped = whole.replace(/\B(?=(\d{3})+(?!\d))/g, ",");
  return fraction === undefined ? grouped : `${grouped}.${fraction}`;
}

function formatPercent(ratio: number): string {
  const percent = Math.round(ratio * 1000) / 10;
  return `${Number.isInteger(percent) ? percent : percent.toFixed(1)}%`;
}

/** Builds the compact composer indicator, or undefined without context data. */
export function contextUsageIndicator(
  context: ContextUsage | null | undefined,
  localize?: (used: string, capacity?: string, percent?: number) => ContextUsageIndicator,
): ContextUsageIndicator | undefined {
  if (!context || !validCount(context.usedTokens)) return undefined;
  const used = context.usedTokens;
  const capacity = validCount(context.capacityTokens) && context.capacityTokens > 0
    ? context.capacityTokens
    : undefined;
  if (capacity === undefined) {
    if (localize) return localize(compactTokens(used));
    return {
      text: `${compactTokens(used)} tokens`,
      title: `Current context: ${formatTokenCount(used)} tokens (capacity unavailable)`,
    };
  }
  const ratio = validCount(context.ratio) ? context.ratio : used / capacity;
  if (localize) {
    return localize(compactTokens(used), compactTokens(capacity), Math.round(ratio * 100));
  }
  const percent = formatPercent(ratio);
  return {
    text: `${compactTokens(used)} / ${compactTokens(capacity)} (${percent})`,
    title: `Current context: ${formatTokenCount(used)} / ${
      formatTokenCount(capacity)
    } tokens (${percent})`,
  };
}

/** Projects context and session usage without folding cache or reasoning counts into totals. */
export function usageDetails(input: ConversationUsageInput): UsageDetails {
  const context = input.context;
  const usage = input.usage;
  const contextAvailable = context != null && validCount(context.usedTokens);
  let contextValue = "Unavailable";
  if (contextAvailable) {
    const capacity = validCount(context.capacityTokens) && context.capacityTokens > 0
      ? context.capacityTokens
      : undefined;
    if (capacity === undefined) {
      contextValue = `${formatTokenCount(context.usedTokens)} tokens (capacity unavailable)`;
    } else {
      const ratio = validCount(context.ratio) ? context.ratio : context.usedTokens / capacity;
      contextValue = `${formatTokenCount(context.usedTokens)} / ${
        formatTokenCount(capacity)
      } tokens (${formatPercent(ratio)})`;
    }
  }

  const counter = (id: string, label: string, value: number | undefined): UsageDetailRow => {
    const count = usage != null && validCount(value) ? value : undefined;
    return {
      id,
      label,
      value: count !== undefined
        ? formatTokenCount(count)
        : usage == null
        ? "Unavailable"
        : "Not reported",
      available: count !== undefined,
    };
  };
  const cost = usage != null && validCount(usage.estimatedCostUsd)
    ? usage.estimatedCostUsd
    : undefined;
  const costRow: UsageDetailRow = {
    id: "session.estimatedCostUsd",
    label: "Estimated cost",
    value: cost !== undefined
      ? `~$${formatCost(cost)} (estimated)`
      : usage == null
      ? "Unavailable"
      : "Not reported",
    available: cost !== undefined,
    ...(cost !== undefined ? { estimated: true } : {}),
  };

  return {
    sessionId: input.sessionId,
    context: [{
      id: "context.current",
      label: "Current context",
      value: contextValue,
      available: contextAvailable,
    }],
    session: [
      counter("session.inputTokens", "Input tokens", usage?.inputTokens),
      counter("session.outputTokens", "Output tokens", usage?.outputTokens),
      counter("session.cachedInputTokens", "Cache reads", usage?.cachedInputTokens),
      counter(
        "session.cacheCreationInputTokens",
        "Cache writes",
        usage?.cacheCreationInputTokens,
      ),
      counter("session.reasoningTokens", "Reasoning tokens", usage?.reasoningTokens),
      costRow,
    ],
  };
}

/** Formats the same projection for the conversation-usage palette command. */
export function usagePickerItems(details: UsageDetails): UsagePickerItem[] {
  const items: UsagePickerItem[] = [{
    label: "Session",
    description: details.sessionId,
  }];
  const add = (row: UsageDetailRow) => {
    items.push({
      label: `${row.label}: ${row.value}`,
      ...(row.available ? {} : { description: "Unavailable" }),
    });
  };
  for (const row of details.context) add(row);
  for (const row of details.session) add(row);
  return items;
}
