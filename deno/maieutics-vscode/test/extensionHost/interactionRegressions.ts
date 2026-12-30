import * as vscode from "vscode";
import type { FrontendClient } from "../../client.ts";
import { uploadAttachment } from "../../attachments.ts";
import { ConversationInteractions } from "../../conversationInteractions.ts";
import { presentFrontendInput } from "../../inputPresentation.ts";
import { QuickInputCoordinator } from "../../quickInput.ts";
import { waitForStartup } from "../../startupWait.ts";
import type { StructuredInput } from "../../../maieutics-frontend/frontendInput.ts";
import { openWorkbenchProbe, waitForQuickPick } from "./workbenchProbe.ts";

export async function testNativeImageSubmission(): Promise<void> {
  const folder = vscode.workspace.workspaceFolders?.[0];
  if (!folder) throw new Error("Missing isolated test workspace");
  const directory = vscode.Uri.joinPath(folder.uri, `attachments-${crypto.randomUUID()}`);
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(20_000)]);
  const bytes = new Uint8Array([0, 137, 255, 10]);
  const submissions: StructuredInput[] = [];
  const client = {
    async *events(_id: string, { signal }: { signal: AbortSignal }) {
      yield { type: "hello" };
      await waitForStartup(new Promise<void>(() => {}), signal);
    },
    uploadObject(_id: string, payload: Uint8Array) {
      if (
        payload.length !== bytes.length || payload.some((value, index) => value !== bytes[index])
      ) {
        throw new Error("Native upload changed binary bytes");
      }
      return Promise.resolve({ sha256: "a".repeat(64), byteLength: bytes.length });
    },
    submitTurn() {
      throw new Error("Percent-prefixed prose bypassed the busy queue");
    },
    enqueue(_id: string, input: StructuredInput) {
      if (typeof input !== "object") {
        throw new Error("Percent-prefixed prose lost structured input");
      }
      submissions.push(input);
      return Promise.resolve({ kind: "queue", itemId: String(submissions.length) });
    },
  } as unknown as FrontendClient;
  const native = new ConversationInteractions(
    "a".repeat(32),
    () => {},
    () => {},
    () => {},
    () => {},
  );
  try {
    await vscode.workspace.fs.createDirectory(directory);
    await native.ready(client, signal);
    native.observeRun("active");
    for (
      const [name, mediaType] of [
        ["image.PNG", "image/png"],
        ["image.jpg", "image/jpeg"],
        ["image.JPEG", "image/jpeg"],
        ["image.gif", "image/gif"],
        ["image.webp", "image/webp"],
        ["opaque.bin", "application/octet-stream"],
      ]
    ) {
      const file = vscode.Uri.joinPath(directory, name);
      await vscode.workspace.fs.writeFile(file, bytes);
      const context = await uploadAttachment(client, "a".repeat(32), file, signal);
      await native.submit(client, {
        text: "%-encoded URLs [literal](skill://example)",
        context: [context],
      }, true);
      const delivered = submissions.at(-1)?.context?.[0];
      if (
        delivered?.kind !== "object" || delivered.mediaType !== mediaType || delivered.name !== name
      ) {
        throw new Error(`Native attachment lost the model media declaration: ${name}`);
      }
    }
  } finally {
    lifetime.abort();
    await native.stop();
    await vscode.workspace.fs.delete(directory, { recursive: true });
  }
}

export async function testPendingFormCancellation(): Promise<void> {
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(40_000)]);
  const probe = await openWorkbenchProbe(signal);
  const ui = new QuickInputCoordinator();
  const answers: string[] = [];
  const client = {
    submitInput(_id: string, _value: unknown, options: { action: string }) {
      answers.push(options.action);
      return Promise.resolve();
    },
  } as unknown as FrontendClient;
  try {
    for (
      const [index, field] of [
        { type: "string" },
        { type: "boolean" },
        { type: "string", enum: ["alpha", "beta"] },
      ].entries()
    ) {
      const title = `Pending field ${index}`;
      const presented = presentFrontendInput(
        {
          type: "input.request",
          requestId: `field-cancellation-${index}`,
          kind: "request",
          prompt: title,
          schema: {
            type: "object",
            properties: { field: { ...field, title: "Field" } },
            required: ["field"],
          },
        },
        client,
        signal,
        "a".repeat(32),
        ui,
      );
      await waitForQuickPick(probe, title);
      await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
      await waitForQuickPick(probe, `${title} — Field`);
      await vscode.commands.executeCommand("workbench.action.closeQuickOpen");
      await probe.inspect(
        `new Promise(resolve => {
        if (location.protocol !== "vscode-file:") return resolve(null);
        const check = () => {
          if (document.body.textContent.includes("Input is still pending")) {
            observer.disconnect(); resolve(true);
          }
        };
        const observer = new MutationObserver(check);
        observer.observe(document.body, {subtree:true,childList:true,characterData:true}); check();
      })`,
        (value): value is true => value === true,
      );
      if (answers.length !== index || ui.pending !== 1) {
        throw new Error("Hiding a field answered its request");
      }
      ui.reopen();
      await waitForQuickPick(probe, `${title} — Field`);
      await probe.inspect(
        `(() => {
        if (location.protocol !== "vscode-file:") return null;
        const widget = document.querySelector(".quick-input-widget");
        const button = [...widget.querySelectorAll("[aria-label], [title]")].find(node =>
          node.getAttribute("aria-label") === "Cancel request" || node.getAttribute("title") === "Cancel request");
        if (!button) throw new Error("Pending field has no explicit Cancel request button");
        button.click(); return true;
      })()`,
        (value): value is true => value === true,
      );
      await presented;
      if (answers.length !== index + 1 || answers[index] !== "cancel") {
        throw new Error("Explicit field cancellation was lost");
      }
    }
  } finally {
    lifetime.abort();
    ui.dispose();
    probe.dispose();
  }
}

export async function testInputResolvedAndQuickPickEmptyEnter(): Promise<void> {
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(20_000)]);
  const probe = await openWorkbenchProbe(signal);
  const resolved = Promise.withResolvers<void>();
  const answers: string[] = [];
  const client = {
    async *events(_id: string, { signal: streamSignal }: { signal: AbortSignal }) {
      yield { type: "hello" };
      yield { type: "run.started", runId: "active-run", runActive: true };
      yield {
        type: "input.request",
        kind: "approval",
        requestId: "unscoped-approval-1",
        runId: "active-run",
        prompt: "Approve resolved test",
        tool: "read_file",
      };
      await waitForStartup(resolved.promise, streamSignal);
      yield { type: "input.resolved", requestId: "unscoped-approval-1" };
      await waitForStartup(new Promise<void>(() => {}), streamSignal);
    },
    submitInput(id: string) {
      answers.push(id);
      return Promise.resolve();
    },
  } as unknown as FrontendClient;
  const interactions = new ConversationInteractions(
    "b".repeat(32),
    console.log,
    () => {},
    () => {},
    () => {},
  );
  interactions.attach({ visible: () => true, title: () => {} });
  try {
    await interactions.ready(client, signal);
    await waitForQuickPick(probe, "Approve resolved test");
    // Filtering to zero items and pressing Enter must not dismiss/cancel the priority QuickPick.
    await probe.inspect(
      `(() => {
        if (location.protocol !== "vscode-file:") return null;
        const input = document.querySelector(".quick-input-widget input");
        if (!input) throw new Error("Missing QuickPick filter input");
        input.value = "zzzxxyyzz_no_match";
        input.dispatchEvent(new Event("input", { bubbles: true }));
        input.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", keyCode: 13, bubbles: true }));
        return true;
      })()`,
      (value): value is true => value === true,
    );
    if (answers.length > 0 || interactions.quickInputs.pending !== 1) {
      throw new Error("Pressing Enter with zero QuickPick matches cancelled the pending approval");
    }
    resolved.resolve();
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
    if (answers.length > 0) {
      throw new Error("input.resolved triggered an answer instead of retiring the QuickPick");
    }
  } finally {
    lifetime.abort();
    await interactions.stop();
    probe.dispose();
  }
}

export async function testPendingFormProgressSharedAcrossPauseAndResume(): Promise<void> {
  const lifetime = new AbortController();
  const signal = AbortSignal.any([lifetime.signal, AbortSignal.timeout(40_000)]);
  const probe = await openWorkbenchProbe(signal);
  const submitted: { id: string; value: unknown; action?: string }[] = [];
  const client = {
    async *events(_id: string, { signal: streamSignal }: { signal: AbortSignal }) {
      yield { type: "hello" };
      yield {
        type: "input.request",
        requestId: "multi-field-progress",
        kind: "request",
        scoped: true,
        prompt: "Shared progress form",
        schema: {
          type: "object",
          properties: {
            first: { type: "string", title: "First" },
            input: { type: "string", title: "Input" },
          },
          required: ["first", "input"],
        },
      };
      await waitForStartup(new Promise<void>(() => {}), streamSignal);
    },
    submitInput(id: string, value: unknown, options: { action?: string }) {
      submitted.push({ id, value, action: options.action });
      return Promise.resolve();
    },
  } as unknown as FrontendClient;
  const interactions = new ConversationInteractions(
    "e".repeat(32),
    console.log,
    () => {},
    () => {},
    () => {},
  );
  interactions.attach({ visible: () => true, title: () => {} });
  try {
    await interactions.ready(client, signal);
    await waitForQuickPick(probe, "Shared progress form");
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    await waitForQuickPick(probe, "Shared progress form — First");
    await probe.inspect(
      `(() => {
        if (location.protocol !== "vscode-file:") return null;
        const input = document.querySelector(".quick-input-widget input");
        if (!input) throw new Error("Missing First field input");
        input.value = "alpha-value";
        input.dispatchEvent(new Event("input", { bubbles: true }));
        return true;
      })()`,
      (value): value is true => value === true,
    );
    await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
    await waitForQuickPick(probe, "Shared progress form — Input");
    await probe.inspect(
      `(() => {
        if (location.protocol !== "vscode-file:") return null;
        const input = document.querySelector(".quick-input-widget input");
        if (!input) throw new Error("Missing Input field input");
        input.value = "partial-beta";
        input.dispatchEvent(new Event("input", { bubbles: true }));
        return true;
      })()`,
      (value): value is true => value === true,
    );
    await vscode.commands.executeCommand("workbench.action.closeQuickOpen");
    const pending = interactions.pendingRequests();
    if (pending.length !== 1) {
      throw new Error(`Expected one pending request after pause, got ${pending.length}`);
    }
    const firstField = pending[0].fields?.find((field) => field.name === "first");
    const inputField = pending[0].fields?.find((field) => field.name === "input");
    if (firstField?.initialValue !== "alpha-value") {
      throw new Error(
        `Paused QuickInput lost first field value: ${JSON.stringify(firstField)}`,
      );
    }
    if (inputField?.initialValue !== "partial-beta") {
      throw new Error(
        `Paused QuickInput lost input field draft: ${JSON.stringify(inputField)}`,
      );
    }
    interactions.updateRequestDraft("multi-field-progress", {
      kind: "elicitation",
      fields: { input: "edited-in-popover" },
    });
    const updatedInputField = interactions.pendingRequests()[0]?.fields?.find((field) =>
      field.name === "input"
    );
    if (updatedInputField?.initialValue !== "edited-in-popover") {
      throw new Error(
        `Updating structured field named input did not persist draft: ${
          JSON.stringify(updatedInputField)
        }`,
      );
    }
    await interactions.answerRequest(
      client,
      "multi-field-progress",
      {
        action: "accept",
        value: { first: firstField.initialValue, input: "final-beta" },
      },
      signal,
    );
    if (
      submitted.length !== 1 ||
      submitted[0].action !== "accept" ||
      JSON.stringify(submitted[0].value) !==
        JSON.stringify({ first: "alpha-value", input: "final-beta" })
    ) {
      throw new Error(`Unexpected submitted answer: ${JSON.stringify(submitted)}`);
    }
    if (interactions.pendingRequests().length !== 0 || interactions.quickInputs.pending !== 0) {
      throw new Error("Answering via webview popover did not retire the paused QuickInput");
    }
  } finally {
    lifetime.abort();
    await interactions.stop();
    probe.dispose();
  }
}
