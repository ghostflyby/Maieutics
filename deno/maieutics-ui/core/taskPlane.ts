import type { TaskListEntry, TaskSnapshot } from "../../maieutics-frontend/frontendProtocol.ts";

/** A task whose lifecycle already ended: cancelling is idempotent, so there is
 * nothing to do but look at it. An unknown or missing status is treated as
 * unsettled — the cancel endpoint answers a terminal task unchanged, so
 * offering cancel on a stale status is always safe. */
export function isSettled(status: string | undefined): boolean {
  return status === "complete" || status === "fail" || status === "cancel";
}

/** The short display id: the authority's tail id when its detail is present
 * (the agent child's run id, the terminal session id), else the URI's last
 * path segment. Eight characters are enough to tell tasks apart. */
export function shortTaskId(task: TaskListEntry | TaskSnapshot): string {
  const candidate = task.agent?.runId ?? task.terminal?.sessionId ?? lastUriSegment(task.uri);
  return candidate.slice(-8);
}

/** The status word plus what sharpens it (a one-shot's exit code). Absent
 * statuses render as "unknown" instead of guessing. */
export function taskStatusLabel(task: TaskListEntry | TaskSnapshot): string {
  const status = task.status ?? "unknown";
  const exitCode = task.terminal?.exitCode;
  if (task.historical) return `${status} · history`;
  return exitCode === undefined ? status : `${status} · exit ${exitCode}`;
}

/** The bounded detail text of one task: identity, status, and whatever the
 * plane carries — a one-shot's terminal state or the child's report preview
 * and usage. Never fetches anything and never carries a transcript. */
export function taskDetailText(task: TaskListEntry | TaskSnapshot): string {
  const lines = [
    `${task.kind} task ${shortTaskId(task)} — ${taskStatusLabel(task)}`,
    task.uri,
  ];
  if (task.terminal !== undefined) {
    lines.push(
      `terminal session ${task.terminal.sessionId} is ${task.terminal.state}` +
        (task.terminal.exitCode === undefined ? "" : ` (exit ${task.terminal.exitCode})`),
    );
  }
  const description = "description" in task ? task.description : undefined;
  if (description !== undefined && description.length > 0) lines.push(description);

  const agent = task.agent;
  if (agent?.report !== undefined && agent.report.length > 0) {
    lines.push("", agent.report);
    if (agent.reportTruncated === true) lines.push("(report preview truncated)");
  }
  const usage = agent?.usage;
  if (usage !== undefined) {
    const parts: string[] = [];
    if (usage.inputTokens !== undefined) parts.push(`${usage.inputTokens} in`);
    if (usage.outputTokens !== undefined) parts.push(`${usage.outputTokens} out`);
    if (parts.length > 0) lines.push(`usage: ${parts.join(" / ")}`);
  }
  return lines.join("\n");
}

function lastUriSegment(uri: string): string {
  const withoutQuery = uri.split("?", 1)[0];
  const segment = withoutQuery.split("/").at(-1) ?? withoutQuery;
  return segment.length > 0 ? segment : uri;
}
