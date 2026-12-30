import * as vscode from "vscode";
import { QuickInputCoordinator } from "./quickInput.ts";
import type { FrontendClient } from "./client.ts";
import { type EventFrame, FrontendError } from "./protocol.ts";
import {
  approvalAnswer,
  approvalChoices,
  approvalTitle,
  formatProcessApprovalContext,
  isApprovalRequest,
  planApproval,
  processApprovalDetailRows,
} from "./approval.ts";
import { coerceField, type ElicitField, planElicitation } from "./elicitation.ts";

/** Shared mutable progress so paused QuickInputs and in-webview popovers preserve entered values. */
export interface PendingInputProgress {
  readonly fields: Record<string, string>;
  text?: string;
}

// Reconnects can replay a request. One native dialog owns it.
const pending = new Map<string, Promise<void>>();
const answered = new Set<string>();

/** Presents a pending kernel request through the same native controls for every frontend. */
export function presentFrontendInput(
  frame: EventFrame,
  client: FrontendClient,
  signal?: AbortSignal,
  sessionId?: string,
  coordinator?: QuickInputCoordinator,
  ownerSessionId?: string,
  progress?: PendingInputProgress,
): Promise<void> {
  const id = frame.requestId;
  if (!id || answered.has(id) || signal?.aborted) return Promise.resolve();
  const existing = pending.get(id);
  if (existing) {
    return existing.catch((error) => {
      if (error instanceof DOMException && error.name === "AbortError" && !signal?.aborted) {
        return presentFrontendInput(
          frame,
          client,
          signal,
          sessionId,
          coordinator,
          ownerSessionId,
          progress,
        );
      }
      throw error;
    });
  }
  if (pending.size >= 64) return Promise.reject(new Error("Too many pending input dialogs"));
  const task = present(frame, id, client, signal, sessionId, coordinator, ownerSessionId, progress)
    .catch(
      (error) => {
        if (!(error instanceof FrontendError && error.status === 404)) throw error;
      },
    ).then(() => {
      if (signal?.aborted) return;
      answered.add(id);
      if (answered.size > 2048) answered.delete(answered.values().next().value!);
    }).finally(() => pending.delete(id));
  pending.set(id, task);
  return task;
}

async function present(
  frame: EventFrame,
  id: string,
  client: FrontendClient,
  signal?: AbortSignal,
  sessionId?: string,
  coordinator?: QuickInputCoordinator,
  ownerSessionId?: string,
  progress?: PendingInputProgress,
): Promise<void> {
  const ui = coordinator ?? new QuickInputCoordinator();
  const priority = {
    priority: true,
    pendingOnHide: true,
    cancelButton: true,
    signal,
    scope: ownerSessionId,
  };
  const owner = new vscode.CancellationTokenSource();
  const abort = () => owner.cancel();
  signal?.addEventListener("abort", abort, { once: true });
  const answer = async (
    value: string | Record<string, unknown>,
    action?: "accept" | "always" | "decline" | "cancel",
    explicit = false,
  ) => {
    signal?.throwIfAborted();
    await client.submitInput(id, value, { action, alwaysSendAction: explicit, signal, sessionId });
  };
  try {
    if (isApprovalRequest(frame.kind)) {
      const plan = planApproval(
        frame.prompt ?? "Allow this tool to run?",
        frame.tool,
        frame.reason,
        frame.schema,
        frame.allowAlways === false,
      );
      if (plan.process) {
        const command = formatProcessApprovalContext(plan.argumentContext);
        if (!plan.usable || command === undefined) {
          await ui.pick(
            [{ label: "Decline request" }],
            { title: "The full command details could not be displayed." },
            owner.token,
            priority,
          );
          await answer("", "decline", true);
          return;
        }
        const choices: (vscode.QuickPickItem & { action?: "accept" | "cancel" | "always" })[] = [
          { label: vscode.l10n.t("Cancel"), action: "cancel" },
          ...processApprovalDetailRows(
            [plan.prompt, plan.reason, command].filter(Boolean).join("\n"),
          )
            .map((label) => ({ label, alwaysShow: true })),
          { label: vscode.l10n.t("Run outside sandbox once"), action: "accept" },
          ...(plan.singleUse ? [] : [{
            label: vscode.l10n.t("Allow this exact command in this directory for this session"),
            action: "always" as const,
          }]),
        ];
        const picked = await ui.pick(
          choices,
          {
            title: vscode.l10n.t("Allow this command to run outside the process sandbox?"),
            ignoreFocusOut: true,
          },
          owner.token,
          priority,
        );
        await answer("", approvalAnswer(picked?.action).action, true);
        return;
      }
      const pick = plan.usable
        ? await ui.pick(
          approvalChoices(plan).map((row) => ({ ...row })),
          {
            title: approvalTitle(plan),
            placeHolder: "This tool call needs your approval before it runs",
            ignoreFocusOut: true,
          },
          owner.token,
          priority,
        )
        : await ui.pick(
          [{ label: "Decline request", action: "decline" as const }],
          { title: "Approval details unavailable" },
          owner.token,
          priority,
        );
      await answer("", plan.usable ? approvalAnswer(pick?.action).action : "decline", true);
      return;
    }
    const generic = frame.kind === "request";
    const plan = planElicitation(
      frame.prompt ?? "Input requested",
      frame.schema,
      frame.serverId,
      generic,
    );
    if (!plan) {
      if (generic) {
        await ui.pick(
          [{ label: "Decline request" }],
          { title: "This request's schema cannot be displayed." },
          owner.token,
          priority,
        );
        await answer("", "decline");
        return;
      }
      const value = await ui.input(
        {
          prompt: frame.prompt ?? "REPL input",
          value: progress?.text ?? "",
          password: frame.password === true,
          ignoreFocusOut: true,
        },
        owner.token,
        {
          ...priority,
          onChange: progress
            ? (nextValue) => {
              progress.text = nextValue;
            }
            : undefined,
        },
      );
      if (progress && value !== undefined) progress.text = value;
      await answer(value ?? "");
      return;
    }
    const pick = await ui.pick(
      [
        {
          label: "$(edit) Fill in form",
          description: "Answer every field",
          action: "accept" as const,
        },
        {
          label: "$(circle-slash) Decline",
          description: "Refuse this request",
          action: "decline" as const,
        },
        { label: "$(close) Cancel", description: "Cancel the request", action: "cancel" as const },
      ],
      {
        title: `${plan.prompt}${plan.serverId === undefined ? "" : ` (server ${plan.serverId})`}`,
        placeHolder: generic
          ? "This run asked for structured input"
          : "This MCP server asked for structured input",
        ignoreFocusOut: true,
      },
      owner.token,
      priority,
    );
    if (pick?.action !== "accept") {
      await answer("", pick?.action ?? "cancel");
      return;
    }
    const values: Record<string, unknown> = Object.create(null);
    for (const field of plan.fields) {
      const raw = await promptField(
        field,
        `${plan.prompt}${plan.serverId === undefined ? "" : ` (server ${plan.serverId})`}`,
        owner.token,
        ui,
        ownerSessionId,
        progress,
      );
      if (raw === undefined) {
        await answer("", "cancel");
        return;
      }
      if (progress) progress.fields[field.name] = raw;
      const value = coerceField(field, raw);
      if (!value.ok) {
        await answer("", "cancel");
        vscode.window.setStatusBarMessage(
          `Maieutics: ${value.error} The request was cancelled.`,
          5000,
        );
        return;
      }
      if (value.value !== undefined) values[field.name] = value.value;
    }
    await answer(values, "accept");
  } finally {
    signal?.removeEventListener("abort", abort);
    owner.dispose();
    if (!coordinator) ui.dispose();
  }
}

async function promptField(
  field: ElicitField,
  prompt: string,
  token: vscode.CancellationToken,
  ui: QuickInputCoordinator,
  ownerSessionId?: string,
  progress?: PendingInputProgress,
): Promise<string | undefined> {
  const title = `${prompt} — ${field.title}${field.required ? "" : " (optional)"}`;
  const saved = progress && Object.hasOwn(progress.fields, field.name)
    ? progress.fields[field.name]
    : undefined;
  const initialValue = saved ?? field.defaultValue;
  if (field.enumValues) {
    return (await ui.pick(
      field.enumValues.map((value) => ({
        label: value,
        description: value === initialValue ? "default" : undefined,
      })),
      {
        title,
        placeHolder: field.description,
        ignoreFocusOut: true,
      },
      token,
      { priority: true, pendingOnHide: true, cancelButton: true, scope: ownerSessionId },
    ))?.label;
  }
  if (field.type === "boolean") {
    const pick = await ui.pick(
      [{ label: "$(check) Yes", value: "true" }, { label: "$(circle-slash) No", value: "false" }],
      { title, placeHolder: field.description, ignoreFocusOut: true },
      token,
      { priority: true, pendingOnHide: true, cancelButton: true, scope: ownerSessionId },
    );
    return pick?.value;
  }
  return await ui.input(
    {
      title,
      prompt: field.description,
      value: initialValue,
      validateInput: (value) => {
        const result = coerceField(field, value);
        return result.ok ? undefined : result.error;
      },
      ignoreFocusOut: true,
    },
    token,
    {
      priority: true,
      pendingOnHide: true,
      cancelButton: true,
      scope: ownerSessionId,
      onChange: progress
        ? (nextValue) => {
          progress.fields[field.name] = nextValue;
        }
        : undefined,
    },
  );
}
