import { assertEquals, assertStringIncludes } from "@std/assert";
import { isSettled, shortTaskId, taskDetailText, taskStatusLabel } from "./taskPlane.ts";
import type { TaskListEntry } from "../../maieutics-frontend/frontendProtocol.ts";

const agentTask: TaskListEntry = {
  uri: "task://agent/session/0123456789abcdef0123456789abcdef",
  kind: "agent",
  status: "working",
  agent: { agentSessionId: "session", runId: "0123456789abcdef0123456789abcdef" },
};

const terminalTask: TaskListEntry = {
  uri: "task://terminal/session/terminal-id",
  kind: "terminal",
  status: "complete",
  description: "sleep 60",
  terminal: {
    agentSessionId: "session",
    sessionId: "terminal-id",
    state: "completed",
    exitCode: 0,
  },
};

Deno.test("settled statuses are the terminal vocabulary and unknown stays cancellable", () => {
  for (const status of ["complete", "fail", "cancel"]) assertEquals(isSettled(status), true);
  for (const status of ["working", "unknown", undefined]) assertEquals(isSettled(status), false);
});

Deno.test("short ids come from the authority detail and fall back to the URI", () => {
  assertEquals(shortTaskId(agentTask), "89abcdef");
  assertEquals(shortTaskId(terminalTask), "minal-id");
  assertEquals(
    shortTaskId({ ...terminalTask, terminal: undefined, agent: undefined }),
    "minal-id",
  );
});

Deno.test("status labels name the exit code of settled one-shots", () => {
  assertEquals(taskStatusLabel(terminalTask), "complete · exit 0");
  assertEquals(taskStatusLabel({ ...terminalTask, terminal: undefined }), "complete");
  assertEquals(taskStatusLabel({ ...terminalTask, status: undefined }), "unknown · exit 0");
  assertEquals(
    taskStatusLabel({ ...terminalTask, status: undefined, terminal: undefined }),
    "unknown",
  );
});

Deno.test("detail text carries identity, terminal state, and description only", () => {
  const text = taskDetailText(terminalTask);
  assertStringIncludes(text, "terminal task minal-id — complete · exit 0");
  assertStringIncludes(text, terminalTask.uri);
  assertStringIncludes(text, "terminal session terminal-id is completed (exit 0)");
  assertStringIncludes(text, "sleep 60");
});

Deno.test("retained child reports show history, preview bounds and usage", () => {
  const task: TaskListEntry = {
    ...agentTask,
    status: "complete",
    historical: true,
    agent: {
      agentSessionId: "session",
      runId: "0123456789abcdef0123456789abcdef",
      report: "child answer",
      reportTruncated: true,
      usage: { inputTokens: 3, outputTokens: 4 },
    },
  };
  assertEquals(taskStatusLabel(task), "complete · history");
  assertEquals(isSettled(task.status), true);
  const detail = taskDetailText(task);
  assertStringIncludes(detail, "child answer");
  assertStringIncludes(detail, "(report preview truncated)");
  assertStringIncludes(detail, "3 in / 4 out");
});
