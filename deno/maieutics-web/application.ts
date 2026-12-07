import { type App, createApp, defineComponent, h, ref } from "vue";
import {
  type CommandCompletion,
  ConversationComposer,
  ConversationContextPicker,
  ConversationHistory,
  ConversationRuntime,
  type ConversationViewState,
  type PromptChoice,
  QueueDraftRecovery,
  type SkillChoice,
} from "../maieutics-ui/mod.ts";
import {
  type BrowserMessage,
  createLocalizer,
  createSharedLocalizer,
  formatMessage,
} from "./localize.ts";
import type { Capabilities, SessionInfo } from "../maieutics-frontend/frontendProtocol.ts";
import { parseNotebook } from "../maieutics-frontend/notebookFormat.ts";
import {
  MaximumSnapshotEntries,
  SnapshotConversation,
  SnapshotEntryCapacityError,
} from "../maieutics-frontend/snapshotConversation.ts";
import { boundedBytes, boundedJson, BrowserConnection, BrowserError } from "./transport.ts";
import { BrowserSession, safeError } from "./session.ts";
import { passiveHost } from "./presentation.ts";
import { action } from "./components/binding.ts";
import {
  AppearanceSettings,
  ArtifactList,
  ArtifactPreview,
  AuthorizationView,
  BrowserShell,
  ComposerActions,
  ConnectionInfo,
  ConnectionNotice,
  ConversationHeader,
  PendingRequestList,
  QueuePanel,
  RunDetails,
  SessionList,
  SessionSettings,
  SnapshotReader,
} from "./mod.ts";
import { focusBoundary } from "./components/focus.ts";
import type { Artifact, ArtifactPreviewModel } from "./contracts.ts";
import { modelSelection } from "./components/settings.ts";
import { ManagementPanel } from "./components/management.ts";
import type { ManagementRequest } from "../maieutics-frontend/frontendManagement.ts";
import type { BranchTarget, CommittedInput } from "../maieutics-frontend/frontendConversation.ts";
import type { HistoryHit, HistorySearchPage } from "../maieutics-frontend/frontendConversation.ts";
import type { StructuredInput } from "../maieutics-frontend/frontendInput.ts";
import {
  exportHistory,
  type HistoryReader,
  locateHit,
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
  private readonly managementRequest: ManagementRequest = (path, signal, method, body) =>
    this.connection?.request(path, signal, method, body) ??
      Promise.reject(new Error("Disconnected"));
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
    finish(): void;
  } | undefined;
  private catalog: SessionInfo[] = [];
  private selected: string | undefined;
  private connection: BrowserConnection | undefined;
  private capabilities: Capabilities | undefined;
  private profiles: { id: string; provider: string; model: string }[] = [];
  private readonly tick = ref(0);
  private app: App | undefined;
  private page = "conversation";
  private inspector = false;
  private tab: "run" | "queue" | "artifacts" = "run";
  private theme = "light";
  private readonly locale = ref("zh-CN");
  private motion = "auto";
  private readonly localize = createLocalizer(() => this.locale.value);
  private readonly localizeShared = createSharedLocalizer(() => this.locale.value);
  private filter = "";
  private creating = false;
  private message: BrowserMessage = "";
  private navigation = false;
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
  private lastFocus: HTMLElement | undefined;
  private disposed: Promise<void> | undefined;
  private readonly popstate = () => this.act(() => this.route());
  private readonly narrow = matchMedia("(max-width:1279px)");
  private readonly mobile = matchMedia("(max-width:767px)");
  constructor(private readonly root: HTMLElement) {}
  mount() {
    try {
      this.locale.value = localStorage.getItem("maieutics.locale") === "en" ? "en" : "zh-CN";
      const motion = localStorage.getItem("maieutics.motion");
      this.motion = motion === "reduce" || motion === "full" ? motion : "auto";
      this.theme = localStorage.getItem("maieutics.theme") === "dark" ? "dark" : "light";
    } catch { /* Preferences are optional. */ }
    this.root.classList.add("mweb-application");
    this.applyTheme();
    this.app = createApp(defineComponent({
      setup: () => () => {
        this.tick.value;
        return this.render();
      },
    }));
    this.app.mount(this.root);
    addEventListener("popstate", this.popstate);
    this.narrow.addEventListener("change", this.changed);
    this.mobile.addEventListener("change", this.changed);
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
  private changed = () => {
    this.tick.value++;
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
    if (["/", "/ui/", "/ui"].includes(location.pathname)) {
      history.replaceState(null, "", `/ui/sessions/${capabilities.session.id}`);
    }
    await this.route();
  }
  private async route() {
    this.contextPicker?.finish();
    this.branchAction = undefined;
    this.closeHistory();
    this.fileReview = undefined;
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
      if (this.sessions.size >= 8) {
        throw new BrowserError(
          "view_capacity",
          { key: "sessionObserversRetained" },
        );
      }
      const info = await this.connection.request<SessionInfo>(
        `/v1/agent/sessions/${id}`,
        this.owner.signal,
      );
      this.owner.signal.throwIfAborted();
      if (generation !== this.navGeneration) return;
      session = new BrowserSession(
        this.connection,
        info,
        this.changed,
        this.localize,
        this.localizeShared,
        this.recovery,
        () => void this.refreshProfiles(),
      );
      session.structured = this.capabilities?.structuredInput?.version === 1;
      session.typedProfile = this.capabilities?.sessionProfile?.version === 1;
      session.initialDraft = this.branchDrafts.get(id);
      this.branchDrafts.delete(id);
      this.sessions.set(id, session);
      await session.connect();
    }
    if (generation !== this.navGeneration) return;
    this.owner.signal.throwIfAborted();
    this.selected = id;
    this.page = settings ? "settings" : "conversation";
    this.navigation = false;
    this.inspector = false;
    this.clearPreview();
    document.title = `${session.state.info.title ?? this.localize("newConversation")} · Maieutics`;
    if (settings) {
      await Promise.all([session.refreshSettings(), this.refreshProfiles()]);
    }
    this.changed();
  }
  private async refreshProfiles() {
    if (!this.connection) return;
    try {
      const profiles = await this.connection.request<
        { id: string; provider: string; model: string }[]
      >(
        "/v1/model/profiles",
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
  private async createSession() {
    if (!this.connection || this.creating || this.creationUnknown) return;
    if (this.sessions.size >= 8) {
      throw new BrowserError("view_capacity", { key: "sessionObserverCapacity" });
    }
    this.creating = true;
    let created: SessionInfo | undefined;
    this.changed();
    try {
      const info = await this.connection.request<SessionInfo>(
        "/v1/agent/sessions",
        this.owner.signal,
        "POST",
      );
      created = info;
      this.catalog = [info, ...this.catalog];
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
    if (this.sessions.size >= 8) {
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
      "/v1/agent/sessions",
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
  private setLocale = (locale: string) => {
    this.locale.value = locale === "en" ? "en" : "zh-CN";
    this.preference("locale", this.locale.value);
    this.applyTheme();
    this.changed();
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
  private openDetails = (tab: "run" | "queue" | "artifacts" = "run") => {
    this.lastFocus = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : undefined;
    this.navigation = false;
    this.inspector = true;
    this.tab = tab;
    this.changed();
  };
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
  private async upload(file: File, session = this.current(), view = session?.state.view) {
    if (!session || !this.connection || !view || view.signal.aborted) return;
    if (file.size > 24 * 1024 * 1024) {
      throw new BrowserError("object_capacity", { key: "uploadTooLarge" });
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
  private async pickContext(session: BrowserSession, view: ConversationViewState): Promise<void> {
    if (!session.structured || !this.connection) {
      throw new BrowserError(
        "structured_input_unavailable",
        { key: "structuredInputUnavailable" },
        400,
      );
    }
    const generation = this.navGeneration;
    const [skills, prompts] = await Promise.all([
      this.connection.request<{ skills: SkillChoice[] }>("/v1/skills", view.signal),
      this.connection.request<{ prompts: PromptChoice[] }>("/v1/prompts", view.signal),
    ]);
    if (
      generation !== this.navGeneration || view.signal.aborted || session !== this.current() ||
      view !== session.state.view
    ) return;
    this.contextPicker?.finish();
    await new Promise<void>((resolve) => {
      const finish = () => {
        view.signal.removeEventListener("abort", finish);
        if (this.contextPicker?.finish === finish) this.contextPicker = undefined;
        resolve();
        this.changed();
      };
      view.signal.addEventListener("abort", finish, { once: true });
      this.contextPicker = {
        session,
        view,
        skills: skills.skills,
        prompts: prompts.prompts,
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
  private render() {
    if (!this.connection && this.page === "snapshot") {
      return h("section", { class: "mweb-offline-snapshot" }, [
        h("header", [
          action(this.localize("returnToAuthorization"), () => {
            this.page = "conversation";
            history.pushState(null, "", "/ui/");
            this.changed();
          }),
          h(
            "h1",
            this.localize(
              "readOnlySnapshotTitle",
              this.snapshot?.name ?? this.localize("selectSnapshot"),
            ),
          ),
          this.snapshot
            ? h(
              "a",
              { href: this.snapshot.fileUrl, download: this.snapshot.name },
              this.localize("exportSnapshot"),
            )
            : null,
        ]),
        this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`
          ? h(SnapshotReader, {
            view: this.snapshot.view,
            host: this.snapshot.host.host,
            localize: this.localizeShared,
            title: this.localize("readOnlySnapshot"),
          })
          : action(
            this.localize("chooseLocalSnapshot"),
            () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
          ),
      ]);
    }
    if (!this.connection) {
      return h(AuthorizationView, {
        localize: this.localize,
        model: {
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
          onSnapshot: () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
        },
      });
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
    const details = () => this.openDetails();
    return h(BrowserShell, {
      localize: this.localize,
      class: { "mweb-navigation-open": this.navigation, "mweb-inspector-open": this.inspector },
    }, {
      navigation: () =>
        h("aside", {
          class: "mweb-sidebar",
          "aria-label": this.localize("sessionNavigation"),
          inert: inspectorModal,
          ...focusBoundary(navigationModal, this.closeNavigation),
        }, [
          h("strong", { class: "mweb-brand" }, "maieutics ·"),
          h(
            "p",
            { class: "mweb-workspace" },
            this.capabilities?.workspaceRoot ?? this.localize("localWorkspace"),
          ),
          action(this.localize("closeNavigation"), this.closeNavigation, false, "mweb-mobile"),
          h("label", [
            this.localize("searchLoadedTitles"),
            h("input", {
              type: "search",
              value: this.filter,
              onInput: (e: Event) => {
                this.filter = (e.target as HTMLInputElement).value;
                this.changed();
              },
            }),
          ]),
          h(SessionList, {
            localize: this.localize,
            model: {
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
              onSnapshot: () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
            },
          }),
        ]),
      header: () => [
        h("button", {
          type: "button",
          class: "mweb-mobile mweb-menu",
          inert,
          "aria-expanded": this.navigation,
          onClick: () => {
            this.inspector = false;
            this.navigation = !this.navigation;
            this.changed();
          },
        }, this.localize("sessionNavigation")),
        h(ConversationHeader, {
          localize: this.localize,
          inert,
          model: {
            readonly: this.page === "snapshot",
            title: this.page === "settings"
              ? this.localize("settings")
              : this.page === "snapshot"
              ? this.localize("readOnlySnapshotTitle", this.snapshot?.name ?? "")
              : state?.info.title ?? this.localize("newConversation"),
            run: state?.run ?? { state: "idle", tools: [] },
            disabled,
            onStop: () => current && this.act(() => current.stop()),
            onDetails: details,
            onRename: () => {
              if (!current) return;
              const title = prompt(this.localize("sessionTitle"), state?.info.title ?? "");
              if (title !== null) this.act(() => current.rename(title));
            },
          },
        }),
      ],
      connection: () =>
        h("section", { class: "mweb-notices", inert }, [
          state
            ? h(ConnectionNotice, {
              localize: this.localize,
              model: {
                state: state.connection,
                error: state.error,
                onReconnect: () => this.act(() => current?.connect() ?? Promise.resolve()),
              },
            })
            : null,
          notice ? h("p", { role: "status" }, formatMessage(this.localize, notice)) : null,
          state?.admissionUnknown
            ? action(this.localize("allowSubmissionAfterChecking"), () => {
              if (
                confirm(this.localize("confirmUncertainSubmission"))
              ) {
                state.admissionUnknown = false;
                state.notice = undefined;
                this.changed();
              }
            })
            : null,
        ]),
      history: () =>
        this.page === "settings"
          ? h("section", {
            class: "mweb-settings-page",
            inert,
            "aria-label": this.localize("settingsPage"),
          }, [
            h(AppearanceSettings, {
              localize: this.localize,
              model: {
                theme: this.theme,
                onTheme: this.setTheme,
                locale: this.locale.value,
                onLocale: this.setLocale,
                motion: this.motion,
                onMotion: this.setMotion,
              },
            }),
            state
              ? h(SessionSettings, {
                localize: this.localize,
                model: {
                  interaction: state.interaction,
                  disabled,
                  profileId: state.profileId,
                  overrideProfileId: state.overrideProfileId,
                  typedProfile: current?.typedProfile,
                  profiles: this.profiles,
                  onChange: (value: Partial<typeof state.interaction>) =>
                    this.act(() => current?.settings(value) ?? Promise.resolve()),
                  onProfile: (id: string | null) =>
                    this.act(() => {
                      this.message = "";
                      return current?.profile(id) ?? Promise.resolve();
                    }),
                },
              })
              : null,
            h(ConnectionInfo, {
              localize: this.localize,
              model: {
                workspace: this.capabilities?.workspaceRoot ?? this.localize("localMachine"),
                origin: location.origin,
              },
            }),
            current && this.capabilities?.management?.version === 1
              ? h(ManagementPanel, {
                key: current.state.info.id,
                sessionId: current.state.info.id,
                request: this.managementRequest,
                mode: "status",
                localize: this.localize,
              })
              : null,
            this.selected
              ? action(
                this.localize("returnToConversation"),
                () => this.navigate(`/ui/sessions/${this.selected}`),
              )
              : null,
          ])
          : this.page === "snapshot"
          ? this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`
            ? h(SnapshotReader, {
              inert,
              view: this.snapshot.view,
              host: this.snapshot.host.host,
              localize: this.localizeShared,
              title: this.localize("readOnlySnapshot"),
            })
            : h("section", { class: "mweb-empty", inert }, [
              h("p", formatMessage(this.localize, this.message)),
              action(
                this.localize("chooseLocalSnapshot"),
                () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
              ),
            ])
          : state?.view
          ? h(ConversationHistory, {
            inert,
            view: state.view,
            host: {
              ...state.host,
              openBranchActions: (target: BranchTarget) => {
                if (current && state.view && !disabled) {
                  this.branchAction = { session: current, view: state.view, target };
                  this.changed();
                }
              },
            },
            localize: this.localizeShared,
            title: this.localize("conversationHistory"),
          })
          : h(
            "section",
            { class: "mweb-empty", inert },
            this.localize("loadingConversationSnapshot"),
          ),
      requests: () =>
        this.page === "conversation" && current
          ? h(PendingRequestList, {
            localize: this.localize,
            inert,
            model: {
              requests: state?.requests ?? [],
              busy: disabled ? new Set(state?.requests.map((r) => r.requestId)) : current.answering,
              errors: current.answerErrors,
              onAnswer: (
                request: Parameters<BrowserSession["answer"]>[0],
                action: string,
                value: string,
              ) => this.act(() => current.answer(request, action, value)),
            },
          })
          : null,
      composer: () =>
        this.page === "conversation" && state?.view && current
          ? h("section", {
            class: "mweb-compose-area",
            inert,
            "aria-label": this.localize("inputAndQueue"),
          }, [
            h(ConversationComposer, {
              view: state.view,
              actions: {
                pickContext: () => this.pickContext(current, state.view as ConversationViewState),
                complete: (text: string, cursor: number, signal: AbortSignal) =>
                  this.connection?.request<CommandCompletion>(
                    "/v1/agent/complete",
                    signal,
                    "POST",
                    { text, cursor },
                  ) ?? Promise.reject(new Error("disconnected")),
              },
              localize: this.localizeShared,
              disabled: disabled || state.pendingAdmission || state.admissionUnknown,
              submitLabel: ["running", "waiting", "stopping"].includes(state.run.state)
                ? this.localize("queueTurn")
                : this.localize("send"),
              onSubmit: (submission: Parameters<BrowserSession["submit"]>[0]) =>
                this.act(async () => {
                  const generation = this.navGeneration;
                  const destination = await current?.submit(submission);
                  if (
                    current && destination && generation === this.navGeneration &&
                    current === this.current() && this.page === "conversation"
                  ) {
                    this.message = current.state.notice ?? "";
                    await this.navigate(`/ui/sessions/${destination}`);
                  }
                }),
            }),
            h(ComposerActions, {
              localize: this.localize,
              model: {
                queueCount: state.queue?.items.length ?? 0,
                onQueue: () => this.openDetails("queue"),
              },
            }),
            current.typedProfile
              ? modelSelection({
                profileId: state.profileId,
                overrideProfileId: state.overrideProfileId,
                typedProfile: true,
                profiles: this.profiles,
                disabled,
                onProfile: (id) => this.act(() => current.profile(id)),
              }, this.localize)
              : null,
            this.branchAction?.session === current
              ? this.renderBranchActions(this.branchAction)
              : null,
            this.capabilities?.history?.version === 1
              ? action(this.localize("searchOrExportHistory"), () => {
                this.historyPanel = { session: current, query: "", start: "", count: "" };
                this.changed();
              }, disabled)
              : null,
            this.historyPanel?.session === current
              ? this.renderHistoryPanel(this.historyPanel)
              : null,
            this.capabilities?.management?.version === 1
              ? action(this.localize("reviewFileChanges"), () => {
                this.fileReview = { session: current };
                this.changed();
              }, disabled)
              : null,
            this.fileReview?.session === current
              ? h("section", { class: "mweb-file-review" }, [
                action(this.localize("closeFileReview"), () => {
                  this.fileReview = undefined;
                  this.changed();
                }),
                h(ManagementPanel, {
                  key: `${current.state.info.id}:${this.fileReview.runId ?? "all"}`,
                  sessionId: current.state.info.id,
                  request: this.managementRequest,
                  mode: "changes",
                  runId: this.fileReview.runId,
                  localize: this.localize,
                }),
              ])
              : null,
            this.creationUnknown
              ? action(this.localize("refreshSessionsAllowBranch"), () =>
                this.act(async () => {
                  await this.refreshSessionCatalog();
                  if (confirm(this.localize("confirmAllowNewBranch"))) this.creationUnknown = false;
                }))
              : null,
            current.savedDrafts.length
              ? action(this.localize("restoreSavedDraft"), () => current.restoreSaved())
              : null,
            this.contextPicker && this.contextPicker.session === current &&
              this.contextPicker.view === state.view
              ? h(ConversationContextPicker, {
                skills: this.contextPicker.skills,
                prompts: this.contextPicker.prompts,
                localize: this.localizeShared,
                onClose: () => {
                  this.contextPicker?.finish();
                },
                onSelect: (
                  context: import("../maieutics-frontend/frontendInput.ts").InputContext,
                ) => {
                  const picker = this.contextPicker;
                  if (
                    picker && !picker.view.signal.aborted && picker.view === current.state.view &&
                    current === this.current()
                  ) picker.view.input.select(context);
                  picker?.finish();
                },
                onFile: () => {
                  const picker = this.contextPicker;
                  picker?.finish();
                  if (picker) {
                    this.filePicker("", (file) => this.upload(file, picker.session, picker.view));
                  }
                },
              })
              : null,
          ])
          : null,
      inspector: () =>
        this.inspector && state && current
          ? h("aside", {
            class: "mweb-inspector",
            "aria-label": this.localize("sessionDetails"),
            ...focusBoundary(inspectorModal, this.closeDetails),
          }, [
            action(this.localize("closeDetails"), this.closeDetails),
            h(
              "nav",
              { "aria-label": this.localize("detailCategories") },
              (["run", "queue", "artifacts"] as const).map((tab, index) =>
                action(
                  [
                    this.localize("run"),
                    this.localize("queue"),
                    this.localize("attachments"),
                  ][index],
                  () => {
                    this.tab = tab;
                    this.changed();
                  },
                )
              ),
            ),
            this.tab === "run"
              ? h(RunDetails, {
                localize: this.localize,
                model: {
                  ...state.run,
                  disabled,
                  onCancelChild: (id: string) => this.act(() => current.stopChild(id)),
                },
              })
              : this.tab === "queue"
              ? h(QueuePanel, {
                localize: this.localize,
                model: {
                  queue: state.queue,
                  disabled,
                  onRemove: (id: string) => this.act(() => current.removeQueued(id)),
                  onClear: () => this.act(() => current.removeQueued()),
                  recoveries: this.recovery.entries(current.state.info.id),
                  onRestore: (id: string) =>
                    this.act(() => Promise.resolve(current.restoreQueued(id))),
                  onDismiss: (id: string) => {
                    this.recovery.release(id);
                    this.changed();
                  },
                },
              })
              : h(ArtifactList, {
                localize: this.localize,
                model: {
                  artifacts: state.artifacts,
                  onSelect: (artifact: Artifact) => this.act(() => this.previewArtifact(artifact)),
                },
              }),
            this.tab === "artifacts" && this.preview.artifact
              ? h(ArtifactPreview, { localize: this.localize, model: this.preview })
              : null,
          ])
          : null,
    });
  }
  private renderBranchActions(selection: NonNullable<BrowserApplication["branchAction"]>) {
    return h("section", {
      role: "dialog",
      class: "mweb-branch-actions",
      "aria-label": this.localize("turnActions"),
    }, [
      action(
        this.localize("branchAfterTurn"),
        () => this.act(() => this.fork(selection, "after")),
        this.creating || this.creationUnknown,
      ),
      selection.target.hasAuthoredInput
        ? action(
          this.localize("editInNewBranch"),
          () => this.act(() => this.fork(selection, "edit")),
          this.creating || this.creationUnknown,
        )
        : null,
      selection.target.hasAuthoredInput
        ? h("label", [
          this.localize("tryAnotherModel"),
          h("select", {
            disabled: this.creating || this.creationUnknown,
            value: "",
            onChange: (event: Event) => {
              const id = (event.target as HTMLSelectElement).value;
              if (id) this.act(() => this.fork(selection, "edit", id));
            },
          }, [
            h("option", { value: "" }, this.localize("selectModel")),
            ...this.profiles.map((profile) => h("option", { value: profile.id }, profile.id)),
          ]),
        ])
        : null,
      this.capabilities?.management?.version === 1
        ? action(this.localize("reviewRunFiles"), () => {
          this.fileReview = { session: selection.session, runId: selection.target.runId };
          this.branchAction = undefined;
          this.changed();
        })
        : null,
      action(this.localize("close"), () => {
        this.branchAction = undefined;
        this.changed();
      }),
    ]);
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

  private renderHistoryPanel(panel: NonNullable<BrowserApplication["historyPanel"]>) {
    const sessionId = panel.session.state.info.id;
    const search = (cursor?: string) =>
      this.historyRequest(panel, async (read, signal) => {
        const query = cursor ? panel.capturedQuery ?? panel.query : panel.query;
        if (!cursor) panel.results = undefined;
        const page = await readSearch(read, sessionId, query, signal, cursor);
        signal.throwIfAborted();
        panel.capturedQuery = query;
        panel.results = {
          ...page,
          hits: cursor ? [...(panel.results?.hits ?? []), ...page.hits].slice(-128) : page.hits,
        };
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
    return h("section", {
      class: "mweb-history-actions",
      role: "dialog",
      "aria-label": this.localize("committedHistory"),
    }, [
      action(this.localize("close"), () => {
        this.closeHistory();
        this.changed();
      }),
      h("form", {
        onSubmit: (event: SubmitEvent) => {
          event.preventDefault();
          search();
        },
      }, [
        h("label", [
          this.localize("searchCommittedHistory"),
          h("input", {
            type: "search",
            required: true,
            maxlength: 256,
            value: panel.query,
            onInput: (event: Event) => {
              panel.query = (event.target as HTMLInputElement).value;
            },
          }),
        ]),
        h("button", { type: "submit", disabled: !!panel.request }, this.localize("search")),
      ]),
      panel.results
        ? h(
          "p",
          this.localize(
            panel.results.coverage === "durable" ? "storedHistory" : "retainedHistory",
          ),
        )
        : null,
      h(
        "ul",
        (panel.results?.hits ?? []).map((hit) =>
          h(
            "li",
            { key: `${hit.runId}:${hit.messageIndex}` },
            action(`${hit.role} · ${hit.excerpt}`, () => reveal(hit), !!panel.request),
          )
        ),
      ),
      panel.results?.cursor
        ? action(this.localize("moreResults"), () => search(panel.results?.cursor), !!panel.request)
        : null,
      h("form", {
        onSubmit: (event: SubmitEvent) => {
          event.preventDefault();
          download();
        },
      }, [
        h("label", [
          this.localize("firstTurnOptional"),
          h("input", {
            type: "number",
            min: 1,
            value: panel.start,
            onInput: (event: Event) => {
              panel.start = (event.target as HTMLInputElement).value;
            },
          }),
        ]),
        h("label", [
          this.localize("numberOfTurnsOptional"),
          h("input", {
            type: "number",
            min: 1,
            max: 10000,
            value: panel.count,
            onInput: (event: Event) => {
              panel.count = (event.target as HTMLInputElement).value;
            },
          }),
        ]),
        h(
          "button",
          { type: "submit", disabled: !!panel.request },
          this.localize("downloadSnapshot"),
        ),
      ]),
      panel.notice ? h("p", { role: "status" }, formatMessage(this.localize, panel.notice)) : null,
    ]);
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
    this.narrow.removeEventListener("change", this.changed);
    this.mobile.removeEventListener("change", this.changed);
    this.clearPreview();
    this.app?.unmount();
    await Promise.all([...this.sessions.values()].map((session) => session.dispose()));
    await Promise.allSettled([...this.tasks]);
    await this.snapshot?.runtime.dispose();
    await this.snapshot?.host.dispose();
    if (this.snapshot) URL.revokeObjectURL(this.snapshot.fileUrl);
  }
}
