import { pluginApprovalActive, pluginPagePath } from "../maieutics-frontend/pluginPage.ts";
import {
  accumulateHistorySearchIncomplete,
  exportHistory,
  HistoryExportCapacityError,
  locateHit,
  readSearch,
} from "../maieutics-frontend/frontendHistory.ts";
import type { HistoryHit, HistoryLocation } from "../maieutics-frontend/frontendConversation.ts";
import { realpath } from "node:fs/promises";
import { isAbsolute, relative, sep } from "node:path";
import { attachmentMetadata, MaximumAttachmentBytes, uploadAttachment } from "./attachments.ts";
import messages from "./locales/en.json" with { type: "json" };
import { conversationChrome, escapeHtml } from "./conversationChrome.ts";
import * as vscode from "vscode";
import { randomUUID } from "node:crypto";
import type { FrontendClient } from "./client.ts";
import { FrontendError } from "./protocol.ts";
import { type ViewAddress } from "./conversationProtocol.ts";
import { waitForStartup } from "./startupWait.ts";
import {
  type AttachmentChoice,
  type ComposerPickerChoices,
  type ContextChoice,
  type ConversationViewCommand,
  type PendingInputAnswer,
  type PendingInputDraft,
  type QueuePopoverAction,
  type QueuePopoverState,
  readActorEnvelope,
  readCancellationRunId,
} from "./actorProtocol.ts";

import { ConversationInteractions } from "./conversationInteractions.ts";
import { ConversationPresentation } from "./conversationPresentation.ts";
import { createFormSurface } from "./conversationFormsSurface.ts";
import { WebviewActorServer } from "./webviewActorServer.ts";
import type { ManagementSurface, SessionResult, SessionSurface } from "./actorProtocol.ts";
import { parseNotebook } from "../maieutics-frontend/notebookFormat.ts";
import {
  type ContextUsage,
  formatModelProfileDisplay,
  formatProfileIdFallback,
  type UsageSummary,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { ConversationUsageInput } from "../maieutics-frontend/usageDetails.ts";
import { SessionActivity } from "./runActivity.ts";
import { SnapshotConversation } from "../maieutics-frontend/snapshotConversation.ts";
import { VfsScheme } from "./vfs.ts";
import { parseSessionEntry } from "./vfsPaths.ts";
import { QuickInputCoordinator } from "./quickInput.ts";
import {
  assertContextSkillAvailable,
  ComposerPickerRegistry,
  type ContextChoiceRecord,
  discoverWithRetry,
  loadContextChoices,
  loadProfileChoices,
  type PickerLocalizer,
  refreshContextPrompt,
  validateContextChoice,
} from "./composerPickers.ts";
import {
  type DraftSnapshot,
  QueueDraftRecovery,
  readDraftSnapshot,
  snapshotFromInput,
} from "../maieutics-ui/core/draft.ts";
import {
  type InputContext,
  type PromptChoice,
  readStructuredInput,
  type StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";
import type { ComposerState } from "../maieutics-ui/vue/contracts.ts";
import { FileReviewDocuments } from "./managementDocuments.ts";
import type { CheckpointReview, FileReview } from "../maieutics-frontend/frontendManagement.ts";

const PanelType = "maieutics.conversation";
export const SnapshotEditorType = "maieutics.snapshot";
export const InactiveEditorDimmingSetting = "maieutics.conversation.dimInactiveEditors";
const MaximumSnapshotBytes = 32 * 1024 * 1024;

const EmptyComposerState: ComposerState = Object.freeze({
  focused: false,
  composing: false,
  canSubmit: false,
  canPreview: false,
  canAddContext: false,
  hasDraft: false,
  hasAttachments: false,
});

const DeferredBranchDraftLimit = 32;
const DeferredBranchDraftLifetime = 30 * 60_000;

class DeferredBranchDrafts {
  private readonly drafts = new Map<string, { snapshot: DraftSnapshot; expires: number }>();
  constructor(private readonly now: () => number = Date.now) {}
  put(sessionId: string, snapshot: DraftSnapshot): void {
    this.prune();
    this.drafts.delete(sessionId);
    this.drafts.set(sessionId, {
      snapshot,
      expires: this.now() + DeferredBranchDraftLifetime,
    });
    while (this.drafts.size > DeferredBranchDraftLimit) {
      const oldest = this.drafts.keys().next().value;
      if (oldest === undefined) break;
      this.drafts.delete(oldest);
    }
  }
  get(sessionId: string): DraftSnapshot | undefined {
    this.prune();
    return this.drafts.get(sessionId)?.snapshot;
  }
  delete(sessionId: string): void {
    this.drafts.delete(sessionId);
  }
  clear(): void {
    this.drafts.clear();
  }
  private prune(): void {
    const now = this.now();
    for (const [sessionId, entry] of this.drafts) {
      if (entry.expires <= now) this.drafts.delete(sessionId);
    }
  }
}

interface ConversationCommandState {
  readonly running: boolean;
  readonly composer: ComposerState;
  readonly profile: boolean;
  readonly history: boolean;
  readonly management: boolean;
  readonly pendingInput: boolean;
  readonly findOpen: boolean;
  readonly findBlocked: boolean;
}

/** Editor-area host; browser code receives only addressed capabilities, never kernel credentials. */
export class ConversationPanels implements vscode.Disposable {
  readonly activity = new SessionActivity();
  private workerSource?: Promise<string>;
  private readonly panels = new Set<ConversationPanel>();
  private readonly interactions = new Map<string, ConversationInteractions>();
  private readonly closing = new Set<Promise<void>>();
  private readonly deferredBranchDrafts = new DeferredBranchDrafts();
  private readonly registrations: vscode.Disposable[];
  private closed = false;
  private readonly recovery = new QueueDraftRecovery();
  private readonly contextValues = new Map<string, boolean>();
  constructor(
    private readonly root: vscode.Uri,
    private readonly clientOf: (waitForProjects?: boolean) => Promise<FrontendClient>,
    private readonly log: (message: string) => void,
    readonly quickInputs = new QuickInputCoordinator(),
    private readonly sessionsChanged: () => void = () => {},
  ) {
    const reviews = new FileReviewDocuments();
    this.showFileDiff = (review) => reviews.show(review);
    this.registrations = [
      reviews,
      this.quickInputs.onDidChange(() => this.refreshContext()),
      vscode.workspace.onDidChangeConfiguration((event) => {
        if (!event.affectsConfiguration(InactiveEditorDimmingSetting)) return;
        for (const view of this.panels) view.refreshDimming();
      }),
      vscode.window.registerWebviewPanelSerializer(PanelType, {
        deserializeWebviewPanel: (panel, state: unknown) => {
          const saved = state as { sessionId?: unknown } | undefined;
          if (typeof saved?.sessionId !== "string" || !/^[a-f0-9]{32}$/.test(saved.sessionId)) {
            panel.dispose();
            return Promise.resolve();
          }
          this.openLive(saved.sessionId, panel);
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
          resolveCustomEditor: (document, panel, token) => {
            if (document.snapshot) {
              this.attach(panel, document.sessionId, document.snapshot);
              return;
            }
            if (!token.isCancellationRequested) this.openLive(document.sessionId, panel);
          },
        } satisfies vscode.CustomReadonlyEditorProvider<ConversationDocument>,
      ),
    ];
    this.refreshContext();
  }

  private readonly showFileDiff: (review: FileReview) => Promise<void>;

  get activePanel(): ConversationPanel | undefined {
    return [...this.panels].find((view) =>
      !view.isDisposed && view.panel.active && view.panel.visible
    );
  }

  get activeSessionId(): string | undefined {
    const panel = this.activePanel;
    return panel?.isLive ? panel.sessionId : undefined;
  }

  async command(command: ConversationViewCommand): Promise<void> {
    const panel = this.activePanel;
    if (!panel?.isLive) return;
    try {
      await panel.command(command);
    } catch (error) {
      if (!this.closed) this.log(`Conversation command failed: ${String(error)}`);
    }
  }

  async selectModel(): Promise<void> {
    await this.command({ kind: "selectModel" });
  }

  private setContext(key: string, value: boolean): void {
    if (this.contextValues.get(key) === value) return;
    this.contextValues.set(key, value);
    void vscode.commands.executeCommand("setContext", key, value);
  }

  private refreshContext(): void {
    const panel = this.activePanel;
    const live = panel?.isLive === true;
    const state = panel?.commandState;
    this.setContext("maieutics.conversationLive", live);
    this.setContext("maieutics.conversationRunning", live && state?.running === true);
    this.setContext("maieutics.composerFocus", live && state?.composer.focused === true);
    this.setContext(
      "maieutics.composerComposing",
      live && state?.composer.composing === true,
    );
    this.setContext("maieutics.conversationCanSubmit", live && state?.composer.canSubmit === true);
    this.setContext(
      "maieutics.conversationCanPreview",
      live && state?.composer.canPreview === true,
    );
    this.setContext(
      "maieutics.conversationCanAddContext",
      live && state?.composer.canAddContext === true,
    );
    this.setContext("maieutics.conversationHasDraft", live && state?.composer.hasDraft === true);
    this.setContext(
      "maieutics.conversationHasAttachments",
      live && state?.composer.hasAttachments === true,
    );
    this.setContext("maieutics.conversationProfile", live && state?.profile === true);
    this.setContext("maieutics.conversationHistory", live && state?.history === true);
    this.setContext("maieutics.conversationManagement", live && state?.management === true);
    this.setContext("maieutics.conversationFindOpen", live && state?.findOpen === true);
    this.setContext("maieutics.conversationFindBlocked", live && state?.findBlocked === true);
    this.setContext(
      "maieutics.conversationFindAvailable",
      live && state?.history === true &&
        state?.composer.composing !== true && state?.findBlocked !== true &&
        this.quickInputs.activeCount === 0,
    );
    this.setContext("maieutics.quickInputActive", this.quickInputs.activeCount > 0);
    this.setContext(
      "maieutics.conversationPendingInput",
      live && state?.pendingInput === true,
    );
  }

  reload(): void {
    for (const view of this.panels) {
      if (view.isLive) view.resume();
    }
  }

  private find(sessionId: string): ConversationPanel | undefined {
    return [...this.panels].find((view) => view.isLive && view.sessionId === sessionId);
  }

  open(sessionId: string): void {
    this.openLive(sessionId);
  }

  async openPlugin(sessionId: string, plugin: string): Promise<void> {
    this.openLive(sessionId);
    await this.find(sessionId)?.selectPlugin(plugin);
  }

  forgetBranchDraft(sessionId: string): void {
    this.deferredBranchDrafts.delete(sessionId);
  }

  private openLive(sessionId: string, offered?: vscode.WebviewPanel, draft?: DraftSnapshot): void {
    if (this.closed) return;
    if (!/^[a-f0-9]{32}$/.test(sessionId)) throw new Error(vscode.l10n.t(messages.invalidSession));
    const existing = this.find(sessionId);
    if (existing) {
      if (offered !== existing.panel) offered?.dispose();
      existing.panel.reveal();
      return;
    }
    const pendingDraft = draft ?? this.deferredBranchDrafts.get(sessionId);
    const panel = offered ?? vscode.window.createWebviewPanel(
      PanelType,
      "Maieutics",
      vscode.ViewColumn.Active,
      { enableScripts: true },
    );
    this.attach(panel, sessionId, undefined, pendingDraft);
    if (pendingDraft) this.deferredBranchDrafts.delete(sessionId);
  }

  async resetInteractions(): Promise<void> {
    for (const view of this.panels) {
      if (view.isLive) view.suspend();
    }
    await Promise.all([...this.interactions.values()].map((session) => session.stop()));
  }

  private nativeSession(sessionId: string): ConversationInteractions {
    const existing = this.interactions.get(sessionId);
    if (existing) return existing;
    const session = new ConversationInteractions(
      sessionId,
      this.log,
      (running) => running ? this.activity.markBusy(sessionId) : this.activity.markIdle(sessionId),
      (outcome) => {
        const label = outcome === "completed"
          ? messages.backgroundCompleted
          : outcome === "failed"
          ? messages.backgroundFailed
          : messages.backgroundUnavailable;
        const notification = vscode.l10n.t(label, sessionId.slice(0, 8));
        this.log(notification);
        void Promise.resolve(vscode.window.showInformationMessage(notification)).catch((error) =>
          this.log(`Conversation notification failed: ${String(error)}`)
        );
      },
      () => {
        if (this.interactions.get(sessionId) !== session) return;
        this.interactions.delete(sessionId);
        this.track(session.stop());
      },
      this.quickInputs,
      this.recovery,
    );
    this.interactions.set(sessionId, session);
    return session;
  }

  private attach(
    panel: vscode.WebviewPanel,
    sessionId: string,
    snapshot?: SnapshotConversation,
    draft?: DraftSnapshot,
  ): void {
    if (this.closed) {
      panel.dispose();
      return;
    }
    const view = new ConversationPanel(
      panel,
      this.root,
      sessionId,
      this.clientOf,
      this.log,
      (task) => this.track(task),
      undefined,
      snapshot,
      snapshot ? undefined : this.nativeSession(sessionId),
      (id, input, defer) => {
        if (defer) {
          if (input) this.deferredBranchDrafts.put(id, snapshotFromInput(input));
          return;
        }
        this.openLive(id, undefined, input ? snapshotFromInput(input) : undefined);
      },
      draft,
      this.showFileDiff,
      () => this.refreshContext(),
      () => this.sessionsChanged(),
      () =>
        this.workerSource ??= Promise.resolve(vscode.workspace.fs.readFile(
          vscode.Uri.joinPath(this.root, "dist", "webview", "component-worker.js"),
        )).then((bytes) => new TextDecoder().decode(bytes)).catch((error) => {
          this.workerSource = undefined;
          throw error;
        }),
    );
    this.panels.add(view);
    this.refreshContext();
    panel.onDidDispose(() => {
      this.panels.delete(view);
      this.refreshContext();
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
    this.deferredBranchDrafts.clear();
    for (const registration of this.registrations) registration.dispose();
    for (const view of this.panels) view.panel.dispose();
    this.panels.clear();
    this.refreshContext();
    for (const session of this.interactions.values()) this.track(session.stop());
    this.interactions.clear();
  }
  async settled(): Promise<void> {
    await Promise.all(this.closing);
  }
}

interface ConversationDocument extends vscode.CustomDocument {
  readonly sessionId: string;
  readonly snapshot?: SnapshotConversation;
}

interface SavedDraft {
  readonly id: string;
  readonly snapshot: DraftSnapshot;
}

/** One physical webview and its cancellable bridge; also exercised by real-editor conformance. */
export class ConversationPanel {
  private address: ViewAddress;
  private owner = new AbortController();
  private activeInteraction = new AbortController();
  private readonly tasks = new Set<Promise<void>>();
  private readonly listeners: vscode.Disposable[] = [];
  private epoch = "";
  private activeRunId: string | undefined;
  private draft: DraftSnapshot = { text: "", items: [] };
  private structured = false;
  private admissionUnknown = false;
  private submissions = 0;
  private readonly files = new Map<string, vscode.Uri>();
  private readonly savedDrafts: SavedDraft[] = [];
  private profileRead = 0;
  private profileCatalog: readonly {
    id: string;
    provider: string;
    model: string;
    selected?: boolean;
  }[] = [];
  private typedProfile = false;
  private typedManagement = false;
  private historyEnabled = false;
  private managementEnabled = false;
  private findOpen = false;
  private findBlocked = false;
  private readonly composerPickers = new ComposerPickerRegistry();
  private activeQuickPick:
    | { readonly kind: "profile" | "context"; readonly cancel: AbortController }
    | undefined;
  private readonly localizePicker: PickerLocalizer = (message, ...values) =>
    vscode.l10n.t(message, ...values);
  private contextUsage: ContextUsage | undefined;
  private sessionUsage: UsageSummary | undefined;
  private composerUi: ComposerState = EmptyComposerState;
  private checkpointFork = false;
  private branchUnknown = false;
  private branching = false;
  private presentation: ConversationPresentation | undefined;
  private actors: WebviewActorServer | undefined;
  private ready = false;
  private suspended = false;
  private disposed = false;
  private readonly native?: ConversationInteractions;
  private readonly viewId = randomUUID();

  constructor(
    readonly panel: vscode.WebviewPanel,
    private readonly root: vscode.Uri,
    readonly sessionId: string,
    private readonly clientOf: (waitForProjects?: boolean) => Promise<FrontendClient>,
    private readonly log: (message: string) => void,
    private readonly closing: (task: Promise<void>) => void,
    private readonly decorateHtml: (html: string) => string = (html) => html,
    private readonly snapshot?: SnapshotConversation,
    native?: ConversationInteractions,
    private readonly openBranch?: (id: string, input?: StructuredInput, defer?: boolean) => void,
    draft?: DraftSnapshot,
    private readonly showFileDiff?: (review: FileReview) => Promise<void>,
    private readonly contextChanged: () => void = () => {},
    private readonly branchCreated?: () => void,
    private readonly readWorker?: () => Promise<string>,
  ) {
    if (draft) this.draft = draft;
    this.address = this.newAddress();
    if (!snapshot) {
      this.native = native ?? new ConversationInteractions(
        sessionId,
        log,
        () => {},
        () => {},
        () => {
          if (this.native) this.closing(this.native.stop());
        },
      );
      this.native.attach({
        visible: () => panel.visible,
        title: (value) => panel.title = value,
        contextChanged: (usage) => {
          this.contextUsage = usage;
          if (this.actors) this.actors.state.sources.context.value = usage;
        },
        usageChanged: (usage) => {
          this.sessionUsage = usage;
          if (this.actors) this.actors.state.sources.usage.value = usage ?? null;
        },
        planChanged: (plan) => {
          if (this.actors) this.actors.state.sources.plan.value = plan ?? null;
        },
        profilesChanged: (client) => {
          if (this.typedProfile && !this.owner.signal.aborted) {
            this.track(this.refreshProfile(client, this.owner.signal), this.address);
          }
        },
      });
    }
    panel.webview.options = {
      enableScripts: true,
      localResourceRoots: [vscode.Uri.joinPath(root, "dist", "webview")],
    };
    this.listeners.push(panel.webview.onDidReceiveMessage((value) => {
      const envelope = readActorEnvelope(value);
      if (envelope?.generation === this.address.generation) this.actors?.receive(value);
    }));
    this.listeners.push(panel.onDidChangeViewState(() => {
      this.syncActiveInteraction();
      this.contextChanged();
      if (panel.visible) this.actors?.notifyView("active", panel.active);
      if (!panel.visible) this.stop();
      else if (!this.suspended && this.owner.signal.aborted) this.reload();
    }));
    this.listeners.push(panel.onDidDispose(() => {
      this.disposed = true;
      this.stop();
      this.native?.detach();
      for (const listener of this.listeners) listener.dispose();
    }));
    this.syncActiveInteraction();
    this.render();
  }

  get isLive(): boolean {
    return this.snapshot === undefined;
  }

  get isDisposed(): boolean {
    return this.disposed;
  }

  get commandState(): ConversationCommandState {
    return {
      running: this.activeRunId !== undefined,
      composer: this.composerUi,
      profile: this.typedProfile,
      history: this.historyEnabled,
      management: this.managementEnabled,
      pendingInput: this.native?.quickInputs.hasPaused(this.sessionId) === true,
      findOpen: this.findOpen,
      findBlocked: this.findBlocked,
    };
  }

  command(command: ConversationViewCommand): Promise<void> {
    if (!this.isLive) return Promise.resolve();
    if (command.kind === "focusComposer") this.panel.reveal(this.panel.viewColumn, false);
    return this.actors?.postView("command", command) ?? Promise.resolve();
  }

  refreshDimming(): void {
    this.actors?.notifyView("dimInactive", this.dimInactiveEnabled());
  }

  suspend(): void {
    this.suspended = true;
    this.stop();
  }

  resume(): void {
    this.suspended = false;
    if (this.panel.visible) this.reload();
  }

  reload(): void {
    this.stop();
    this.owner = new AbortController();
    this.address = this.newAddress();
    this.ready = false;
    this.render();
  }

  private newAddress(): ViewAddress {
    return { version: 1, sessionId: this.sessionId, viewId: this.viewId, generation: randomUUID() };
  }
  private syncActiveInteraction(): void {
    if (!this.panel.active) this.activeInteraction.abort();
    else if (this.activeInteraction.signal.aborted) this.activeInteraction = new AbortController();
  }
  private selectionSignal(signal: AbortSignal): AbortSignal {
    this.syncActiveInteraction();
    return AbortSignal.any([signal, this.activeInteraction.signal]);
  }
  private async selection<T>(
    signal: AbortSignal,
    operation: (selection: AbortSignal) => Promise<T>,
  ): Promise<T | undefined> {
    if (signal.aborted) return undefined;
    try {
      const result = await operation(signal);
      return signal.aborted ? undefined : result;
    } catch (error) {
      if (signal.aborted) return undefined;
      throw error;
    }
  }
  private stop(): void {
    if (this.submissions > 0) this.admissionUnknown = true;
    this.cancelActiveQuickPick();
    this.owner.abort();
    this.activeRunId = undefined;
    this.epoch = "";
    this.structured = false;
    this.typedProfile = false;
    this.typedManagement = false;
    this.historyEnabled = false;
    this.managementEnabled = false;
    this.findOpen = false;
    this.findBlocked = false;
    this.composerPickers.clear();
    this.composerUi = EmptyComposerState;
    this.contextChanged();
    if (this.presentation) {
      this.closing(this.presentation.dispose());
      this.presentation = undefined;
    }
    if (this.actors) {
      this.closing(this.actors.dispose());
      this.actors = undefined;
    }
    this.files.clear();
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
      this.actors?.notifyView("failure", { message: vscode.l10n.t(messages.reconnect) });
    }).finally(() => this.tasks.delete(observed));
    this.tasks.add(observed);
  }
  /** Runs one typed session call, preserving frontend error codes across the Actor boundary. */
  private async run<T>(
    method: string,
    params: Record<string, unknown> = {},
    signal?: AbortSignal,
  ): Promise<SessionResult<T>> {
    const combined = signal ? AbortSignal.any([signal, this.owner.signal]) : this.owner.signal;
    try {
      combined.throwIfAborted();
      if (method === "submit") this.submissions++;
      try {
        return { ok: true, value: await this.execute(method, params, combined) as T };
      } finally {
        if (method === "submit") this.submissions--;
      }
    } catch (error) {
      return {
        ok: false,
        error: {
          code: error instanceof FrontendError ? error.code : "view_error",
          status: error instanceof FrontendError ? error.status : 0,
          message: error instanceof Error ? error.message : vscode.l10n.t(messages.operationFailed),
        },
      };
    }
  }
  private sessionSurface(): SessionSurface {
    return {
      ready: (signal) => this.run("ready", {}, signal),
      reload: () => {
        setTimeout(() => this.reload(), 0);
        return Promise.resolve({ ok: true, value: undefined });
      },
      page: (offset, limit, signal) => this.run("page", { offset, limit }, signal),
      content: (id, revision, signal) => this.run("content", { id, revision }, signal),
      presenterComponent: (pluginId, presenterName, signal) =>
        this.run("presenterComponent", { pluginId, presenterName }, signal),
      pluginAction: (request, signal) => this.run("pluginAction", { request }, signal),
      submit: (input, signal) => this.run("submit", { input }, signal),
      cancel: (runId, signal) => this.run("cancel", runId === undefined ? {} : { runId }, signal),
      copy: (text) => this.run("copy", { text }),
      draft: (update) => this.run("draft", { ...update }),
      contextOptions: (signal) => this.run("contextOptions", {}, signal),
      selectContext: (operationId, token, signal) =>
        this.run("selectContext", { operationId, token }, signal),
      contextQuickPick: (signal) => this.run("contextQuickPick", {}, signal),
      pluginViews: (signal) => this.run("pluginViews", {}, signal),
      pluginView: (plugin, body, signal) => this.run("pluginView", { plugin, body }, signal),
      pluginPage: (plugin, signal) => this.run("pluginPage", { plugin }, signal),
      catalog: (signal) => this.run("catalog", {}, signal),
      selectPrompt: (prompt, signal) => this.run("selectPrompt", { prompt }, signal),
      validatePromptContext: (prompt, arguments_, signal) =>
        this.run("validatePromptContext", { prompt, arguments: arguments_ }, signal),
      upload: (handle, itemId, attempt, signal) =>
        this.run("upload", { handle, itemId, attempt }, signal),
      revokeUpload: (attempt) => this.run("revokeUpload", { attempt }),
      prepareUpload: (name, mediaType, size, signal) =>
        this.run("prepareUpload", { name, mediaType, size }, signal),
      uploadUri: (uri, signal) => this.run("uploadUri", { uri }, signal),
      complete: (text, cursor, signal) => this.run("complete", { text, cursor }, signal),
      queue: (signal) => this.run("queue", {}, signal),
      queueState: (signal) => this.run("queueState", {}, signal),
      queueAction: (action, signal) => this.run("queueAction", { action }, signal),
      confirmAdmissionUnknown: () => this.run("confirmAdmissionUnknown", {}),
      reopenInput: () => this.run("reopenInput", {}),
      pendingInputs: (signal) => this.run("pendingInputs", {}, signal),
      savePendingInputDraft: (requestId, draft, signal) =>
        this.run("savePendingInputDraft", { requestId, draft }, signal),
      answerPendingInput: (requestId, answer, signal) =>
        this.run("answerPendingInput", { requestId, answer }, signal),
      pickAttachment: (items, signal) => this.run("pickAttachment", { items }, signal),
      composerState: (value) => this.run("composerState", { value }),
      branch: (runId, signal) => this.run("branch", { runId }, signal),
      switchBranch: (sessionId, signal) => this.run("switchBranch", { sessionId }, signal),
      continueTurn: (runId, signal) => this.run("continueTurn", { runId }, signal),
      search: (query, cursor, signal) =>
        this.run(
          "searchHistory",
          cursor === undefined ? { query } : { query, cursor },
          signal,
        ),
      locate: (hit, signal) => this.run("locateHistory", { hit }, signal),
      findState: (value) => this.run("findState", { value }),
    };
  }
  private managementSurface(): ManagementSurface {
    return {
      profileOptions: (signal) => this.run("profileOptions", {}, signal),
      selectProfile: (operationId, token, signal) =>
        this.run("selectProfile", { operationId, token }, signal),
      profileQuickPick: (signal) => this.run("profileQuickPick", {}, signal),
      search: (signal) => this.run("search", {}, signal),
      exportHistory: (signal) => this.run("exportHistory", {}, signal),
      fileChanges: (signal) => this.run("fileChanges", {}, signal),
      checkpoints: (signal) => this.run("checkpoints", {}, signal),
    };
  }
  private async execute(
    method: string,
    params: Record<string, unknown>,
    signal: AbortSignal,
  ): Promise<unknown> {
    const request = { method, params };
    const cancellationRunId = request.method === "cancel"
      ? readCancellationRunId(this.activeRunId, params.runId)
      : undefined;
    if (request.method === "copy") {
      await vscode.env.clipboard.writeText(text(params.text, 8_000_000));
      return null;
    }
    if (this.snapshot) return await this.executeSnapshot(request.method, params, this.snapshot);
    if (request.method === "revokeUpload") {
      await this.presentation?.revokeUpload(text(params.attempt, 36));
      return null;
    }
    if (request.method === "composerState") {
      this.composerUi = readComposerState(params.value);
      this.contextChanged();
      return null;
    }
    if (request.method === "findState") {
      const value = readFindState(params.value);
      this.findOpen = value.open;
      this.findBlocked = value.blocked;
      this.contextChanged();
      return null;
    }
    if (request.method === "draft") {
      const nextDraft = params.snapshot
        ? readDraftSnapshot(params.snapshot)
        : { text: text(params.text, 64_000), items: [] };
      const saved = params.saved ? readDraftSnapshot(params.saved) : undefined;
      if (typeof params.savedDraftId === "string" && params.savedDraftId.length <= 128) {
        const restored = this.savedDrafts.findIndex((entry) => entry.id === params.savedDraftId);
        if (restored >= 0) this.savedDrafts.splice(restored, 1);
      }
      if (saved) {
        this.savedDrafts.push({ id: randomUUID(), snapshot: saved });
        if (this.savedDrafts.length > 8) this.savedDrafts.shift();
      }
      this.draft = nextDraft;
      if (this.actors) this.actors.state.sources.draft.value = this.draft;
      if (typeof params.recoveredItemId === "string") {
        this.native?.recovery.release(params.recoveredItemId);
      }
      this.contextChanged();
      return null;
    }
    if (request.method === "ready") {
      if (this.ready) {
        // A document reloaded in place needs a fresh generation and event stream.
        setTimeout(() => this.reload(), 0);
        return null;
      }
      this.ready = true;
      const client = await waitForStartup(this.clientOf(), signal);
      const capabilities = await client.capabilities(signal);
      signal.throwIfAborted();
      this.structured = capabilities.structuredInput?.version === 1;
      this.typedProfile = capabilities.sessionProfile?.version === 1;
      this.typedManagement = capabilities.management?.version === 1;
      this.historyEnabled = capabilities.history?.version === 1;
      this.managementEnabled = this.typedManagement && this.showFileDiff !== undefined;
      if (capabilities.conversationView?.version !== 1) {
        throw new FrontendError(
          "conversation_view_unsupported",
          0,
          vscode.l10n.t(messages.updateExecutable),
        );
      }
      const [session, initialProfiles] = await Promise.all([
        client.sessionInfo(this.sessionId, signal),
        this.typedProfile
          ? client.profiles(signal).catch(() => this.profileCatalog)
          : Promise.resolve(this.profileCatalog),
      ]);
      signal.throwIfAborted();
      this.profileCatalog = initialProfiles;
      this.checkpointFork = capabilities.management?.checkpointFork === true &&
        session.persistenceEnabled && this.openBranch !== undefined;
      this.panel.title = session.title || "Maieutics";
      if (this.typedProfile) this.postProfile(session);
      this.contextUsage = session.context;
      this.sessionUsage = session.usage;
      if (this.actors) {
        const { context, usage, plan } = this.actors.state.sources;
        context.value = session.context ?? null;
        usage.value = session.usage ?? null;
        plan.value = session.plan ?? null;
      }
      if (this.actors) this.actors.state.sources.draft.value = this.draft;
      // The native stream announces IDE capability before the browser can submit.
      await this.native?.ready(client, signal);
      this.track(this.pump(client, this.owner.signal), this.address);
      this.contextChanged();
      return {
        admissionUnknown: this.admissionUnknown,
        history: this.historyEnabled,
        management: this.managementEnabled,
        active: this.panel.active,
        dimInactive: this.dimInactiveEnabled(),
      };
    }
    if (!this.epoch) {
      throw new FrontendError("view_not_ready", 0, vscode.l10n.t(messages.interrupted));
    }
    if (request.method === "cancel" && cancellationRunId === undefined) return null;
    const client = await waitForStartup(
      this.clientOf(request.method !== "cancel"),
      signal,
    );
    signal.throwIfAborted();
    if (
      (request.method === "pluginViews" || request.method === "pluginView" ||
        request.method === "pluginPage") &&
      !vscode.workspace.isTrusted
    ) throw new Error("workspace_not_trusted");
    if (request.method === "searchHistory") {
      const query = text(params.query, 256);
      if (!query.trim()) throw new Error(vscode.l10n.t(messages.invalidText));
      const cursor = params.cursor === undefined ? undefined : text(params.cursor, 4096);
      return await readSearch(
        (path, caller) => client.get(path, caller),
        this.sessionId,
        query,
        signal,
        cursor,
      );
    }
    if (request.method === "locateHistory") {
      return await locateHit(
        (path, caller) => client.get(path, caller),
        this.sessionId,
        readHistoryHit(params.hit),
        signal,
      );
    }
    if (request.method === "pluginViews") {
      const { plugins } = await client.plugins(signal, { sessionId: this.sessionId });
      const selected = this.requestedPlugin;
      this.requestedPlugin = undefined;
      return {
        selected,
        plugins: plugins.map((item) => ({ ...item, pageUrl: item.pageUrl ? "available" : null })),
      };
    }
    if (request.method === "pluginPage" || request.method === "pluginView") {
      const id = text(params.plugin, 256);
      if (!id || id === "." || id === ".." || /[/\\%?#]/.test(id)) {
        throw new Error("invalid_plugin");
      }
      if (request.method === "pluginPage") {
        const selected = (await client.plugins(signal, { sessionId: this.sessionId })).plugins
          .find((item) => item.id === id);
        const path = pluginPagePath(selected?.pageUrl, id);
        if (!path || !pluginApprovalActive(selected?.approvalState)) {
          throw new Error("unavailable_plugin_page");
        }
        signal.throwIfAborted();
        await vscode.env.openExternal(vscode.Uri.parse(new URL(path, client.baseUrl).href));
        return null;
      }
      return await client.changePluginView(
        this.sessionId,
        id,
        params.body as import("../maieutics-frontend/frontendProtocol.ts").PluginViewRequest,
        signal,
      );
    }
    if (request.method === "presenterComponent") {
      const pluginId = text(params.pluginId, 128);
      const presenterName = text(params.presenterName, 64);
      if (!pluginId || !/^[a-z][a-z0-9-]{0,63}$/.test(presenterName)) {
        throw new Error("invalid_presenter");
      }
      return await client.presenterComponent(pluginId, presenterName, signal);
    }
    if (request.method === "pluginAction") {
      const raw = params.request as Record<string, unknown> | undefined;
      if (!raw || typeof raw !== "object" || Array.isArray(raw)) {
        throw new Error("invalid_plugin_action");
      }
      const pluginId = text(raw.pluginId, 128);
      const presenterName = text(raw.presenterName, 64);
      const actionName = text(raw.actionName, 64);
      if (!pluginId || !/^[a-z][a-z0-9-]{0,63}$/.test(presenterName) || !actionName) {
        throw new Error("invalid_plugin_action");
      }
      return await client.pluginAction(
        this.sessionId,
        {
          pluginId,
          presenterName,
          actionName,
          payload: raw.payload ?? null,
          ...(typeof raw.commId === "string" ? { commId: raw.commId } : {}),
          ...(typeof raw.transcriptCallId === "string"
            ? { transcriptCallId: raw.transcriptCallId }
            : {}),
        },
        signal,
      );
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
      if (cancellationRunId !== undefined) {
        await client.cancelRun(cancellationRunId, signal);
      }
      return null;
    }
    if (request.method === "submit") {
      if (this.admissionUnknown) {
        throw new FrontendError(
          "outcome_unknown",
          0,
          "Inspect queue and history before allowing another submission.",
        );
      }
      let input: import("../maieutics-frontend/frontendInput.ts").StructuredInput;
      try {
        input = readStructuredInput(params.input ?? { text: text(params.text, 64_000) });
      } catch {
        throw new FrontendError("invalid_request", 400, "The submitted input is invalid.");
      }
      let answer: import("./client.ts").SubmitAnswer | undefined;
      try {
        answer = await this.native?.submit(client, input, this.structured);
      } catch (error) {
        if (!(error instanceof FrontendError) || error.status === 0 || error.status >= 500) {
          this.admissionUnknown = true;
        }
        throw error;
      }
      if (answer?.kind === "queue") {
        try {
          const queue = await client.queue(this.sessionId, signal);
          const outcome = queue.outcomes?.find((item) => item.itemId === answer.itemId);
          if (outcome?.runId || outcome?.state === "cancelled") {
            this.native?.recovery.release(answer.itemId);
          }
        } catch {
          // The queue acknowledgement already succeeded; live events and reopen reconcile outcomes.
        }
      }
      return answer;
    }
    if (request.method === "complete") {
      return await client.complete(
        text(params.text, 64_000),
        Number(params.cursor),
        signal,
        this.sessionId,
      );
    }
    if (request.method === "reopenInput") {
      this.native?.quickInputs.reopen(this.sessionId);
      return null;
    }
    if (request.method === "pendingInputs") {
      return this.native?.pendingRequests() ?? [];
    }
    if (request.method === "savePendingInputDraft") {
      this.native?.updateRequestDraft(
        text(params.requestId, 128),
        readPendingInputDraft(params.draft),
      );
      return null;
    }
    if (request.method === "answerPendingInput") {
      if (!this.native) return null;
      await this.native.answerRequest(
        client,
        text(params.requestId, 128),
        readPendingInputAnswer(params.answer),
        signal,
      );
      return null;
    }
    if (request.method === "confirmAdmissionUnknown") {
      this.admissionUnknown = false;
      return null;
    }
    if (request.method === "contextOptions") {
      this.cancelActiveQuickPick();
      return await this.contextChoices(client, signal);
    }
    if (request.method === "selectContext") {
      return await this.selectContext(
        client,
        text(params.operationId, 64),
        text(params.token, 64),
        signal,
        true,
      );
    }
    if (request.method === "contextQuickPick") {
      return await this.contextQuickPick(client, signal);
    }
    if (request.method === "catalog") {
      if (!this.structured) return { skills: [], prompts: [], templates: [] };
      const [skills, prompts] = await Promise.all([
        client.skills(signal, { sessionId: this.sessionId }),
        client.prompts(signal, { sessionId: this.sessionId }),
      ]);
      return {
        skills: skills.skills,
        prompts: prompts.prompts,
        templates: prompts.templates ?? [],
      };
    }
    if (request.method === "selectPrompt") {
      if (!this.structured || !this.native) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          vscode.l10n.t(messages.contextPickerUnavailable),
        );
      }
      const prompt = readPromptChoice(params.prompt);
      if (!prompt) throw new FrontendError("invalid_request", 400, "Invalid prompt selection.");
      return await this.collectPromptArguments(
        this.native.quickInputs,
        prompt,
        this.selectionSignal(signal),
      );
    }
    if (request.method === "validatePromptContext") {
      if (!this.structured || !this.native) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          vscode.l10n.t(messages.contextPickerUnavailable),
        );
      }
      const prompt = readPromptChoice(params.prompt);
      if (!prompt) throw new FrontendError("invalid_request", 400, "Invalid prompt selection.");
      const refreshed = await refreshContextPrompt(
        client,
        prompt,
        signal,
        this.localizePicker,
        { sessionId: this.sessionId },
      );
      if (signal.aborted) return undefined;
      const provided = readPromptArguments(params.arguments);
      const arguments_: Record<string, string> = Object.create(null);
      for (const argument of refreshed.arguments) {
        const value = provided[argument.name] ?? "";
        if (argument.required && !value) {
          throw new FrontendError(
            "invalid_request",
            400,
            vscode.l10n.t(messages.promptArgumentRequired),
          );
        }
        if (value || argument.required) arguments_[argument.name] = value;
      }
      return validateContextChoice(
        {
          kind: "prompt",
          name: refreshed.name,
          serverId: refreshed.serverId,
          arguments: arguments_,
        },
        this.localizePicker,
      );
    }
    if (request.method === "upload") {
      const handle = text(params.handle, 128), uri = this.files.get(handle);
      if (!uri) throw new FrontendError("upload_expired", 400, "Select the file again.");
      text(params.itemId, 128);
      text(params.attempt, 128);
      try {
        return await uploadAttachment(client, this.sessionId, uri, signal);
      } finally {
        this.files.delete(handle);
      }
    }
    if (request.method === "prepareUpload") {
      if (!this.structured) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          "Update the executable to attach files.",
        );
      }
      if (!this.presentation) {
        throw new FrontendError("view_not_ready", 0, vscode.l10n.t(messages.interrupted));
      }
      const name = text(params.name, 1024);
      const mediaType = typeof params.mediaType === "string" ? text(params.mediaType, 256) : "";
      const size = typeof params.size === "number" ? params.size : undefined;
      if (
        size !== undefined &&
        (!Number.isFinite(size) || size < 0 || size > MaximumAttachmentBytes)
      ) {
        throw new FrontendError("payload_too_large", 413, "File exceeds 24 MiB.");
      }
      return {
        ...await this.presentation.offerUpload(signal),
        ...attachmentMetadata(name, mediaType),
      };
    }
    if (request.method === "uploadUri") {
      if (!this.structured) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          "Update the executable to attach files.",
        );
      }
      const rawUri = text(params.uri, 4096);
      const uri = vscode.Uri.parse(rawUri, true);
      const folder = uri.scheme === "file" ? vscode.workspace.getWorkspaceFolder(uri) : undefined;
      if (!folder) {
        throw new FrontendError(
          "invalid_request",
          400,
          "Only files inside the open workspace can be dropped directly.",
        );
      }
      const [realFile, realRoot] = await Promise.all([
        realpath(uri.fsPath),
        realpath(folder.uri.fsPath),
      ]);
      signal.throwIfAborted();
      const rel = relative(realRoot, realFile);
      if (rel === ".." || rel.startsWith(`..${sep}`) || isAbsolute(rel)) {
        throw new FrontendError(
          "invalid_request",
          400,
          "Only files inside the open workspace can be dropped directly.",
        );
      }
      return await uploadAttachment(client, this.sessionId, vscode.Uri.file(realFile), signal);
    }
    if (request.method === "queue") return await this.showQueue(client, signal);
    if (request.method === "queueState") return await this.readQueueState(client, signal);
    if (request.method === "queueAction") {
      return await this.applyQueueAction(client, readQueuePopoverAction(params.action), signal);
    }
    if (request.method === "pickAttachment") {
      if (!this.native) return undefined;
      const ui = this.native.quickInputs;
      const choices = readAttachmentChoices(params.items);
      if (!choices.length) return undefined;
      const selection = this.selectionSignal(signal);
      const selected = await this.selection(selection, () =>
        ui.pick(
          choices.map((item) => ({
            label: item.label.replaceAll("$(", "\\u0024("),
            description: item.state === "pending"
              ? "Uploading"
              : item.state === "failed"
              ? "Failed"
              : "Ready",
            ...(item.error ? { detail: item.error.replaceAll("$(", "\\u0024(") } : {}),
            id: item.id,
          })),
          {
            title: "Attachments",
            placeHolder: "Select an attachment to remove",
          },
          undefined,
          { signal: selection },
        ));
      return selected?.id;
    }
    if (request.method === "branch") {
      return await this.branch(client, text(params.runId, 32), signal);
    }
    if (request.method === "switchBranch") {
      return await this.switchBranch(client, text(params.sessionId, 32), signal);
    }
    if (request.method === "continueTurn") {
      return await this.continueTurn(client, text(params.runId, 32), signal);
    }
    if (request.method === "profileOptions") {
      this.cancelActiveQuickPick();
      return await this.profileChoices(client, signal);
    }
    if (request.method === "selectProfile") {
      await this.applyProfileChoice(
        client,
        text(params.operationId, 64),
        text(params.token, 64),
        signal,
      );
      return null;
    }
    if (request.method === "profileQuickPick") {
      await this.profileQuickPick(client, signal);
      return null;
    }
    if (request.method === "search") return await this.searchHistory(client, signal);
    if (request.method === "exportHistory") return await this.saveHistory(client, signal);
    if (request.method === "fileChanges") return await this.reviewFiles(client, signal);
    if (request.method === "checkpoints") return await this.reviewCheckpoints(client, signal);
    throw new Error(vscode.l10n.t(messages.unsupported));
  }

  private async reviewFiles(
    client: FrontendClient,
    signal: AbortSignal,
    runId?: string,
  ): Promise<void> {
    const ui = this.native?.quickInputs;
    if (!ui || !this.showFileDiff || !this.typedManagement) return;
    const selection = this.selectionSignal(signal);
    const read = client.management(this.sessionId, selection);
    const management = client.management(this.sessionId, signal);
    const changes = await this.selection(selection, () => read.changes(runId));
    if (!changes) return;
    const selected = await this.selection(selection, () =>
      ui.pick(
        changes.map((file) => ({
          label: file.path,
          description: file.reverted ? "Reverted" : `Run ${file.runId.slice(0, 8)}`,
          id: file.id,
        })),
        {
          title: "Tracked file changes",
          placeHolder: changes.length ? "Select a file to review" : "No tracked edits are retained",
        },
        undefined,
        { signal: selection },
      ));
    if (!selected) return;
    const review = await this.selection(selection, () => read.review(selected.id));
    if (!review) return;
    const decision = await this.selection(selection, () =>
      ui.pick(
        [
          { label: "Open diff", action: "diff" },
          ...(review.file.canRevert ? [{ label: "Revert this change", action: "revert" }] : []),
        ],
        { title: `${review.file.path} · ${review.file.afterRevision.slice(0, 12)}` },
        undefined,
        { signal: selection },
      ));
    if (decision?.action === "diff") {
      if (!selection.aborted) await this.showFileDiff(review);
    } else if (decision?.action === "revert") {
      const confirm = await vscode.window.showWarningMessage(
        `Restore the reviewed change to ${review.file.path}?`,
        { modal: true },
        "Revert",
      );
      if (confirm !== "Revert" || selection.aborted) return;
      await management.revert(review.file);
      void vscode.window.showInformationMessage(`Restored ${review.file.path}.`);
    }
  }

  private async reviewCheckpoints(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<void> {
    const ui = this.native?.quickInputs;
    if (!ui || !this.typedManagement) return;
    const selection = this.selectionSignal(signal);
    const read = client.management(this.sessionId, selection);
    const management = client.management(this.sessionId, signal);
    const checkpoints = await this.selection(selection, () => read.checkpoints());
    if (!checkpoints) return;
    const selected = await this.selection(selection, () =>
      ui.pick(
        checkpoints.map((checkpoint) => ({
          label: `Run ${checkpoint.runId.slice(0, 8)} · ${checkpoint.fileCount} file(s)`,
          description: checkpoint.restored
            ? "Restored"
            : checkpoint.complete
            ? "Captured"
            : `Incomplete${checkpoint.incompleteReason ? ` (${checkpoint.incompleteReason})` : ""}`,
          id: checkpoint.id,
        })),
        {
          title: "Workspace checkpoints",
          placeHolder: checkpoints.length
            ? "Select a checkpoint to inspect"
            : "No workspace checkpoint is retained",
        },
        undefined,
        { signal: selection },
      ));
    if (!selected) return;
    const review = await this.selection(selection, () => read.reviewCheckpoint(selected.id));
    if (!review) return;
    const decision = await this.selection(selection, () =>
      ui.pick(
        [
          { label: "Open checkpoint diff", action: "diff" },
          ...(review.checkpoint.complete && !review.checkpoint.restored
            ? [
              { label: "Restore workspace to this checkpoint", action: "restore" },
              ...(this.checkpointFork
                ? [{ label: "Restore checkpoint and fork", action: "fork" }]
                : []),
            ]
            : []),
        ],
        {
          title: `Run ${
            review.checkpoint.runId.slice(0, 8)
          } · ${review.checkpoint.fileCount} file(s)${
            review.git?.repositories.length
              ? ` · ${
                review.git.repositories.map((repository) =>
                  `${repository.name} ${repository.clean ? "clean" : "dirty"}`
                ).join(", ")
              }`
              : ""
          }`,
        },
        undefined,
        { signal: selection },
      ));
    if (decision?.action === "diff") {
      await this.showCheckpointDiff(review);
    } else if (decision?.action === "restore" || decision?.action === "fork") {
      const fork = decision.action === "fork";
      const label = fork ? "Restore and Fork" : "Restore";
      const runLabel = review.checkpoint.runId.slice(0, 8);
      const confirm = await vscode.window.showWarningMessage(
        fork
          ? `Restore the files in this checkpoint and fork before run ${runLabel}?`
          : `Restore the files in this checkpoint to before run ${runLabel}?`,
        { modal: true },
        label,
      );
      if (confirm !== label || selection.aborted) return;
      if (fork) {
        const created = await management.forkCheckpoint(review.checkpoint);
        if (!signal.aborted) this.finishBranch(created.id, undefined, selection);
        return;
      }
      const restored = await management.restoreCheckpoint(review.checkpoint);
      void vscode.window.showInformationMessage(
        `Restored ${restored.checkpoint.fileCount} file(s) from the workspace checkpoint.`,
      );
    }
  }

  private async showCheckpointDiff(review: CheckpointReview): Promise<void> {
    const content = review.files.map((file) =>
      `# ${file.path}\n${file.diff ?? "(no diff for this file)"}${
        file.diffTruncated ? "\n(diff truncated)" : ""
      }`
    ).join("\n\n");
    const document = await vscode.workspace.openTextDocument({ content, language: "diff" });
    await vscode.window.showTextDocument(document, { preview: true });
  }

  private async searchHistory(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<HistoryLocation | undefined> {
    const ui = this.native?.quickInputs;
    if (!ui) return;
    const selection = this.selectionSignal(signal);
    try {
      const query = await ui.input(
        {
          title: vscode.l10n.t(messages.searchCommittedHistory),
          validateInput: (value) =>
            !value.trim() || value.length > 256
              ? vscode.l10n.t(messages.searchQueryInvalid)
              : undefined,
        },
        undefined,
        { signal: selection },
      );
      if (!query) return;
      let cursor: string | undefined;
      let incomplete = false;
      do {
        const page = await readSearch(
          (path, caller) => client.get(path, caller),
          this.sessionId,
          query,
          selection,
          cursor,
        );
        incomplete = accumulateHistorySearchIncomplete(incomplete, page);
        cursor = page.cursor;
        const rows: { label: string; description?: string; hit?: HistoryHit; more?: boolean }[] =
          page
            .hits.map((hit) => ({
              label: hit.excerpt.replaceAll("$(", "\\u0024("),
              description: hit.role,
              hit,
            }));
        if (cursor) rows.push({ label: vscode.l10n.t(messages.searchMoreResults), more: true });
        if (!rows.length) {
          await vscode.window.showInformationMessage(
            incomplete
              ? vscode.l10n.t(messages.searchNoMatchesProjectionIncomplete)
              : vscode.l10n.t(messages.searchNoMatches),
          );
          return;
        }
        const title = page.coverage === "durable"
          ? vscode.l10n.t(messages.searchStoredHistory)
          : vscode.l10n.t(messages.searchRetainedHistory);
        const selected = await ui.pick(
          rows,
          {
            title: incomplete ? vscode.l10n.t(messages.searchHistoryTitleIncomplete, title) : title,
          },
          undefined,
          { signal: selection },
        );
        if (selected?.hit) {
          const hit = selected.hit;
          for (let attempt = 0; attempt < 2; attempt++) {
            const location = await locateHit(
              (path, caller) => client.get(path, caller),
              this.sessionId,
              hit,
              selection,
            );
            if (!location.available) break;
            if (location.epoch === this.epoch) return location;
          }
          await vscode.window.showInformationMessage(
            vscode.l10n.t(messages.searchMessageOutsideView),
            {
              detail: hit.excerpt,
              modal: true,
            },
          );
          return;
        }
        if (!selected?.more) return;
      } while (cursor);
    } catch (error) {
      if (selection.aborted) return;
      throw error;
    }
  }

  private async saveHistory(client: FrontendClient, signal: AbortSignal): Promise<void> {
    const ui = this.native?.quickInputs;
    if (!ui) return;
    const read = <T>(path: string, caller: AbortSignal) => client.get<T>(path, caller);
    const selection = this.selectionSignal(signal);
    let result;
    try {
      result = await exportHistory(read, this.sessionId, selection);
    } catch (error) {
      if (selection.aborted) return;
      if (
        !(error instanceof HistoryExportCapacityError) &&
        !(error instanceof FrontendError && error.code === "history_turn_too_large")
      ) throw error;
      const range = await this.selection(selection, () =>
        ui.input(
          {
            title: "Export a smaller range",
            prompt: "First turn and turn count, separated by a comma",
            value: "1,100",
            validateInput: (value) =>
              /^([1-9][0-9]*),([1-9][0-9]{0,3}|10000)$/.test(value.trim())
                ? undefined
                : "Use start,count with a count of 1–10,000.",
          },
          undefined,
          { signal: selection },
        ));
      if (!range) return;
      const [start, count] = range.split(",").map(Number);
      result = await this.selection(
        selection,
        () => exportHistory(read, this.sessionId, selection, { start: start - 1, count }),
      );
      if (!result) return;
    }
    if (selection.aborted) return;
    const folder = vscode.workspace.workspaceFolders?.[0]?.uri;
    const destination = await vscode.window.showSaveDialog({
      ...(folder
        ? { defaultUri: vscode.Uri.joinPath(folder, `${this.sessionId}.maieuticsnb`) }
        : {}),
      filters: { "Maieutics snapshot": ["maieuticsnb"] },
      title: "Export committed history",
    });
    if (!destination || selection.aborted) return;
    await vscode.workspace.fs.writeFile(destination, result.bytes);
    const { turns, coverage, omittedObjects } = result.summary;
    void vscode.window.showInformationMessage(
      `Exported ${turns} ${coverage} turns. ${omittedObjects} object payloads and live-only output were omitted.`,
    );
  }

  private async refreshProfile(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<void> {
    const stamp = ++this.profileRead;
    const [session, profiles] = await Promise.all([
      client.sessionInfo(this.sessionId, signal),
      client.profiles(signal).catch(() => this.profileCatalog),
    ]);
    if (stamp === this.profileRead && !signal.aborted) {
      this.profileCatalog = profiles;
      this.postProfile(session);
    }
  }

  private resolveProfileLabel(profileId: string | null | undefined): string | null {
    if (!profileId) return null;
    const match = this.profileCatalog.find(
      (item) => item.id.toLowerCase() === profileId.toLowerCase(),
    );
    return match ? formatModelProfileDisplay(match).label : formatProfileIdFallback(profileId);
  }

  private postProfile(
    profile: Pick<
      import("../maieutics-frontend/frontendProtocol.ts").SessionInfo,
      "overrideProfileId" | "effectiveProfileId"
    >,
  ): void {
    if (this.actors) {
      const effectiveId = profile.effectiveProfileId ?? null;
      const overrideId = profile.overrideProfileId ?? null;
      this.actors.state.sources.profile.value = {
        overrideProfileId: overrideId,
        effectiveProfileId: effectiveId,
        effectiveLabel: this.resolveProfileLabel(effectiveId),
      };
    }
  }

  async selectModel(): Promise<void> {
    const signal = this.owner.signal;
    const client = await waitForStartup(this.clientOf(), signal);
    await this.profileQuickPick(client, signal);
  }

  /** Usage projection for the active conversation, including recorded snapshot totals. */
  usageInput(): ConversationUsageInput {
    if (this.snapshot) {
      return {
        sessionId: this.snapshot.recordedSessionId ?? this.sessionId,
        usage: this.snapshot.usage,
      };
    }
    return {
      sessionId: this.sessionId,
      context: this.contextUsage,
      usage: this.sessionUsage,
    };
  }

  private async profileChoices(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<ComposerPickerChoices> {
    if (!this.typedProfile) {
      this.composerPickers.invalidate("profile");
      return {
        status: "unavailable",
        choices: [],
        message: vscode.l10n.t(messages.modelPickerUnavailable),
      };
    }
    return await loadProfileChoices(
      client,
      this.sessionId,
      this.composerPickers,
      signal,
      this.localizePicker,
      (profiles) => {
        this.profileCatalog = profiles;
      },
    );
  }

  private cancelActiveQuickPick(): void {
    const active = this.activeQuickPick;
    if (active === undefined) return;
    this.activeQuickPick = undefined;
    active.cancel.abort();
  }

  private async applyProfileChoice(
    client: FrontendClient,
    operationId: string,
    token: string,
    signal: AbortSignal,
  ): Promise<void> {
    if (!this.typedProfile) {
      throw new FrontendError(
        "profile_unavailable",
        400,
        vscode.l10n.t(messages.modelPickerUnavailable),
      );
    }
    if (signal.aborted) return;
    const record = this.composerPickers.consume("profile", operationId, token);
    if (record?.kind !== "profile") return;
    if (record.profileId !== null) {
      let profiles: Awaited<ReturnType<FrontendClient["profiles"]>>;
      try {
        profiles = await client.profiles(signal);
      } catch (error) {
        if (signal.aborted) return;
        throw error;
      }
      if (signal.aborted) return;
      if (!profiles.some((profile) => profile.id === record.profileId)) {
        throw new FrontendError(
          "profile_unavailable",
          400,
          vscode.l10n.t(messages.profileGone),
        );
      }
    }
    if (signal.aborted || this.owner.signal.aborted) return;
    if (!this.typedProfile) {
      throw new FrontendError(
        "profile_unavailable",
        400,
        vscode.l10n.t(messages.modelPickerUnavailable),
      );
    }
    await client.selectProfile(this.sessionId, record.profileId, this.owner.signal);
    await this.refreshProfile(client, this.owner.signal);
  }

  private async profileQuickPick(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<void> {
    if (!this.native) return;
    const ui = this.native.quickInputs;
    this.cancelActiveQuickPick();
    const active = { kind: "profile" as const, cancel: new AbortController() };
    this.activeQuickPick = active;
    try {
      const selection = AbortSignal.any([
        this.selectionSignal(signal),
        active.cancel.signal,
      ]);
      const result = await discoverWithRetry(
        () => this.selection(selection, () => this.profileChoices(client, selection)),
        async (message) => {
          const retry = vscode.l10n.t(messages.retry);
          const action = await Promise.resolve(
            vscode.window.showErrorMessage(message, retry),
          ).catch(() => undefined);
          return action === retry && !this.disposed && this.activeQuickPick === active;
        },
        selection,
        this.localizePicker,
      );
      if (!result || selection.aborted || result.status === "stale") return;
      if (result.status === "unavailable") {
        void Promise.resolve(
          vscode.window.showInformationMessage(
            result.message ?? vscode.l10n.t(messages.modelPickerUnavailable),
          ),
        ).catch(() => {});
        return;
      }
      if (!result.operationId) return;
      const items = result.choices.map((choice) => ({
        label: choice.label,
        description: [
          choice.current ? vscode.l10n.t(messages.currentChoice) : "",
          choice.description,
        ].filter(Boolean).join(" · ") || undefined,
        detail: choice.detail,
        token: choice.token,
      }));
      const selected = await this.selection(selection, () =>
        ui.pick(
          items,
          {
            title: vscode.l10n.t(messages.modelPickerTitle),
            ...(result.currentLabel
              ? {
                placeHolder: vscode.l10n.t(
                  messages.currentProfile,
                  result.currentLabel,
                ),
              }
              : {}),
          },
          undefined,
          { signal: selection },
        ));
      if (!selected) return;
      await this.applyProfileChoice(
        client,
        result.operationId,
        selected.token,
        selection,
      );
    } finally {
      if (this.activeQuickPick === active) this.activeQuickPick = undefined;
    }
  }

  /** Resumes and opens one sibling branch picked by the inline switcher. */
  private async switchBranch(
    client: FrontendClient,
    sessionId: string,
    signal: AbortSignal,
  ): Promise<void> {
    if (!this.openBranch || !/^[a-f0-9]{32}$/.test(sessionId) || sessionId === this.sessionId) {
      return;
    }
    await client.resumeSession(sessionId, signal);
    signal.throwIfAborted();
    this.openBranch(sessionId);
  }

  /** Appends a continuation turn after the latest interrupted run. */
  private async continueTurn(
    client: FrontendClient,
    runId: string,
    signal: AbortSignal,
  ): Promise<void> {
    if (!/^[a-f0-9]{32}$/.test(runId)) return;
    await client.continueTurn(this.sessionId, runId, signal);
  }

  private async branch(client: FrontendClient, runId: string, signal: AbortSignal): Promise<void> {
    if (!this.native || !this.openBranch || this.branching || !/^[a-f0-9]{32}$/.test(runId)) return;
    const ui = this.native.quickInputs;
    const selection = this.selectionSignal(signal);
    if (this.branchUnknown) {
      const sessions = await this.selection(selection, () => client.listSessions(selection));
      if (!sessions) return;
      const choice = await this.selection(selection, () =>
        ui.pick(
          [
            { label: "I verified the sessions below. Allow another branch", allow: true },
            ...sessions.slice(0, 100).map((session) => ({
              label: session.title ?? session.id,
              description: session.id,
              allow: false,
            })),
          ],
          { title: "Previous branch outcome unknown. Inspect sessions before retrying." },
          undefined,
          { signal: selection },
        ));
      if (choice?.allow) this.branchUnknown = false;
      return;
    }
    this.branching = true;
    try {
      const source = await this.selection(
        selection,
        () => client.committedInput(this.sessionId, runId, selection),
      );
      if (!source) return;
      const choice = await this.selection(selection, () =>
        ui.pick(
          [
            { label: "Branch after this turn", action: "after" },
            ...(this.showFileDiff && this.typedManagement
              ? [{ label: "Review this run’s files", action: "files" }]
              : []),
            ...(source.input
              ? [{ label: "Edit in a new branch", action: "edit" }, {
                label: "Try another model",
                action: "model",
              }]
              : []),
          ],
          { title: "Turn actions" },
          undefined,
          { signal: selection },
        ));
      if (!choice) return;
      if (choice.action === "files") return await this.reviewFiles(client, signal, runId);
      let profileId: string | undefined;
      if (choice.action === "model") {
        const profiles = await this.selection(selection, () => client.profiles(selection));
        if (!profiles) return;
        const profile = await this.selection(selection, () =>
          ui.pick(
            profiles.map((item) => ({
              label: item.id,
              description: item.model,
              id: item.id,
            })),
            { title: "Model for the new branch" },
            undefined,
            { signal: selection },
          ));
        if (!profile) return;
        profileId = profile.id;
      }
      signal.throwIfAborted();
      let created: { id: string };
      try {
        created = await client.fork(
          this.sessionId,
          choice.action === "after" ? { seq: source.target.keepCount } : { runId, profileId },
          signal,
        );
      } catch (error) {
        if (!(error instanceof FrontendError) || !error.status || error.status >= 500) {
          this.branchUnknown = true;
          if (!signal.aborted) await client.listSessions(signal).catch(() => []);
          throw new FrontendError(
            "branch_outcome_unknown",
            503,
            "Branch creation outcome unknown. Inspect sessions before retrying.",
          );
        }
        throw error;
      }
      if (!signal.aborted) {
        this.finishBranch(
          created.id,
          choice.action === "after" ? undefined : source.input,
          selection,
        );
      }
    } finally {
      this.branching = false;
    }
  }
  private finishBranch(
    id: string,
    input: StructuredInput | undefined,
    selection: AbortSignal,
  ): void {
    if (!this.openBranch) return;
    this.branchCreated?.();
    if (selection.aborted) {
      this.openBranch(id, input, true);
      void vscode.window.showInformationMessage(
        input ? "Branch created. Its draft is preserved." : "Branch created.",
        "Open Branch",
      ).then((action) => {
        if (action === "Open Branch") this.openBranch?.(id);
      });
      return;
    }
    this.openBranch(id, input);
  }

  private async contextChoices(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<ComposerPickerChoices> {
    if (!this.structured || !this.native) {
      this.composerPickers.invalidate("context");
      return {
        status: "unavailable",
        choices: [],
        message: vscode.l10n.t(messages.contextPickerUnavailable),
      };
    }
    return await loadContextChoices(
      client,
      this.composerPickers,
      signal,
      this.localizePicker,
      { sessionId: this.sessionId },
    );
  }

  private async applyContextChoice(
    client: FrontendClient,
    record: ContextChoiceRecord,
    signal: AbortSignal,
    inlinePromptArgs = false,
  ): Promise<ContextChoice | undefined> {
    if (record.kind === "file") {
      const files = await vscode.window.showOpenDialog({
        canSelectMany: false,
        canSelectFolders: false,
        title: vscode.l10n.t(messages.addContext),
      });
      if (signal.aborted || !files?.[0]) return undefined;
      if (!this.structured) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          vscode.l10n.t(messages.contextPickerUnavailable),
        );
      }
      if (this.files.size >= 64) {
        throw new Error(vscode.l10n.t(messages.tooManyFiles));
      }
      const handle = randomUUID();
      this.files.set(handle, files[0]);
      return { kind: "file", handle, name: files[0].path.split("/").pop() ?? "file" };
    }
    let chosen: InputContext;
    if (record.kind === "skill") {
      await assertContextSkillAvailable(client, record.name, signal, this.localizePicker, {
        sessionId: this.sessionId,
      });
      if (signal.aborted) return undefined;
      chosen = { kind: "skill", name: record.name };
    } else {
      if (!this.native) {
        throw new FrontendError(
          "structured_input_unavailable",
          400,
          vscode.l10n.t(messages.contextPickerUnavailable),
        );
      }
      const prompt = await refreshContextPrompt(
        client,
        record.prompt,
        signal,
        this.localizePicker,
        { sessionId: this.sessionId },
      );
      if (signal.aborted) return undefined;
      if (inlinePromptArgs) {
        if (prompt.arguments.length > 0) {
          return { kind: "prompt-args", prompt };
        }
        chosen = {
          kind: "prompt",
          name: prompt.name,
          serverId: prompt.serverId,
          arguments: Object.create(null),
        };
      } else {
        const selected = await this.collectPromptArguments(
          this.native.quickInputs,
          prompt,
          signal,
        );
        if (!selected || signal.aborted) return undefined;
        chosen = selected;
      }
    }
    if (signal.aborted) return undefined;
    if (!this.structured) {
      throw new FrontendError(
        "structured_input_unavailable",
        400,
        vscode.l10n.t(messages.contextPickerUnavailable),
      );
    }
    return validateContextChoice(chosen, this.localizePicker);
  }

  private async selectContext(
    client: FrontendClient,
    operationId: string,
    token: string,
    signal: AbortSignal,
    inlinePromptArgs = false,
  ): Promise<ContextChoice | undefined> {
    if (!this.structured || !this.native) {
      throw new FrontendError(
        "structured_input_unavailable",
        400,
        vscode.l10n.t(messages.contextPickerUnavailable),
      );
    }
    if (signal.aborted) return undefined;
    const record = this.composerPickers.consume("context", operationId, token);
    if (!record || record.kind === "profile") return undefined;
    const interaction = this.selectionSignal(signal);
    try {
      return await this.applyContextChoice(client, record, interaction, inlinePromptArgs);
    } catch (error) {
      if (interaction.aborted) return undefined;
      throw error;
    }
  }

  private async contextQuickPick(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<ContextChoice | undefined> {
    if (!this.native) return undefined;
    const ui = this.native.quickInputs;
    this.cancelActiveQuickPick();
    const active = { kind: "context" as const, cancel: new AbortController() };
    this.activeQuickPick = active;
    try {
      const selection = AbortSignal.any([
        this.selectionSignal(signal),
        active.cancel.signal,
      ]);
      const result = await discoverWithRetry(
        () => this.selection(selection, () => this.contextChoices(client, selection)),
        async (message) => {
          const retry = vscode.l10n.t(messages.retry);
          const action = await Promise.resolve(
            vscode.window.showErrorMessage(message, retry),
          ).catch(() => undefined);
          return action === retry && !this.disposed && this.activeQuickPick === active;
        },
        selection,
        this.localizePicker,
      );
      if (!result || selection.aborted || result.status === "stale") return undefined;
      if (result.status === "unavailable") {
        void Promise.resolve(
          vscode.window.showInformationMessage(
            result.message ?? vscode.l10n.t(messages.contextPickerUnavailable),
          ),
        ).catch(() => {});
        return undefined;
      }
      if (!result.operationId) return undefined;
      const items = result.choices.map((choice) => ({
        label: choice.kind === "file" ? vscode.l10n.t(messages.selectFile) : choice.label,
        description: choice.description,
        detail: choice.detail,
        token: choice.token,
      }));
      const selected = await this.selection(selection, () =>
        ui.pick(
          items,
          {
            title: vscode.l10n.t(messages.addContext),
            matchOnDescription: true,
            matchOnDetail: true,
          },
          undefined,
          { signal: selection },
        ));
      if (!selected) return undefined;
      const choice = await this.selectContext(
        client,
        result.operationId,
        selected.token,
        selection,
      );
      return selection.aborted ? undefined : choice;
    } finally {
      if (this.activeQuickPick === active) this.activeQuickPick = undefined;
    }
  }

  private async collectPromptArguments(
    ui: QuickInputCoordinator,
    prompt: PromptChoice,
    signal: AbortSignal,
  ): Promise<InputContext | undefined> {
    const arguments_: Record<string, string> = Object.create(null);
    for (const argument of prompt.arguments) {
      const value = await this.selection(signal, () =>
        ui.input(
          {
            title: prompt.name,
            prompt: argument.description ?? argument.name,
            placeHolder: vscode.l10n.t(
              argument.required
                ? messages.promptArgumentRequiredPlaceholder
                : messages.promptArgumentOptionalPlaceholder,
              argument.name,
            ),
            validateInput: (value) =>
              argument.required && !value
                ? vscode.l10n.t(messages.promptArgumentRequired)
                : undefined,
          },
          undefined,
          { signal },
        ));
      if (value === undefined) return;
      if (value || argument.required) arguments_[argument.name] = value;
    }
    return {
      kind: "prompt",
      name: prompt.name,
      serverId: prompt.serverId,
      arguments: arguments_,
    };
  }

  private async readQueueState(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<QueuePopoverState> {
    const queue = await client.queue(this.sessionId, signal);
    return {
      items: queue.items.map((item) => ({
        id: item.id,
        label: item.input?.text ||
          item.input?.context?.map((selection) => selection.name).join(", ") ||
          item.text ||
          item.id,
      })),
      failedOutcomes: (queue.outcomes ?? [])
        .filter((item) => item.state === "failed" && !item.runId)
        .map((item) => ({
          itemId: item.itemId,
          code: item.error?.code ?? "failed",
          message: item.error?.message ?? item.itemId,
          recoverable: Boolean(this.native?.recovery.get(this.sessionId, item.itemId)),
        })),
      outcomesUnavailable: queue.outcomes === undefined,
      savedDraftsCount: this.savedDrafts.length,
      admissionUnknown: this.admissionUnknown,
    };
  }

  private async applyQueueAction(
    client: FrontendClient,
    action: QueuePopoverAction,
    signal: AbortSignal,
  ): Promise<
    {
      input?: import("../maieutics-frontend/frontendInput.ts").StructuredInput;
      draft?: DraftSnapshot;
      itemId?: string;
      releaseUnknown?: boolean;
      savedDraftId?: string;
    } | undefined
  > {
    if (action.kind === "clear") {
      await client.removeQueued(this.sessionId, undefined, signal);
      return;
    }
    if (action.kind === "remove") {
      await client.removeQueued(this.sessionId, action.itemId, signal);
      return;
    }
    if (action.kind === "releaseUnknown") {
      return { releaseUnknown: true };
    }
    if (action.kind === "restoreSaved") {
      const saved = this.savedDrafts.at(-1);
      if (saved) return { draft: saved.snapshot, savedDraftId: saved.id };
      return;
    }
    if (action.kind === "restoreFailed") {
      const input = this.native?.recovery.get(this.sessionId, action.itemId);
      if (!input) throw new Error("queue_item_expired: the originating draft is unavailable.");
      return { input, itemId: action.itemId };
    }
  }

  private async showQueue(
    client: FrontendClient,
    signal: AbortSignal,
  ): Promise<
    {
      input?: import("../maieutics-frontend/frontendInput.ts").StructuredInput;
      draft?: DraftSnapshot;
      itemId?: string;
      releaseUnknown?: boolean;
      savedDraftId?: string;
    } | undefined
  > {
    if (!this.native) return;
    const selection = this.selectionSignal(signal);
    const queue = await this.selection(selection, () => client.queue(this.sessionId, selection));
    if (!queue) return;
    const ui = this.native.quickInputs;
    const rows: { label: string; description?: string; action: string; id?: string }[] = [
      ...queue.items.map((item) => ({
        label: (item.input?.text ||
          item.input?.context?.map((selection) => selection.name).join(", ") || item.text ||
          item.id).replaceAll("$(", "\\u0024("),
        action: "remove",
        id: item.id,
      })),
      ...(queue.outcomes === undefined
        ? [{
          label: "queue_recovery_unavailable: upgrade executable and inspect history",
          action: "noop",
        }]
        : queue.outcomes.filter((item) => item.state === "failed" && !item.runId).map((item) => ({
          label: (item.error?.message ?? item.itemId).replaceAll("$(", "\\u0024("),
          description: `${item.error?.code ?? "failed"} — ${
            this.native?.recovery.get(this.sessionId, item.itemId)
              ? "Restore draft"
              : "Draft unavailable"
          }`,
          action: "restore",
          id: item.itemId,
        }))),
      { label: "Clear waiting items", action: "clear" },
      ...(this.savedDrafts.length ? [{ label: "Restore saved newer draft", action: "saved" }] : []),
      ...(this.admissionUnknown
        ? [{ label: "I inspected queue and history — allow a new submission", action: "unknown" }]
        : []),
    ];
    const selected = await this.selection(
      selection,
      () => ui.pick(rows, { title: "Session queue" }, undefined, { signal: selection }),
    );
    if (!selected) return;
    if (selected.action === "clear") await client.removeQueued(this.sessionId, undefined, signal);
    if (selected.action === "remove" && selected.id) {
      await client.removeQueued(this.sessionId, selected.id, signal);
    }
    if (selected.action === "unknown") {
      return { releaseUnknown: true };
    }
    if (selected.action === "saved") {
      const saved = this.savedDrafts.at(-1);
      if (saved) return { draft: saved.snapshot, savedDraftId: saved.id };
      return;
    }
    if (selected.action === "restore" && selected.id) {
      const input = this.native.recovery.get(this.sessionId, selected.id);
      if (!input) throw new Error("queue_item_expired: the originating draft is unavailable.");
      return { input, itemId: selected.id };
    }
  }

  private executeSnapshot(
    method: string,
    params: Record<string, unknown>,
    snapshot: SnapshotConversation,
  ): unknown {
    if (method === "ready") {
      if (this.ready) {
        setTimeout(() => this.reload(), 0);
        return null;
      }
      this.ready = true;
      this.actors?.notifyView("frame", {
        type: "view.snapshot",
        page: snapshot.page(undefined, 80),
      });
      return {
        admissionUnknown: false,
        history: false,
        management: false,
        active: this.panel.active,
        dimInactive: this.dimInactiveEnabled(),
      };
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

  private async pump(client: FrontendClient, signal: AbortSignal): Promise<void> {
    for await (const frame of client.conversationEvents(this.sessionId, signal)) {
      if (signal.aborted) return;
      if (frame.type === "view.snapshot") this.epoch = frame.page.epoch;
      const wasRunning = this.activeRunId !== undefined;
      this.activeRunId = frame.activeRunId;
      if (wasRunning !== (this.activeRunId !== undefined)) this.contextChanged();
      if (frame.activeRunId) this.native?.observeRun(frame.activeRunId);
      await this.actors?.postView("frame", frame);
    }
  }
  private requestedPlugin?: string;

  async selectPlugin(id: string): Promise<void> {
    if (!this.ready) {
      this.requestedPlugin = id;
      return;
    }
    await this.actors?.postView("plugin", id);
  }
  private render(): void {
    const address = this.address;
    const presentation: { current?: ConversationPresentation } = {};
    const actors = new WebviewActorServer({
      generation: address.generation,
      signal: this.owner.signal,
      actors: {
        session: this.sessionSurface(),
        management: this.managementSurface(),
        forms: createFormSurface((message) =>
          presentation.current?.handleFormMessage(message) ?? Promise.resolve()
        ),
        rendering: {
          deliver: async (message) => {
            await presentation.current?.receive(message);
          },
        },
      },
      post: (value) =>
        address.generation === this.address.generation && !this.owner.signal.aborted
          ? this.panel.webview.postMessage(value)
          : undefined,
      log: this.log,
    });
    this.actors = actors;
    const current = new ConversationPresentation({
      sessionId: this.sessionId,
      signal: this.owner.signal,
      client: this.clientOf,
      actors,
      theme: () => {
        const kind = vscode.window.activeColorTheme.kind;
        return kind === vscode.ColorThemeKind.HighContrast ||
            kind === vscode.ColorThemeKind.HighContrastLight
          ? "high-contrast"
          : kind === vscode.ColorThemeKind.Dark
          ? "dark"
          : "light";
      },
      externalUri: async (url) =>
        (await vscode.env.asExternalUri(vscode.Uri.parse(url))).toString(),
      writeClipboard: async (text) => await vscode.env.clipboard.writeText(text),
      log: this.log,
    });
    presentation.current = current;
    this.presentation = current;
    if (this.snapshot) {
      this.renderDocument("'none'");
      return;
    }
    this.track(
      (async () => {
        let uploadSource = "'none'";
        try {
          uploadSource = await current.uploadSource();
        } catch {
          if (!this.owner.signal.aborted) {
            this.log(
              "Attachment uploads are unavailable; retaining Markdown and readonly previews.",
            );
          }
        }
        if (this.owner.signal.aborted || address.generation !== this.address.generation) return;
        let source = "";
        try {
          if (this.isLive) {
            source = this.readWorker ? await this.readWorker() : new TextDecoder().decode(
              await vscode.workspace.fs.readFile(
                vscode.Uri.joinPath(this.root, "dist", "webview", "component-worker.js"),
              ),
            );
          }
        } catch {
          this.log("Component worker unavailable. Retaining static previews.");
        }
        if (this.owner.signal.aborted || address.generation !== this.address.generation) return;
        this.renderDocument(uploadSource, source);
      })(),
      address,
    );
  }
  private renderDocument(uploadSource: string, workerSource = ""): void {
    const webview = this.panel.webview;
    const uri = (name: string) =>
      webview.asWebviewUri(vscode.Uri.joinPath(this.root, "dist", "webview", name)).toString();
    const nonce = randomUUID();
    const config = JSON.stringify(
      {
        ...this.address,
        ...(this.snapshot ? { readonly: true } : {}),
        active: this.panel.active,
        dimInactive: this.dimInactiveEnabled(),
      },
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
        this.isLive ? " blob:; frame-src 'self'; worker-src blob:" : ""
      }; style-src ${webview.cspSource} 'unsafe-inline'; font-src ${webview.cspSource}; img-src ${webview.cspSource} data:; connect-src ${uploadSource};">
<link rel="stylesheet" href="${uri("conversation.css")}"><link rel="stylesheet" href="${
        uri("conversationTheme.css")
      }"><link id="output-theme" rel="stylesheet" href="${uri("conversationOutput.css")}"></head>
<body>${
        conversationChrome({
          conversation: vscode.l10n.t(messages.conversation),
          actions: vscode.l10n.t(messages.actions),
          status: this.isLive ? "" : vscode.l10n.t(messages.snapshot),
          live: this.isLive,
          stop: this.isLive ? vscode.l10n.t(messages.stop) : undefined,
          queue: vscode.l10n.t("Queue"),
          pendingInput: vscode.l10n.t("Pending input"),
        })
      }
${
        this.isLive
          ? `<script id="component-source" nonce="${nonce}" type="application/json">${
            JSON.stringify(workerSource).replaceAll("<", "\\u003c")
          }</script>`
          : ""
      }
<script id="localization" nonce="${nonce}" type="application/json">${localization}</script>
<script id="configuration" nonce="${nonce}" type="application/json">${config}</script><script type="module" nonce="${nonce}" src="${
        uri("conversation.js")
      }"></script></body></html>`,
    );
  }

  private dimInactiveEnabled(): boolean {
    return vscode.workspace.getConfiguration("maieutics").get<boolean>(
      "conversation.dimInactiveEditors",
      true,
    );
  }
}

function readComposerState(value: unknown): ComposerState {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_composer_state");
  }
  const record = value as Record<string, unknown>;
  const boolean = (key: string): boolean => {
    if (typeof record[key] !== "boolean") throw new Error("invalid_composer_state");
    return record[key];
  };
  return {
    focused: boolean("focused"),
    composing: boolean("composing"),
    canSubmit: boolean("canSubmit"),
    canPreview: boolean("canPreview"),
    canAddContext: boolean("canAddContext"),
    hasDraft: boolean("hasDraft"),
    hasAttachments: boolean("hasAttachments"),
  };
}

function readFindState(value: unknown): { open: boolean; blocked: boolean } {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_find_state");
  }
  const record = value as Record<string, unknown>;
  if (typeof record.open !== "boolean" || typeof record.blocked !== "boolean") {
    throw new Error("invalid_find_state");
  }
  return { open: record.open, blocked: record.blocked };
}

function readHistoryHit(value: unknown): HistoryHit {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_history_hit");
  }
  const record = value as Record<string, unknown>;
  const messageIndex = record.messageIndex;
  const occurrence = record.occurrence;
  const occurrenceCount = record.occurrenceCount;
  if (
    !Number.isSafeInteger(messageIndex) || (messageIndex as number) < 0 ||
    !Number.isSafeInteger(occurrence) || (occurrence as number) < 0 ||
    !Number.isSafeInteger(occurrenceCount) || (occurrenceCount as number) < 0
  ) throw new Error("invalid_history_hit");
  return {
    runId: text(record.runId, 64),
    messageIndex: messageIndex as number,
    role: text(record.role, 64),
    excerpt: text(record.excerpt, 1024),
    query: text(record.query, 256),
    occurrence: occurrence as number,
    occurrenceCount: occurrenceCount as number,
  };
}

function readAttachmentChoices(value: unknown): AttachmentChoice[] {
  if (!Array.isArray(value) || value.length > 64) {
    throw new Error("invalid_attachment_choices");
  }
  return value.map((entry) => {
    if (!entry || typeof entry !== "object" || Array.isArray(entry)) {
      throw new Error("invalid_attachment_choice");
    }
    const record = entry as Record<string, unknown>;
    const state = record.state;
    if (state !== "pending" && state !== "ready" && state !== "failed") {
      throw new Error("invalid_attachment_choice");
    }
    const error = record.error;
    if (
      error !== undefined &&
      (typeof error !== "string" || error.length > 256)
    ) throw new Error("invalid_attachment_choice");
    return {
      id: text(record.id, 128),
      label: text(record.label, 1024),
      state,
      ...(error !== undefined ? { error } : {}),
    };
  });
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

function readPromptChoice(value: unknown): PromptChoice | undefined {
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const candidate = value as Partial<PromptChoice>;
  if (
    typeof candidate.serverId !== "string" || candidate.serverId.length === 0 ||
    candidate.serverId.length > 1024 ||
    typeof candidate.name !== "string" || candidate.name.length === 0 ||
    candidate.name.length > 64 ||
    candidate.referencable !== true ||
    !Array.isArray(candidate.arguments) || candidate.arguments.length > 64
  ) {
    return undefined;
  }
  const args: { name: string; description?: string; required: boolean }[] = [];
  for (const item of candidate.arguments) {
    if (!item || typeof item !== "object" || Array.isArray(item)) return undefined;
    const arg = item as { name?: unknown; description?: unknown; required?: unknown };
    if (
      typeof arg.name !== "string" || arg.name.length === 0 || arg.name.length > 128 ||
      typeof arg.required !== "boolean" ||
      (arg.description !== undefined &&
        (typeof arg.description !== "string" || arg.description.length > 1024))
    ) {
      return undefined;
    }
    args.push({
      name: arg.name,
      ...(arg.description !== undefined ? { description: arg.description } : {}),
      required: arg.required,
    });
  }
  return {
    serverId: candidate.serverId,
    name: candidate.name,
    description: typeof candidate.description === "string"
      ? candidate.description.slice(0, 1024)
      : undefined,
    referencable: true,
    arguments: args,
  };
}

function readPromptArguments(value: unknown): Record<string, string> {
  if (!value || typeof value !== "object" || Array.isArray(value)) return Object.create(null);
  const record = value as Record<string, unknown>;
  const entries = Object.entries(record);
  if (entries.length > 64) throw new Error("invalid_prompt_arguments");
  const result: Record<string, string> = Object.create(null);
  for (const [key, item] of entries) {
    if (key.length === 0 || key.length > 128 || typeof item !== "string" || item.length > 16_000) {
      throw new Error("invalid_prompt_arguments");
    }
    result[key] = item;
  }
  return result;
}

function readQueuePopoverAction(value: unknown): QueuePopoverAction {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_queue_action");
  }
  const record = value as Record<string, unknown>;
  const kind = record.kind;
  if (kind === "clear" || kind === "restoreSaved" || kind === "releaseUnknown") {
    return { kind };
  }
  if (kind === "remove" || kind === "restoreFailed") {
    return { kind, itemId: text(record.itemId, 128) };
  }
  throw new Error("invalid_queue_action");
}

function readPendingInputAnswer(value: unknown): PendingInputAnswer {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_pending_input_answer");
  }
  const record = value as Record<string, unknown>;
  const action = record.action;
  if (
    action !== undefined && action !== "accept" && action !== "always" &&
    action !== "decline" && action !== "cancel"
  ) {
    throw new Error("invalid_pending_input_answer");
  }
  let parsedValue: string | Record<string, unknown> | undefined;
  if (typeof record.value === "string") {
    parsedValue = text(record.value, 64_000);
  } else if (record.value && typeof record.value === "object" && !Array.isArray(record.value)) {
    const entries = Object.entries(record.value as Record<string, unknown>);
    if (entries.length > 64) throw new Error("invalid_pending_input_answer");
    const objectValue: Record<string, unknown> = Object.create(null);
    for (const [key, item] of entries) {
      if (key.length === 0 || key.length > 128) throw new Error("invalid_pending_input_answer");
      if (
        typeof item === "string" && item.length <= 64_000 ||
        typeof item === "boolean" ||
        typeof item === "number" && Number.isFinite(item)
      ) {
        objectValue[key] = item;
      } else if (item !== undefined) {
        throw new Error("invalid_pending_input_answer");
      }
    }
    parsedValue = objectValue;
  } else if (record.value !== undefined) {
    throw new Error("invalid_pending_input_answer");
  }
  return {
    ...(action !== undefined ? { action } : {}),
    ...(parsedValue !== undefined ? { value: parsedValue } : {}),
    ...(typeof record.explicit === "boolean" ? { explicit: record.explicit } : {}),
  };
}

function readPendingInputDraft(value: unknown): PendingInputDraft {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new Error("invalid_pending_input_draft");
  }
  const record = value as Record<string, unknown>;
  if (record.kind === "text") {
    if (typeof record.value !== "string" || record.value.length > 64_000) {
      throw new Error("invalid_pending_input_draft");
    }
    return { kind: "text", value: record.value };
  }
  if (record.kind === "elicitation") {
    const rawFields = record.fields;
    if (!rawFields || typeof rawFields !== "object" || Array.isArray(rawFields)) {
      throw new Error("invalid_pending_input_draft");
    }
    const entries = Object.entries(rawFields as Record<string, unknown>);
    if (entries.length > 64) throw new Error("invalid_pending_input_draft");
    const fields: Record<string, string | boolean> = Object.create(null);
    for (const [key, item] of entries) {
      if (key.length === 0 || key.length > 128) throw new Error("invalid_pending_input_draft");
      if (typeof item === "string" && item.length <= 64_000 || typeof item === "boolean") {
        fields[key] = item;
      } else if (item !== undefined) {
        throw new Error("invalid_pending_input_draft");
      }
    }
    return { kind: "elicitation", fields };
  }
  throw new Error("invalid_pending_input_draft");
}
