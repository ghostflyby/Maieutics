/**
 * The `.maieuticsnb` portable interaction snapshot format (version 1).
 *
 * The notebook file is frontend-owned: saving and loading never touches the
 * live server session (invariant 13). The codec is tolerant on read — missing
 * optional fields degrade, and unknown fields are ignored (they do not
 * survive a round trip; forward-compatible data must become explicit fields,
 * as `CellSnapshot.turn` and `OutputSnapshot.subagents` did) — and strict
 * enough that a foreign document is rejected with a typed error instead of
 * silently corrupting a user's notebook.
 */

import type {
  ContinuationSnapshot,
  ReasoningSummaryView,
  SubagentSnapshotView,
} from "./turnView.ts";
import type { ModelIdentity, UsageSummary } from "./frontendProtocol.ts";
import type { TranscriptMessage } from "./frontendProtocol.ts";
import { readStructuredInput, type StructuredInput } from "./frontendInput.ts";
import {
  MaximumDisplayTools,
  MaximumTimelineCharacters,
  MaximumTimelineEntries,
  type TimelineEntry,
} from "./turnTimeline.ts";

export const NotebookKind = "maieutics-notebook";
export const NotebookVersion = 1;

/** The per-cell turn binding: the run a committed cell created and the text
 * that was submitted, so stale detection needs no server round trip. */
export interface TurnBinding {
  runId: string;
  input: string;
}

export interface OutputSnapshot {
  runId?: string;
  input?: string;
  model?: ModelIdentity;
  usage?: UsageSummary;
  /** Final assistant markdown, when the turn produced text. */
  text?: string;
  /** First-appearance order of model messages, summaries, tools and child runs. */
  timeline?: TimelineEntry[];
  timelineTruncated?: boolean;
  reasoning?: ReasoningSummaryView[];
  truncated?: boolean;
  error?: { code: string; message: string };
  /** Tool activity summaries in call order. */
  tools?: ToolSnapshot[];
  /** REPL rich displays in first-appearance order. */
  repl?: ReplDisplaySnapshot[];
  /** Folded subagent child reports (ADR 0030): display data only — the
   * child transcript itself is never persisted ("carry reports, never live
   * child state"). */
  subagents?: SubagentSnapshotView[];
  subagentsOverflow?: boolean;
  /** TurnStop verification continuations recorded during the run. */
  continuations?: ContinuationSnapshot[];
}

export interface ReplDisplaySnapshot {
  displayId: string;
  /** Mime bundle: mime -> payload (string or structured value). */
  data: Record<string, unknown>;
}

export interface ToolSnapshot {
  tool: string;
  status: "running" | "ok" | "error";
  argsSummary?: string;
  durationMs?: number;
  arguments?: unknown;
  result?: unknown;
  progress?: string;
  detailsTruncated?: boolean;
  note?: string;
  /** Bounded unified diff captured from a structured edit-tool result;
   * optional so older snapshots keep loading. */
  diff?: ToolDiffSnapshot;
}

/** The persisted edit diff of a tool snapshot (already capped when written). */
export interface ToolDiffSnapshot {
  unified: string;
  additions: number;
  deletions: number;
  truncated: boolean;
}

export interface CellSnapshot {
  kind: "agent" | "markdown";
  text: string;
  output?: OutputSnapshot;
  /** The turn binding of a committed cell; survives clear-output, so the
   * commit frontier never depends on outputs being present. */
  turn?: TurnBinding;
  /** Passive committed input and expanded messages retained by explicit history export. */
  recorded?: { authoredInput?: StructuredInput; messages: TranscriptMessage[] };
}

export interface MaieuticsNotebook {
  maieutics: typeof NotebookKind;
  version: number;
  session?: { serverSessionId?: string };
  cells: CellSnapshot[];
}

/** Typed decode failure for documents that are not Maieutics notebooks. */
export class NotebookFormatError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "NotebookFormatError";
  }
}

export function emptyNotebook(): MaieuticsNotebook {
  return {
    maieutics: NotebookKind,
    version: NotebookVersion,
    cells: [{ kind: "agent", text: "" }],
  };
}

export function parseNotebook(bytes: Uint8Array): MaieuticsNotebook {
  let document: unknown;
  try {
    document = JSON.parse(new TextDecoder().decode(bytes));
  } catch (error) {
    throw new NotebookFormatError(
      `The notebook is not valid JSON: ${(error as Error).message}`,
    );
  }
  if (typeof document !== "object" || document === null) {
    throw new NotebookFormatError("The notebook must be a JSON object.");
  }
  const record = document as Record<string, unknown>;
  if (record.maieutics !== NotebookKind) {
    throw new NotebookFormatError(
      `The document is not a ${NotebookKind} snapshot.`,
    );
  }
  const version = typeof record.version === "number" ? record.version : 0;
  if (version > NotebookVersion) {
    throw new NotebookFormatError(
      `The notebook was written by a newer version (${version} > ${NotebookVersion}).`,
    );
  }
  const cells = Array.isArray(record.cells) ? record.cells : [];
  return {
    maieutics: NotebookKind,
    version: NotebookVersion,
    session: isRecord(record.session) && typeof record.session.serverSessionId === "string"
      ? { serverSessionId: record.session.serverSessionId }
      : undefined,
    cells: cells.map(parseCell),
  };
}

export function serializeNotebook(notebook: MaieuticsNotebook): Uint8Array {
  return new TextEncoder().encode(
    `${
      JSON.stringify(
        {
          ...notebook,
          cells: notebook.cells.map((cell) =>
            cell.output ? { ...cell, output: freezeOutputDisplays(cell.output) } : cell
          ),
        },
        null,
        2,
      )
    }\n`,
  );
}

/** Executable Vue sources are live-only and never replay from notebook snapshots. */
export const VueOutputMime = "application/vnd.maieutics.vue+json";

/** New form snapshots are data-only and never reattach to a model on file open. */
export const FormOutputMime = "application/vnd.maieutics.form+json";
/** Historical input marker, decoded as frozen data only. */
export const NativeViewMime = "application/vnd.maieutics.view+json";

/** Freeze output data before persistence, including inputs from retired renderer versions. */
export function freezeOutputDisplays(output: OutputSnapshot): OutputSnapshot {
  if (output.repl === undefined) return output;
  let changed = false;
  const repl = output.repl.map((display) => {
    const data = frozenDisplayData(display.data);
    if (JSON.stringify(data) === JSON.stringify(display.data)) return display;
    changed = true;
    return { ...display, data };
  });
  return changed ? { ...output, repl } : output;
}

function parseCell(value: unknown): CellSnapshot {
  const record = isRecord(value) ? value : {};
  const text = typeof record.text === "string" ? record.text : "";
  const kind = record.kind === "markdown" ? "markdown" : "agent";
  const output = isRecord(record.output) ? parseOutput(record.output) : undefined;
  const turn = isRecord(record.turn) && typeof record.turn.runId === "string" &&
      typeof record.turn.input === "string"
    ? { runId: record.turn.runId, input: record.turn.input }
    : undefined;
  const recorded = parseRecorded(record.recorded);
  return { kind, text, output, turn, ...(recorded ? { recorded } : {}) };
}

function parseRecorded(value: unknown): CellSnapshot["recorded"] {
  if (!isRecord(value) || !Array.isArray(value.messages)) return undefined;
  const messages = value.messages.filter(isRecord).map((message): TranscriptMessage => ({
    role: typeof message.role === "string" ? message.role : "unknown",
    parts: Array.isArray(message.parts)
      ? message.parts.filter(isRecord).map((part) => ({
        kind: part.kind === "text" || part.kind === "data" || part.kind === "tool_call" ||
            part.kind === "tool_result"
          ? part.kind
          : "unknown",
        ...(typeof part.text === "string" ? { text: part.text } : {}),
        ...(typeof part.name === "string" ? { name: part.name } : {}),
        ...(typeof part.callId === "string" ? { callId: part.callId } : {}),
        ...("value" in part ? { value: part.value } : {}),
        ...(typeof part.note === "string" && part.note.length > 0 ? { note: part.note } : {}),
      }))
      : [],
    ...(typeof message.continuationAttempt === "number" &&
        Number.isInteger(message.continuationAttempt) && message.continuationAttempt > 0
      ? { continuationAttempt: message.continuationAttempt }
      : {}),
    ...(typeof message.continuationMax === "number" &&
        Number.isInteger(message.continuationMax) && message.continuationMax > 0
      ? { continuationMax: message.continuationMax }
      : {}),
    ...(typeof message.continuationReason === "string" && message.continuationReason.length > 0
      ? { continuationReason: message.continuationReason }
      : {}),
  }));
  let authoredInput: StructuredInput | undefined;
  if (value.authoredInput) {
    try {
      authoredInput = readStructuredInput(value.authoredInput);
    } catch { /* Historical or future context formats still retain the recorded messages. */ }
  }
  return { messages, ...(authoredInput ? { authoredInput } : {}) };
}

function parseOutput(value: Record<string, unknown>): OutputSnapshot {
  const tools = Array.isArray(value.tools)
    ? value.tools.slice(0, MaximumDisplayTools).filter(isRecord).map(parseTool)
    : undefined;
  const repl = Array.isArray(value.repl)
    ? value.repl.filter(isRecord).map((display) => ({
      displayId: typeof display.displayId === "string" ? display.displayId : "",
      data: frozenDisplayData(display.data),
    }))
    : undefined;
  const subagents = Array.isArray(value.subagents)
    ? value.subagents.filter(isRecord).map(parseSubagent)
    : undefined;
  const timeline = Array.isArray(value.timeline) ? parseTimeline(value.timeline) : undefined;
  const continuations = Array.isArray(value.continuations)
    ? value.continuations.slice(0, 32).filter(isRecord).map((entry): ContinuationSnapshot => {
      const attempt = typeof entry.attempt === "number" && Number.isFinite(entry.attempt)
        ? Math.max(1, Math.trunc(entry.attempt))
        : 1;
      const maximum = typeof entry.maxContinuations === "number" &&
          Number.isFinite(entry.maxContinuations)
        ? Math.max(attempt, Math.trunc(entry.maxContinuations))
        : attempt;
      return {
        attempt,
        maxContinuations: maximum,
        ...(typeof entry.feedback === "string" && entry.feedback.length > 0
          ? { feedback: entry.feedback }
          : {}),
        ...(typeof entry.reason === "string" && entry.reason.length > 0
          ? { reason: entry.reason }
          : {}),
      };
    })
    : undefined;
  return {
    ...(typeof value.runId === "string" ? { runId: value.runId } : {}),
    ...(typeof value.input === "string" ? { input: value.input } : {}),
    ...(isRecord(value.model) && typeof value.model.profileId === "string" &&
        typeof value.model.provider === "string" && typeof value.model.model === "string"
      ? {
        model: {
          profileId: value.model.profileId,
          provider: value.model.provider,
          model: value.model.model,
        },
      }
      : {}),
    ...(isRecord(value.usage) && typeof value.usage.inputTokens === "number" &&
        typeof value.usage.outputTokens === "number"
      ? {
        usage: {
          inputTokens: value.usage.inputTokens,
          outputTokens: value.usage.outputTokens,
          ...(typeof value.usage.totalTokens === "number"
            ? { totalTokens: value.usage.totalTokens }
            : {}),
          ...(typeof value.usage.cachedInputTokens === "number"
            ? { cachedInputTokens: value.usage.cachedInputTokens }
            : {}),
          ...(typeof value.usage.cacheCreationInputTokens === "number"
            ? { cacheCreationInputTokens: value.usage.cacheCreationInputTokens }
            : {}),
          ...(typeof value.usage.reasoningTokens === "number"
            ? { reasoningTokens: value.usage.reasoningTokens }
            : {}),
          ...(typeof value.usage.estimatedCostUsd === "number"
            ? { estimatedCostUsd: value.usage.estimatedCostUsd }
            : {}),
        },
      }
      : {}),
    text: typeof value.text === "string" ? value.text : undefined,
    ...(timeline === undefined ? {} : { timeline: timeline.entries }),
    ...(value.timelineTruncated === true || timeline?.truncated ||
        (Array.isArray(value.tools) && value.tools.length > MaximumDisplayTools)
      ? { timelineTruncated: true }
      : {}),
    ...(Array.isArray(value.reasoning) ? { reasoning: parseReasoning(value.reasoning) } : {}),
    truncated: typeof value.truncated === "boolean" ? value.truncated : undefined,
    error: isRecord(value.error) && typeof value.error.code === "string"
      ? {
        code: value.error.code,
        message: typeof value.error.message === "string" ? value.error.message : "",
      }
      : undefined,
    tools,
    repl,
    subagents,
    ...(value.subagentsOverflow === true ? { subagentsOverflow: true } : {}),
    ...(continuations === undefined ? {} : { continuations }),
  };
}

/** One folded subagent child report; malformed entries degrade field by
 * field (an unknown status reads as running, matching the live mark). */
function parseSubagent(value: Record<string, unknown>): SubagentSnapshotView {
  const status = SubagentStatuses.has(value.status as string)
    ? value.status as SubagentSnapshotView["status"]
    : "running";
  return {
    status,
    ...(Array.isArray(value.reasoning) ? { reasoning: parseReasoning(value.reasoning) } : {}),
    text: typeof value.text === "string" ? value.text : "",
    tools: Array.isArray(value.tools)
      ? value.tools.slice(0, MaximumDisplayTools).filter(isRecord).map(parseTool)
      : [],
    ...(value.truncated === true ||
        (Array.isArray(value.tools) && value.tools.length > MaximumDisplayTools)
      ? { truncated: true }
      : {}),
    ...(typeof value.code === "string" ? { code: value.code } : {}),
  };
}

function parseTool(tool: Record<string, unknown>): ToolSnapshot {
  const diff = tool.diff;
  return {
    tool: typeof tool.tool === "string" ? tool.tool : "unknown",
    status: tool.status === "error" ? "error" : tool.status === "running" ? "running" : "ok",
    ...(typeof tool.argsSummary === "string" ? { argsSummary: tool.argsSummary } : {}),
    ...(typeof tool.durationMs === "number" ? { durationMs: tool.durationMs } : {}),
    ...(tool.arguments === undefined ? {} : { arguments: tool.arguments }),
    ...(tool.result === undefined ? {} : { result: tool.result }),
    ...(typeof tool.progress === "string" ? { progress: tool.progress } : {}),
    ...(tool.detailsTruncated === true ? { detailsTruncated: true } : {}),
    ...(typeof tool.note === "string" && tool.note.length > 0 ? { note: tool.note } : {}),
    ...(isRecord(diff) && typeof diff.unified === "string" &&
        typeof diff.additions === "number" && typeof diff.deletions === "number"
      ? {
        diff: {
          unified: diff.unified,
          additions: diff.additions,
          deletions: diff.deletions,
          truncated: diff.truncated === true,
        },
      }
      : {}),
  };
}

/** Additive v1 field: old snapshots retain the category-based fallback. */
function parseTimeline(value: unknown[]): { entries: TimelineEntry[]; truncated: boolean } {
  const entries: TimelineEntry[] = [];
  let truncated = value.length > MaximumTimelineEntries;
  let room = MaximumTimelineCharacters;
  for (const entry of value.slice(0, MaximumTimelineEntries)) {
    if (!isRecord(entry)) continue;
    if ((entry.kind === "text" || entry.kind === "runtime") && typeof entry.text === "string") {
      const text = entry.text.slice(0, room);
      truncated ||= text.length < entry.text.length;
      room -= text.length;
      if (entry.kind === "runtime") {
        entries.push({ kind: "runtime", text });
        continue;
      }
      entries.push({
        kind: "text",
        messageId: typeof entry.messageId === "string" ? entry.messageId : "",
        text,
      });
    } else if (entry.kind === "reasoning" && typeof entry.messageId === "string") {
      entries.push({ kind: "reasoning", messageId: entry.messageId });
    } else if (
      (entry.kind === "tool" || entry.kind === "subagent") &&
      typeof entry.index === "number" && Number.isSafeInteger(entry.index) && entry.index >= 0
    ) {
      entries.push({ kind: entry.kind, index: entry.index });
    }
  }
  return { entries, truncated };
}

const SubagentStatuses: Set<string> = new Set(["running", "ok", "failed", "cancelled"]);

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** Optional additive snapshot member: old files load and malformed summaries are ignored. */
function parseReasoning(value: unknown): ReasoningSummaryView[] | undefined {
  if (!Array.isArray(value)) return undefined;
  let room = 20_000;
  return value.filter(isRecord)
    .filter((entry) => typeof entry.messageId === "string" && typeof entry.text === "string")
    .slice(0, 64)
    .map((entry) => {
      const text = (entry.text as string).slice(0, room);
      room -= text.length;
      return { messageId: entry.messageId as string, text };
    }).filter((entry) => entry.text.length > 0);
}

/** Executable Vue sources never gain authority from an untrusted notebook file. */
function frozenDisplayData(value: unknown): Record<string, unknown> {
  const data = isRecord(value) ? { ...value } : {};
  delete data[VueOutputMime];
  const legacy = data[NativeViewMime];
  if (isRecord(legacy)) {
    delete data[NativeViewMime];
    if (!(FormOutputMime in data) && legacy.viewFamily === "maieutics/form") {
      data[FormOutputMime] = {
        version: 1,
        modelId: legacy.modelId,
        state: legacy.state,
        snapshot: true,
      };
    } else if (!("application/json" in data)) {
      data["application/json"] = { retiredView: legacy.viewFamily, state: legacy.state };
    }
  }
  const form = data[FormOutputMime];
  if (isRecord(form)) {
    // Whitelist data fields rather than carrying executable legacy properties forward.
    data[FormOutputMime] = {
      version: form.version,
      modelId: form.modelId,
      state: form.state,
      snapshot: true,
    };
  }
  if ("application/vnd.jupyter.widget-view+json" in data) {
    delete data["application/vnd.jupyter.widget-view+json"];
    data["text/plain"] ??= "Legacy widget output (renderer retired).";
  }
  return data;
}
