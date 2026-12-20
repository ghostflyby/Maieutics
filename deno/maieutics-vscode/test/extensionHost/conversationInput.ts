import * as vscode from "vscode";
import type { FrontendClient } from "../../client.ts";
import { ConversationInteractions } from "../../conversationInteractions.ts";
import { ConversationPanel } from "../../conversationPanels.ts";
import type { EventFrame } from "../../protocol.ts";
import { waitForStartup } from "../../startupWait.ts";
import { openWorkbenchProbe, waitForQuickPick } from "./workbenchProbe.ts";
import { QuickInputCoordinator } from "../../quickInput.ts";

export async function testQuickInputCoordination(): Promise<void> {
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(20_000)]);
  const probe = await openWorkbenchProbe(signal);
  const ui = new QuickInputCoordinator();
  const scope = "session-a";
  let answered = false;
  try {
    const navigation = ui.input(
      { title: "Maieutics navigation draft", value: "preserved value" },
      undefined,
      { signal },
    );
    await waitForQuickPick(probe, "Maieutics navigation draft");
    const approval = ui.pick(
      [{ label: "Explicitly accept", action: "accept" }],
      { title: "Maieutics priority request" },
      undefined,
      { signal, priority: true, pendingOnHide: true, scope },
    ).then((value) => {
      answered = true;
      return value;
    });
    await waitForQuickPick(probe, "Maieutics priority request");
    await vscode.commands.executeCommand("workbench.action.closeQuickOpen");
    await waitForQuickPick(probe, "Maieutics navigation draft");
    if (
      answered || ui.pending !== 1 || !ui.hasPaused(scope) || ui.hasPaused("session-b")
    ) {
      throw new Error("Hiding a pending request submitted an implicit answer.");
    }
    ui.reopen("session-b");
    if (!ui.hasPaused(scope)) throw new Error("Reopening another session consumed the request.");
    ui.reopen(scope);
    await waitForQuickPick(probe, "Maieutics priority request");
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    if ((await approval)?.action !== "accept") throw new Error("Explicit approval was lost.");
    await waitForQuickPick(probe, "Maieutics navigation draft");
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    if (await navigation !== "preserved value") {
      throw new Error("Preemption discarded a partially filled navigation form.");
    }
  } finally {
    lifetime.abort();
    ui.dispose();
    probe.dispose();
  }
}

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
    capabilities: () => Promise.resolve({ conversationView: { version: 1 } }),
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

export async function testHistoricalConversationReplay(): Promise<void> {
  const signal = AbortSignal.timeout(10_000);
  const replayed = Promise.withResolvers<void>();
  const activity: boolean[] = [];
  const outcomes: string[] = [];
  const client = {
    async *events(_id: string, { signal }: { signal: AbortSignal }): AsyncGenerator<EventFrame> {
      yield { type: "hello" };
      yield { type: "run.started", runId: "history", runActive: false };
      yield { type: "run.completed", runId: "history" };
      yield { type: "run.started", runId: "legacy-history" };
      yield { type: "run.failed", runId: "legacy-history" };
      replayed.resolve();
      await waitForStartup(new Promise<void>(() => {}), signal);
    },
  } as unknown as FrontendClient;
  const interactions = new ConversationInteractions(
    "d".repeat(32),
    console.log,
    (running) => activity.push(running),
    (outcome) => outcomes.push(outcome),
    () => {},
  );
  interactions.attach({ visible: () => false, title: () => {} });
  try {
    await interactions.ready(client, signal);
    await waitForStartup(replayed.promise, signal);
    if (activity.length || outcomes.length) {
      throw new Error("Replaying settled runs marked the hidden conversation busy or notified it");
    }
  } finally {
    await interactions.stop();
  }
}

export async function testProcessApprovalCancellation(): Promise<void> {
  const signal = AbortSignal.timeout(20_000);
  const probe = await openWorkbenchProbe(signal);
  const settle = Promise.withResolvers<void>();
  const settled = Promise.withResolvers<void>();
  const activity: boolean[] = [];
  const outcomes: string[] = [];
  const answers: string[] = [];
  const client = {
    async *events(_id: string, { signal }: { signal: AbortSignal }): AsyncGenerator<EventFrame> {
      yield { type: "hello" };
      yield { type: "run.started", runId: "live", runActive: true };
      yield {
        type: "input.request",
        kind: "approval",
        requestId: "approve-cancellable-process",
        tool: "process_spawn",
        allowAlways: false,
        schema: {
          description: JSON.stringify({ workingDirectory: "/fixture-work", argv: ["/bin/echo"] }),
        },
      };
      await waitForStartup(settle.promise, signal);
      yield { type: "run.failed", runId: "live" };
      settled.resolve();
      await waitForStartup(new Promise<void>(() => {}), signal);
    },
    submitInput(id: string) {
      answers.push(id);
      return Promise.resolve();
    },
  } as unknown as FrontendClient;
  const interactions = new ConversationInteractions(
    "d".repeat(32),
    console.log,
    (running) => activity.push(running),
    (outcome) => outcomes.push(outcome),
    () => {},
  );
  interactions.attach({ visible: () => false, title: () => {} });
  try {
    await interactions.ready(client, signal);
    await waitForQuickPick(probe, "Allow this command to run outside the process sandbox?");
    settle.resolve();
    await waitForStartup(settled.promise, signal);
    await probe.inspect(
      `new Promise(resolve => {
        if (location.protocol !== "vscode-file:") return resolve(null);
        const check = () => {
          const widget = document.querySelector(".quick-input-widget");
          if (!widget?.getBoundingClientRect().height) resolve(true);
          else requestAnimationFrame(check);
        };
        check();
      })`,
      (value): value is true => value === true,
    );
    if (answers.length || activity.join(",") !== "true,false" || outcomes.join(",") !== "failed") {
      throw new Error(
        "A live terminal must close process approval without answering and report once",
      );
    }
  } finally {
    await interactions.stop();
    probe.dispose();
  }
}
