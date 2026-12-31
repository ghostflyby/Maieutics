/// <reference path="../vue-shims.d.ts" />
import { probeRequest } from "../maieutics-frontend/modelProbes.ts";
import { pluginApprovalActive, pluginPagePath } from "../maieutics-frontend/pluginPage.ts";
import type {
  PluginViewResponse,
  PluginViews,
  PromptTemplateInfo,
} from "../maieutics-frontend/frontendProtocol.ts";
import { type App, createApp, ref, type ShallowRef, shallowRef } from "vue";
import {
  type ApiManagementHost,
  type CommandCompletion,
  type ComposerContextCatalog,
  type ConversationFindRequest,
  type ConversationHost,
  ConversationRuntime,
  type ConversationViewState,
  type PromptChoice,
  QueueDraftRecovery,
  type SkillChoice,
} from "../maieutics-ui/mod.ts";
import { renderMarkdownPreview } from "../maieutics-output-client/mod.ts";
import {
  type BrowserMessage,
  createLocalizer,
  createSharedLocalizer,
  formatMessage,
  loadLocale,
} from "./localize.ts";
import type {
  Capabilities,
  ChatGptAccount,
  ChatGptAccountsResponse,
  ChatGptLoginFlowStatus,
  ChatGptLoginStart,
  EndpointProbe,
  PluginsResponse,
  SessionInfo,
  WorkspaceInfo,
  WorkspaceList,
} from "../maieutics-frontend/frontendProtocol.ts";
import { contextUsageIndicator } from "../maieutics-frontend/usageDetails.ts";
import { usageIndicator } from "../maieutics-frontend/usage.ts";
import { parseNotebook } from "../maieutics-frontend/notebookFormat.ts";
import {
  MaximumSnapshotEntries,
  SnapshotConversation,
  SnapshotEntryCapacityError,
} from "../maieutics-frontend/snapshotConversation.ts";
import { boundedBytes, boundedJson, BrowserConnection, BrowserError } from "./transport.ts";
import { BrowserSession, safeError } from "./session.ts";
import { passiveHost } from "./presentation.ts";
import BrowserApp from "./components/BrowserApp.vue";
import type {
  BrowserAppModel,
  BrowserBranchDialogModel,
  BrowserHistoryDialogModel,
  InspectorTab,
} from "./appModel.ts";
import type { Artifact, ArtifactPreviewModel } from "./contracts.ts";
import type { ManagementRequest } from "../maieutics-frontend/frontendManagement.ts";
import type { BranchTarget, CommittedInput } from "../maieutics-frontend/frontendConversation.ts";
import type { HistoryHit, HistorySearchPage } from "../maieutics-frontend/frontendConversation.ts";
import type { StructuredInput } from "../maieutics-frontend/frontendInput.ts";
import {
  exportHistory,
  type HistoryReader,
  locateHit,
  mergeHistorySearchPage,
  readSearch,
} from "../maieutics-frontend/frontendHistory.ts";

/** The application owns adapters and routes; independent view components receive plain bindings. */
export class BrowserApplication {
  private readonly owner = new AbortController();
  private readonly tasks = new Set<Promise<unknown>>();
  private readonly sessions = new Map<string, BrowserSession>();
  private readonly recovery = new QueueDraftRecovery();
  private readonly branchDrafts = new Map<string, StructuredInput>();
  private branchAction?: {
    session: BrowserSession;
    view: ConversationViewState;
    target: BranchTarget;
  };
  private fileReview?: { session: BrowserSession; runId?: string };
  private pendingPlugins: string[] = [];
  private pluginsDismissed = false;
  private readonly managementRequest: ManagementRequest = (path, signal, method, body) =>
    this.connection?.request(path, signal, method, body) ??
      Promise.reject(new Error("Disconnected"));
  private apiManagementTab: "chatgpt" | "providers" | "profiles" = "chatgpt";
  private readonly apiManagementHost: ApiManagementHost = {
    loadConfig: (signal) =>
      this.managementRequest("/v1/providers/config", signal ?? this.owner.signal),
    loadChatGpt: (signal) =>
      this.managementRequest("/v1/auth/chatgpt/accounts", signal ?? this.owner.signal),
    upsertSource: (sourceId, request, signal) =>
      this.managementRequest(
        `/v1/providers/sources/${encodeURIComponent(sourceId)}`,
        signal ?? this.owner.signal,
        "PUT",
        request,
      ),
    deleteSource: (sourceId, deleteProfiles, signal) =>
      this.managementRequest(
        `/v1/providers/sources/${encodeURIComponent(sourceId)}${
          deleteProfiles ? "?deleteProfiles=true" : ""
        }`,
        signal ?? this.owner.signal,
        "DELETE",
      ),
    upsertProfile: (profileId, request, signal) =>
      this.managementRequest(
        `/v1/providers/profiles/${encodeURIComponent(profileId)}`,
        signal ?? this.owner.signal,
        "PUT",
        request,
      ),
    batchUpdateProfiles: (request, signal) =>
      this.managementRequest(
        "/v1/providers/profiles/batch",
        signal ?? this.owner.signal,
        "POST",
        request,
      ),
    deleteProfile: (profileId, signal) =>
      this.managementRequest(
        `/v1/providers/profiles/${encodeURIComponent(profileId)}`,
        signal ?? this.owner.signal,
        "DELETE",
      ),
    setDefaultProfile: (profileId, signal) =>
      this.managementRequest(
        "/v1/providers/default-profile",
        signal ?? this.owner.signal,
        "PUT",
        { profileId },
      ),
    discoverModels: (sourceId, signal) =>
      this.managementRequest(
        `/v1/model/sources/${encodeURIComponent(sourceId)}/discover`,
        signal ?? this.owner.signal,
        "POST",
      ),
    probeEndpoint: (sourceId, model, signal) => {
      const { path, body } = probeRequest(sourceId, model);
      return this.managementRequest(
        path,
        signal ?? this.owner.signal,
        "POST",
        body,
      );
    },
    startChatGptLogin: (mode, account, signal) =>
      this.managementRequest(
        "/v1/auth/chatgpt/login",
        signal ?? this.owner.signal,
        "POST",
        account ? { mode, account } : { mode },
      ),
    pollChatGptLogin: (flowId, signal) =>
      this.managementRequest(
        `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`,
        signal ?? this.owner.signal,
      ),
    submitChatGptCallback: (flowId, callbackUrl, signal) =>
      this.managementRequest(
        `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}/callback`,
        signal ?? this.owner.signal,
        "POST",
        { callbackUrl },
      ),
    cancelChatGptLogin: (flowId, signal) =>
      this.managementRequest(
        `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`,
        signal ?? this.owner.signal,
        "DELETE",
      ),
    logoutChatGpt: (account, signal) =>
      this.managementRequest(
        `/v1/auth/chatgpt/accounts/${encodeURIComponent(account)}`,
        signal ?? this.owner.signal,
        "DELETE",
      ),
    openExternal: (url) => {
      globalThis.open(url, "_blank", "noopener,noreferrer");
    },
    onChanged: () => {
      this.act(async () => {
        await Promise.all([this.refreshProfiles(true), this.refreshChatGptAccounts()]);
      });
    },
  };
  private historyPanel?: {
    session: BrowserSession;
    query: string;
    capturedQuery?: string;
    results?: HistorySearchPage;
    start: string;
    count: string;
    notice?: BrowserMessage;
    request?: AbortController;
  };
  private contextPicker: {
    session: BrowserSession;
    view: ConversationViewState;
    skills: readonly SkillChoice[];
    prompts: readonly PromptChoice[];
    initialPrompt?: PromptChoice;
    finish(selected?: boolean): void;
  } | undefined;
  private catalog: SessionInfo[] = [];
  private workspaces: WorkspaceInfo[] = [];
  private selectedWorkspaceRoot: string | undefined;
  private showArchived = false;
  private selected: string | undefined;
  private connection: BrowserConnection | undefined;
  private capabilities: Capabilities | undefined;
  private profiles: { id: string; provider: string; model: string }[] = [];
  private modelSources: string[] = [];
  private endpointProbes: EndpointProbe[] = [];
  private discoveryNotice = "";
  private chatGptAccounts: ChatGptAccount[] = [];
  private chatGptStorageBackend: string | undefined;
  private chatGptNativeProtected: boolean | undefined;
  private chatGptActiveFlow: ChatGptLoginStart | undefined;
  private chatGptBusy = false;
  private chatGptNotice: BrowserMessage = "";
  private chatGptError: BrowserMessage = "";
  private chatGptPollOwner: AbortController | undefined;
  private viewModel: ShallowRef<BrowserAppModel> | undefined;
  private app: App | undefined;
  private page: "conversation" | "settings" | "snapshot" = "conversation";
  private inspector = false;
  private tab: InspectorTab = "run";
  private theme = "light";
  private readonly locale = ref("zh-CN");
  private motion = "auto";
  private readonly localize = createLocalizer(() => this.locale.value);
  private readonly localizeShared = createSharedLocalizer(() => this.locale.value);
  private filter = "";
  private creating = false;
  private message: BrowserMessage = "";
  private navigation = false;
  private sidebarCollapsed = false;
  private authorizationBusy = false;
  private navGeneration = 0;
  private creationUnknown = false;
  private preview: ArtifactPreviewModel = {};
  private previewOwner: AbortController | undefined;
  private downloadCleanup: { timer: ReturnType<typeof setTimeout>; url: string } | undefined;
  private snapshot: {
    id: string;
    runtime: ConversationRuntime;
    view: ConversationViewState;
    host: ReturnType<typeof passiveHost>;
    name: string;
    fileUrl: string;
  } | undefined;
  private snapshotSequence = 0;
  private findSequence = 0;
  private findRequest: ConversationFindRequest | undefined;
  private findOpen = false;
  private lastFocus: HTMLElement | undefined;
  private disposed: Promise<void> | undefined;
  private readonly popstate = () => this.act(() => this.route());
  private readonly keydown = (event: KeyboardEvent) => {
    if (event.isComposing || event.keyCode === 229) return;
    if (
      this.page !== "conversation" || this.capabilities?.history?.version !== 1 ||
      !this.current()?.state.view
    ) return;
    if (
      (this.narrow.matches && (this.navigation || this.inspector)) ||
      this.branchAction || this.fileReview || this.contextPicker || this.historyPanel
    ) return;
    const key = event.key.toLowerCase();
    if ((event.metaKey || event.ctrlKey) && !event.altKey && !event.shiftKey && key === "f") {
      event.preventDefault();
      this.requestFind("open");
    } else if (
      this.findOpen && (event.metaKey || event.ctrlKey) && !event.altKey && key === "g"
    ) {
      event.preventDefault();
      this.requestFind(event.shiftKey ? "previous" : "next");
    }
  };
  private readonly narrow = matchMedia("(max-width:1279px)");
  private readonly mobile = matchMedia("(max-width:767px)");
  constructor(private readonly root: HTMLElement) {}
  mount(locale = preferredLocale()) {
    this.locale.value = locale;
    try {
      const motion = localStorage.getItem("maieutics.motion");
      this.motion = motion === "reduce" || motion === "full" ? motion : "auto";
      this.theme = localStorage.getItem("maieutics.theme") === "dark" ? "dark" : "light";
    } catch { /* Preferences are optional. */ }
    this.root.classList.add("mweb-application");
    this.applyTheme();
    const viewModel = shallowRef<BrowserAppModel>(this.buildViewModel());
    this.viewModel = viewModel;
    this.app = createApp(BrowserApp, {
      read: () => viewModel.value,
    });
    this.app.mount(this.root);
    addEventListener("popstate", this.popstate);
    document.addEventListener("keydown", this.keydown, true);
    this.narrow.addEventListener("change", this.changed);
    this.mobile.addEventListener("change", this.changed);
  }
  private requestFind(kind: ConversationFindRequest["kind"]): void {
    this.findRequest = { sequence: ++this.findSequence, kind };
    this.changed();
  }
  act(work: () => Promise<unknown>) {
    const task = Promise.resolve().then(work).catch((error) => {
      if (!this.owner.signal.aborted) this.message = safeError(error);
    }).finally(() => {
      this.tasks.delete(task);
      this.changed();
    });
    this.tasks.add(task);
    return task;
  }
  private updatePending = false;
  private changed = () => {
    if (this.updatePending || !this.viewModel) return;
    this.updatePending = true;
    queueMicrotask(() => {
      this.updatePending = false;
      if (!this.owner.signal.aborted && this.viewModel) {
        this.viewModel.value = this.buildViewModel();
      }
    });
  };
  async authorize(grant: string) {
    this.authorizationBusy = true;
    this.changed();
    try {
      await this.connect(
        await BrowserConnection.authorize(location.origin, grant, this.owner.signal),
      );
    } finally {
      this.authorizationBusy = false;
      this.changed();
    }
  }
  private async connect(connection: BrowserConnection) {
    const capabilities = await connection.request<Capabilities>(
      "/v1/agent/capabilities",
      this.owner.signal,
    );
    if (capabilities.protocolVersion !== 1 || capabilities.conversationView?.version !== 1) {
      throw new BrowserError("incompatible", { key: "viewVersionUnsupported" });
    }
    this.connection = connection;
    this.capabilities = capabilities;
    void this.refreshPendingPlugins();
    void this.refreshChatGptAccounts();
    void this.refreshWorkspaces();
    const [catalog, profiles] = await Promise.all([
      connection.request<SessionInfo[]>("/v1/agent/sessions", this.owner.signal),
      connection.request<{ id: string; provider: string; model: string }[]>(
        "/v1/model/profiles",
        this.owner.signal,
      ),
    ]);
    if (!Array.isArray(catalog) || catalog.length > 2000) {
      throw new BrowserError("catalog_capacity", { key: "sessionCatalogCapacity" });
    }
    this.catalog = catalog;
    this.profiles = profiles;
    void this.refreshProfiles(true);
    if (["/", "/ui/", "/ui"].includes(location.pathname)) {
      history.replaceState(null, "", `/ui/sessions/${capabilities.session.id}`);
    }
    await this.route();
  }
  private async route() {
    this.contextPicker?.finish();
    void this.refreshPendingPlugins();
    this.branchAction = undefined;
    this.closeHistory();
    this.fileReview = undefined;
    this.findRequest = undefined;
    this.findOpen = false;
    this.owner.signal.throwIfAborted();
    const generation = ++this.navGeneration;
    if (location.pathname.startsWith("/ui/snapshots/")) {
      this.page = "snapshot";
      if (location.pathname.split("/")[3] !== this.snapshot?.id) {
        this.message = { key: "snapshotMissingFromTab" };
      }
      this.changed();
      return;
    }
    if (!this.connection) {
      this.page = "conversation";
      this.changed();
      return;
    }
    if (!this.capabilities) return;
    const settings = location.pathname === "/ui/settings";
    const id = location.pathname.startsWith("/ui/sessions/")
      ? location.pathname.split("/")[3]
      : settings
      ? this.selected ?? this.capabilities.session.id
      : this.capabilities.session.id;
    if (!/^[a-f0-9]{32}$/i.test(id)) {
      throw new BrowserError("not_found", { key: "invalidSessionAddress" });
    }
    let session = this.sessions.get(id);
    if (!session) {
      const info = await this.connection.request<SessionInfo>(
        `/v1/agent/sessions/${id}`,
        this.owner.signal,
      );
      this.owner.signal.throwIfAborted();
      if (generation !== this.navGeneration) return;
      if (this.sessions.size >= 8) {
        const victim = this.idleSession();
        if (!victim) throw new BrowserError("view_capacity", { key: "sessionObserversRetained" });
        this.sessions.delete(victim[0]);
        await victim[1].dispose();
        if (generation !== this.navGeneration) return;
        this.owner.signal.throwIfAborted();
      }
      session = new BrowserSession(
        this.connection,
        info,
        this.changed,
        this.localize,
        this.localizeShared,
        this.recovery,
        () => void this.refreshProfiles(),
        () => this.findOpen && this.selected === id,
      );
      session.structured = this.capabilities?.structuredInput?.version === 1;
      session.typedProfile = this.capabilities?.sessionProfile?.version === 1;
      session.terminalEnabled = this.capabilities?.terminal?.version === 1;
      session.initialDraft = this.branchDrafts.get(id);
      this.branchDrafts.delete(id);
      this.sessions.set(id, session);
      await session.connect();
    }
    if (generation !== this.navGeneration) return;
    this.owner.signal.throwIfAborted();
    this.sessions.delete(id);
    this.sessions.set(id, session);
    this.selected = id;
    this.page = settings ? "settings" : "conversation";
    this.navigation = false;
    this.inspector = false;
    this.clearPreview();
    document.title = `${session.state.info.title ?? this.localize("newConversation")} · Maieutics`;
    this.changed();
    if (settings) {
      await Promise.all([
        session.refreshSettings(),
        this.refreshProfiles(),
        this.refreshSources(),
        this.refreshProbes(),
        this.refreshChatGptAccounts(),
      ]);
      if (generation !== this.navGeneration) return;
      this.changed();
    }
  }
  /** The startup pending-plugin badge: a bounded, non-blocking read of the plugins surface.
   * A legacy server without the management capability simply reports no badge. */
  private async refreshPendingPlugins(): Promise<void> {
    if (!this.connection || this.capabilities?.management?.version !== 1) return;
    try {
      const activeSessionId = this.current()?.state.info.id;
      const query = activeSessionId
        ? `?sessionId=${encodeURIComponent(activeSessionId)}`
        : this.selectedWorkspaceRoot
        ? `?workspaceRoot=${encodeURIComponent(this.selectedWorkspaceRoot)}`
        : "";
      const response = await this.connection.request<PluginsResponse>(
        `/v1/plugins${query}`,
        this.owner.signal,
      );
      this.pendingPlugins = (response.plugins ?? [])
        .filter((plugin) => plugin.approvalState === "PendingApproval")
        .map((plugin) => plugin.name)
        .slice(0, 16);
      this.changed();
    } catch {
      // A badge is advisory: a failed read must never block the conversation.
    }
  }

  private async refreshChatGptAccounts(): Promise<void> {
    if (!this.connection) return;
    try {
      const response = await this.connection.request<ChatGptAccountsResponse>(
        "/v1/auth/chatgpt/accounts",
        this.owner.signal,
      );
      if (response && Array.isArray(response.accounts)) {
        this.chatGptStorageBackend = response.storageBackend;
        this.chatGptNativeProtected = response.isNativeProtected;
        this.chatGptAccounts = [...response.accounts];
        this.changed();
      }
    } catch {
      // Optional surface on older hosts without ChatGPT auth routes.
    }
  }

  private stopChatGptPolling(): void {
    this.chatGptPollOwner?.abort();
    this.chatGptPollOwner = undefined;
  }

  private async startChatGptLogin(mode: "pkce" | "device", account?: string): Promise<void> {
    if (!this.connection) return;
    this.stopChatGptPolling();
    this.chatGptBusy = true;
    this.chatGptError = "";
    this.chatGptNotice = "";
    this.changed();
    try {
      const started = await this.connection.request<ChatGptLoginStart>(
        "/v1/auth/chatgpt/login",
        this.owner.signal,
        "POST",
        { account: account ?? "default", mode },
      );
      this.chatGptActiveFlow = started;
      this.chatGptBusy = false;
      this.changed();
      if (started.mode === "pkce" && started.authorizeUrl) {
        try {
          globalThis.open(started.authorizeUrl, "_blank", "noopener,noreferrer");
        } catch {
          // Inline browser guidance provides a manual fallback button when popups are blocked.
        }
      }
      this.beginChatGptPolling(started.flowId);
    } catch (error) {
      this.chatGptBusy = false;
      this.chatGptError = safeError(error);
      this.changed();
    }
  }

  private beginChatGptPolling(flowId: string): void {
    this.stopChatGptPolling();
    const pollOwner = new AbortController();
    this.chatGptPollOwner = pollOwner;
    const onOwnerAbort = () => pollOwner.abort();
    this.owner.signal.addEventListener("abort", onOwnerAbort, { once: true });
    this.act(async () => {
      try {
        while (
          !pollOwner.signal.aborted && this.connection && this.chatGptActiveFlow?.flowId === flowId
        ) {
          await new Promise<void>((resolve) => {
            const timer = setTimeout(resolve, 1500);
            pollOwner.signal.addEventListener("abort", () => {
              clearTimeout(timer);
              resolve();
            }, { once: true });
          });
          if (pollOwner.signal.aborted || !this.connection) return;
          const status = await this.connection.request<ChatGptLoginFlowStatus>(
            `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`,
            pollOwner.signal,
          );
          if (status.status === "pending") continue;
          await this.handleChatGptLoginSettled(status);
          return;
        }
      } catch (error) {
        if (!pollOwner.signal.aborted) {
          this.chatGptError = safeError(error);
          this.changed();
        }
      } finally {
        this.owner.signal.removeEventListener("abort", onOwnerAbort);
        if (this.chatGptPollOwner === pollOwner) this.chatGptPollOwner = undefined;
      }
    });
  }

  private async handleChatGptLoginSettled(status: ChatGptLoginFlowStatus): Promise<void> {
    this.stopChatGptPolling();
    this.chatGptActiveFlow = undefined;
    if (status.status === "completed") {
      const label = status.accountSummary?.email || status.account;
      this.chatGptError = "";
      this.chatGptNotice = { key: "chatGptSignInCompleted", args: [label] };
      await Promise.all([
        this.refreshChatGptAccounts(),
        this.refreshProfiles(),
        this.refreshSources(),
      ]);
      if (this.modelSources.includes("chatgpt")) {
        void this.discoverModels("chatgpt");
      }
    } else if (status.status !== "cancelled") {
      this.chatGptError = status.errorDetail || status.errorCode || "Sign-in did not complete.";
    }
    this.changed();
  }

  private async submitChatGptCallback(flowId: string, callbackUrl: string): Promise<void> {
    if (!this.connection) return;
    this.chatGptBusy = true;
    this.chatGptError = "";
    this.changed();
    try {
      const status = await this.connection.request<ChatGptLoginFlowStatus>(
        `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}/callback`,
        this.owner.signal,
        "POST",
        { callbackUrl },
      );
      this.chatGptBusy = false;
      await this.handleChatGptLoginSettled(status);
    } catch (error) {
      this.chatGptBusy = false;
      this.chatGptError = safeError(error);
      this.changed();
    }
  }

  private async cancelChatGptLogin(flowId: string): Promise<void> {
    this.stopChatGptPolling();
    this.chatGptActiveFlow = undefined;
    this.changed();
    if (!this.connection) return;
    try {
      await this.connection.request<void>(
        `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`,
        this.owner.signal,
        "DELETE",
      );
    } catch {
      // Best-effort cancellation on the server.
    }
  }

  private async logoutChatGpt(account: string): Promise<void> {
    if (!this.connection) return;
    this.stopChatGptPolling();
    this.chatGptBusy = true;
    this.chatGptError = "";
    this.chatGptNotice = "";
    this.changed();
    try {
      await this.connection.request<void>(
        `/v1/auth/chatgpt/accounts/${encodeURIComponent(account)}`,
        this.owner.signal,
        "DELETE",
      );
      this.chatGptActiveFlow = undefined;
      this.chatGptNotice = { key: "chatGptSignOutCompleted", args: [account] };
      await Promise.all([
        this.refreshChatGptAccounts(),
        this.refreshProfiles(),
        this.refreshSources(),
      ]);
    } catch (error) {
      this.chatGptError = safeError(error);
    } finally {
      this.chatGptBusy = false;
      this.changed();
    }
  }

  private async refreshSources() {
    if (!this.connection) return;
    try {
      const sources = await this.connection.request<string[]>(
        "/v1/model/sources",
        this.owner.signal,
      );
      if (Array.isArray(sources)) {
        this.modelSources = sources.filter((source) => typeof source === "string").slice(0, 32);
        this.changed();
      }
    } catch {
      // A transient source listing failure keeps the existing catalog.
    }
  }
  /** Explicitly refreshes one source's model listing (never runs on startup). */
  private async discoverModels(sourceId: string) {
    if (!this.connection) return;
    this.discoveryNotice = this.localize("discoveringModels", sourceId);
    this.changed();
    try {
      const groups = await this.connection.request<
        { sourceId: string; models: { id: string }[]; failure?: string | null }[]
      >(
        `/v1/model/sources/${encodeURIComponent(sourceId)}/discover`,
        this.owner.signal,
        "POST",
      );
      const count = Array.isArray(groups)
        ? groups.reduce((total, group) => total + (group.models?.length ?? 0), 0)
        : 0;
      this.discoveryNotice = this.localize("discoveredModels", String(count));
      await this.refreshProfiles();
    } catch {
      this.discoveryNotice = this.localize("modelDiscoveryFailed");
    }
    this.changed();
  }
  /** Explicitly probes one source endpoint; the kernel records the result in its cache. */
  private async probeEndpoint(sourceId: string, model?: string) {
    if (!this.connection) return;
    this.discoveryNotice = this.localize("probingEndpoint", sourceId);
    this.changed();
    try {
      const { path, body } = probeRequest(sourceId, model);
      const probe = await this.connection.request<EndpointProbe>(
        path,
        this.owner.signal,
        "POST",
        body,
      );
      await this.refreshProbes();
      const supported = [
        probe.responses ? "Responses" : "",
        probe.chatCompletions ? "ChatCompletions" : "",
        probe.functionCalling ? "tools" : "",
        probe.strictSchema ? "strict schema" : "",
        probe.applyPatch ? "apply_patch" : "",
        probe.imageInput ? "images" : "",
        probe.reasoning ? "reasoning" : "",
        probe.promptCaching ? "prompt caching" : "",
      ].filter((name) => name.length > 0);
      this.discoveryNotice = supported.length > 0
        ? this.localize("probedEndpoint", supported.join(", "))
        : probe.detail ?? this.localize("probeUnsupported");
    } catch {
      this.discoveryNotice = this.localize("probeFailed");
    }
    this.changed();
  }
  private async refreshProbes() {
    if (!this.connection) return;
    try {
      const probes = await this.connection.request<EndpointProbe[]>(
        "/v1/model/probes",
        this.owner.signal,
      );
      if (Array.isArray(probes)) {
        this.endpointProbes = probes.slice(0, 32);
        this.changed();
      }
    } catch {
      // A transient probe-cache read keeps the last displayed entries.
    }
  }
  /** Clears the persisted probe cache after the user asks for it. */
  private async clearProbes() {
    if (!this.connection) return;
    try {
      await this.connection.request<void>("/v1/model/probes", this.owner.signal, "DELETE");
      this.endpointProbes = [];
      this.discoveryNotice = this.localize("probesCleared");
    } catch {
      this.discoveryNotice = this.localize("probeClearFailed");
    }
    this.changed();
  }
  private async refreshProfiles(discover = false) {
    if (!this.connection) return;
    try {
      const profiles = await this.connection.request<
        { id: string; provider: string; model: string }[]
      >(
        discover ? "/v1/model/profiles?discover=1" : "/v1/model/profiles",
        this.owner.signal,
      );
      if (Array.isArray(profiles)) {
        this.profiles = profiles;
        this.changed();
      }
    } catch {
      // Transient profile catalog readback failure keeps existing list.
    }
  }
  /** Navigate and observe settlement without giving a region ownership of the router. */
  navigate(path: string): Promise<unknown> {
    history.pushState(null, "", path);
    return this.act(() => this.route());
  }
  private current() {
    return this.selected ? this.sessions.get(this.selected) : undefined;
  }
  private async refreshWorkspaces() {
    if (!this.connection || this.capabilities?.workspaces?.version !== 1) return;
    try {
      const list = await this.connection.request<WorkspaceList>(
        "/v1/workspaces",
        this.owner.signal,
      );
      if (Array.isArray(list.workspaces)) {
        this.workspaces = list.workspaces;
        if (
          this.selectedWorkspaceRoot &&
          !this.workspaces.some((item) => item.rootPath === this.selectedWorkspaceRoot)
        ) {
          this.selectedWorkspaceRoot = undefined;
        }
        this.changed();
      }
    } catch {
      // Transient workspace catalog failure keeps existing list.
    }
  }
  private async createOrOpenWorkspace(request: { rootPath?: string; name?: string }) {
    if (!this.connection) throw new BrowserError("offline", { key: "restoreConnectionFirst" });
    const created = await this.connection.request<WorkspaceInfo>(
      "/v1/workspaces",
      this.owner.signal,
      "POST",
      request,
    );
    this.selectedWorkspaceRoot = created.rootPath;
    await this.refreshWorkspaces();
    this.changed();
  }
  private idleSession() {
    for (const pair of this.sessions) {
      if (pair[0] !== this.selected && pair[1].evictable) return pair;
    }
  }
  private async createSession() {
    if (!this.connection || this.creating || this.creationUnknown) return;
    if (this.sessions.size >= 8 && !this.idleSession()) {
      throw new BrowserError("view_capacity", { key: "sessionObserverCapacity" });
    }
    this.creating = true;
    let created: SessionInfo | undefined;
    this.changed();
    try {
      const body = this.selectedWorkspaceRoot
        ? { workspaceRoot: this.selectedWorkspaceRoot }
        : undefined;
      const info = await this.connection.request<SessionInfo>(
        "/v1/agent/sessions",
        this.owner.signal,
        "POST",
        body,
      );
      created = info;
      this.catalog = [info, ...this.catalog];
      if (info.workspaceRoot) this.selectedWorkspaceRoot = info.workspaceRoot;
      void this.refreshWorkspaces();
      await this.connection.request(
        `/v1/agent/sessions/${info.id}/interaction`,
        this.owner.signal,
        "POST",
        { humanRequests: null, imageOutput: !!this.capabilities?.outputMedia },
      );
      this.navigate(`/ui/sessions/${info.id}`);
    } catch (error) {
      if (created) {
        this.message = { key: "sessionCreatedOutputSetupIncomplete", args: [safeError(error)] };
        this.navigate(`/ui/sessions/${created.id}`);
        return;
      }
      if (!(error instanceof BrowserError) || !error.status || error.status >= 500) {
        this.creationUnknown = true;
        this.message = { key: "sessionCreationUnconfirmed" };
        return;
      }
      throw error;
    } finally {
      this.creating = false;
      this.changed();
    }
  }
  private async renameSession(id: string, title: string) {
    const open = this.sessions.get(id);
    if (open) {
      await open.rename(title);
      this.catalog = this.catalog.map((info) =>
        info.id === id ? { ...info, title: open.state.info.title } : info
      );
      if (this.capabilities?.session.id === id) {
        this.capabilities = {
          ...this.capabilities,
          session: { ...this.capabilities.session, title: open.state.info.title },
        };
      }
      this.changed();
      return;
    }
    if (!this.connection) throw new BrowserError("offline", { key: "restoreConnectionFirst" });
    const answer = await this.connection.request<{ title?: string }>(
      `/v1/agent/sessions/${id}/rename`,
      this.owner.signal,
      "POST",
      { title },
    );
    this.catalog = this.catalog.map((info) =>
      info.id === id ? { ...info, title: answer.title } : info
    );
    if (this.capabilities?.session.id === id) {
      this.capabilities = {
        ...this.capabilities,
        session: { ...this.capabilities.session, title: answer.title },
      };
    }
    this.changed();
  }
  private async copySessionId(id: string) {
    if (!navigator.clipboard?.writeText) return;
    await navigator.clipboard.writeText(id);
    this.message = { key: "sessionIdCopied" };
    this.changed();
  }
  private async setSessionRetention(id: string, change: "archive" | "pin", value: boolean) {
    if (!this.connection) throw new BrowserError("offline", { key: "restoreConnectionFirst" });
    const updated = await this.connection.request<SessionInfo>(
      `/v1/agent/sessions/${id}/${change}`,
      this.owner.signal,
      "POST",
      change === "archive" ? { archived: value } : { pinned: value },
    );
    const open = this.sessions.get(id);
    if (open) {
      open.state.info = { ...open.state.info, archived: updated.archived, pinned: updated.pinned };
    }
    this.catalog = this.catalog
      .map((info) =>
        info.id === id ? { ...info, archived: updated.archived, pinned: updated.pinned } : info
      )
      .sort((a, b) => Number(b.pinned ?? false) - Number(a.pinned ?? false));
    this.message = {
      key: change === "archive"
        ? (value ? "sessionArchived" : "sessionUnarchived")
        : (value ? "sessionPinned" : "sessionUnpinned"),
    };
    this.changed();
  }
  private async deleteSession(id: string) {
    if (!this.connection) throw new BrowserError("offline", { key: "restoreConnectionFirst" });
    const answer = await this.connection.request<{ deletedId: string; session?: SessionInfo }>(
      `/v1/agent/sessions/${id}`,
      this.owner.signal,
      "DELETE",
    );
    const open = this.sessions.get(id);
    if (open) {
      this.sessions.delete(id);
      await open.dispose();
    }
    this.catalog = this.catalog.filter((info) => info.id !== id);
    if (this.selected === id) {
      const replacement = answer.session?.id;
      if (replacement) await this.navigate(`/ui/sessions/${replacement}`);
      else await this.createSession();
    } else {
      this.changed();
    }
  }
  private async continueTurn(runId: string) {
    const current = this.current();
    if (current) await current.continueTurn(runId);
  }
  private async fork(
    action: NonNullable<BrowserApplication["branchAction"]>,
    mode: "after" | "edit",
    profileId?: string,
  ) {
    const connection = this.connection, generation = this.navGeneration;
    if (
      !connection || this.creating || this.creationUnknown || this.current() !== action.session ||
      action.session.state.view !== action.view || action.view.signal.aborted
    ) return;
    if (this.sessions.size >= 8 && !this.idleSession()) {
      throw new BrowserError("view_capacity", { key: "sessionObserverCapacity" });
    }
    const path = `/v1/agent/sessions/${action.session.state.info.id}`;
    let input: StructuredInput | undefined;
    if (mode === "edit") {
      const source = await connection.request<CommittedInput>(
        `${path}/turns/${action.target.runId}/input`,
        action.view.signal,
      );
      if (!source.input) {
        throw new BrowserError(
          "authored_input_unavailable",
          { key: "authoredInputUnavailable" },
          404,
        );
      }
      input = source.input;
    }
    if (
      generation !== this.navGeneration || this.creating || this.creationUnknown ||
      action.view.signal.aborted
    ) return;
    this.creating = true;
    this.branchAction = undefined;
    this.changed();
    let acknowledged = false;
    try {
      const created = await connection.request<{ id: string; title?: string }>(
        `${path}/fork`,
        this.owner.signal,
        "POST",
        mode === "after"
          ? { seq: action.target.keepCount }
          : { runId: action.target.runId, profileId },
      );
      acknowledged = true;
      if (input) {
        this.branchDrafts.set(created.id, input);
        while (this.branchDrafts.size > 8) {
          this.branchDrafts.delete(this.branchDrafts.keys().next().value ?? "");
        }
      }
      this.catalog = [{
        ...created,
        turns: action.target.keepCount - (mode === "edit" ? 1 : 0),
        persistenceEnabled: true,
      }, ...this.catalog];
      if (
        generation === this.navGeneration && action.session.state.view === action.view &&
        !action.view.signal.aborted
      ) {
        await this.navigate(`/ui/sessions/${created.id}`);
      }
    } catch (error) {
      if (acknowledged) throw error;
      if (error instanceof BrowserError && error.status >= 400 && error.status < 500) throw error;
      this.creationUnknown = true;
      this.message = { key: "branchCreationUnconfirmed" };
      await this.refreshSessionCatalog().catch(() => {});
    } finally {
      this.creating = false;
      this.changed();
    }
  }
  private async refreshSessionCatalog() {
    const result = await this.connection?.request<SessionInfo[]>(
      `/v1/agent/sessions${this.showArchived ? "?includeArchived=1" : ""}`,
      this.owner.signal,
    );
    if (!result || result.length > 2000) {
      throw new BrowserError("catalog_capacity", { key: "sessionCatalogCapacity" });
    }
    this.catalog = result;
    this.changed();
  }
  private setTheme = (theme: string) => {
    this.theme = theme === "dark" ? "dark" : "light";
    try {
      localStorage.setItem("maieutics.theme", this.theme);
    } catch { /* Do not require persistent browser storage. */ }
    this.applyTheme();
    this.changed();
  };
  private localeRequest = 0;
  private applyLocale(requested: "en" | "zh-CN") {
    this.locale.value = requested;
    this.preference("locale", requested);
    this.applyTheme();
    if (this.viewModel) this.viewModel.value = this.buildViewModel();
  }
  private setLocale = (locale: string) => {
    const requested = locale === "en" ? "en" : "zh-CN";
    const request = ++this.localeRequest;
    if (requested === "en") {
      this.applyLocale(requested);
      return;
    }
    this.act(async () => {
      await loadLocale(requested);
      if (request !== this.localeRequest || this.owner.signal.aborted) return;
      this.applyLocale(requested);
    });
  };
  private setMotion = (motion: string) => {
    this.motion = motion === "reduce" || motion === "full" ? motion : "auto";
    this.preference("motion", this.motion);
    this.applyTheme();
    this.changed();
  };
  private preference(key: string, value: string) {
    try {
      localStorage.setItem(`maieutics.${key}`, value);
    } catch { /* Optional preferences. */ }
  }
  private applyTheme() {
    this.root.dataset.theme = this.theme;
    this.root.dataset.motion = this.motion;
    this.root.lang = this.locale.value;
  }
  private closeDetails = () => {
    this.inspector = false;
    this.clearPreview();
    this.changed();
    queueMicrotask(() => this.lastFocus?.focus());
  };
  private openDetails = (tab: InspectorTab = "run") => {
    this.lastFocus = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : undefined;
    this.navigation = false;
    this.inspector = true;
    this.tab = tab;
    this.refreshDetails(tab);
    this.changed();
  };
  private refreshDetails(tab: InspectorTab) {
    const session = this.current();
    if (!session) return;
    if (tab === "tasks") this.act(() => session.refreshTasks());
    if (tab === "terminals") this.act(() => session.refreshTerminals());
  }
  private closeNavigation = () => {
    this.navigation = false;
    this.changed();
    queueMicrotask(() => this.root.querySelector<HTMLButtonElement>(".mweb-menu")?.focus());
  };
  private clearPreview() {
    this.previewOwner?.abort();
    if (this.preview.url) URL.revokeObjectURL(this.preview.url);
    this.preview = {};
  }
  private async previewArtifact(artifact: Artifact) {
    const session = this.current();
    if (!session) return;
    this.clearPreview();
    const owner = new AbortController();
    this.previewOwner = owner;
    this.preview = { artifact, busy: true };
    this.changed();
    try {
      if (!/^[a-f0-9]{64}$/.test(artifact.sha256) || artifact.size > 24 * 1024 * 1024) {
        throw new BrowserError("object_capacity", { key: "attachmentPreviewTooLarge" });
      }
      const response = await session.object(artifact, owner.signal);
      const bytes = await boundedBytes(response, 24 * 1024 * 1024, owner.signal);
      owner.signal.throwIfAborted();
      this.preview = {
        artifact,
        url: URL.createObjectURL(new Blob([bytes], { type: artifact.mediaType })),
      };
    } catch (error) {
      if (!owner.signal.aborted) this.preview = { artifact, error: safeError(error) };
    } finally {
      this.changed();
    }
  }
  private acceptsDocumentInput() {
    return this.capabilities?.inputMedia?.media?.includes("document") ?? false;
  }
  private async upload(file: File, session = this.current(), view = session?.state.view) {
    if (!session || !this.connection || !view || view.signal.aborted) return;
    if (file.size > 24 * 1024 * 1024) {
      throw new BrowserError("object_capacity", { key: "uploadTooLarge" });
    }
    if (
      (file.type === "application/pdf" || file.name.toLowerCase().endsWith(".pdf")) &&
      !this.acceptsDocumentInput()
    ) {
      throw new BrowserError("document_input_unavailable", { key: "documentInputUnavailable" });
    }
    const connection = this.connection;
    if (!session.structured) {
      throw new BrowserError(
        "structured_input_unavailable",
        { key: "structuredInputUnavailable" },
        400,
      );
    }
    await view.input.upload(file.name, async (signal) => {
      const descriptor = await connection.fetch(
        `/v1/agent/sessions/${session.state.info.id}/objects?name=${encodeURIComponent(file.name)}`,
        signal,
        "POST",
        file,
        file.type || "application/octet-stream",
      );
      const object = await boundedJson<{ sha256: string; byteLength: number }>(
        descriptor,
        64_000,
        signal,
      );
      if (!/^[a-f0-9]{64}$/.test(object.sha256)) {
        throw new BrowserError("protocol_error", { key: "invalidObjectReference" });
      }
      return {
        kind: "object",
        sha256: object.sha256,
        mediaType: file.type || "application/octet-stream",
        name: file.name,
      };
    });
    this.changed();
  }
  private async loadContextCatalog(
    session: BrowserSession,
    signal: AbortSignal,
  ): Promise<ComposerContextCatalog> {
    if (!session.structured || !this.connection) {
      return { skills: [], prompts: [], templates: [] };
    }
    const query = `?sessionId=${encodeURIComponent(session.state.info.id)}`;
    const [skills, prompts] = await Promise.all([
      this.connection.request<{ skills: SkillChoice[] }>(
        `/v1/skills${query}`,
        signal,
      ),
      this.connection.request<{ prompts: PromptChoice[]; templates?: PromptTemplateInfo[] }>(
        `/v1/prompts${query}`,
        signal,
      ),
    ]);
    return { skills: skills.skills, prompts: prompts.prompts, templates: prompts.templates ?? [] };
  }
  private async pickContext(
    session: BrowserSession,
    view: ConversationViewState,
    initialPrompt?: PromptChoice,
  ): Promise<boolean> {
    if (!session.structured || !this.connection) {
      throw new BrowserError(
        "structured_input_unavailable",
        { key: "structuredInputUnavailable" },
        400,
      );
    }
    const generation = this.navGeneration;
    const { skills, prompts } = initialPrompt
      ? { skills: [] as SkillChoice[], prompts: [initialPrompt] }
      : await this.loadContextCatalog(session, view.signal);
    if (
      generation !== this.navGeneration || view.signal.aborted || session !== this.current() ||
      view !== session.state.view
    ) return false;
    this.contextPicker?.finish(false);
    return await new Promise<boolean>((resolve) => {
      const finish = (selected = false) => {
        view.signal.removeEventListener("abort", onAbort);
        if (this.contextPicker?.finish === finish) this.contextPicker = undefined;
        resolve(selected);
        this.changed();
      };
      const onAbort = () => finish(false);
      view.signal.addEventListener("abort", onAbort, { once: true });
      this.contextPicker = {
        session,
        view,
        skills,
        prompts,
        initialPrompt,
        finish,
      };
      this.changed();
    });
  }
  private async openSnapshot(file: File) {
    if (file.size > 8 * 1024 * 1024) {
      throw new BrowserError("snapshot_capacity", { key: "snapshotFileTooLarge" });
    }
    const notebook = parseNotebook(new Uint8Array(await file.arrayBuffer()));
    this.owner.signal.throwIfAborted();
    if (notebook.cells.length > 10000) {
      throw new BrowserError("snapshot_capacity", { key: "snapshotCellCapacity" });
    }
    const id = `snapshot-${++this.snapshotSequence}`;
    let source: SnapshotConversation;
    try {
      source = new SnapshotConversation(id, notebook);
    } catch (error) {
      if (error instanceof SnapshotEntryCapacityError) {
        throw new BrowserError("snapshot_capacity", { key: "snapshotEntryCapacity" });
      }
      throw error;
    }
    if (source.page(0, 1).total > MaximumSnapshotEntries) {
      throw new BrowserError("snapshot_capacity", { key: "snapshotEntryCapacity" });
    }
    const runtime = new ConversationRuntime(id, {
      readPage: (query) => Promise.resolve(source.page(query.offset, query.limit)),
      readContent: (id, rev) => {
        const value = source.content(id, rev);
        if (!value) throw new BrowserError("not_found", { key: "snapshotContentUnavailable" });
        return Promise.resolve(value);
      },
    });
    try {
      await runtime.loadPage();
      this.owner.signal.throwIfAborted();
    } catch (error) {
      await runtime.dispose();
      throw error;
    }
    const view = runtime.attachView(id);
    const host = passiveHost(this.localizeShared);
    await this.snapshot?.runtime.dispose();
    await this.snapshot?.host.dispose();
    if (this.snapshot) URL.revokeObjectURL(this.snapshot.fileUrl);
    this.snapshot = {
      id,
      runtime,
      view,
      host,
      name: file.name,
      fileUrl: URL.createObjectURL(file),
    };
    ++this.navGeneration;
    this.page = "snapshot";
    history.pushState(null, "", `/ui/snapshots/${id}`);
    this.navigation = false;
    this.changed();
  }
  private filePicker(accept: string, callback: (file: File) => Promise<void>) {
    const input = document.createElement("input");
    input.type = "file";
    input.accept = accept;
    input.onchange = () => {
      const file = input.files?.[0];
      if (file) this.act(() => callback(file));
    };
    input.click();
  }
  private historyHostCache?: {
    session: BrowserSession | undefined;
    host: BrowserSession["state"]["host"];
    view: BrowserSession["state"]["view"];
    connection: BrowserConnection | undefined;
    hasFind: boolean;
    disabled: boolean;
    highlightHref: string | undefined;
    value: ConversationHost;
  };
  private conversationHistoryHost(
    current: BrowserSession | undefined,
    state: BrowserSession["state"],
    disabled: boolean,
  ): ConversationHost {
    const hasFind = this.capabilities?.history?.version === 1 && !!current && !!this.connection;
    const highlightHref = hasFind
      ? document.querySelector<HTMLLinkElement>('link[rel="stylesheet"]')?.href
      : undefined;
    const cached = this.historyHostCache;
    if (
      cached &&
      cached.session === current &&
      cached.host === state.host &&
      cached.view === state.view &&
      cached.connection === this.connection &&
      cached.hasFind === hasFind &&
      cached.disabled === disabled &&
      cached.highlightHref === highlightHref
    ) return cached.value;
    const value: ConversationHost = {
      ...state.host,
      find: hasFind && current && this.connection
        ? {
          search: (query, cursor, signal) => {
            const connection = this.connection;
            if (!connection) return Promise.reject(new Error("disconnected"));
            return readSearch(
              (path, caller) => connection.request(path, caller),
              current.state.info.id,
              query,
              signal,
              cursor,
            );
          },
          locate: (hit, signal) => {
            const connection = this.connection;
            if (!connection) return Promise.reject(new Error("disconnected"));
            return locateHit(
              (path, caller) => connection.request(path, caller),
              current.state.info.id,
              hit,
              signal,
            );
          },
          hostShortcuts: false,
          highlightStylesheetUrl: highlightHref,
          state: ({ open }) => {
            this.findOpen = open;
          },
        }
        : undefined,
      openBranchActions: (target: BranchTarget) => {
        if (current && state.view && !disabled) {
          this.branchAction = { session: current, view: state.view, target };
          this.changed();
        }
      },
      switchBranch: (sessionId: string) => {
        if (!disabled) void this.navigate(`/ui/sessions/${sessionId}`);
      },
      continueTurn: (runId: string) => {
        if (!disabled) this.act(() => this.continueTurn(runId));
      },
    };
    this.historyHostCache = {
      session: current,
      host: state.host,
      view: state.view,
      connection: this.connection,
      hasFind,
      disabled,
      highlightHref,
      value,
    };
    return value;
  }
  private buildViewModel(): BrowserAppModel {
    const chooseSnapshot = () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file));
    const snapshotView = this.snapshot
      ? {
        view: this.snapshot.view,
        host: this.snapshot.host.host,
        name: this.snapshot.name,
        fileUrl: this.snapshot.fileUrl,
      }
      : undefined;
    const snapshotActive = Boolean(
      this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`,
    );

    if (!this.connection && this.page === "snapshot") {
      return {
        kind: "offline-snapshot",
        localize: this.localize,
        localizeShared: this.localizeShared,
        snapshot: snapshotView,
        active: snapshotActive,
        onReturnToAuthorization: () => {
          this.page = "conversation";
          history.pushState(null, "", "/ui/");
          this.changed();
        },
        onChooseSnapshot: chooseSnapshot,
      };
    }

    if (!this.connection) {
      return {
        kind: "authorization",
        localize: this.localize,
        busy: this.authorizationBusy,
        error: this.message,
        onDiscovery: () =>
          this.filePicker(".json", async (file) => {
            if (file.size > 4096) {
              throw new BrowserError("authorization", { key: "discoveryFileTooLarge" });
            }
            await this.connect(
              BrowserConnection.fromDiscovery(JSON.parse(await file.text()), location.origin),
            );
          }),
        onSnapshot: chooseSnapshot,
      };
    }

    const current = this.current();
    const state = current?.state;
    const notice = this.message || state?.notice;
    const sessions = new Map(this.catalog.map((info) => [info.id, info]));
    if (this.capabilities) {
      sessions.set(
        this.capabilities.session.id,
        this.sessions.get(this.capabilities.session.id)?.state.info ?? this.capabilities.session,
      );
    }
    for (const [id, session] of this.sessions) sessions.set(id, session.state.info);
    const visible = [...sessions.values()].filter((info) =>
      `${info.title ?? ""} ${info.id}`.toLowerCase().includes(this.filter.toLowerCase())
    );
    const disabled = state?.connection !== "connected";
    const inspectorModal = this.inspector && this.narrow.matches;
    const navigationModal = this.navigation && this.mobile.matches;
    const inert = inspectorModal || navigationModal;
    const runActive = Boolean(
      state && ["running", "waiting", "stopping"].includes(state.run.state),
    );

    return {
      kind: "shell",
      localize: this.localize,
      localizeShared: this.localizeShared,
      page: this.page,
      disabled,
      inert,
      navigationOpen: this.navigation,
      sidebarCollapsed: this.sidebarCollapsed,
      inspectorOpen: this.inspector,
      sidebar: {
        workspace: state?.info.workspaceRoot ??
          this.selectedWorkspaceRoot ??
          this.capabilities?.workspaceRoot ??
          this.capabilities?.workspacesRoot ??
          this.localize("localWorkspace"),
        workspacePicker: this.capabilities?.workspaces?.version === 1
          ? {
            workspaces: this.workspaces,
            selectedRoot: this.selectedWorkspaceRoot,
            onSelect: (rootPath: string | undefined) => {
              this.selectedWorkspaceRoot = rootPath;
              this.changed();
            },
            onCreateManaged: (name?: string) => {
              const trimmed = name?.trim();
              this.act(() => this.createOrOpenWorkspace({ name: trimmed || undefined }));
            },
            onOpenPath: (path: string) => {
              const trimmed = path.trim();
              if (trimmed.length === 0) return;
              this.act(() => this.createOrOpenWorkspace({ rootPath: trimmed }));
            },
          }
          : undefined,
        filter: this.filter,
        modal: navigationModal,
        inert: inspectorModal,
        onFilter: (value: string) => {
          this.filter = value;
          this.changed();
        },
        onClose: this.closeNavigation,
        sessionList: {
          sessions: visible.map((info) => ({
            ...info,
            state: this.sessions.get(info.id)?.state.run.state,
          })),
          selected: this.selected,
          openSessionIds: [...this.sessions.keys()],
          busy: this.creating || this.creationUnknown,
          onSelect: (id: string) => this.navigate(`/ui/sessions/${id}`),
          onCreate: () => this.act(() => this.createSession()),
          onSettings: () => this.navigate("/ui/settings"),
          onSnapshot: chooseSnapshot,
          onRename: (id: string) => {
            const title = prompt(this.localize("sessionTitle"), sessions.get(id)?.title ?? "");
            if (title !== null) this.act(() => this.renameSession(id, title));
          },
          onCopyId: (id: string) => this.act(() => this.copySessionId(id)),
          onPin: (id: string, pinned: boolean) =>
            this.act(() => this.setSessionRetention(id, "pin", pinned)),
          onArchive: (id: string, archived: boolean) =>
            this.act(() => this.setSessionRetention(id, "archive", archived)),
          onDelete: (id: string) => {
            if (!confirm(this.localize("confirmDeleteSession"))) return;
            this.act(() => this.deleteSession(id));
          },
          showArchived: this.showArchived,
          onToggleArchived: () => {
            this.showArchived = !this.showArchived;
            this.act(() => this.refreshSessionCatalog());
          },
        },
      },
      headerShowStop: this.page !== "conversation" || !state?.view,
      header: {
        readonly: this.page === "snapshot",
        title: this.page === "settings"
          ? this.localize("settings")
          : this.page === "snapshot"
          ? this.localize("readOnlySnapshotTitle", this.snapshot?.name ?? "")
          : state?.info.title ?? this.localize("newConversation"),
        run: state?.run ?? { state: "idle", tools: [] },
        disabled,
        ...this.contextHeader(state?.info.context),
        ...this.usageHeader(state?.info.usage),
        plan: state?.info.plan,
        onStop: () => current && this.act(() => current.stop()),
        onDetails: () => this.openDetails(),
        onRename: () => {
          if (!current) return;
          const title = prompt(this.localize("sessionTitle"), state?.info.title ?? "");
          if (title !== null) this.act(() => this.renameSession(current.state.info.id, title));
        },
      },
      onToggleNavigation: () => {
        this.inspector = false;
        this.navigation = !this.navigation;
        this.changed();
      },
      onToggleSidebar: () => {
        this.sidebarCollapsed = !this.sidebarCollapsed;
        this.changed();
      },
      onOpenFind: this.page === "conversation" && current &&
          this.capabilities?.history?.version === 1
        ? () => {
          this.closeHistory();
          this.requestFind("open");
        }
        : undefined,
      onOpenHistory: this.page === "conversation" && current &&
          this.capabilities?.history?.version === 1
        ? () => {
          this.historyPanel = { session: current, query: "", start: "", count: "" };
          this.changed();
        }
        : undefined,
      onOpenFileReview: this.page === "conversation" && current &&
          this.capabilities?.management?.version === 1
        ? () => {
          this.fileReview = { session: current };
          this.changed();
        }
        : undefined,
      connectionNotice: state
        ? {
          state: state.connection,
          error: state.error,
          onReconnect: () => this.act(() => current?.connect() ?? Promise.resolve()),
        }
        : undefined,
      noticeText: notice ? formatMessage(this.localize, notice) : undefined,
      onAllowUncertainSubmission: state?.admissionUnknown
        ? () => {
          if (confirm(this.localize("confirmUncertainSubmission"))) {
            state.admissionUnknown = false;
            state.notice = undefined;
            this.changed();
          }
        }
        : undefined,
      appearance: {
        theme: this.theme,
        onTheme: this.setTheme,
        locale: this.locale.value,
        onLocale: this.setLocale,
        motion: this.motion,
        onMotion: this.setMotion,
      },
      apiManagement: this.connection
        ? {
          host: this.apiManagementHost,
          initialTab: this.apiManagementTab,
        }
        : undefined,
      chatGptAuth: this.connection
        ? {
          disabled,
          busy: this.chatGptBusy,
          storageBackend: this.chatGptStorageBackend,
          isNativeProtected: this.chatGptNativeProtected,
          accounts: this.chatGptAccounts,
          activeFlow: this.chatGptActiveFlow,
          notice: this.chatGptNotice || undefined,
          error: this.chatGptError || undefined,
          onStartLogin: (mode: "pkce" | "device", account?: string) =>
            this.act(() => this.startChatGptLogin(mode, account)),
          onCancelLogin: (flowId: string) => this.act(() => this.cancelChatGptLogin(flowId)),
          onSubmitCallback: (flowId: string, callbackUrl: string) =>
            this.act(() => this.submitChatGptCallback(flowId, callbackUrl)),
          onLogout: (account: string) => this.act(() => this.logoutChatGpt(account)),
          onRefresh: () => this.act(() => this.refreshChatGptAccounts()),
        }
        : undefined,
      chatGptOnboarding: this.connection &&
          this.page === "conversation" &&
          this.profiles.length === 0 &&
          !this.chatGptAccounts.some((account) => account.signedIn && !account.needsReauth)
        ? {
          busy: this.chatGptBusy,
          onSignIn: () => {
            this.apiManagementTab = "chatgpt";
            void this.navigate("/ui/settings");
          },
          onConfigureApi: () => {
            this.apiManagementTab = "providers";
            void this.navigate("/ui/settings");
          },
          onOpenSettings: () => {
            this.apiManagementTab = "chatgpt";
            void this.navigate("/ui/settings");
          },
        }
        : undefined,
      sessionSettings: state
        ? {
          interaction: state.interaction,
          disabled,
          profileId: state.profileId,
          overrideProfileId: state.overrideProfileId,
          typedProfile: current?.typedProfile,
          profiles: this.profiles,
          sources: this.modelSources,
          discoveryNotice: this.discoveryNotice,
          probes: this.endpointProbes,
          onChange: (value: Partial<typeof state.interaction>) =>
            this.act(() => current?.settings(value) ?? Promise.resolve()),
          onProfile: (id: string | null) =>
            this.act(() => {
              this.message = "";
              return current?.profile(id) ?? Promise.resolve();
            }),
          onDiscover: (sourceId: string) => this.act(() => this.discoverModels(sourceId)),
          onProbe: (sourceId: string, model?: string) =>
            this.act(() => this.probeEndpoint(sourceId, model)),
          onRefreshProbes: () => this.act(() => this.refreshProbes()),
          onClearProbes: () => this.act(() => this.clearProbes()),
        }
        : undefined,
      connectionInfo: {
        workspace: state?.info.workspaceRoot ??
          this.selectedWorkspaceRoot ??
          this.capabilities?.workspaceRoot ??
          this.capabilities?.workspacesRoot ??
          this.localize("localMachine"),
        origin: location.origin,
      },
      management: current && this.capabilities?.management?.version === 1
        ? {
          sessionId: current.state.info.id,
          request: this.managementRequest,
          fetchLease: (path: string, signal: AbortSignal) =>
            this.connection
              ? this.connection.stream(path, signal)
              : Promise.reject(new Error("connection_unavailable")),
        }
        : undefined,
      pluginNotice: this.pendingPlugins.length > 0 && !this.pluginsDismissed
        ? {
          count: this.pendingPlugins.length,
          names: this.pendingPlugins,
          onReview: () => void this.navigate("/ui/settings"),
          onDismiss: () => {
            this.pluginsDismissed = true;
            this.changed();
          },
        }
        : undefined,
      onReturnToConversation: this.selected
        ? () => this.navigate(`/ui/sessions/${this.selected}`)
        : undefined,
      activeSnapshot: snapshotActive ? snapshotView : undefined,
      emptySnapshotMessage: formatMessage(this.localize, this.message),
      onChooseSnapshot: chooseSnapshot,
      conversationHistory: state?.view
        ? {
          view: state.view,
          findBlocked: Boolean(
            inert || this.branchAction || this.fileReview || this.contextPicker ||
              this.historyPanel,
          ),
          findRequest: this.findRequest,
          blockCommitSequence: state.blockCommitSequence,
          host: this.conversationHistoryHost(current, state, disabled),
        }
        : undefined,
      pendingRequests: this.page === "conversation" && current
        ? {
          requests: state?.requests ?? [],
          busy: disabled ? new Set(state?.requests.map((r) => r.requestId)) : current.answering,
          errors: current.answerErrors,
          onAnswer: (
            request: Parameters<BrowserSession["answer"]>[0],
            actionName: string,
            value: string,
          ) => this.act(() => current.answer(request, actionName, value)),
        }
        : undefined,
      composer: this.page === "conversation" && state?.view && current
        ? {
          view: state.view,
          actions: {
            pluginViews: {
              list: (signal) =>
                this.connection?.request<PluginsResponse>(
                  `/v1/plugins?sessionId=${encodeURIComponent(current.state.info.id)}`,
                  signal,
                ) ??
                  Promise.reject(new Error("disconnected")),
              change: (plugin, body, signal) =>
                this.connection?.request<PluginViewResponse>(
                  `/v1/agent/sessions/${current.state.info.id}/plugins/${
                    encodeURIComponent(plugin)
                  }/views`,
                  signal,
                  "POST",
                  body,
                ) ?? Promise.reject(new Error("disconnected")),
              open: async (plugin, signal) => {
                const result = await this.connection?.request<PluginsResponse>(
                  `/v1/plugins?sessionId=${encodeURIComponent(current.state.info.id)}`,
                  signal,
                );
                const selected = result?.plugins?.find((item) => item.id === plugin);
                const page = pluginPagePath(selected?.pageUrl, plugin);
                if (!page || !pluginApprovalActive(selected?.approvalState)) {
                  throw new Error(
                    "unavailable_plugin_page",
                  );
                }
                signal.throwIfAborted();
                globalThis.open(page, "_blank", "noopener,noreferrer");
              },
            } satisfies PluginViews,
            pickContext: async () => {
              await this.pickContext(current, state.view as ConversationViewState);
            },
            complete: (text: string, cursor: number, signal: AbortSignal) =>
              this.connection?.request<CommandCompletion>(
                "/v1/agent/complete",
                signal,
                "POST",
                { text, cursor, sessionId: current.state.info.id },
              ) ?? Promise.reject(new Error("disconnected")),
            loadContextCatalog: (signal: AbortSignal) => this.loadContextCatalog(current, signal),
            selectPrompt: (prompt: PromptChoice) =>
              this.pickContext(current, state.view as ConversationViewState, prompt),
            uploadFiles: async (files: readonly File[]) => {
              for (const file of files) {
                await this.upload(file, current, state.view as ConversationViewState);
              }
            },
            renderPreview: (text: string, element: HTMLElement, signal: AbortSignal) =>
              renderMarkdownPreview(text, element, signal, "/ui/output.css"),
          },
          disabled: disabled || state.pendingAdmission || state.admissionUnknown,
          submitLabel: runActive ? this.localize("queueTurn") : this.localize("send"),
          onSubmit: (submission) =>
            this.act(async () => {
              const generation = this.navGeneration;
              const destination = await current.submit(submission);
              if (
                destination && generation === this.navGeneration &&
                current === this.current() && this.page === "conversation"
              ) {
                this.message = current.state.notice ?? "";
                await this.navigate(`/ui/sessions/${destination}`);
              }
            }),
          composerActions: {
            queueCount: state.queue?.items.length ?? 0,
            onQueue: () => this.openDetails("queue"),
          },
          modelProfile: current.typedProfile
            ? {
              profileId: state.profileId,
              overrideProfileId: state.overrideProfileId,
              typedProfile: true,
              profiles: this.profiles,
              disabled,
              onProfile: (id: string | null) => this.act(() => current.profile(id)),
            }
            : undefined,
          stopRun: state.run.runId && runActive
            ? {
              disabled: disabled || state.run.state === "stopping",
              onStop: () => this.act(() => current.stop()),
            }
            : undefined,
          onAllowNewBranch: this.creationUnknown
            ? () =>
              this.act(async () => {
                await this.refreshSessionCatalog();
                if (confirm(this.localize("confirmAllowNewBranch"))) {
                  this.creationUnknown = false;
                }
              })
            : undefined,
          onRestoreSavedDraft: current.savedDrafts.length
            ? () => current.restoreSaved()
            : undefined,
          branchDialog: this.branchAction?.session === current
            ? this.buildBranchDialog(this.branchAction)
            : undefined,
          historyDialog: this.historyPanel?.session === current
            ? this.buildHistoryDialog(this.historyPanel)
            : undefined,
          fileReviewDialog: this.fileReview?.session === current
            ? {
              sessionId: current.state.info.id,
              runId: this.fileReview.runId,
              request: this.managementRequest,
              onFork: this.capabilities?.management?.checkpointFork &&
                  current.state.info.persistenceEnabled
                ? (id: string) => {
                  this.fileReview = undefined;
                  this.act(() => this.navigate(`/ui/sessions/${id}`));
                }
                : undefined,
              onClose: () => {
                this.fileReview = undefined;
                this.changed();
              },
            }
            : undefined,
          contextPicker: this.contextPicker && this.contextPicker.session === current &&
              this.contextPicker.view === state.view
            ? {
              skills: this.contextPicker.skills,
              prompts: this.contextPicker.prompts,
              initialPrompt: this.contextPicker.initialPrompt,
              onClose: () => {
                this.contextPicker?.finish();
              },
              onSelect: (context) => {
                const picker = this.contextPicker;
                let selected = false;
                if (
                  picker && !picker.view.signal.aborted && picker.view === current.state.view &&
                  current === this.current()
                ) {
                  picker.view.input.select(context);
                  selected = true;
                }
                picker?.finish(selected);
              },
              onFile: () => {
                const picker = this.contextPicker;
                picker?.finish();
                if (picker) {
                  this.filePicker("", (file) => this.upload(file, picker.session, picker.view));
                }
              },
            }
            : undefined,
        }
        : undefined,
      inspector: this.inspector && state && current
        ? {
          tab: this.tab,
          modal: inspectorModal,
          runDetails: {
            ...state.run,
            disabled,
            onCancelChild: (id: string) => this.act(() => current.stopChild(id)),
          },
          queueModel: {
            queue: state.queue,
            disabled,
            onRemove: (id: string) => this.act(() => current.removeQueued(id)),
            onClear: () => this.act(() => current.removeQueued()),
            recoveries: this.recovery.entries(current.state.info.id),
            onRestore: (id: string) => this.act(() => Promise.resolve(current.restoreQueued(id))),
            onDismiss: (id: string) => {
              this.recovery.release(id);
              this.changed();
            },
          },
          artifactList: {
            artifacts: state.artifacts,
            onSelect: (artifact: Artifact) => this.act(() => this.previewArtifact(artifact)),
          },
          artifactPreview: this.preview,
          tasks: {
            entries: state.tasks,
            busy: state.tasksBusy,
            error: state.tasksError ? formatMessage(this.localize, state.tasksError) : undefined,
            detail: state.taskDetail,
            selectedUri: state.taskSelectedUri,
            disabled,
            onRefresh: () => this.act(() => current.refreshTasks()),
            onSelect: (entry) => this.act(() => current.selectTask(entry)),
            onCancel: (entry) => this.act(() => current.cancelTask(entry)),
            onCloseDetail: () => current.closeTaskDetail(),
          },
          memory: this.capabilities?.memory?.version === 1
            ? { sessionId: current.state.info.id, request: this.managementRequest }
            : undefined,
          terminalPlane: {
            terminals: state.terminals,
            selectedId: state.terminal?.id,
            terminal: state.terminal,
            disabled,
            onRefresh: () => this.act(() => current.refreshTerminals()),
            onOpen: (id: string) => current.openTerminal(id),
            onInput: (text: string) => this.act(() => current.sendTerminalInput(text)),
            onInterrupt: () => this.act(() => current.interruptTerminal()),
            onClose: () => current.closeTerminal(),
            onLoadScrollback: this.capabilities?.terminal?.scrollback === true
              ? () => this.act(() => current.loadTerminalScrollback())
              : undefined,
            onEnd: this.capabilities?.terminal?.close === true
              ? (id: string) => {
                if (confirm(this.localize("confirmEndTerminal"))) {
                  this.act(() => current.endTerminal(id));
                }
              }
              : undefined,
          },
          terminalAvailable: this.capabilities?.terminal?.version === 1,
          onSelectTab: (tab: InspectorTab) => {
            this.tab = tab;
            this.refreshDetails(tab);
            this.changed();
          },
          onClose: this.closeDetails,
        }
        : undefined,
    };
  }
  private contextHeader(
    context?: import("../maieutics-frontend/frontendProtocol.ts").ContextUsage,
  ): { contextText?: string; contextTitle?: string } {
    const indicator = contextUsageIndicator(context, (used, capacity, percent) => ({
      text: capacity === undefined
        ? this.localize("contextUsageNoCapacity", used)
        : this.localize("contextUsage", used, capacity, percent ?? 0),
      title: this.localize("contextUsageTitle"),
    }));
    return indicator ? { contextText: indicator.text, contextTitle: indicator.title } : {};
  }

  /** Session-total token, cache, and estimated-cost indicator for the conversation header. */
  private usageHeader(
    usage?: import("../maieutics-frontend/frontendProtocol.ts").UsageSummary,
  ): { usageText?: string; usageTitle?: string } {
    const indicator = usageIndicator(usage);
    return indicator ? { usageText: indicator.text, usageTitle: indicator.title } : {};
  }

  private buildBranchDialog(
    selection: NonNullable<BrowserApplication["branchAction"]>,
  ): BrowserBranchDialogModel {
    return {
      hasAuthoredInput: selection.target.hasAuthoredInput,
      disabled: this.creating || this.creationUnknown,
      canReviewFiles: this.capabilities?.management?.version === 1,
      profiles: this.profiles,
      onBranchAfter: () => this.act(() => this.fork(selection, "after")),
      onEditInNewBranch: () => this.act(() => this.fork(selection, "edit")),
      onTryModel: (id: string) => this.act(() => this.fork(selection, "edit", id)),
      onReviewFiles: () => {
        this.fileReview = { session: selection.session, runId: selection.target.runId };
        this.branchAction = undefined;
        this.changed();
      },
      onClose: () => {
        this.branchAction = undefined;
        this.changed();
      },
    };
  }
  private clearDownload() {
    if (!this.downloadCleanup) return;
    clearTimeout(this.downloadCleanup.timer);
    URL.revokeObjectURL(this.downloadCleanup.url);
    this.downloadCleanup = undefined;
  }
  private closeHistory() {
    this.historyPanel?.request?.abort();
    this.historyPanel = undefined;
  }

  private historyRequest(
    panel: NonNullable<BrowserApplication["historyPanel"]>,
    operation: (read: HistoryReader, signal: AbortSignal) => Promise<void>,
  ) {
    const connection = this.connection;
    if (!connection) return;
    panel.request?.abort();
    const owner = new AbortController();
    panel.request = owner;
    panel.notice = undefined;
    const signal = AbortSignal.any([this.owner.signal, owner.signal]);
    this.changed();
    this.act(async () => {
      try {
        await operation((path, caller) => connection.request(path, caller), signal);
      } catch (error) {
        if (!signal.aborted) panel.notice = safeError(error);
      } finally {
        if (panel.request === owner) panel.request = undefined;
      }
    });
  }

  private buildHistoryDialog(
    panel: NonNullable<BrowserApplication["historyPanel"]>,
  ): BrowserHistoryDialogModel {
    const sessionId = panel.session.state.info.id;
    const search = (cursor?: string) =>
      this.historyRequest(panel, async (read, signal) => {
        const query = cursor ? panel.capturedQuery ?? panel.query : panel.query;
        if (!cursor) panel.results = undefined;
        const page = await readSearch(read, sessionId, query, signal, cursor);
        signal.throwIfAborted();
        panel.capturedQuery = query;
        panel.results = mergeHistorySearchPage(panel.results, page, 128);
      });
    const reveal = (hit: HistoryHit) =>
      this.historyRequest(panel, async (read, signal) => {
        for (let attempt = 0; attempt < 2; attempt++) {
          const view = panel.session.state.view;
          const target = await locateHit(read, sessionId, hit, signal);
          signal.throwIfAborted();
          if (!target.available) break;
          if (
            view && view === panel.session.state.view &&
            target.epoch === view.runtime.projection.epoch
          ) {
            view.reveal(target);
            return;
          }
        }
        panel.notice = { key: "messageOutsideView" };
      });
    const download = () =>
      this.historyRequest(panel, async (read, signal) => {
        const range = panel.count || panel.start
          ? {
            start: Number(panel.start || "1") - 1,
            count: panel.count ? Number(panel.count) : undefined,
          }
          : undefined;
        const result = await exportHistory(read, sessionId, signal, range);
        signal.throwIfAborted();
        this.clearDownload();
        const url = URL.createObjectURL(
          new Blob([result.bytes as Uint8Array<ArrayBuffer>], { type: "application/json" }),
        );
        const timer = setTimeout(() => {
          if (this.downloadCleanup?.url === url) this.clearDownload();
        }, 60_000);
        this.downloadCleanup = { timer, url };
        const link = document.createElement("a");
        link.href = url;
        link.download = `${sessionId}.maieuticsnb`;
        link.click();
        const { turns, coverage, omittedObjects } = result.summary;
        panel.notice = {
          key: "exportedSummary",
          args: [turns, coverage, omittedObjects],
        };
      });
    return {
      query: panel.query,
      start: panel.start,
      count: panel.count,
      busy: !!panel.request,
      results: panel.results,
      notice: panel.notice,
      onQuery: (value: string) => {
        panel.query = value;
      },
      onStart: (value: string) => {
        panel.start = value;
      },
      onCount: (value: string) => {
        panel.count = value;
      },
      onSearch: search,
      onReveal: reveal,
      onDownload: download,
      onClose: () => {
        this.closeHistory();
        this.changed();
      },
    };
  }
  get hasDrafts() {
    return [...this.sessions.values()].some((session) =>
      session.state.view && !session.state.view.input.empty
    );
  }
  dispose(): Promise<void> {
    return this.disposed ??= this.close();
  }
  private async close() {
    this.closeHistory();
    this.clearDownload();
    this.contextPicker?.finish();
    this.owner.abort();
    removeEventListener("popstate", this.popstate);
    document.removeEventListener("keydown", this.keydown, true);
    this.narrow.removeEventListener("change", this.changed);
    this.mobile.removeEventListener("change", this.changed);
    this.clearPreview();
    this.app?.unmount();
    this.app = undefined;
    this.viewModel = undefined;
    await Promise.all([...this.sessions.values()].map((session) => session.dispose()));
    await Promise.allSettled([...this.tasks]);
    await this.snapshot?.runtime.dispose();
    await this.snapshot?.host.dispose();
    if (this.snapshot) URL.revokeObjectURL(this.snapshot.fileUrl);
  }
}

export function preferredLocale() {
  try {
    return localStorage.getItem("maieutics.locale") === "en" ? "en" : "zh-CN";
  } catch {
    return "zh-CN";
  }
}
