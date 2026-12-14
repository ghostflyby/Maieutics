/**
 * Pure pick-model for the session task surface (ADR 0028): turns task list
 * entries into quick-pick rows and decides what executing a row does —
 * working tasks cancel by URI, settled tasks show their bounded detail.
 * No vscode or network imports, so the decisions are unit-testable. Unknown
 * task kinds are tolerated (ADR 0031): they render generically and cancel by
 * URI like any other authority.
 */

import type { TaskListEntry } from "./protocol.ts";
import {
  isSettled,
  shortTaskId,
  taskDetailText,
  taskStatusLabel,
} from "../maieutics-ui/core/taskPlane.ts";

export { isSettled, shortTaskId, taskDetailText, taskStatusLabel };

/** What executing one picked row does: the row's task rides along so the
 * caller can route the cancel (run cancel for agent children, the task
 * endpoint for everything else) without re-finding the entry. */
export type TaskPickAction =
  | { kind: "cancel"; task: TaskListEntry }
  | { kind: "detail"; task: TaskListEntry };

/** One quick-pick row (structurally a vscode.QuickPickItem plus the action). */
export interface TaskPick {
  label: string;
  description: string;
  detail?: string;
  action: TaskPickAction;
}

/** Why the task list is empty, so the surface explains itself: a fresh install has
 * no subagent activity yet, and one-shot terminals only surface on timeout. */
export const TasksEmptyHint = "Subagent runs and retained reports appear here. " +
  "Timed-out one-shot terminal commands appear until closed.";

/** The quick-pick rows, server order (newest children first is the server's
 * choice, not ours). */
export function taskPicks(tasks: readonly TaskListEntry[]): TaskPick[] {
  return tasks.map((task) => ({
    label: `${kindIcon(task.kind)} ${task.kind} ${shortTaskId(task)}`,
    description: taskStatusLabel(task),
    detail: pickDetail(task),
    action: isSettled(task.status) ? { kind: "detail", task } : { kind: "cancel", task },
  }));
}

function kindIcon(kind: string): string {
  if (kind === "agent") return "$(git-branch)";
  if (kind === "terminal") return "$(terminal)";
  return "$(circle-outline)";
}

/** The one-line pick detail: the report's first line when there is one, else
 * the one-shot's terminal state, else the server's own description. */
function pickDetail(task: TaskListEntry): string | undefined {
  const report = task.agent?.report;
  if (report !== undefined && report.length > 0) {
    const firstLine = report.split("\n", 1)[0];
    const preview = firstLine.length > 120 ? `${firstLine.slice(0, 120)}…` : firstLine;
    return task.agent?.reportTruncated === true ? `${preview} (truncated)` : preview;
  }
  if (task.terminal !== undefined) {
    return `terminal session ${task.terminal.sessionId} · ${task.terminal.state}`;
  }
  return task.description;
}
