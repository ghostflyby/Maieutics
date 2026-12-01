import { type App, createApp, defineComponent, h, ref } from "vue";
import {
  ConversationComposer,
  ConversationHistory,
  ConversationRuntime,
  type ConversationViewState,
} from "../maieutics-ui/mod.ts";
import en from "../maieutics-ui/locales/en.json" with { type: "json" };
import zh from "../maieutics-ui/locales/zh-CN.json" with { type: "json" };
import type { Capabilities, SessionInfo } from "../maieutics-vscode/protocol.ts";
import { parseNotebook } from "../maieutics-vscode/notebookFormat.ts";
import { SnapshotConversation } from "../maieutics-vscode/snapshotConversation.ts";
import { attachmentMarker } from "./attachments.ts";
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

const translations = new Map(
  Object.keys(en).map(
    (key) => [(en as Record<string, string>)[key], (zh as Record<string, string>)[key]],
  ),
);
const localize = (message: string, ...args: readonly (string | number)[]) =>
  (translations.get(message) ?? message).replace(
    /\{(\d+)\}/g,
    (all, index) => args[Number(index)] === undefined ? all : String(args[Number(index)]),
  );

/** The application owns adapters and routes; independent view components receive plain bindings. */
export class BrowserApplication {
  private readonly owner = new AbortController();
  private readonly tasks = new Set<Promise<unknown>>();
  private readonly sessions = new Map<string, BrowserSession>();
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
  private filter = "";
  private creating = false;
  private message = "";
  private navigation = false;
  private authorizationBusy = false;
  private navGeneration = 0;
  private creationUnknown = false;
  private preview: ArtifactPreviewModel = {};
  private previewOwner: AbortController | undefined;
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
      throw new BrowserError("incompatible", "当前内核不支持会话视图 v1。");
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
      throw new BrowserError("catalog_capacity", "会话列表超过当前浏览器容量。");
    }
    this.catalog = catalog;
    this.profiles = profiles;
    if (["/", "/ui/", "/ui"].includes(location.pathname)) {
      history.replaceState(null, "", `/ui/sessions/${capabilities.session.id}`);
    }
    await this.route();
  }
  private async route() {
    this.owner.signal.throwIfAborted();
    const generation = ++this.navGeneration;
    if (location.pathname.startsWith("/ui/snapshots/")) {
      this.page = "snapshot";
      if (location.pathname.split("/")[3] !== this.snapshot?.id) {
        this.message = "此快照不在当前标签页内存中，请重新选择文件。";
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
    if (location.pathname === "/ui/settings") {
      this.page = "settings";
      this.changed();
      return;
    }
    const id = location.pathname.startsWith("/ui/sessions/")
      ? location.pathname.split("/")[3]
      : this.capabilities.session.id;
    if (!/^[a-f0-9]{32}$/i.test(id)) throw new BrowserError("not_found", "无效的会话地址。");
    let session = this.sessions.get(id);
    if (!session) {
      if (this.sessions.size >= 8) {
        throw new BrowserError(
          "view_capacity",
          "已保留 8 个会话观察器。请刷新页面释放连接；运行仍由内核持有。",
        );
      }
      const info = await this.connection.request<SessionInfo>(
        `/v1/agent/sessions/${id}`,
        this.owner.signal,
      );
      this.owner.signal.throwIfAborted();
      if (generation !== this.navGeneration) return;
      session = new BrowserSession(this.connection, info, this.changed);
      this.sessions.set(id, session);
      await session.connect();
    }
    if (generation !== this.navGeneration) return;
    this.owner.signal.throwIfAborted();
    this.selected = id;
    this.page = "conversation";
    this.navigation = false;
    this.inspector = false;
    this.clearPreview();
    document.title = `${session.state.info.title ?? "新对话"} · Maieutics`;
    this.changed();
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
    if (this.sessions.size >= 8) throw new BrowserError("view_capacity", "会话观察器已达到上限。");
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
        this.message = `会话已创建，初始化输出设置未完成：${safeError(error)}`;
        this.navigate(`/ui/sessions/${created.id}`);
        return;
      }
      if (!(error instanceof BrowserError) || !error.status || error.status >= 500) {
        this.creationUnknown = true;
        this.message = "新建会话的结果未确认。请核对内核会话后重新授权，不能自动再次创建。";
        return;
      }
      throw error;
    } finally {
      this.creating = false;
      this.changed();
    }
  }
  private setTheme = (theme: string) => {
    this.theme = theme === "dark" ? "dark" : "light";
    try {
      localStorage.setItem("maieutics.theme", this.theme);
    } catch { /* Do not require persistent browser storage. */ }
    this.applyTheme();
    this.changed();
  };
  private applyTheme() {
    this.root.dataset.theme = this.theme;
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
        throw new BrowserError("object_capacity", "附件超过 24 MiB 预览上限。");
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
  private async upload(file: File) {
    const session = this.current();
    if (!session || !this.connection || !session.state.view) return;
    if (file.size > 24 * 1024 * 1024) {
      throw new BrowserError("object_capacity", "上传文件超过 24 MiB。");
    }
    session.state.uploading++;
    this.changed();
    try {
      const descriptor = await this.connection.fetch(
        `/v1/agent/sessions/${session.state.info.id}/objects?name=${encodeURIComponent(file.name)}`,
        this.owner.signal,
        "POST",
        file,
        file.type || "application/octet-stream",
      );
      const object = await boundedJson<{ sha256: string; byteLength: number }>(
        descriptor,
        64_000,
        this.owner.signal,
      );
      if (!/^[a-f0-9]{64}$/.test(object.sha256)) {
        throw new BrowserError("protocol_error", "对象引用无效。");
      }
      const marker = attachmentMarker(
        object.sha256,
        file.type || "application/octet-stream",
        file.name,
      );
      const draft = `${session.state.view.draft}\n${marker}`;
      if (draft.length > 64_000) {
        throw new BrowserError(
          "draft_capacity",
          "加入附件引用后输入超过 64,000 字符，原草稿保留。",
        );
      }
      session.state.view.setDraft(draft);
    } finally {
      session.state.uploading--;
      this.changed();
    }
  }
  private async openSnapshot(file: File) {
    if (file.size > 8 * 1024 * 1024) {
      throw new BrowserError("snapshot_capacity", "快照超过 8 MiB。");
    }
    const notebook = parseNotebook(new Uint8Array(await file.arrayBuffer()));
    this.owner.signal.throwIfAborted();
    if (notebook.cells.length > 10000) {
      throw new BrowserError("snapshot_capacity", "快照超过 10,000 个交互单元。");
    }
    const id = `snapshot-${++this.snapshotSequence}`;
    const source = new SnapshotConversation(id, notebook);
    if (source.page(0, 1).total > 100000) {
      throw new BrowserError("snapshot_capacity", "快照展示项超过容量。");
    }
    const runtime = new ConversationRuntime(id, {
      readPage: (query) => Promise.resolve(source.page(query.offset, query.limit)),
      readContent: (id, rev) => {
        const value = source.content(id, rev);
        if (!value) throw new BrowserError("not_found", "快照内容不可用。");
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
    const host = passiveHost();
    await this.snapshot?.runtime.dispose();
    this.snapshot?.host.dispose();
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
          action("返回授权页", () => {
            this.page = "conversation";
            history.pushState(null, "", "/ui/");
            this.changed();
          }),
          h("h1", `只读 · ${this.snapshot?.name ?? "请选择快照"}`),
          this.snapshot
            ? h("a", { href: this.snapshot.fileUrl, download: this.snapshot.name }, "导出原始快照")
            : null,
        ]),
        this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`
          ? h(SnapshotReader, { view: this.snapshot.view, host: this.snapshot.host.host, localize })
          : action(
            "选择本地快照",
            () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
          ),
      ]);
    }
    if (!this.connection) {
      return h(AuthorizationView, {
        model: {
          busy: this.authorizationBusy,
          error: this.message,
          onDiscovery: () =>
            this.filePicker(".json", async (file) => {
              if (file.size > 4096) throw new BrowserError("authorization", "发现文件过大。");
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
      class: { "mweb-navigation-open": this.navigation, "mweb-inspector-open": this.inspector },
    }, {
      navigation: () =>
        h("aside", {
          class: "mweb-sidebar",
          "aria-label": "会话导航",
          inert: inspectorModal,
          ...focusBoundary(navigationModal, this.closeNavigation),
        }, [
          h("strong", { class: "mweb-brand" }, "maieutics ·"),
          h("p", { class: "mweb-workspace" }, this.capabilities?.workspaceRoot ?? "本机工作区"),
          action("收起导航", this.closeNavigation, false, "mweb-mobile"),
          h("label", [
            "查找已加载标题",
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
            model: {
              sessions: visible.map((info) => ({
                ...info,
                state: this.sessions.get(info.id)?.state.run.state,
              })),
              selected: this.selected,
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
        }, "会话导航"),
        h(ConversationHeader, {
          inert,
          model: {
            readonly: this.page === "snapshot",
            title: this.page === "settings"
              ? "设置"
              : this.page === "snapshot"
              ? `只读 · ${this.snapshot?.name}`
              : state?.info.title ?? "新对话",
            run: state?.run ?? { state: "idle", tools: [] },
            disabled,
            onStop: () => current && this.act(() => current.stop()),
            onDetails: details,
            onRename: () => {
              if (!current) return;
              const title = prompt("会话标题", state?.info.title ?? "");
              if (title !== null) this.act(() => current.rename(title));
            },
          },
        }),
      ],
      connection: () =>
        h("section", { class: "mweb-notices", inert }, [
          state
            ? h(ConnectionNotice, {
              model: {
                state: state.connection,
                error: state.error,
                onReconnect: () => this.act(() => current?.connect() ?? Promise.resolve()),
              },
            })
            : null,
          this.message || state?.notice
            ? h("p", { role: "status" }, this.message || state?.notice)
            : null,
          state?.admissionUnknown
            ? action("核对后解除提交保护", () => {
              if (confirm("结果仍未确认，重新发送可能产生重复运行。确定允许新的提交？")) {
                state.admissionUnknown = false;
                state.notice = undefined;
                this.changed();
              }
            })
            : null,
        ]),
      history: () =>
        this.page === "settings"
          ? h("section", { class: "mweb-settings-page", inert, "aria-label": "设置页面" }, [
            h(AppearanceSettings, { model: { theme: this.theme, onTheme: this.setTheme } }),
            state
              ? h(SessionSettings, {
                model: {
                  interaction: state.interaction,
                  disabled,
                  profileId: state.profileId,
                  profiles: this.profiles,
                  onChange: (value: Partial<typeof state.interaction>) =>
                    this.act(() => current?.settings(value) ?? Promise.resolve()),
                  onProfile: (id: string) =>
                    this.act(() => current?.profile(id) ?? Promise.resolve()),
                },
              })
              : null,
            h(ConnectionInfo, {
              model: {
                workspace: this.capabilities?.workspaceRoot ?? "本机",
                origin: location.origin,
              },
            }),
            this.selected
              ? action("返回对话", () => this.navigate(`/ui/sessions/${this.selected}`))
              : null,
          ])
          : this.page === "snapshot"
          ? this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`
            ? h(SnapshotReader, {
              inert,
              view: this.snapshot.view,
              host: this.snapshot.host.host,
              localize,
            })
            : h("section", { class: "mweb-empty", inert }, [
              h("p", this.message),
              action(
                "选择本地快照",
                () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
              ),
            ])
          : state?.view
          ? h(ConversationHistory, {
            inert,
            view: state.view,
            host: state.host,
            localize,
            title: "对话历史",
          })
          : h("section", { class: "mweb-empty", inert }, "正在获取会话快照…"),
      requests: () =>
        this.page === "conversation" && current
          ? h(PendingRequestList, {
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
        this.page === "conversation" && state?.view
          ? h("section", { class: "mweb-compose-area", inert, "aria-label": "输入与队列" }, [
            h(ConversationComposer, {
              view: state.view,
              localize,
              disabled: disabled || state.pendingAdmission || state.admissionUnknown ||
                state.uploading > 0,
              submitLabel: ["running", "waiting", "stopping"].includes(state.run.state)
                ? "加入队列"
                : "发送",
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
              model: {
                uploading: state.uploading > 0,
                uploadDisabled: disabled || !this.capabilities?.outputMedia,
                queueCount: state.queue?.items.length ?? 0,
                onUpload: () => this.filePicker("", (file) => this.upload(file)),
                onQueue: () => this.openDetails("queue"),
              },
            }),
          ])
          : null,
      inspector: () =>
        this.inspector && state && current
          ? h("aside", {
            class: "mweb-inspector",
            "aria-label": "会话详情",
            ...focusBoundary(inspectorModal, this.closeDetails),
          }, [
            action("关闭详情", this.closeDetails),
            h(
              "nav",
              { "aria-label": "详情分类" },
              (["run", "queue", "artifacts"] as const).map((tab, index) =>
                action(["运行", "队列", "附件"][index], () => {
                  this.tab = tab;
                  this.changed();
                })
              ),
            ),
            this.tab === "run"
              ? h(RunDetails, {
                model: {
                  ...state.run,
                  disabled,
                  onCancelChild: (id: string) => this.act(() => current.stopChild(id)),
                },
              })
              : this.tab === "queue"
              ? h(QueuePanel, {
                model: {
                  queue: state.queue,
                  disabled,
                  onRemove: (id: string) => this.act(() => current.removeQueued(id)),
                  onClear: () => this.act(() => current.removeQueued()),
                },
              })
              : h(ArtifactList, {
                model: {
                  artifacts: state.artifacts,
                  onSelect: (artifact: Artifact) => this.act(() => this.previewArtifact(artifact)),
                },
              }),
            this.tab === "artifacts" && this.preview.artifact
              ? h(ArtifactPreview, { model: this.preview })
              : null,
          ])
          : null,
    });
  }
  get hasDrafts() {
    return [...this.sessions.values()].some((session) => !!session.state.view?.draft);
  }
  dispose(): Promise<void> {
    return this.disposed ??= this.close();
  }
  private async close() {
    this.owner.abort();
    removeEventListener("popstate", this.popstate);
    this.narrow.removeEventListener("change", this.changed);
    this.mobile.removeEventListener("change", this.changed);
    this.clearPreview();
    this.app?.unmount();
    await Promise.all([...this.sessions.values()].map((session) => session.dispose()));
    await Promise.allSettled([...this.tasks]);
    await this.snapshot?.runtime.dispose();
    this.snapshot?.host.dispose();
    if (this.snapshot) URL.revokeObjectURL(this.snapshot.fileUrl);
  }
}
