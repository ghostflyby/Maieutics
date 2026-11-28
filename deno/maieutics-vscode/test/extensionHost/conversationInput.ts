import * as vscode from "vscode";
import type { FrontendClient } from "../../client.ts";
import { ConversationInteractions } from "../../conversationInteractions.ts";
import { ConversationPanel } from "../../conversationPanels.ts";
import type { EventFrame } from "../../protocol.ts";
import { waitForStartup } from "../../startupWait.ts";
import { openWorkbenchProbe, waitForQuickPick } from "./workbenchProbe.ts";

export async function testBackgroundConversationInput(): Promise<void> {
  const extension = vscode.extensions.getExtension("ghostflyby.maieutics-vscode");
  if (!extension) throw new Error("Maieutics extension missing");
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(20_000)]);
  const probe = await openWorkbenchProbe(signal);
  const sessionId = "c".repeat(32);
  const runId = "conversation-with-input";
  const projectionStopped = Promise.withResolvers<void>();
  const projectionReady = Promise.withResolvers<void>();
  const allowFirst = Promise.withResolvers<void>();
  const firstAnswered = Promise.withResolvers<void>();
  const secondAnswered = Promise.withResolvers<void>();
  const nativeStopped = Promise.withResolvers<void>();
  const finished = Promise.withResolvers<string>();
  const closing: Promise<void>[] = [];
  const answers: { id: string; action?: string; explicit?: boolean }[] = [];
  const fake = {
    sessionInfo: () => Promise.resolve({ id: sessionId, turns: 0 }),
    async *conversationEvents(_id: string, viewSignal: AbortSignal) {
      try {
        yield {
          type: "view.snapshot",
          page: { sessionId, epoch: "background", revision: "0", total: 0, entries: [] },
          activeRunId: runId,
        };
        projectionReady.resolve();
        await waitForStartup(new Promise<void>(() => {}), viewSignal);
      } finally {
        projectionStopped.resolve();
      }
    },
    async *events(_id: string, options: { signal: AbortSignal }): AsyncGenerator<EventFrame> {
      try {
        yield { type: "hello" };
        yield { type: "run.started", runId };
        await waitForStartup(allowFirst.promise, options.signal);
        yield {
          type: "input.request",
          kind: "approval",
          requestId: "hide-approval",
          runId,
          prompt: "Approval across hide",
          tool: "read_file",
        };
        await waitForStartup(firstAnswered.promise, options.signal);
        yield { type: "run.completed", runId: "child-of-background-run" };
        yield {
          type: "input.request",
          kind: "approval",
          requestId: "close-approval",
          runId,
          prompt: "Approval across close",
          tool: "read_file",
        };
        await waitForStartup(secondAnswered.promise, options.signal);
        yield { type: "run.completed", runId };
        await waitForStartup(new Promise<void>(() => {}), options.signal);
      } finally {
        nativeStopped.resolve();
      }
    },
    submitInput(
      id: string,
      _value: string,
      options: { action?: string; alwaysSendAction?: boolean },
    ) {
      answers.push({ id, action: options.action, explicit: options.alwaysSendAction });
      if (id === "hide-approval") firstAnswered.resolve();
      if (id === "close-approval") secondAnswered.resolve();
      return Promise.resolve();
    },
  } as unknown as FrontendClient;
  const panel = vscode.window.createWebviewPanel(
    "maieutics-background-input-test",
    "Background Approval",
    vscode.ViewColumn.Active,
  );
  const interactions = new ConversationInteractions(
    sessionId,
    console.log,
    () => {},
    (outcome) => finished.resolve(outcome),
    () => closing.push(interactions.stop()),
  );
  let cover: vscode.WebviewPanel | undefined;
  try {
    new ConversationPanel(
      panel,
      extension.extensionUri,
      sessionId,
      () => Promise.resolve(fake),
      console.log,
      (task) => closing.push(task),
      undefined,
      undefined,
      interactions,
    );
    await waitForStartup(projectionReady.promise, signal);
    allowFirst.resolve();
    await waitForQuickPick(probe, "Approval across hide");
    cover = vscode.window.createWebviewPanel(
      "maieutics-background-input-cover",
      "Cover the approval's conversation",
      panel.viewColumn ?? vscode.ViewColumn.Active,
    );
    await waitForStartup(projectionStopped.promise, signal);
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    await waitForStartup(firstAnswered.promise, signal).catch((error) => {
      throw new Error("Hiding the conversation prevented the approval from reaching the kernel", {
        cause: error,
      });
    });
    await waitForQuickPick(probe, "Approval across close");
    panel.dispose();
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    await waitForStartup(secondAnswered.promise, signal).catch((error) => {
      throw new Error("Closing the conversation prevented the approval from reaching the kernel", {
        cause: error,
      });
    });
    if (
      await waitForStartup(finished.promise, signal) !== "completed" ||
      answers.length !== 2 || answers.some(({ action, explicit }) =>
        action !== "accept" || !explicit
      )
    ) {
      throw new Error(
        `Background run lost its approval or terminal outcome: ${JSON.stringify(answers)}`,
      );
    }
    await waitForStartup(nativeStopped.promise, signal);
  } finally {
    panel.dispose();
    cover?.dispose();
    await interactions.stop();
    await Promise.all(closing);
    lifetime.abort();
    probe.dispose();
  }
}
