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
import { createLocalizer } from "./localize.ts";
import type { Capabilities, SessionInfo } from "../shared/frontendProtocol.ts";
import { parseNotebook } from "../maieutics-vscode/notebookFormat.ts";
import { SnapshotConversation } from "../maieutics-vscode/snapshotConversation.ts";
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

/** The application owns adapters and routes; independent view components receive plain bindings. */
export class BrowserApplication {
  private readonly owner = new AbortController();
  private readonly tasks = new Set<Promise<unknown>>();
  private readonly sessions = new Map<string, BrowserSession>();
  private readonly recovery = new QueueDraftRecovery();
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
    this.contextPicker?.finish();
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
    const settings = location.pathname === "/ui/settings";
    const id = location.pathname.startsWith("/ui/sessions/")
      ? location.pathname.split("/")[3]
      : settings
      ? this.selected ?? this.capabilities.session.id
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
      session = new BrowserSession(
        this.connection,
        info,
        this.changed,
        this.localize,
        this.recovery,
      );
      session.structured = this.capabilities?.structuredInput?.version === 1;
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
    document.title = `${session.state.info.title ?? "新对话"} · Maieutics`;
    if (settings) await session.refreshSettings();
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
  private async upload(file: File, session = this.current(), view = session?.state.view) {
    if (!session || !this.connection || !view || view.signal.aborted) return;
    if (file.size > 24 * 1024 * 1024) {
      throw new BrowserError("object_capacity", "上传文件超过 24 MiB。");
    }
    const connection = this.connection;
    if (!session.structured) {
      throw new BrowserError(
        "structured_input_unavailable",
        "当前内核不支持结构化附件，请升级内核。",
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
        throw new BrowserError("protocol_error", "对象引用无效。");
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
        "当前内核不支持结构化上下文，请升级内核。",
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
    const host = passiveHost(this.localize);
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
          action(this.localize("返回授权页"), () => {
            this.page = "conversation";
            history.pushState(null, "", "/ui/");
            this.changed();
          }),
          h("h1", this.localize("只读 · {0}", this.snapshot?.name ?? this.localize("请选择快照"))),
          this.snapshot
            ? h(
              "a",
              { href: this.snapshot.fileUrl, download: this.snapshot.name },
              this.localize("导出原始快照"),
            )
            : null,
        ]),
        this.snapshot && location.pathname === `/ui/snapshots/${this.snapshot.id}`
          ? h(SnapshotReader, {
            view: this.snapshot.view,
            host: this.snapshot.host.host,
            localize: this.localize,
          })
          : action(
            this.localize("选择本地快照"),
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
                throw new BrowserError("authorization", this.localize("发现文件过大。"));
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
          "aria-label": this.localize("会话导航"),
          inert: inspectorModal,
          ...focusBoundary(navigationModal, this.closeNavigation),
        }, [
          h("strong", { class: "mweb-brand" }, "maieutics ·"),
          h(
            "p",
            { class: "mweb-workspace" },
            this.capabilities?.workspaceRoot ?? this.localize("本机工作区"),
          ),
          action(this.localize("收起导航"), this.closeNavigation, false, "mweb-mobile"),
          h("label", [
            this.localize("查找已加载标题"),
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
        }, this.localize("会话导航")),
        h(ConversationHeader, {
          localize: this.localize,
          inert,
          model: {
            readonly: this.page === "snapshot",
            title: this.page === "settings"
              ? this.localize("设置")
              : this.page === "snapshot"
              ? this.localize("只读 · {0}", this.snapshot?.name ?? "")
              : state?.info.title ?? this.localize("新对话"),
            run: state?.run ?? { state: "idle", tools: [] },
            disabled,
            onStop: () => current && this.act(() => current.stop()),
            onDetails: details,
            onRename: () => {
              if (!current) return;
              const title = prompt(this.localize("会话标题"), state?.info.title ?? "");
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
          this.message || state?.notice
            ? h("p", { role: "status" }, this.localize(this.message || state?.notice || ""))
            : null,
          state?.admissionUnknown
            ? action(this.localize("核对后解除提交保护"), () => {
              if (
                confirm(this.localize("结果仍未确认，重新发送可能产生重复运行。确定允许新的提交？"))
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
            "aria-label": this.localize("设置页面"),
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
                  profiles: this.profiles,
                  onChange: (value: Partial<typeof state.interaction>) =>
                    this.act(() => current?.settings(value) ?? Promise.resolve()),
                  onProfile: (id: string) =>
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
                workspace: this.capabilities?.workspaceRoot ?? this.localize("本机"),
                origin: location.origin,
              },
            }),
            this.selected
              ? action(
                this.localize("返回对话"),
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
              localize: this.localize,
            })
            : h("section", { class: "mweb-empty", inert }, [
              h("p", this.message),
              action(
                this.localize("选择本地快照"),
                () => this.filePicker(".maieuticsnb", (file) => this.openSnapshot(file)),
              ),
            ])
          : state?.view
          ? h(ConversationHistory, {
            inert,
            view: state.view,
            host: state.host,
            localize: this.localize,
            title: this.localize("对话历史"),
          })
          : h("section", { class: "mweb-empty", inert }, this.localize("正在获取会话快照…")),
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
            "aria-label": this.localize("输入与队列"),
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
              localize: this.localize,
              disabled: disabled || state.pendingAdmission || state.admissionUnknown ||
                state.uploading > 0,
              submitLabel: ["running", "waiting", "stopping"].includes(state.run.state)
                ? this.localize("加入队列")
                : this.localize("发送"),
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
                uploading: state.uploading > 0,
                uploadDisabled: disabled || !this.capabilities?.outputMedia,
                queueCount: state.queue?.items.length ?? 0,
                onUpload: () => {
                  const view = state.view;
                  this.filePicker("", (file) => this.upload(file, current, view));
                },
                onQueue: () => this.openDetails("queue"),
              },
            }),
            current.savedDrafts.length
              ? action(this.localize("恢复保留的较新草稿"), () => current.restoreSaved())
              : null,
            this.contextPicker && this.contextPicker.session === current &&
              this.contextPicker.view === state.view
              ? h(ConversationContextPicker, {
                skills: this.contextPicker.skills,
                prompts: this.contextPicker.prompts,
                localize: this.localize,
                onClose: () => {
                  this.contextPicker?.finish();
                },
                onSelect: (context: import("../shared/frontendInput.ts").InputContext) => {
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
            "aria-label": this.localize("会话详情"),
            ...focusBoundary(inspectorModal, this.closeDetails),
          }, [
            action(this.localize("关闭详情"), this.closeDetails),
            h(
              "nav",
              { "aria-label": this.localize("详情分类") },
              (["run", "queue", "artifacts"] as const).map((tab, index) =>
                action(
                  [this.localize("运行"), this.localize("队列"), this.localize("附件")][index],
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
                  onRestore: (id: string) => current.restoreQueued(id),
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
  get hasDrafts() {
    return [...this.sessions.values()].some((session) =>
      session.state.view && !session.state.view.input.empty
    );
  }
  dispose(): Promise<void> {
    return this.disposed ??= this.close();
  }
  private async close() {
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
