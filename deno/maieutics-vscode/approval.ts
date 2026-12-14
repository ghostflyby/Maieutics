/** Tool-approval planning (ADR 0044).
 *
 * An `input.request` frame carrying `kind: "approval"` asks whether one model
 * tool call may execute. This module turns that frame into a presentation plan
 * and maps the user's pick back to the answer's `action`, so the decision
 * vocabulary lives in one place. Pure: no vscode imports, so planning and
 * mapping are unit-testable. */

export interface ApprovalPlan {
  /** The tool awaiting the decision. */
  readonly toolName: string;
  /** The frame's prompt (already policy-composed server-side). */
  readonly prompt: string;
  /** Why the tool needs approval. */
  readonly reason?: string;
  /** Read-only argument context the server attached, when present. */
  readonly argumentContext?: string;
  /** Whether the request is usable: a plan without a tool name cannot be
   * answered meaningfully, so callers fall back to the plain input box. */
  readonly usable: boolean;
  readonly process: boolean;
  readonly singleUse: boolean;
}

/** The four decisions a user can make. `always` is the session-scoped one. */
export type ApprovalAction = "accept" | "always" | "decline" | "cancel";

/** Whether one frame is an approval request. Servers predating the discriminator
 * never send `kind`, so only an explicit `approval` counts — an elicitation must
 * not be misread as an approval. */
export function isApprovalRequest(kind: unknown): boolean {
  return kind === "approval";
}

/** Builds the plan for one approval frame. */
export function planApproval(
  prompt: string,
  toolName: unknown,
  reason: unknown,
  schema: unknown,
  singleUse = false,
): ApprovalPlan {
  const name = typeof toolName === "string" ? toolName.trim() : "";
  const kind = typeof schema === "object" && schema !== null
    ? (schema as Record<string, unknown>)["x-maieutics-approval"]
    : undefined;
  const process = kind === "process" || (kind === undefined && singleUse);
  return {
    process,
    singleUse,
    toolName: name,
    prompt,
    reason: typeof reason === "string" && reason.trim().length > 0 ? reason : undefined,
    argumentContext: readArgumentContext(schema, process),
    usable: name.length > 0,
  };
}

/** Command approvals need the complete JSON. Other tool approvals use a preview. */
function readArgumentContext(schema: unknown, singleUse: boolean): string | undefined {
  if (typeof schema !== "object" || schema === null) return undefined;
  const description = (schema as Record<string, unknown>).description;
  if (typeof description !== "string") return undefined;
  const trimmed = description.trim();
  if (trimmed.length === 0 || trimmed === "{}") return undefined;
  if (trimmed.length <= 2048) return trimmed;
  return singleUse ? undefined : `${trimmed.slice(0, 2048)}…`;
}

/** Formats the read-only command while visibly escaping controls and bidi marks. */
export function formatProcessApprovalContext(context: string | undefined): string | undefined {
  if (context === undefined) return undefined;
  try {
    const { workingDirectory, argv } = JSON.parse(context);
    if (
      typeof workingDirectory !== "string" || !Array.isArray(argv) ||
      argv.length === 0 || !argv.every((argument) => typeof argument === "string")
    ) return undefined;
    return JSON.stringify({ workingDirectory, argv }, null, 2)
      .replace(
        /[\u007f-\u009f\p{Cf}\p{Zl}\p{Zp}]/gu,
        (character) => `\\u{${character.codePointAt(0)?.toString(16)}}`,
      );
  } catch {
    return undefined;
  }
}

/** Keep the whole command readable in the scrolling picker, including long arguments. */
export function processApprovalDetailRows(text: string): string[] {
  const rows: string[] = [];
  for (const line of text.replaceAll("$(", "\\u0024(").split("\n")) {
    const characters = Array.from(line);
    for (let start = 0; start < characters.length; start += 32) {
      rows.push(characters.slice(start, start + 32).join(""));
    }
  }
  return rows;
}

/** Decisions available for this tool and target. */
export function approvalChoices(plan: ApprovalPlan): readonly {
  readonly label: string;
  readonly description: string;
  readonly action: ApprovalAction;
}[] {
  return [
    {
      label: "$(check) Allow once",
      description: `Run '${plan.toolName}' this time`,
      action: "accept",
    },
    ...(plan.singleUse ? [] : [{
      label: "$(verified) Allow for this target",
      description: `Run '${plan.toolName}' for this target for the rest of this session`,
      action: "always" as const,
    }]),
    { label: "$(circle-slash) Deny", description: "Do not run this call", action: "decline" },
    { label: "$(close) Cancel", description: "Dismiss without deciding", action: "cancel" },
  ];
}

/** The title for the approval pick, carrying the reason and argument context so
 * the user decides with the same evidence the model had. */
export function approvalTitle(plan: ApprovalPlan): string {
  const parts = [plan.prompt];
  if (plan.reason !== undefined && !plan.prompt.includes(plan.reason)) parts.push(plan.reason);
  if (plan.argumentContext !== undefined) parts.push(`Arguments: ${plan.argumentContext}`);
  return parts.join("\n\n");
}

/** The answer body for one picked action. A dismissal (`undefined`) and an
 * explicit cancel both deny: the kernel treats every non-accept action as a
 * denial, and a dismissed dialog must not be read as consent. */
export function approvalAnswer(action: ApprovalAction | undefined): {
  readonly value: string;
  readonly action: ApprovalAction;
} {
  return { value: "", action: action ?? "cancel" };
}
