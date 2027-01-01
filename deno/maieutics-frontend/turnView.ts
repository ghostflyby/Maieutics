/**
 * Pure per-run view state machine: folds event frames into a rendered turn.
 * No VSCode or network imports, so the folding behavior is unit-testable and
 * the notebook controller only bridges the result into cell outputs.
 *
 * Text deltas are folded eagerly; the controller decides when to repaint its
 * output (throttling is a rendering concern, not a protocol one — the server
 * forwards every Agent event unsampled).
 */

import type { EventFrame, ModelIdentity, UsageSummary } from "./frontendProtocol.ts";
import { MaximumDisplayTools, type TimelineEntry, TurnTimeline } from "./turnTimeline.ts";

/** Renders compactly: JSON collapsed to one line and truncated for the tool
 * activity line. */
function summarize(value: unknown, limit = 48): string | undefined {
  if (value === undefined || value === null) return undefined;
  let text: string;
  try {
    text = typeof value === "string" ? value : JSON.stringify(value);
  } catch {
    return undefined;
  }
  // Backticks and control characters are stripped: the preview is embedded
  // in a markdown code span, and tool arguments are untrusted model output.
  // deno-lint-ignore no-control-regex -- stripping control characters is the point.
  const oneLine = text.replace(/[\u0000-\u001f\u007f`]+/g, " ").trim();
  if (oneLine.length === 0 || oneLine === "{}") return undefined;
  return oneLine.length <= limit ? oneLine : `${oneLine.slice(0, limit)}…`;
}

export interface ToolEntry {
  version: number;
  callId: string;
  tool: string;
  status: "running" | "ok" | "error";
  /** Compact argument preview captured from tool.started. */
  args?: string;
  /** Latest progress text captured from tool.progress (last wins, so the
   * line stays bounded however chatty the tool is). */
  progress?: string;
  progressDetail?: string;
  /** Structured edit diff captured from tool.finished (workspace edit tools). */
  diff?: EditDiffSummary;
  /** Wall-clock duration measured between the start and finish frames
   * (receipt time, so replayed streams under-report). */
  startedAt?: number;
  durationMs?: number;
  arguments?: unknown;
  result?: unknown;
  detailsTruncated?: boolean;
  /** Sanitized post-invoke transform diagnostic metadata. */
  note?: string;
}

/** A bounded unified diff carried by a structured edit-tool result. */
export interface EditDiffSummary {
  unified: string;
  additions: number;
  deletions: number;
  truncated: boolean;
}

/** Diff body lines rendered per tool; the server already bounds the text,
 * this only caps the visible preview. */
export const MaximumDiffPreviewLines = 40;

/** Bounded body shared by Markdown and passive HTML previews. */
export function diffBodyLines(
  diff: Pick<EditDiffSummary, "unified" | "truncated">,
  truncated: string,
): string[] {
  const body = diff.unified.length > 0 && diff.unified.endsWith("\n")
    ? diff.unified.slice(0, -1).split("\n")
    : diff.unified.split("\n");
  const lines = body.slice(0, MaximumDiffPreviewLines);
  if (body.length > MaximumDiffPreviewLines || diff.truncated) {
    lines.push(truncated);
  }

  return lines;
}

/** Renders one diff as a ```diff fence, capped, with a note when the body
 * was cut (locally or by the server bound). */
export function fencedDiffLines(diff: EditDiffSummary): string[] {
  const lines = diffBodyLines(diff, "… diff preview truncated");
  return ["```diff", ...lines, "```"];
}

/** Formats a `+a −d` change summary; plain text so it stays unambiguous
 * inside a markdown code span. */
function diffStat(diff: EditDiffSummary): string {
  return `+${diff.additions} −${diff.deletions}`;
}

export type TerminalState =
  | { kind: "completed"; truncated: boolean }
  | { kind: "failed"; code: string; message: string }
  | { kind: "missing" };

/** One REPL rich display routed into the run, keyed by display id. */
export interface ReplDisplayEntry {
  displayId: string;
  /** Mime bundle: mime -> payload (string or structured value). */
  data: Record<string, unknown>;
}

/** Identifies one cell output segment (a stable notebook output). */
export type SegmentId =
  | `repl:${string}`
  | `tools:${string}`
  | `subagents:${string}`
  | `reasoning:${string}`
  | `answer:${string}`;

/** Which output segments a frame touched. */
export type SegmentChange = {
  created: SegmentId[];
  updated: SegmentId[];
};

/** Lifecycle status of one folded subagent child run: `cancelled` is the
 * server's `run.failed` with code `cancelled` for a cooperative cancel. */
export type SubagentStatus = "running" | "ok" | "failed" | "cancelled";

/** One folded subagent child run as the snapshot and renderer see it: the
 * report (text) plus its tool timeline. The child transcript itself is never
 * persisted or refetchable — this fold is display data (ADR 0030). */
export interface SubagentSnapshotView {
  status: SubagentStatus;
  text: string;
  reasoning?: ReasoningSummaryView[];
  tools: ToolSnapshotView[];
  truncated?: boolean;
  /** The terminal frame's code for a failed/cancelled child. */
  code?: string;
}

/** View-layer retention bounds. The server already bounds real fan-out
 * (ADR 0030 decision 10: depth cap and per-turn child budget); these caps
 * keep a hostile or buggy frame stream from growing the cell output without
 * bound ("bound retained logs" discipline). */
export const MaximumSubagents = 16;
export const MaximumSubagentTextLength = 20_000;

/** One in-flight subagent child view inside the parent turn. */
interface SubagentEntry {
  version: number;
  runId: string;
  status: SubagentStatus;
  text: string;
  textMessageId?: string;
  textCompleted: boolean;
  /** The fold hit the view-layer text cap (the report may be longer). */
  textCapped: boolean;
  /** The child announced turn.truncated (model iteration budget). */
  truncated: boolean;
  code?: string;
  readonly reasoning: ReasoningSummaryView[];
  readonly tools: Map<string, ToolEntry>;
  readonly toolOrder: string[];
}

function newSubagentEntry(runId: string): SubagentEntry {
  return {
    runId,
    version: 0,
    status: "running",
    text: "",
    textCompleted: false,
    textCapped: false,
    reasoning: [],
    truncated: false,
    tools: new Map(),
    toolOrder: [],
  };
}

/** Display-only provider summaries, kept separate from answer text and canonical history. */
export interface ReasoningSummaryView {
  messageId: string;
  text: string;
}

export const MaximumReasoningCharacters = 20_000;
const MaximumReasoningMessages = 64;

/** Bounds both text and message count even for malformed or hostile event streams. */
function foldReasoning(summaries: ReasoningSummaryView[], frame: EventFrame): boolean {
  if (typeof frame.messageId !== "string" || typeof frame.text !== "string" || !frame.text) {
    return false;
  }
  const room = MaximumReasoningCharacters -
    summaries.reduce((sum, entry) => sum + entry.text.length, 0);
  if (room <= 0) return false;
  let entry = summaries.find((entry) => entry.messageId === frame.messageId);
  if (entry === undefined) {
    if (summaries.length >= MaximumReasoningMessages) return false;
    entry = { messageId: frame.messageId, text: "" };
    summaries.push(entry);
  }
  entry.text += frame.text.slice(0, room);
  return true;
}

/** One in-run TurnStop verification continuation recorded for display. */
export interface ContinuationSnapshot {
  attempt: number;
  maxContinuations: number;
  feedback?: string;
  reason?: string;
}

/** Detached public snapshots and shared immutable render snapshots have the same shape. */
export interface TurnOutputSnapshot {
  runId: string;
  input?: string;
  text: string;
  timeline?: TimelineEntry[];
  timelineTruncated?: boolean;
  reasoning?: ReasoningSummaryView[];
  tools: ToolSnapshotView[];
  truncated: boolean;
  repl: ReplDisplayEntry[];
  subagents?: SubagentSnapshotView[];
  subagentsOverflow?: boolean;
  continuations?: ContinuationSnapshot[];
  usage?: UsageSummary;
  model?: ModelIdentity;
  error?: { code: string; message: string };
}

export class TurnView {
  readonly runId: string;
  private text = "";
  private textMessageId: string | undefined;
  private textCompleted = false;
  private readonly timeline = new TurnTimeline();
  private readonly reasoning: ReasoningSummaryView[] = [];
  private readonly continuations: ContinuationSnapshot[] = [];
  private readonly tools = new Map<string, ToolEntry>();
  private readonly toolOrder: string[] = [];
  private readonly replDisplays = new Map<string, ReplDisplayEntry>();
  private anonymousDisplays = 0;
  /** Subagent child runs folded under the shared `subagents` segment, keyed
   * by the child's runId in first-appearance order (ADR 0030). */
  private readonly subagents = new Map<string, SubagentEntry>();
  private subagentsOverflow = false;
  private truncated = false;
  private terminal: TerminalState | null = null;
  private usage: UsageSummary | undefined;
  private model: ModelIdentity | undefined;
  private readonly dirty = new Set<SegmentId>();
  private readonly renderedTools = new WeakMap<
    ToolEntry,
    { version: number; value: ToolSnapshotView }
  >();
  private readonly renderedReasoning = new WeakMap<ReasoningSummaryView, ReasoningSummaryView>();
  private readonly renderedChildren = new WeakMap<
    SubagentEntry,
    { version: number; value: SubagentSnapshotView }
  >();

  constructor(runId: string) {
    this.runId = runId;
  }

  get isTerminal(): boolean {
    return this.terminal !== null;
  }

  get terminalState(): TerminalState | null {
    return this.terminal;
  }

  /** REPL rich displays in first-appearance order. */
  replList(): ReplDisplayEntry[] {
    return [...this.replDisplays.values()];
  }

  /** The stable output-segment id of a REPL display entry (must match the
   * dirty keys reported by {@link takeDirty}). */
  replSegmentId(entry: ReplDisplayEntry): SegmentId {
    const displayId = entry.displayId || `anon:${this.anonIndexOf(entry)}`;
    return `repl:${displayId}`;
  }

  private anonIndexOf(entry: ReplDisplayEntry): number {
    let anon = 0;
    for (const candidate of this.replDisplays.values()) {
      if (candidate === entry) return anon;
      if (candidate.displayId === "") anon++;
    }

    return anon;
  }

  /** Live tool entries in first-appearance call order. */
  private orderedEntries(): ToolEntry[] {
    return this.toolOrder
      .map((callId) => this.tools.get(callId))
      .filter((entry) => entry !== undefined);
  }

  /** Drains the set of output segments touched since the last call. The answer
   * segment is reported dirty while text streamed since the last drain. */
  takeDirty(): Set<SegmentId> {
    if (this.terminal !== null) this.dirty.add(`answer:${this.runId}`);
    const drained = new Set(this.dirty);
    this.dirty.clear();
    return drained;
  }

  /** Applies one frame. Frames of other runs, unknown types, and anything
   * after a terminal frame are ignored — terminal frames may repeat across
   * reconnects and must stay idempotent. REPL presentation frames carry no
   * runId (the session routes them to its single in-flight run). */
  apply(frame: EventFrame): boolean {
    if (this.terminal !== null) return false;
    if (frame.runId !== undefined && frame.runId !== this.runId) return false;
    switch (frame.type) {
      case "repl.display":
      case "repl.updateDisplay": {
        if (typeof frame.data !== "object" || frame.data === null) return false;
        const displayId = typeof frame.displayId === "string" ? frame.displayId : "";
        const key = displayId || `anon:${this.anonymousDisplays++}`;
        this.replDisplays.set(key, { displayId, data: frame.data });
        const segment: SegmentId = `repl:${key}`;
        this.dirty.add(segment);
        return true;
      }
      case "repl.clear": {
        for (const entry of this.replList()) this.dirty.add(this.replSegmentId(entry));
        this.replDisplays.clear();
        this.anonymousDisplays = 0;
        return true;
      }
      case "repl.error": {
        if (typeof frame.data !== "object" || frame.data === null) return false;
        const key = `anon:${this.anonymousDisplays++}`;
        this.replDisplays.set(key, { displayId: "", data: frame.data });
        this.dirty.add(`repl:${key}`);
        return true;
      }
      default:
        break;
    }
    if (frame.runId !== this.runId && frame.type !== "run.missing") return false;
    switch (frame.type) {
      case "runtime.notification":
        if (!frame.text) return false;
        this.timeline.runtime(frame.text);
        return true;
      case "reasoning.delta": {
        const existed = this.reasoning.some((entry) => entry.messageId === frame.messageId);
        if (!foldReasoning(this.reasoning, frame)) return false;
        if (!existed && typeof frame.messageId === "string") {
          this.timeline.add({ kind: "reasoning", messageId: frame.messageId });
        }
        this.dirty.add(`reasoning:${this.runId}`);
        return true;
      }
      case "text.delta": {
        if (typeof frame.text !== "string" || frame.text.length === 0) return false;
        if (
          this.textCompleted ||
          (frame.messageId !== undefined && frame.messageId !== this.textMessageId)
        ) this.text = "";
        this.textMessageId = frame.messageId;
        this.textCompleted = false;
        this.text += frame.text;
        this.timeline.text(frame);
        this.dirty.add(`answer:${this.runId}`);
        return true;
      }
      case "tool.started":
      case "tool.progress":
      case "tool.finished": {
        if (
          frame.type === "tool.started" && typeof frame.callId === "string" &&
          !this.tools.has(frame.callId) && this.toolOrder.length >= MaximumDisplayTools
        ) {
          this.timeline.truncated = true;
          this.dirty.add(`tools:${this.runId}`);
          return true;
        }
        const index = this.toolOrder.length;
        const existed = frame.callId !== undefined && this.tools.has(frame.callId);
        if (this.foldToolFrame(this.tools, this.toolOrder, frame)) {
          if (!existed && this.toolOrder.length > index) {
            this.timeline.add({ kind: "tool", index });
          }
          this.dirty.add(`tools:${this.runId}`);
        }
        return true;
      }
      case "message.completed": {
        // The completed message is authoritative over the eagerly folded
        // deltas: replace the accumulated text with its text parts. A frame
        // without a message leaves the streamed text alone.
        const parts = frame.agentMessage?.parts;
        if (Array.isArray(parts)) {
          this.text = parts
            .filter((part) => part.kind === "text")
            .map((part) => part.text ?? "")
            .join("");
          this.timeline.text(frame, this.text);
          this.textMessageId = frame.messageId;
          this.textCompleted = true;
          this.dirty.add(`answer:${this.runId}`);
        }
        return true;
      }
      case "turn.truncated": {
        this.truncated = true;
        return true;
      }
      case "turn.continuation": {
        const attempt = typeof frame.continuationAttempt === "number"
          ? Math.max(1, Math.trunc(frame.continuationAttempt))
          : 1;
        const maximum = typeof frame.maxContinuations === "number"
          ? Math.max(attempt, Math.trunc(frame.maxContinuations))
          : attempt;
        if (
          this.continuations.length >= 32 ||
          this.continuations.some((item) => item.attempt === attempt)
        ) {
          return false;
        }
        this.continuations.push({
          attempt,
          maxContinuations: maximum,
          ...(typeof frame.feedback === "string" && frame.feedback.length > 0
            ? { feedback: frame.feedback }
            : {}),
          ...(typeof frame.reason === "string" && frame.reason.length > 0
            ? { reason: frame.reason }
            : {}),
        });
        return true;
      }
      case "run.completed": {
        this.terminal = {
          kind: "completed",
          truncated: frame.truncated === true || this.truncated,
        };
        this.usage = readUsage(frame);
        this.model = readModel(frame);
        return true;
      }
      case "run.failed": {
        this.terminal = {
          kind: "failed",
          code: typeof frame.code === "string" ? frame.code : "agent_error",
          message: typeof frame.message === "string" ? frame.message : "The agent turn failed.",
        };
        return true;
      }
      case "run.missing": {
        this.terminal = { kind: "missing" };
        return true;
      }
      default:
        return false;
    }
  }

  /** Folds one subagent child frame (ADR 0030) into the shared `subagents`
   * segment. Child frames keep their own runId and sequence space; they never
   * touch the parent's text, tools, or terminal state — a child's terminal
   * frame only settles the child's status mark, never the parent run. Frames
   * without a runId and frame types the child timeline does not render
   * (repl presentations are denied to children, input requests are answered
   * server-side) are ignored. Returns whether anything changed. */
  applySubagent(frame: EventFrame): boolean {
    if (this.terminal !== null || frame.runId === undefined) return false;

    if (frame.type === "run.started") {
      if (this.subagents.has(frame.runId)) return false; // idempotent replay
      if (this.subagents.size >= MaximumSubagents) return this.subagentsOverflowChanged();
      this.subagents.set(frame.runId, newSubagentEntry(frame.runId));
      this.timeline.add({ kind: "subagent", index: this.subagents.size - 1 });
      this.dirty.add(`subagents:${this.runId}`);
      return true;
    }

    // Content frames adopt their child lazily (replay order is best-effort,
    // so content may precede a lost run.started); frame types the child
    // timeline does not render must never conjure a phantom child view.
    switch (frame.type) {
      case "reasoning.delta":
      case "text.delta":
      case "message.completed":
      case "tool.started":
      case "tool.progress":
      case "tool.finished":
      case "turn.truncated":
      case "run.completed":
      case "run.failed":
        break;
      default:
        return false;
    }

    let child = this.subagents.get(frame.runId);
    if (child === undefined) {
      if (this.subagents.size >= MaximumSubagents) return this.subagentsOverflowChanged();
      child = newSubagentEntry(frame.runId);
      this.subagents.set(frame.runId, child);
      this.timeline.add({ kind: "subagent", index: this.subagents.size - 1 });
    }

    let changed = false;
    switch (frame.type) {
      case "reasoning.delta":
        changed = foldReasoning(child.reasoning, frame);
        break;
      case "text.delta": {
        if (typeof frame.text === "string" && frame.text.length > 0) {
          if (
            child.textCompleted ||
            (frame.messageId !== undefined && frame.messageId !== child.textMessageId)
          ) child.text = "";
          child.textMessageId = frame.messageId;
          child.textCompleted = false;
          const room = MaximumSubagentTextLength - child.text.length;
          if (room > 0) {
            child.text += frame.text.slice(0, room);
            child.textCapped = child.textCapped || frame.text.length > room;
            changed = true;
          }
        }
        break;
      }
      case "message.completed": {
        // The completed message is authoritative over the eagerly folded
        // deltas, mirroring the parent text fold.
        const parts = frame.agentMessage?.parts;
        if (Array.isArray(parts)) {
          const joined = parts
            .filter((part) => part.kind === "text")
            .map((part) => part.text ?? "")
            .join("");
          child.textCapped = child.textCapped || joined.length > MaximumSubagentTextLength;
          child.text = joined.slice(0, MaximumSubagentTextLength);
          child.textMessageId = frame.messageId;
          child.textCompleted = true;
          changed = true;
        }
        break;
      }
      case "tool.started":
      case "tool.progress":
      case "tool.finished":
        if (
          frame.type === "tool.started" && typeof frame.callId === "string" &&
          !child.tools.has(frame.callId) && child.toolOrder.length >= MaximumDisplayTools
        ) {
          child.truncated = true;
          changed = true;
        } else changed = this.foldToolFrame(child.tools, child.toolOrder, frame);
        break;
      case "turn.truncated":
        child.truncated = true;
        changed = true;
        break;
      case "run.completed":
        child.status = "ok";
        changed = true;
        break;
      case "run.failed": {
        const code = typeof frame.code === "string" ? frame.code : "agent_error";
        child.status = code === "cancelled" ? "cancelled" : "failed";
        child.code = code;
        changed = true;
        break;
      }
    }
    if (changed) {
      child.version++;
      this.dirty.add(`subagents:${this.runId}`);
    }
    return changed;
  }

  /** Marks the shared segment dirty once the overflow note appears. */
  private subagentsOverflowChanged(): boolean {
    if (!this.subagentsOverflow) {
      this.subagentsOverflow = true;
      this.dirty.add(`subagents:${this.runId}`);
      return true;
    }
    return false;
  }

  /** Folds one tool lifecycle frame into a tool map (shared by the parent
   * timeline and the subagent folds); returns whether a visible field
   * changed. Progress rides the matching call's line; a call that never
   * started has no line to update and is ignored. */
  private foldToolFrame(
    tools: Map<string, ToolEntry>,
    order: string[],
    frame: EventFrame,
  ): boolean {
    if (typeof frame.callId !== "string") return false;
    switch (frame.type) {
      case "tool.started": {
        if (tools.has(frame.callId) || order.length >= MaximumDisplayTools) return false;
        const detail = retainToolDetail(frame.arguments);
        tools.set(frame.callId, {
          callId: frame.callId,
          version: 0,
          tool: typeof frame.tool === "string" ? frame.tool : "unknown",
          status: "running",
          args: summarize(frame.arguments),
          ...(detail.value === undefined ? {} : { arguments: detail.value }),
          ...(detail.truncated ? { detailsTruncated: true } : {}),
          startedAt: Date.now(),
        });
        order.push(frame.callId);
        return true;
      }
      case "tool.finished": {
        const entry = tools.get(frame.callId);
        const failed = isFailureResult(frame.result);
        if (entry) {
          entry.version++;
          const detail = retainToolDetail(frame.result);
          entry.result = detail.value;
          entry.detailsTruncated ||= detail.truncated;
          entry.status = failed ? "error" : "ok";
          if (typeof frame.note === "string" && frame.note.length > 0) entry.note = frame.note;
          if (!failed) entry.diff = readEditDiff(frame.result);
          if (entry.startedAt !== undefined) entry.durationMs = Date.now() - entry.startedAt;
        }
        return true;
      }
      case "tool.progress": {
        const entry = tools.get(frame.callId);
        const text = frame.content?.text;
        if (entry && typeof text === "string" && text.length > 0) {
          entry.version++;
          entry.progress = summarize(text);
          entry.progressDetail = text.slice(0, MaximumToolDetailCharacters);
          entry.detailsTruncated ||= text.length > MaximumToolDetailCharacters;
          return true;
        }
        return false;
      }
      default:
        return false;
    }
  }

  /** Returns detached display summaries so renderer snapshots cannot mutate the fold. */
  reasoningSummaries(): ReasoningSummaryView[] {
    return this.reasoning.map((entry) => ({ ...entry }));
  }

  /** The final assistant markdown, rendered for the cell output. */
  markdown(): string {
    return this.text;
  }

  /** Markdown lines of the shared subagent timeline segment (the live view
   * and the final paint share one composition). */
  subagentLines(): string[] {
    return subagentSnapshotLines(
      this.subagentSnapshots(),
      this.subagentsOverflow,
    );
  }

  /** The folded subagent views in first-appearance order. */
  private subagentSnapshots(): SubagentSnapshotView[] {
    const snapshots: SubagentSnapshotView[] = [];
    for (const child of this.subagents.values()) {
      snapshots.push({
        status: child.status,
        text: child.textCapped ? `${child.text}\n…` : child.text,
        ...(child.reasoning.length === 0
          ? {}
          : { reasoning: child.reasoning.map((entry) => ({ ...entry })) }),
        tools: toolSnapshotViews(child.toolOrder.map((callId) => child.tools.get(callId))),
        ...(child.truncated ? { truncated: true } : {}),
        ...(child.code === undefined ? {} : { code: child.code }),
      });
    }
    return snapshots;
  }

  /** Markdown lines summarizing tool activity, in call order, with argument
   * previews, the latest progress text, durations (receipt-time measured),
   * and a capped ```diff fence under each structured edit result. */
  toolLines(): string[] {
    const lines: string[] = [];
    for (const entry of this.orderedEntries()) {
      lines.push(toolBullet(
        entry.tool,
        entry.status,
        entry.args,
        entry.progress,
        entry.durationMs,
        entry.diff,
      ));
      lines.push(...toolNoteLines(entry.note));
      if (entry.diff !== undefined) lines.push("", ...fencedDiffLines(entry.diff));
    }

    return lines;
  }

  /** Markdown lines for verification continuations folded into this run. */
  continuationLines(): string[] {
    return this.continuations.map((entry) => {
      const detail = [
        entry.feedback,
        entry.reason === undefined ? undefined : `(${entry.reason})`,
      ].filter((part) => part !== undefined && part.length > 0).join(" ");
      return `- 🔁 Verification continuation ${entry.attempt}/${entry.maxContinuations}${
        detail.length > 0 ? `: ${detail}` : ""
      }`;
    });
  }

  /** Whether anything user-visible streamed (answer text, REPL displays, or
   * subagent child activity): a run that streamed children keeps them when
   * the run fails instead of collapsing to the error alone. */
  get hasStreamedContent(): boolean {
    if (this.text.length > 0 || this.reasoning.length > 0 || this.replDisplays.size > 0) {
      return true;
    }
    for (const child of this.subagents.values()) {
      if (child.text.length > 0 || child.reasoning.length > 0 || child.toolOrder.length > 0) {
        return true;
      }
    }
    return false;
  }

  /** The provider-reported usage carried by the terminal frame, when known. */
  get runUsage(): UsageSummary | undefined {
    return this.usage;
  }

  /** The model identity carried by the terminal frame, when known. */
  get runModel(): ModelIdentity | undefined {
    return this.model;
  }

  /** Renders the complete cell output for a finished run. `input` is the
   * submitted cell text; together with `runId` it forms the turn binding that
   * travels inside the structured snapshot (and round-trips through save). */
  finalOutput(input?: string): TurnOutputSnapshot {
    return structuredClone(this.renderOutput(input));
  }

  /** Internal render projection: callers must not mutate shared node values. */
  renderOutput(input?: string): TurnOutputSnapshot {
    const timeline = this.timeline.renderEntries();
    return {
      runId: this.runId,
      ...(input === undefined ? {} : { input }),
      text: this.text,
      ...(timeline.length === 0 ? {} : { timeline }),
      ...(this.timeline.truncated ? { timelineTruncated: true } : {}),
      ...(this.reasoning.length === 0 ? {} : { reasoning: this.renderReasoning(this.reasoning) }),
      repl: this.replList(),
      tools: this.renderTools(this.orderedEntries()),
      truncated: this.truncated || this.terminal?.kind === "completed" && this.terminal.truncated,
      ...(this.subagents.size === 0 ? {} : {
        subagents: this.renderChildren(),
        subagentsOverflow: this.subagentsOverflow,
      }),
      ...(this.continuations.length === 0 ? {} : {
        continuations: this.continuations.map((entry) => ({ ...entry })),
      }),
      ...(this.usage === undefined ? {} : { usage: this.usage }),
      ...(this.model === undefined ? {} : { model: this.model }),
      error: this.terminal?.kind === "failed"
        ? { code: this.terminal.code, message: this.terminal.message }
        : undefined,
    };
  }
  private renderReasoning(entries: ReasoningSummaryView[]): ReasoningSummaryView[] {
    return entries.map((entry) => {
      let value = this.renderedReasoning.get(entry);
      if (value?.text !== entry.text) {
        value = { ...entry };
        this.renderedReasoning.set(entry, value);
      }
      return value;
    });
  }

  private renderTools(entries: (ToolEntry | undefined)[]): ToolSnapshotView[] {
    return entries.filter((entry) => entry !== undefined).map((entry) => {
      const cached = this.renderedTools.get(entry);
      if (cached?.version === entry.version) return cached.value;
      const value = toolSnapshotViews([entry])[0];
      this.renderedTools.set(entry, { version: entry.version, value });
      return value;
    });
  }

  private renderChildren(): SubagentSnapshotView[] {
    return [...this.subagents.values()].map((child) => {
      const cached = this.renderedChildren.get(child);
      if (cached?.version === child.version) return cached.value;
      const value: SubagentSnapshotView = {
        status: child.status,
        text: child.textCapped ? `${child.text}\n…` : child.text,
        ...(child.reasoning.length ? { reasoning: this.renderReasoning(child.reasoning) } : {}),
        tools: this.renderTools(child.toolOrder.map((id) => child.tools.get(id))),
        ...(child.truncated ? { truncated: true } : {}),
        ...(child.code === undefined ? {} : { code: child.code }),
      };
      this.renderedChildren.set(child, { version: child.version, value });
      return value;
    });
  }
}

/** Maps tool entries onto their snapshot shape (shared by the parent turn
 * and the subagent folds). */
function toolSnapshotViews(entries: readonly (ToolEntry | undefined)[]): ToolSnapshotView[] {
  return entries
    .filter((entry) => entry !== undefined)
    .map((entry) => ({
      tool: entry.tool,
      status: entry.status,
      ...(entry.args === undefined ? {} : { argsSummary: entry.args }),
      ...(entry.durationMs === undefined ? {} : { durationMs: entry.durationMs }),
      ...(entry.diff === undefined ? {} : { diff: entry.diff }),
      ...(entry.arguments === undefined ? {} : { arguments: structuredClone(entry.arguments) }),
      ...(entry.result === undefined ? {} : { result: structuredClone(entry.result) }),
      ...(entry.progressDetail === undefined ? {} : { progress: entry.progressDetail }),
      ...(entry.detailsTruncated ? { detailsTruncated: true } : {}),
      ...(entry.note === undefined ? {} : { note: entry.note }),
    }));
}

/** Status marks of the subagent timeline (matching the tool bullet marks
 * plus a cancelled mark). */
function subagentMark(status: SubagentStatus): string {
  return status === "running"
    ? "⏳"
    : status === "failed"
    ? "❌"
    : status === "cancelled"
    ? "🚫"
    : "✅";
}

/** Renders the subagent timeline as markdown: one quoted block per child —
 * the subagent status heading, the child's tool bullets, then the child's
 * report text. EVERY line carries the `> ` prefix so the child's own
 * markdown structure (headings, fences, lists) cannot escape the subagent
 * indentation level; bare `>` keeps the quote continuous across blank
 * lines, and a true blank line separates the children's blocks. Shared by
 * the live segment paint and the final snapshot paint. */
export function subagentSnapshotLines(
  subagents: readonly SubagentSnapshotView[],
  overflow = false,
): string[] {
  const blocks: string[][] = [];
  const quoted = (line: string): string => line.length === 0 ? ">" : `> ${line}`;
  for (const child of subagents) {
    const lines: string[] = [];
    const code = child.code === undefined ? "" : ` (\`${child.code}\`)`;
    lines.push(`> 🤖 **Subagent** · ${subagentMark(child.status)}${code}`);
    for (const line of toolSnapshotLines(child.tools)) lines.push(quoted(line));
    if (child.text.length > 0) {
      for (const line of child.text.split("\n")) lines.push(quoted(line));
    }
    if (child.truncated === true) lines.push(quoted("> ⚠️ Subagent output was truncated."));
    while (lines.length > 0 && lines.at(-1) === ">") lines.pop();
    blocks.push(lines);
  }
  if (overflow) {
    blocks.push([quoted(`⚠️ Too many subagents. Only the first ${MaximumSubagents} are shown.`)]);
  }
  const out: string[] = [];
  for (const block of blocks) {
    if (out.length > 0) out.push("");
    out.push(...block);
  }
  return out;
}

export interface ToolSnapshotView {
  tool: string;
  status: "running" | "ok" | "error";
  argsSummary?: string;
  durationMs?: number;
  diff?: EditDiffSummary;
  arguments?: unknown;
  result?: unknown;
  progress?: string;
  detailsTruncated?: boolean;
  note?: string;
}

const MaximumToolDetailCharacters = 20_000;

/** Keep ordinary results structured; oversized details become an explicitly marked preview. */
function retainToolDetail(value: unknown): { value?: unknown; truncated: boolean } {
  if (value === undefined) return { truncated: false };
  try {
    const json = JSON.stringify(value);
    if (json === undefined) return { truncated: false };
    return json.length > MaximumToolDetailCharacters
      ? { value: json.slice(0, MaximumToolDetailCharacters), truncated: true }
      : { value: JSON.parse(json), truncated: false };
  } catch {
    return { value: "(detail unavailable)", truncated: true };
  }
}

/** Renders tool snapshot entries as markdown bullets with a capped ```diff
 * fence under each structured edit result — shared by the final cell paint
 * and the notebook snapshot restore so both match the streamed view. */
export function toolSnapshotLines(tools: ToolSnapshotView[]): string[] {
  const lines: string[] = [];
  for (const entry of tools) {
    lines.push(toolBullet(
      entry.tool,
      entry.status,
      entry.argsSummary,
      undefined,
      entry.durationMs,
      entry.diff,
    ));
    lines.push(...toolNoteLines(entry.note));
    if (entry.diff !== undefined) lines.push("", ...fencedDiffLines(entry.diff));
  }

  return lines;
}

function toolNoteLines(note: string | undefined): string[] {
  if (note === undefined || note.length === 0) return [];
  return [`  - Note: ${note.replace(/\r?\n/g, " ")}`];
}

function toolBullet(
  tool: string,
  status: "running" | "ok" | "error",
  args: string | undefined,
  progress: string | undefined,
  durationMs: number | undefined,
  diff: EditDiffSummary | undefined,
): string {
  const detail = [
    args === undefined ? undefined : `\`${args}\``,
    progress === undefined ? undefined : `\`${progress}\``,
    diff === undefined ? undefined : `\`${diffStat(diff)}\``,
    durationMs === undefined ? undefined : formatDuration(durationMs),
  ].filter((part) => part !== undefined).join(" · ");
  const mark = status === "running" ? "⏳" : status === "error" ? "❌" : "✅";
  return `- ${mark} \`${tool}\`${detail === "" ? "" : ` · ${detail}`}`;
}

function readUsage(frame: EventFrame): UsageSummary | undefined {
  const usage = frame.usage;
  if (typeof usage !== "object" || usage === null) return undefined;
  const record = usage as unknown as Record<string, unknown>;
  if (typeof record.inputTokens !== "number" || typeof record.outputTokens !== "number") {
    return undefined;
  }
  return {
    inputTokens: record.inputTokens,
    outputTokens: record.outputTokens,
    ...(typeof record.totalTokens === "number" ? { totalTokens: record.totalTokens } : {}),
    ...(typeof record.cachedInputTokens === "number"
      ? { cachedInputTokens: record.cachedInputTokens }
      : {}),
    ...(typeof record.cacheCreationInputTokens === "number"
      ? { cacheCreationInputTokens: record.cacheCreationInputTokens }
      : {}),
    ...(typeof record.reasoningTokens === "number"
      ? { reasoningTokens: record.reasoningTokens }
      : {}),
    ...(typeof record.estimatedCostUsd === "number"
      ? { estimatedCostUsd: record.estimatedCostUsd }
      : {}),
  };
}

function readModel(frame: EventFrame): ModelIdentity | undefined {
  const model = frame.model;
  if (typeof model !== "object" || model === null) return undefined;
  const record = model as unknown as Record<string, unknown>;
  if (
    typeof record.profileId !== "string" || typeof record.provider !== "string" ||
    typeof record.model !== "string"
  ) return undefined;
  return { profileId: record.profileId, provider: record.provider, model: record.model };
}

/** 900 → "0.9s", 61000 → "1m 1s". */
function formatDuration(ms: number): string {
  if (ms < 1000) return `${ms}ms`;
  const seconds = ms / 1000;
  if (seconds < 60) return `${seconds.toFixed(1)}s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${Math.round(seconds - minutes * 60)}s`;
}

function isFailureResult(result: unknown): boolean {
  if (typeof result !== "object" || result === null) return false;
  const status = (result as Record<string, unknown>).status;
  return typeof status === "string" && status !== "ok" && status !== "cancelled";
}

/** Extracts the bounded edit diff from an ok tool result envelope:
 * `{"status":"ok","value":{"diff":{...}}}` for the single-file edit tools, or
 * `{"status":"ok","value":{"files":[{"diff":{...}}, ...]}}` for apply_patch.
 * Anything else (other tools, malformed shapes) yields undefined. */
function readEditDiff(result: unknown): EditDiffSummary | undefined {
  if (typeof result !== "object" || result === null) return undefined;
  const value = (result as Record<string, unknown>).value;
  if (typeof value !== "object" || value === null) return undefined;

  const direct = readDiffObject((value as Record<string, unknown>).diff);
  if (direct !== undefined) return direct;

  const files = (value as Record<string, unknown>).files;
  if (!Array.isArray(files)) return undefined;

  const unifiedParts: string[] = [];
  let additions = 0;
  let deletions = 0;
  let truncated = false;
  for (const entry of files) {
    if (typeof entry !== "object" || entry === null) continue;
    const diff = readDiffObject((entry as Record<string, unknown>).diff);
    if (diff === undefined) continue;
    unifiedParts.push(diff.unified.replace(/\n$/, ""));
    additions += diff.additions;
    deletions += diff.deletions;
    truncated = truncated || diff.truncated;
  }

  if (unifiedParts.length === 0) return undefined;
  return { unified: unifiedParts.join("\n") + "\n", additions, deletions, truncated };
}

function readDiffObject(diff: unknown): EditDiffSummary | undefined {
  if (typeof diff !== "object" || diff === null) return undefined;
  const record = diff as Record<string, unknown>;
  if (
    typeof record.unified !== "string" || record.unified.length === 0 ||
    typeof record.additions !== "number" || typeof record.deletions !== "number"
  ) return undefined;

  return {
    unified: record.unified,
    additions: record.additions,
    deletions: record.deletions,
    truncated: record.truncated === true,
  };
}
