/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { createApp, h, markRaw, reactive } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { localize } from "./localization.ts";
// Browser-only build entry. The extension host imports only its own wire contract.
import {
  type ComposerActions,
  type ComposerContextCatalog,
  ConversationRuntime,
  type ConversationSubmission,
  type ConversationViewState,
} from "../../maieutics-ui/mod.ts";
import { renderMarkdownPreview } from "../../maieutics-output-client/mod.ts";
import type {
  ViewAddress,
  ViewEvent,
  ViewFrame,
  ViewPage,
  ViewRequest,
  ViewResponse,
} from "../conversationProtocol.ts";
import { ProtectedComponents } from "../../maieutics-output-client/protectedComponent.ts";
import { componentChannel } from "./componentChannel.ts";
import { createConversationSurfaces } from "./presentation.ts";
import { ViewRequests } from "./requests.ts";
import { createActorConnection, messageTransport } from "@maieutics/plugin-sdk/actor/browser";
import {
  ACTOR_ENVELOPE,
  actorEnvelope,
  type ConversationActors,
  readActorEnvelope,
} from "../actorProtocol.ts";
import { createConnectionFormRenderer, createDetachedFormRenderer } from "./formActors.ts";
import { usageIndicator } from "../../maieutics-frontend/usage.ts";
import { type DraftSnapshot, readDraftSnapshot } from "../../maieutics-ui/core/draft.ts";
import type {
  InputContext,
  PromptChoice,
  StructuredInput,
} from "../../maieutics-frontend/frontendInput.ts";
import ConversationApp from "./ConversationApp.vue";
import type { ConversationAppState, ConversationLabels } from "./contracts.ts";

declare function acquireVsCodeApi(): {
  postMessage(value: unknown): void;
  setState(value: unknown): void;
};
const vscode = acquireVsCodeApi();
const config = JSON.parse(document.getElementById("configuration")!.textContent!) as
  & ViewAddress
  & { readonly?: boolean };
vscode.setState({ sessionId: config.sessionId, viewId: config.viewId });
const owner = new AbortController();
const actorTransport = config.readonly ? undefined : messageTransport({
  maxChannels: 8,
  maxPendingMessages: 256,
  maxPendingBytes: 4 * 1024 * 1024,
  send: (frame) => vscode.postMessage(actorEnvelope(frame, config.generation)),
});
let receiveFormState: (message: unknown) => void = () => {};
const actors = actorTransport &&
  createActorConnection<ConversationActors>(actorTransport, {
    actors: {
      view: {
        receive: (message) => {
          receiveFormState(message);
          return Promise.resolve();
        },
      },
    },
    signal: owner.signal,
    maxPendingCalls: 128,
  });
const forms = actors
  ? createConnectionFormRenderer({
    connection: actors,
    signal: owner.signal,
    localize,
    log: (message) => console.warn(message),
  })
  : createDetachedFormRenderer(localize);
receiveFormState = (message) => forms.receive(message);
const requests = new ViewRequests(
  config,
  (value) => vscode.postMessage(value),
  owner.signal,
  undefined,
  localize,
);
const send = (method: ViewRequest["method"], params?: Record<string, unknown>) =>
  requests.send(method, params);
const request = <T>(
  method: ViewRequest["method"],
  params?: Record<string, unknown>,
  caller?: AbortSignal,
): Promise<T> => requests.request<T>(method, params, caller);

const outputTheme = document.querySelector<HTMLLinkElement>("#output-theme");
if (!outputTheme) throw new Error(localize(messages.missingStylesheet));
const outputThemeHref = outputTheme.href;
const workerScript = document.querySelector<HTMLScriptElement>("#component-source");
const components = new ProtectedComponents(
  (key) => localize(messages[key]),
  () => componentChannel(JSON.parse(workerScript?.textContent || '""'), workerScript?.nonce ?? ""),
);
const surfaces = createConversationSurfaces(
  (message) => send("presentation", { message }),
  outputThemeHref,
  localize,
  config.readonly,
  (text) => request("copy", { text }),
  {
    mountVueIsland: (element, code, progressive, signal) =>
      components.mount(element, code, progressive, signal),
    forms,
  },
);

const appRoot = document.getElementById("app")!;
const readLabel = (selector: string, fallback: string) =>
  appRoot.querySelector(selector)?.textContent?.trim() || fallback;

const labels: ConversationLabels = {
  actions: appRoot.querySelector(".conversation-actions")?.getAttribute("aria-label") || "Actions",
  reload: readLabel("#reload", "Reload"),
  stop: readLabel("#cancel", "Stop"),
  queue: readLabel("#queue", "Queue"),
  pendingInput: readLabel("#reopen-input", "Pending input"),
};

const state = reactive<ConversationAppState>({
  readonly: Boolean(config.readonly),
  status: readLabel("#status", localize(messages.connecting)),
  notice: "",
  running: false,
  sending: false,
  admissionUnknown: false,
  historyEnabled: false,
  managementEnabled: false,
  profileVisible: false,
  profileText: "Model",
  contextText: "",
  usageText: "",
  plan: undefined,
  view: undefined,
  host: undefined,
  composerActions: undefined,
});

let runtime: ConversationRuntime | undefined;
let view: ConversationViewState | undefined;
let draft: DraftSnapshot = { text: "", items: [] };
let stopDraft: (() => void) | undefined;
let frameQueue = Promise.resolve();
let queuedFrames = 0;

const MaximumUploadBytes = 24 * 1024 * 1024;
const contextNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });

/** Compact token counts keep the header stable regardless of the model's window size. */
function formatContext(
  usage: { usedTokens: number; capacityTokens?: number; ratio?: number },
): string {
  const compact = (value: number) =>
    value >= 1_000 ? `${contextNumber.format(Math.round(value / 100) / 10)}k` : String(value);
  return usage.capacityTokens
    ? `${compact(usage.usedTokens)} / ${compact(usage.capacityTokens)} (${
      Math.round((usage.ratio ?? 0) * 100)
    }%)`
    : `${compact(usage.usedTokens)} tokens`;
}

let selectPlugin: ((id: string) => void) | undefined;
let pendingPlugin: string | undefined;

function createComposerActions(localView: ConversationViewState): ComposerActions {
  return {
    pluginViews: {
      list: (signal) => request("pluginViews", undefined, signal),
      observe(open, signal) {
        selectPlugin = open;
        signal.addEventListener("abort", () => {
          if (selectPlugin === open) selectPlugin = undefined;
        }, { once: true });
        if (pendingPlugin) {
          open(pendingPlugin);
          pendingPlugin = undefined;
        }
      },
      change: (plugin, body, signal) => request("pluginView", { plugin, body }, signal),
      open: (plugin, signal) => request("pluginPage", { plugin }, signal),
    },
    complete: (text: string, cursor: number, signal: AbortSignal) =>
      request<import("../../maieutics-frontend/frontendInput.ts").CommandCompletion>("complete", {
        text,
        cursor,
      }, signal),
    loadContextCatalog: (signal: AbortSignal) =>
      request<ComposerContextCatalog>("catalog", undefined, signal),
    selectPrompt: async (prompt: PromptChoice): Promise<boolean> => {
      const selected = await request<InputContext | undefined>(
        "selectPrompt",
        { prompt },
        localView.signal,
      );
      if (!selected || localView.signal.aborted || view !== localView) return false;
      localView.input.select(selected);
      return true;
    },
    pickContext: async () => {
      const selected = await request<
        InputContext | { kind: "file"; handle: string; name: string } | undefined
      >("context", undefined, localView.signal);
      if (!selected || localView.signal.aborted || view !== localView) return;
      if (selected.kind === "file") {
        await localView.input.upload(
          selected.name,
          (signal, itemId, attempt) =>
            request<InputContext>("upload", { handle: selected.handle, itemId, attempt }, signal),
        );
      } else localView.input.select(selected);
    },
    uploadFiles: async (files: readonly File[]) => {
      for (const file of files) {
        if (localView.signal.aborted || view !== localView) return;
        const label = file.name || "file";
        await localView.input.upload(label, async (signal) => {
          if (file.size > MaximumUploadBytes) {
            throw new Error("File exceeds 24 MiB.");
          }
          const prepared = await request<{ url: string }>(
            "prepareUpload",
            { name: label, mediaType: file.type, size: file.size },
            signal,
          );
          signal.throwIfAborted();
          const response = await fetch(prepared.url, {
            method: "POST",
            headers: { "Content-Type": "application/octet-stream" },
            body: file,
            credentials: "omit",
            signal,
          });
          if (!response.ok) {
            let message = `Upload failed (${response.status}).`;
            try {
              const error = await response.json() as { message?: string };
              if (typeof error?.message === "string" && error.message) message = error.message;
            } catch { /* Non-JSON gateway denial. */ }
            throw new Error(message);
          }
          return await response.json() as InputContext;
        });
      }
    },
    dropUris: async (uris: readonly string[]) => {
      for (const uri of uris.slice(0, 16)) {
        if (localView.signal.aborted || view !== localView) return;
        const label = decodeURIComponent(uri.split("/").pop() || "file");
        await localView.input.upload(
          label,
          (signal) => request<InputContext>("uploadUri", { uri }, signal),
        );
      }
    },
    renderPreview: (text: string, element: HTMLElement, signal: AbortSignal) =>
      renderMarkdownPreview(text, element, signal, outputThemeHref),
  };
}

function fail(error: unknown): void {
  state.notice = error instanceof Error ? error.message : String(error);
}

function clear(): void {
  stopDraft?.();
  stopDraft = undefined;
  state.view = undefined;
  state.host = undefined;
  state.composerActions = undefined;
  view?.dispose();
  const old = runtime;
  runtime = undefined;
  view = undefined;
  if (old) void old.dispose().catch(fail);
}

async function apply(frame: ViewFrame): Promise<void> {
  if (owner.signal.aborted) return;
  state.running = !!frame.activeRunId;
  state.status = localize(
    config.readonly ? messages.snapshot : frame.activeRunId ? messages.running : messages.connected,
  );
  if (frame.type === "view.snapshot") {
    clear();
    let first: ViewPage | undefined = frame.page;
    const current = new ConversationRuntime(config.sessionId, {
      readPage: (query, signal) => {
        if (first) {
          const page = first;
          first = undefined;
          return Promise.resolve(page);
        }
        return request("page", { offset: query.offset, limit: query.limit }, signal);
      },
      readContent: (id, revision, signal) => request("content", { id, revision }, signal),
    });
    runtime = current;
    await current.loadPage(undefined, owner.signal);
    owner.signal.throwIfAborted();
    const localView = current.attachView(config.viewId);
    view = localView;
    const host = markRaw({
      writeText: (text: string) => request<void>("copy", { text }),
      mountBlock: surfaces.mountBlock,
      openBranchActions: config.readonly ? undefined : (target: { runId: string }) => {
        const signal = view?.signal;
        if (signal) void request("branch", { runId: target.runId }, signal).catch(fail);
      },
      switchBranch: config.readonly ? undefined : (sessionId: string) => {
        const signal = view?.signal;
        if (signal) void request("switchBranch", { sessionId }, signal).catch(fail);
      },
      continueTurn: config.readonly ? undefined : (runId: string) => {
        const signal = view?.signal;
        if (signal) void request("continueTurn", { runId }, signal).catch(fail);
      },
    });
    if (!config.readonly) {
      localView.input.restore(draft);
      stopDraft = localView.subscribe(() => {
        draft = localView.input.snapshot();
        send("draft", { snapshot: draft });
      });
      state.composerActions = markRaw(createComposerActions(localView));
    }
    state.host = host;
    state.view = markRaw(localView);
  } else {
    if (!runtime) throw new Error(localize(messages.missingSnapshot));
    runtime.apply(frame.change);
  }
}

async function submit(submission: ConversationSubmission): Promise<void> {
  if (state.sending || !runtime) return;
  state.sending = true;
  const submittedRuntime = runtime;
  const submittedView = view;
  state.notice = "";
  try {
    const answer = await request<
      { kind: "turn" | "command" | "queue"; markdown?: string; sessionId?: string }
    >("submit", { input: { text: submission.text, context: submission.context ?? [] } });
    if (runtime === submittedRuntime && view === submittedView) {
      submittedRuntime.confirmSubmission(submission.viewId, submission.revision);
    }
    if (answer.kind === "command") {
      state.notice = answer.markdown ?? localize(messages.commandComplete);
      if (answer.sessionId && answer.sessionId !== config.sessionId) {
        state.notice += "\n" + localize(messages.sessionSwitched);
      }
    }
  } catch (error) {
    const status = (error as { status?: number }).status;
    if (status === undefined || status === 0 || status >= 500) state.admissionUnknown = true;
    throw error;
  } finally {
    state.sending = false;
  }
}

const onQueue = () => {
  const localView = view;
  if (!localView) return;
  void request<
    | { input?: StructuredInput; draft?: DraftSnapshot; itemId?: string; releaseUnknown?: boolean }
    | undefined
  >("queue", undefined, localView.signal).then((answer) => {
    if (!answer || view !== localView || localView.signal.aborted) return;
    if (answer.releaseUnknown) {
      state.admissionUnknown = false;
      state.notice = "";
    }
    const recovered = answer.draft ??
      (answer.input
        ? {
          text: answer.input.text,
          items: (answer.input.context ?? []).map((context) => ({
            id: crypto.randomUUID(),
            label: context.name,
            state: "ready" as const,
            context,
          })),
        }
        : undefined);
    if (!recovered) return;
    const saved = !localView.input.empty ? localView.input.snapshot() : undefined;
    localView.input.restore(recovered);
    send("draft", { snapshot: localView.input.snapshot(), saved, recoveredItemId: answer.itemId });
  }).catch(fail);
};

const onSearchHistory = () => {
  const current = view;
  if (!current) return;
  void request<
    import("../../maieutics-frontend/frontendConversation.ts").HistoryLocation | undefined
  >("search", undefined, current.signal).then((target) => {
    if (!target?.available || view !== current || current.signal.aborted) return;
    if (target.epoch !== current.runtime.projection.epoch) {
      state.notice = "This message is outside the current view.";
      return;
    }
    current.reveal(target);
  }).catch(fail);
};

const app = createApp({
  render: () =>
    h(ConversationApp, {
      state,
      labels,
      localize,
      onReload: () => send("reload"),
      onCancel: () => void request("cancel").catch(fail),
      onQueue,
      onReopenInput: () => void request("reopenInput").catch(fail),
      onProfile: () => void request("profile").catch(fail),
      onSearchHistory,
      onExportHistory: () => void request("exportHistory").catch(fail),
      onFileChanges: () => void request("fileChanges").catch(fail),
      onCheckpoints: () => void request("checkpoints").catch(fail),
      onSubmit: (submission: ConversationSubmission) => void submit(submission).catch(fail),
    }),
});
app.mount(appRoot);

globalThis.addEventListener("message", (event: MessageEvent<ViewResponse | ViewEvent>) => {
  const message = event.data;
  const envelope = readActorEnvelope(message);
  if (envelope !== undefined) {
    if (envelope.generation === config.generation) {
      actorTransport?.deliver(envelope[ACTOR_ENVELOPE]);
    }
    return;
  }
  if (
    !message || message.version !== 1 || message.viewId !== config.viewId ||
    message.sessionId !== config.sessionId || message.generation !== config.generation
  ) return;
  if ("id" in message) {
    requests.receive(message);
  } else if (message.event === "plugin" && typeof message.value === "string") {
    if (selectPlugin) selectPlugin(message.value);
    else pendingPlugin = message.value;
  } else if (message.event === "presentation") {
    void surfaces.receive(message.value).catch(fail);
  } else if (message.event === "context") {
    state.contextText = formatContext(
      message.value as import("../../maieutics-frontend/frontendProtocol.ts").ContextUsage,
    );
  } else if (message.event === "usage") {
    state.usageText = usageIndicator(
      message.value as import("../../maieutics-frontend/frontendProtocol.ts").UsageSummary | null ??
        undefined,
    )?.text ?? "";
  } else if (message.event === "plan") {
    state.plan = (message.value ?? undefined) as
      | import("../../maieutics-frontend/frontendProtocol.ts").PlanState
      | undefined;
  } else if (message.event === "profile") {
    const profile = message
      .value as import("../../maieutics-frontend/frontendProtocol.ts").SessionProfile;
    const effective = profile.effectiveProfileId ?? "Default";
    state.profileVisible = true;
    state.profileText = profile.overrideProfileId && profile.overrideProfileId !== effective
      ? `${profile.overrideProfileId} → ${effective}`
      : effective;
  } else if (message.event === "draft") {
    draft = typeof message.value === "string"
      ? { text: message.value, items: [] }
      : readDraftSnapshot(message.value);
    view?.input.restore(draft);
  } else if (message.event === "failure") {
    state.status = localize(messages.interrupted);
    fail((message.value as { message: string }).message);
  } else if (message.event === "frame") {
    if (++queuedFrames > 256) {
      fail(localize(messages.frameBacklog));
      owner.abort();
      return;
    }
    frameQueue = frameQueue.then(() => apply(message.value as ViewFrame)).catch(fail).finally(() =>
      queuedFrames--
    );
  }
}, { signal: owner.signal });

globalThis.addEventListener("pagehide", () => {
  app.unmount();
  clear();
  components.dispose();
  actors?.close();
  void surfaces.dispose().catch(fail);
  owner.abort();
}, { once: true });

void request<
  {
    admissionUnknown?: boolean;
    history?: boolean;
    management?: boolean;
    context?: import("../../maieutics-frontend/frontendProtocol.ts").ContextUsage;
    usage?: import("../../maieutics-frontend/frontendProtocol.ts").UsageSummary;
    plan?: import("../../maieutics-frontend/frontendProtocol.ts").PlanState;
  } | null
>("ready").then((readyState) => {
  state.admissionUnknown = readyState?.admissionUnknown === true;
  state.historyEnabled = readyState?.history === true;
  state.managementEnabled = readyState?.management === true;
  if (readyState?.context) state.contextText = formatContext(readyState.context);
  state.usageText = usageIndicator(readyState?.usage)?.text ?? "";
  state.plan = readyState?.plan ?? undefined;
}).catch((error) => {
  if (owner.signal.aborted) return;
  state.status = localize(messages.interrupted);
  fail(error);
});
