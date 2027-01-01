import type { ViewContent, ViewEntry, ViewPage } from "./frontendConversation.ts";
import type { UsageSummary } from "./frontendProtocol.ts";
import { type MaieuticsNotebook, type OutputSnapshot } from "./notebookFormat.ts";
import { timelineOutputSnapshots } from "./timelineOutputs.ts";
import { transcriptOutput } from "./transcriptView.ts";
import { addUsage } from "./usage.ts";

export const MaximumSnapshotEntries = 100_000;

export class SnapshotEntryCapacityError extends Error {
  readonly code = "snapshot_entry_capacity";
  constructor() {
    super("The snapshot contains too many display entries.");
    this.name = "SnapshotEntryCapacityError";
  }
}

/** A fixed, local catalog. It never resolves file-authored ids against the kernel. */
export class SnapshotConversation {
  private readonly entries: ViewEntry[] = [];
  private readonly contents = new Map<string, ViewContent>();
  readonly usage: UsageSummary | undefined;
  readonly recordedSessionId: string | undefined;

  constructor(private readonly sessionId: string, notebook: MaieuticsNotebook) {
    let usage: UsageSummary | undefined;
    this.recordedSessionId = notebook.session?.serverSessionId;
    for (const [index, cell] of notebook.cells.entries()) {
      const interactionId = String(index);
      const input = cell.text;
      if (input || cell.output !== undefined) {
        this.add(
          interactionId,
          cell.kind === "markdown" ? "display" : "input",
          input,
          cell.kind === "markdown"
            ? { version: 1, kind: "snapshot-turn", value: { text: input } }
            : undefined,
        );
      }
      let output = cell.output;
      if (cell.recorded) {
        // Older exports retained the notices only in the recorded transcript.
        if (
          output && !output.timelineTruncated &&
          !output.timeline?.some((entry) => entry.kind === "runtime") &&
          cell.recorded.messages.some((message) => message.role === "runtime")
        ) {
          const restored = transcriptOutput({
            runId: output.runId ?? interactionId,
            messages: cell.recorded.messages,
            truncated: output.truncated ?? false,
          });
          output = { ...output, timeline: restored.timeline };
        }
        const context = cell.recorded.authoredInput?.context ?? [];
        if (context.length > 0) {
          this.add(
            interactionId,
            "display",
            context.map((item) => `${item.kind}: ${item.name}`).join("\n"),
          );
        }
        for (const [messageIndex, message] of cell.recorded.messages.entries()) {
          const text = message.parts.filter((part) => part.kind === "text").map((part) =>
            part.text ?? ""
          ).join("\n");
          if (message.role === "runtime" && output === undefined) {
            this.add(interactionId, "display", text);
          } else if (message.role === "continuation" && output === undefined) {
            const attempt = Math.max(1, message.continuationAttempt ?? 1);
            const maximum = Math.max(attempt, message.continuationMax ?? attempt);
            this.add(interactionId, "continuation", text, {
              version: 1,
              kind: "continuation",
              value: {
                attempt,
                maxContinuations: maximum,
                ...(text.length > 0 ? { feedback: text } : {}),
                ...(message.continuationReason ? { reason: message.continuationReason } : {}),
              },
            });
          } else if (messageIndex === 0 && text && text !== input) {
            this.add(interactionId, "display", text);
          }
          for (const part of message.parts) {
            if (part.kind === "data" && part.value !== undefined) {
              this.add(interactionId, "display", JSON.stringify(part.value));
            } else if (
              output === undefined && part.kind === "tool_result" &&
              typeof part.note === "string" && part.note
            ) {
              this.add(interactionId, "display", part.note);
            }
          }
        }
      }
      if (output === undefined) continue;
      usage = addUsage(usage, output.usage);
      for (const part of timelineOutputSnapshots(output)) {
        if (
          part.nodeId === "header" && !part.model && !part.usage && !part.error &&
          !part.timelineTruncated && !part.truncated && !part.continuations?.length
        ) continue;
        const entry = part.timeline?.[0];
        if (entry?.kind === "runtime") {
          this.add(interactionId, "display", entry.text);
          continue;
        }
        const kind = entry?.kind === "tool"
          ? "tool"
          : entry?.kind === "reasoning"
          ? "reasoning-summary"
          : entry?.kind === "subagent"
          ? "child-run"
          : part.error
          ? "diagnostic"
          : "message";
        this.add(interactionId, kind, summary(part), {
          version: 1,
          kind: "snapshot-turn",
          value: part,
        });
      }
      for (const display of output.repl ?? []) {
        const preview = display.data["text/plain"] ?? display.data["text/markdown"];
        this.add(interactionId, "display", typeof preview === "string" ? preview : "", {
          version: 1,
          kind: "mime",
          value: display.data,
        });
      }
    }
    this.usage = usage;
  }

  page(offset: number | undefined, limit: number): ViewPage {
    const start = offset ?? Math.max(0, this.entries.length - limit);
    return {
      sessionId: this.sessionId,
      epoch: this.sessionId,
      revision: "1",
      total: this.entries.length,
      entries: this.entries.slice(start, start + limit),
    };
  }

  content(id: string, revision: string): ViewContent | undefined {
    const content = this.contents.get(id);
    if (content?.revision !== revision) return undefined;
    // Let the history index open without serializing every rich value. Exact
    // reads use the browser runtime's presentation limit.
    if (content.presentation && JSON.stringify(content.presentation).length > 200_000) {
      return { ...content, presentation: undefined };
    }
    return content;
  }

  private add(
    interactionId: string,
    kind: ViewEntry["kind"],
    text: string,
    presentation?: ViewContent["presentation"],
  ): void {
    const ordinal = this.entries.length;
    if (ordinal >= MaximumSnapshotEntries) throw new SnapshotEntryCapacityError();
    const id = String(ordinal);
    const contentRevision = "1";
    const bounded = text.slice(0, 200_000);
    this.entries.push({
      id,
      ordinal,
      interactionId,
      kind,
      state: "sealed",
      preview: bounded.slice(0, 1024),
      contentRevision,
    });
    this.contents.set(id, { entryId: id, revision: contentRevision, text: bounded, presentation });
  }
}

function summary(output: OutputSnapshot): string {
  const entry = output.timeline?.[0];
  return (entry?.kind === "text" ? entry.text : undefined) ?? output.error?.message ??
    output.text ?? output.tools?.[0]?.tool ?? output.reasoning?.[0]?.text ??
    output.subagents?.[0]?.text ?? output.continuations?.[0]?.feedback ?? "";
}
