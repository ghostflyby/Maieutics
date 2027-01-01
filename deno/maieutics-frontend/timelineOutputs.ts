import type { OutputSnapshot } from "./notebookFormat.ts";
import type { TimelineEntry } from "./turnTimeline.ts";

/** Projects stored turn metadata and timeline items into independently rendered rows. */
export function timelineOutputSnapshots(
  snapshot: OutputSnapshot,
): Array<OutputSnapshot & { nodeId: string }> {
  const { timeline, tools, reasoning, subagents, text, repl: _repl, ...header } = snapshot;
  const headerNode: OutputSnapshot & { nodeId: string } = {
    ...header,
    nodeId: "header",
  };
  const outputs = [headerNode];
  const entries = timeline ?? [
    ...(reasoning ?? []).map((entry): TimelineEntry => ({
      kind: "reasoning",
      messageId: entry.messageId,
    })),
    ...(tools ?? []).map((_, index): TimelineEntry => ({ kind: "tool", index })),
    ...(subagents ?? []).map((_, index): TimelineEntry => ({ kind: "subagent", index })),
  ];
  for (const [index, entry] of entries.entries()) {
    let fragment: OutputSnapshot | undefined;
    switch (entry.kind) {
      case "runtime":
      case "text":
        if (entry.text) fragment = { timeline: [{ ...entry }] };
        break;
      case "reasoning": {
        const summary = reasoning?.find((summary) => summary.messageId === entry.messageId);
        if (summary !== undefined) {
          fragment = { reasoning: [summary], timeline: [{ ...entry }] };
        }
        break;
      }
      case "tool": {
        const tool = tools?.[entry.index];
        if (tool !== undefined) {
          fragment = { tools: [tool], timeline: [{ kind: "tool", index: 0 }] };
        }
        break;
      }
      case "subagent": {
        const child = subagents?.[entry.index];
        if (child !== undefined) {
          fragment = { subagents: [child], timeline: [{ kind: "subagent", index: 0 }] };
        }
        break;
      }
    }
    if (fragment !== undefined) {
      const id = `entry:${index}`;
      outputs.push({ ...fragment, nodeId: id });
    }
  }
  if (
    !snapshot.error && text &&
    !entries.some((entry) => entry.kind === "text" && entry.text === text)
  ) {
    outputs.push({
      nodeId: "answer",
      timeline: [{ kind: "text", messageId: "", text: text }],
    });
  }
  return outputs;
}
