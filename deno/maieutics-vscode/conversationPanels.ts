import messages from "./locales/en.json" with { type: "json" };
import { conversationChrome, escapeHtml } from "./conversationChrome.ts";
import * as vscode from "vscode";
import { randomUUID } from "node:crypto";
import type { FrontendClient } from "./client.ts";
import { FrontendError } from "./protocol.ts";
import {
  readViewRequest,
  type ViewAddress,
  type ViewEvent,
  type ViewRequest,
  type ViewResponse,
} from "./conversationProtocol.ts";
import { presentFrontendInput } from "./inputPresentation.ts";
import { waitForStartup } from "./startupWait.ts";
import { executeIdeMethod } from "./ideExecution.ts";
import { extractIdeRequest } from "./ide.ts";

import { ConversationPresentation } from "./conversationPresentation.ts";
import { parseNotebook } from "./notebookFormat.ts";
import { SessionActivity } from "./runActivity.ts";
import { SnapshotConversation } from "./snapshotConversation.ts";
import { VfsScheme } from "./vfs.ts";
import { parseSessionEntry } from "./vfsPaths.ts";

const PanelType = "maieutics.conversation";
export const SnapshotEditorType = "maieutics.snapshot";
const MaximumSnapshotBytes = 32 * 1024 * 1024;

/** Editor-area host; browser code receives only addressed capabilities, never kernel credentials. */
export class ConversationPanels implements vscode.Disposable {
  readonly activity = new SessionActivity();
  private readonly panels = new Set<ConversationPanel>();
  private readonly closing = new Set<Promise<void>>();
  private readonly registrations: vscode.Disposable[];
  private readonly owner = new AbortController();
  private closed = false;
  constructor(
    private readonly root: vscode.Uri,
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly log: (message: string) => void,
  ) {
    this.registrations = [
      vscode.window.registerWebviewPanelSerializer(PanelType, {
        deserializeWebviewPanel: (panel, state: unknown) => {
          const saved = state as { sessionId?: unknown } | undefined;
          if (typeof saved?.sessionId !== "string" || !/^[a-f0-9]{32}$/.test(saved.sessionId)) {
            panel.dispose();
            return Promise.resolve();
          }
          if (this.find(saved.sessionId)) {
            panel.dispose();
            return Promise.resolve();
          }
          this.attach(panel, saved.sessionId);
          return Promise.resolve();
        },
      }),
      vscode.window.registerCustomEditorProvider(
        SnapshotEditorType,
        {
          openCustomDocument: async (uri, _context, token) => {
            if (uri.scheme === VfsScheme) {
              const entry = parseSessionEntry(uri.path);
              if (!entry) throw new Error(vscode.l10n.t(messages.invalidSession));
              return { uri, sessionId: entry.sessionId, dispose() {} };
            }
            if ((await vscode.workspace.fs.stat(uri)).size > MaximumSnapshotBytes) {
              throw new Error(vscode.l10n.t(messages.snapshotTooLarge));
            }
            const bytes = await vscode.workspace.fs.readFile(uri);
            if (token.isCancellationRequested) throw new vscode.CancellationError();
            if (bytes.byteLength > MaximumSnapshotBytes) {
              throw new Error(vscode.l10n.t(messages.snapshotTooLarge));
            }
            const sessionId = randomUUID();
            return {
              uri,
              sessionId,
              snapshot: new SnapshotConversation(sessionId, parseNotebook(bytes)),
              dispose() {},
            };
          },
          resolveCustomEditor: (document, panel) => {
            this.attach(panel, document.sessionId, document.snapshot);
          },
        } satisfies vscode.CustomReadonlyEditorProvider<ConversationDocument>,
      ),
    ];
  }

  get activeSessionId(): string | undefined {
    return [...this.panels].find((view) => view.isLive && view.panel.active)?.sessionId;
  }

  reload(): void {
    for (const view of this.panels) {
      if (view.isLive && view.panel.visible) view.reload();
    }
  }

  private find(sessionId: string): ConversationPanel | undefined {
    return [...this.panels].find((view) => view.isLive && view.sessionId === sessionId);
  }

  async open(sessionId: string): Promise<void> {
    if (this.closed) return;
    if (!/^[a-f0-9]{32}$/.test(sessionId)) throw new Error(vscode.l10n.t(messages.invalidSession));
    const existing = this.find(sessionId);
    if (existing) {
      existing.panel.reveal();
      return;
    }
    const client = await waitForStartup(this.clientOf(), this.owner.signal);
    if ((await client.capabilities(this.owner.signal)).conversationView?.version !== 1) {
      throw new Error(vscode.l10n.t(messages.updateExecutable));
    }
    if (this.closed) return;
    const competing = this.find(sessionId);
    if (competing) {
      competing.panel.reveal();
      return;
    }
    const panel = vscode.window.createWebviewPanel(
      PanelType,
      "Maieutics",
      vscode.ViewColumn.Active,
      { enableScripts: true },
    );
    this.attach(panel, sessionId);
  }

  private attach(
    panel: vscode.WebviewPanel,
    sessionId: string,
    snapshot?: SnapshotConversation,
  ): void {
    if (this.closed) {
      panel.dispose();
      return;
    }
    const updateActivity = () => {
      if ([...this.panels].some((view) => view.sessionId === sessionId && view.isRunning)) {
        this.activity.markBusy(sessionId);
      } else this.activity.markIdle(sessionId);
    };
    const view = new ConversationPanel(
      panel,
      this.root,
      sessionId,
      this.clientOf,
      this.log,
      (task) => this.track(task),
      undefined,
      snapshot,
      updateActivity,
    );
    this.panels.add(view);
    panel.onDidDispose(() => {
      this.panels.delete(view);
      updateActivity();
    });
  }
  private track(task: Promise<void>): void {
    const observed = task.catch((error) =>
      this.log(`Conversation cleanup failed: ${String(error)}`)
    ).finally(() => this.closing.delete(observed));
    this.closing.add(observed);
  }
  dispose(): void {
    if (this.closed) return;
    this.closed = true;
    this.owner.abort();
    for (const registration of this.registrations) registration.dispose();
    for (const view of this.panels) view.panel.dispose();
    this.panels.clear();
  }
  async settled(): Promise<void> {
    await Promise.all(this.closing);
  }
}

interface ConversationDocument extends vscode.CustomDocument {
  readonly sessionId: string;
  readonly snapshot?: SnapshotConversation;
}

/** One physical webview and its cancellable bridge; also exercised by real-editor conformance. */
export class ConversationPanel {
  private address: ViewAddress;
  private owner = new AbortController();
  private readonly tasks = new Set<Promise<void>>();
  private readonly requests = new Map<number, AbortController>();
  private readonly listeners: vscode.Disposable[] = [];
  private epoch = "";
  private activeRunId: string | undefined;
  private draft = "";
  private presentation: ConversationPresentation | undefined;
  private ready = false;
  private submitting = false;
  private readonly viewId = randomUUID();
  private lastRequestId = 0;

  constructor(
    readonly panel: vscode.WebviewPanel,
    private readonly root: vscode.Uri,
    readonly sessionId: string,
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly log: (message: string) => void,
    private readonly closing: (task: Promise<void>) => void,
    private readonly decorateHtml: (html: string) => string = (html) => html,
    private readonly snapshot?: SnapshotConversation,
    private readonly activityChanged?: () => void,
  ) {
    this.address = this.newAddress();
    panel.webview.options = {
      enableScripts: true,
      localResourceRoots: [vscode.Uri.joinPath(root, "media")],
    };
    this.listeners.push(panel.webview.onDidReceiveMessage((value) => {
      const request = readViewRequest(value, this.address);
      if (request) this.dispatch(request);
    }));
    this.listeners.push(panel.onDidChangeViewState(() => {
      if (!panel.visible) this.stop();
      else if (this.owner.signal.aborted) this.reload();
    }));
    this.listeners.push(panel.onDidDispose(() => {
      this.stop();
      for (const listener of this.listeners) listener.dispose();
    }));
    this.render();
  }

  get isLive(): boolean {
    return this.snapshot === undefined;
  }

  get isRunning(): boolean {
    return this.activeRunId !== undefined;
  }

  reload(): void {
    this.stop();
    this.owner = new AbortController();
    this.address = this.newAddress();
    this.ready = false;
    this.render();
  }

  private newAddress(): ViewAddress {
    this.lastRequestId = 0;
    return { version: 1, sessionId: this.sessionId, viewId: this.viewId, generation: randomUUID() };
  }
  private stop(): void {
    this.owner.abort();
    this.updateRun(undefined);
    if (this.presentation) {
      this.closing(this.presentation.dispose());
      this.presentation = undefined;
    }
    for (const controller of this.requests.values()) controller.abort();
    this.requests.clear();
    this.closing(Promise.all([...this.tasks]).then(() => {}));
  }
  private track(task: Promise<void>, address: ViewAddress): void {
    const observed = task.catch((error) => {
      if (address.generation !== this.address.generation || this.owner.signal.aborted) return;
      this.log(
        `Conversation operation failed: ${
          error instanceof FrontendError ? error.code : "view_error"
        }`,
      );
      this.trackFailure(this.post({
        ...address,
        event: "failure",
        value: { message: vscode.l10n.t(messages.reconnect) },
      }));
    }).finally(() => this.tasks.delete(observed));
    this.tasks.add(observed);
  }
  private dispatch(request: ViewRequest): void {
    const address = this.address;
    if (this.owner.signal.aborted) return;
    if (request.id <= this.lastRequestId) return;
    this.lastRequestId = request.id;
    if (request.method === "reload") {
      this.reload();
      return;
    }
    if (request.method === "abort") {
      this.requests.get(Number(request.params?.requestId))?.abort();
      return;
    }
    if (this.requests.size >= 64) {
      this.trackFailure(
        this.post({
          ...address,
          id: request.id,
          error: { code: "request_capacity", message: vscode.l10n.t(messages.capacity) },
        }),
      );
      return;
    }
    const controller = new AbortController();
    const signal = AbortSignal.any([this.owner.signal, controller.signal]);
    this.requests.set(request.id, controller);
    const task = (async () => {
      try {
        const result = await this.execute(request, signal);
        if (!signal.aborted) await this.post({ ...address, id: request.id, result });
      } catch (error) {
        if (!signal.aborted) {
          await this.post({
            ...address,
            id: request.id,
            error: {
              code: error instanceof FrontendError ? error.code : "view_error",
              message: error instanceof Error
                ? error.message
                : vscode.l10n.t(messages.operationFailed),
            },
          });
        }
      } finally {
        if (this.requests.get(request.id) === controller) this.requests.delete(request.id);
      }
    })();
    this.track(task, address);
  }
  private trackFailure(post: Promise<void>): void {
    const observed = post.catch(() => this.log("Conversation diagnostic delivery failed"))
      .finally(() => this.tasks.delete(observed));
    this.tasks.add(observed);
  }
  private async execute(request: ViewRequest, signal: AbortSignal): Promise<unknown> {
    const params = request.params ?? {};
    if (request.method === "copy") {
      await vscode.env.clipboard.writeText(text(params.text, 8_000_000));
      return null;
    }
    if (this.snapshot) return await this.executeSnapshot(request.method, params, this.snapshot);
    if (request.method === "presentation") {
      await this.presentation?.receive(params.message);
      return null;
    }
    if (request.method === "draft") {
      this.draft = text(params.text, 64_000);
      return null;
    }
    const client = await waitForStartup(this.clientOf(), signal);
    signal.throwIfAborted();
    if (request.method === "ready") {
      if (this.ready) return null;
      this.ready = true;
      const session = await client.sessionInfo(this.sessionId, signal);
      signal.throwIfAborted();
      this.panel.title = session.title || "Maieutics";
      await this.post({ ...this.address, event: "draft", value: this.draft });
      const nativeReady = Promise.withResolvers<void>();
      const native = this.interactions(client, signal, nativeReady.resolve).then(
        () => nativeReady.reject(new Error("Native interaction channel closed")),
        (error) => {
          nativeReady.reject(error);
          throw error;
        },
      );
      this.track(native, this.address);
      // The hello follows the server's IDE capability announcement. Do not expose a
      // submit-capable browser before the first turn can use that native channel.
      await waitForStartup(nativeReady.promise, signal);
      this.track(this.pump(client, signal), this.address);
      return null;
    }
    if (request.method === "page") {
      const { offset, limit } = pageParameters(params);
      return await client.conversationPage(
        this.sessionId,
        this.epoch,
        offset,
        limit,
        signal,
      );
    }
    if (request.method === "content") {
      return await client.conversationContent(
        this.sessionId,
        this.epoch,
        text(params.id, 256),
        text(params.revision, 24),
        signal,
      );
    }
    if (request.method === "cancel") {
      if (this.activeRunId) await client.cancelRun(this.activeRunId, signal);
      return null;
    }
    if (request.method === "submit") {
      if (this.submitting) throw new Error(vscode.l10n.t(messages.pending));
      this.submitting = true;
      try {
        return await client.submitTurn(this.sessionId, text(params.text, 64_000), signal);
      } finally {
        this.submitting = false;
      }
    }
    throw new Error(vscode.l10n.t(messages.unsupported));
  }

  private async executeSnapshot(
    method: ViewRequest["method"],
    params: Record<string, unknown>,
    snapshot: SnapshotConversation,
  ): Promise<unknown> {
    if (method === "ready") {
      if (this.ready) return null;
      this.ready = true;
      await this.post({
        ...this.address,
        event: "frame",
        value: { type: "view.snapshot", page: snapshot.page(undefined, 80) },
      });
      return null;
    }
    if (method === "page") {
      const { offset, limit } = pageParameters(params);
      return snapshot.page(offset, limit);
    }
    if (method === "content") {
      const content = snapshot.content(text(params.id, 256), text(params.revision, 24));
      if (content) return content;
      throw new Error(vscode.l10n.t(messages.snapshotContentUnavailable));
    }
    throw new Error(vscode.l10n.t(messages.unsupported));
  }

  private updateRun(runId: string | undefined): void {
    if (this.activeRunId === runId) return;
    this.activeRunId = runId;
    this.activityChanged?.();
  }

  private async pump(client: FrontendClient, signal: AbortSignal): Promise<void> {
    const address = this.address;
    try {
      for await (const frame of client.conversationEvents(this.sessionId, signal)) {
        if (signal.aborted) return;
        if (frame.type === "view.snapshot") this.epoch = frame.page.epoch;
        this.updateRun(frame.activeRunId);
        await this.post({ ...address, event: "frame", value: frame });
      }
    } finally {
      if (address.generation === this.address.generation) this.updateRun(undefined);
    }
  }
  private async interactions(
    client: FrontendClient,
    signal: AbortSignal,
    ready: () => void,
  ): Promise<void> {
    const pending = new Set<Promise<void>>();
    try {
      for await (const frame of client.events(this.sessionId, { signal })) {
        if (frame.type === "hello") ready();
        if (frame.type === "session.updated" && frame.session?.id === this.sessionId) {
          this.panel.title = frame.session.title || "Maieutics";
        }
        if (pending.size >= 64) await Promise.race(pending);
        const ide = extractIdeRequest(frame);
        const operation = frame.type === "input.request"
          ? presentFrontendInput(frame, client, signal)
          : ide
          ? client.ideRequests.respond(ide, {
            execute: executeIdeMethod,
            submit: (id, answer, cancellation) => client.submitIdeAnswer(id, answer, cancellation),
            log: this.log,
          }, signal)
          : undefined;
        if (operation) {
          const task = operation.then(() => {}).catch((error) => {
            if (!signal.aborted && !(error instanceof FrontendError && error.status === 404)) {
              this.log(`Conversation input failed: ${String(error)}`);
            }
          }).finally(() => pending.delete(task));
          pending.add(task);
        }
      }
    } finally {
      await Promise.all(pending);
    }
  }
  private async post(message: ViewResponse | ViewEvent): Promise<void> {
    if (message.generation !== this.address.generation || this.owner.signal.aborted) return;
    await this.panel.webview.postMessage(message);
  }
  private render(): void {
    if (this.snapshot) {
      this.renderDocument("'none'");
      return;
    }
    const address = this.address;
    const presentation = new ConversationPresentation({
      sessionId: this.sessionId,
      signal: this.owner.signal,
      client: this.clientOf,
      post: (value) => this.post({ ...address, event: "presentation", value }),
      externalUri: async (url) =>
        (await vscode.env.asExternalUri(vscode.Uri.parse(url))).toString(),
      writeClipboard: async (text) => await vscode.env.clipboard.writeText(text),
      log: this.log,
    });
    this.presentation = presentation;
    this.track(
      (async () => {
        let connectionSource = "'none'";
        try {
          connectionSource = await presentation.connectionSource();
        } catch {
          if (!this.owner.signal.aborted) {
            this.log(
              "Conversation forms are unavailable; retaining Markdown and readonly previews.",
            );
          }
        }
        if (this.owner.signal.aborted || address.generation !== this.address.generation) return;
        this.renderDocument(connectionSource);
      })(),
      address,
    );
  }
  private renderDocument(connectionSource: string): void {
    const webview = this.panel.webview;
    const uri = (name: string) =>
      webview.asWebviewUri(vscode.Uri.joinPath(this.root, "media", name)).toString();
    const nonce = randomUUID();
    const config = JSON.stringify(
      this.snapshot ? { ...this.address, readonly: true } : this.address,
    ).replaceAll(
      "<",
      "\\u003c",
    );
    const localization = JSON.stringify(vscode.l10n.bundle ?? {}).replaceAll("<", "\\u003c");
    this.panel.webview.html = this.decorateHtml(
      `<!doctype html><html lang="${
        escapeHtml(vscode.env.language)
      }"><head><meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-${nonce}'${
        this.isLive ? " 'unsafe-eval'" : ""
      }; style-src ${webview.cspSource} 'unsafe-inline'; font-src ${webview.cspSource}; img-src ${webview.cspSource} data:; connect-src ${connectionSource};">
<link rel="stylesheet" href="${uri("conversation.css")}"><link rel="stylesheet" href="${
        uri("conversationTheme.css")
      }"><link id="output-theme" rel="stylesheet" href="${uri("conversationOutput.css")}"></head>
<body>${
        conversationChrome({
          conversation: vscode.l10n.t(messages.conversation),
          connecting: vscode.l10n.t(this.isLive ? messages.connecting : messages.snapshot),
          actions: vscode.l10n.t(messages.actions),
          reload: this.isLive ? vscode.l10n.t(messages.reload) : undefined,
          stop: this.isLive ? vscode.l10n.t(messages.stop) : undefined,
        })
      }
<script id="localization" nonce="${nonce}" type="application/json">${localization}</script>
<script id="configuration" nonce="${nonce}" type="application/json">${config}</script><script type="module" nonce="${nonce}" src="${
        uri("conversation.js")
      }"></script></body></html>`,
    );
  }
}

function pageParameters(params: Record<string, unknown>): { offset?: number; limit: number } {
  const offset = params.offset;
  if (offset !== undefined && (!Number.isSafeInteger(offset) || Number(offset) < 0)) {
    throw new Error(vscode.l10n.t(messages.invalidOffset));
  }
  const limit = Number(params.limit);
  if (!Number.isInteger(limit) || limit < 1 || limit > 80) {
    throw new Error(vscode.l10n.t(messages.invalidLimit));
  }
  return { offset: offset as number | undefined, limit };
}

function text(value: unknown, limit: number): string {
  if (typeof value !== "string" || value.length > limit) {
    throw new Error(vscode.l10n.t(messages.invalidText));
  }
  return value;
}
