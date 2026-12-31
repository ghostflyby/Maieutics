/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { observeState, viewStateCodec } from "../liveState.ts";
import { createApp, h, markRaw, nextTick, reactive } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { localize } from "./localization.ts";
// Browser-only build entry. The extension host imports only its own wire contract.
import {
  type ComposerActions,
  type ConversationHost,
  ConversationRuntime,
  type ConversationSubmission,
  type ConversationViewState,
} from "../../maieutics-ui/mod.ts";
import { type OutputMessage, renderMarkdownPreview } from "../../maieutics-output-client/mod.ts";
import type { ViewAddress, ViewFrame, ViewPage } from "../conversationProtocol.ts";
import { ProtectedComponents } from "../../maieutics-output-client/protectedComponent.ts";
import { syncOutputStylesheet } from "../../maieutics-output-client/renderDom.ts";
import { createHostStateStream } from "../../maieutics-output-client/componentProtocol.ts";
import { componentChannel } from "./componentChannel.ts";
import { createConversationSurfaces } from "../../maieutics-output-client/conversation.ts";
import { createActorConnection, messageTransport } from "@maieutics/plugin-sdk/actor/browser";
import {
  ACTOR_ENVELOPE,
  actorEnvelope,
  type ContextChoice,
  type ConversationActors,
  type ConversationViewCommand,
  type QueueRecovery,
  readActorEnvelope,
} from "../actorProtocol.ts";
import type { ConversationPickerActions } from "./contracts.ts";
import { createConnectionFormRenderer, createDetachedFormRenderer } from "./formActors.ts";
import {
  createManagementClient,
  createRenderingClient,
  createSessionClient,
} from "./actorClients.ts";
import { DraftSync } from "../draftSync.ts";
import type { PromptChoice } from "../../maieutics-frontend/frontendInput.ts";
import {
  type ContextUsage,
  formatProfileIdFallback,
  type PlanState,
  type SessionProfile,
  type UsageSummary,
} from "../../maieutics-frontend/frontendProtocol.ts";
import ConversationApp from "./ConversationApp.vue";
import type { ConversationAppState, ConversationLabels } from "./contracts.ts";

declare function acquireVsCodeApi(): {
  postMessage(value: unknown): void;
  setState(value: unknown): void;
};
const vscode = acquireVsCodeApi();
const config = JSON.parse(document.getElementById("configuration")!.textContent!) as
  & ViewAddress
  & { readonly?: boolean; active?: boolean; dimInactive?: boolean };
vscode.setState({ sessionId: config.sessionId, viewId: config.viewId });
const owner = new AbortController();
const actorTransport = messageTransport({
  maxChannels: 256,
  maxPendingMessages: 256,
  maxPendingBytes: 4 * 1024 * 1024,
  send: (frame) => vscode.postMessage(actorEnvelope(frame, config.generation)),
});
const connection = createActorConnection<ConversationActors>(actorTransport, {
  codecs: [viewStateCodec],
  actors: {
    view: {
      frame: (value) => handleFrame(value),
      failure: (value) => handleFailure(value),
      plugin: (value) => handlePlugin(value),
      presentation: (value) => handlePresentation(value),
      form: (value) => handlePresentation(value),
      active: (value) => handleActive(value),
      dimInactive: (value) => handleDimInactive(value),
      command: (value) => handleViewCommand(value),
    },
  },
  signal: owner.signal,
  maxPendingCalls: 128,
});
const session = createSessionClient(connection);
const management = createManagementClient(connection);
const rendering = createRenderingClient(connection);

const outputTheme = document.querySelector<HTMLLinkElement>("#output-theme");
if (!outputTheme) throw new Error(localize(messages.missingStylesheet));
const outputThemeHref = outputTheme.href;
const workerScript = document.querySelector<HTMLScriptElement>("#component-source");
const components = new ProtectedComponents(
  (key) => localize(messages[key]),
  () => componentChannel(JSON.parse(workerScript?.textContent || '""'), workerScript?.nonce ?? ""),
);
const forms = config.readonly
  ? createDetachedFormRenderer(localize)
  : createConnectionFormRenderer({
    connection,
    signal: owner.signal,
    localize,
    log: (message) => console.warn(message),
  });
function readVscodeTheme(): "light" | "dark" | "high-contrast" {
  const classes = document.body.classList;
  if (
    classes.contains("vscode-high-contrast") ||
    classes.contains("vscode-high-contrast-light")
  ) {
    return "high-contrast";
  }
  return classes.contains("vscode-dark") ? "dark" : "light";
}

function observeVscodeTheme(notify: () => void): () => void {
  const observer = new MutationObserver(() => notify());
  observer.observe(document.body, { attributes: true, attributeFilter: ["class"] });
  return () => observer.disconnect();
}

async function mountPresenterComponent(
  mountRoot: HTMLElement,
  component: {
    readonly presenter: string;
    readonly pluginId?: string;
    readonly commId?: string;
    readonly props: Readonly<Record<string, unknown>>;
  },
  signal: AbortSignal,
): Promise<() => void> {
  if (!component.pluginId) throw new Error("component_unavailable");
  const compiled = await session.presenterComponent(
    component.pluginId,
    component.presenter,
    signal,
  );
  if (
    compiled?.version !== 1 || typeof compiled.code !== "string" ||
    compiled.code.length === 0 || compiled.code.length > 400_000 ||
    typeof compiled.css !== "string" || compiled.css.length > 48_000
  ) throw new Error("component_invalid");
  const root = mountRoot.getRootNode();
  if (root instanceof ShadowRoot) {
    const sheet = syncOutputStylesheet(root, outputThemeHref);
    if (sheet && sheet.parentNode !== root) root.insertBefore(sheet, root.firstChild);
  }
  if (compiled.css.length > 0) {
    const style = document.createElement("style");
    style.textContent = compiled.css;
    if (root instanceof ShadowRoot) root.append(style);
    else mountRoot.append(style);
  }
  const context = Object.freeze({
    presenter: component.presenter,
    pluginId: component.pluginId,
    commId: component.commId,
    props: component.props,
  });
  const dispose = await components.mount(
    mountRoot,
    compiled.code,
    undefined,
    signal,
    {
      sessionId: config.sessionId,
      theme: readVscodeTheme(),
      subscribeState: (subSignal) =>
        createHostStateStream(
          () => ({ sessionId: config.sessionId, theme: readVscodeTheme() }),
          observeVscodeTheme,
          subSignal,
        ),
      context,
      emitAction: async (actionName, payload) => {
        const result = await session.pluginAction({
          pluginId: component.pluginId ?? "",
          presenterName: component.presenter,
          ...(component.commId === undefined ? {} : { commId: component.commId }),
          ...(typeof component.props.transcriptCallId === "string"
            ? { transcriptCallId: component.props.transcriptCallId }
            : {}),
          actionName,
          payload: payload ?? null,
        }, signal);
        if (!result.ok) {
          throw Object.assign(
            new Error(result.message ?? result.code ?? "plugin_action_failed"),
            { code: result.code ?? "plugin_action_failed" },
          );
        }
        return result.value;
      },
    },
  );
  return () => dispose();
}

const surfaces = createConversationSurfaces(
  (message) => {
    void rendering.deliver(message as OutputMessage).catch((error) => {
      console.warn(`Output rendering delivery failed: ${error}`);
    });
  },
  outputThemeHref,
  localize,
  config.readonly,
  (text) => session.copy(text),
  {
    mountVueIsland: (element, code, progressive, signal) =>
      components.mount(element, code, progressive, signal, {
        sessionId: config.sessionId,
        theme: readVscodeTheme(),
        subscribeState: (subSignal) =>
          createHostStateStream(
            () => ({ sessionId: config.sessionId, theme: readVscodeTheme() }),
            observeVscodeTheme,
            subSignal,
          ),
      }),
    mountComponent: (mountRoot, component, signal) =>
      mountPresenterComponent(mountRoot, component, signal),
    forms,
    onCommit: notifyBlockCommit,
  },
);

const appRoot = document.getElementById("app")!;
const setActive = (active: boolean) => {
  appRoot.dataset.conversationActive = active ? "true" : "false";
};
setActive(config.active !== false);
const setDimInactive = (dimmed: boolean) => {
  appRoot.dataset.dimInactive = dimmed ? "true" : "false";
};
setDimInactive(config.dimInactive !== false);
const readLabel = (selector: string, fallback: string) =>
  appRoot.querySelector(selector)?.textContent?.trim() || fallback;

const labels: ConversationLabels = {
  actions: appRoot.querySelector(".conversation-actions")?.getAttribute("aria-label") || "Actions",
  stop: readLabel("#cancel", "Stop"),
  queue: readLabel("#queue", "Queue"),
  pendingInput: readLabel("#reopen-input", "Pending input"),
};

const state = reactive<ConversationAppState>({
  sessionId: config.sessionId,
  readonly: Boolean(config.readonly),
  status: readLabel("#status", ""),
  notice: "",
  running: false,
  sending: false,
  admissionUnknown: false,
  historyEnabled: false,
  managementEnabled: false,
  pickerDismissSequence: 0,
  profileVisible: false,
  profileText: "Model",
  context: undefined,
  usage: undefined,
  plan: undefined,
  view: undefined,
  host: undefined,
  composerActions: undefined,
  blockCommitSequence: 0,
});
function notifyBlockCommit(): void {
  state.blockCommitSequence = (state.blockCommitSequence ?? 0) + 1;
}

let runtime: ConversationRuntime | undefined;
let view: ConversationViewState | undefined;
const draftSync = new DraftSync((snapshot) => {
  void session.draft({ snapshot }).catch(fail);
});
let stopDraft: (() => void) | undefined;
let frameQueue = Promise.resolve();
let queuedFrames = 0;
let findRequestSequence = 0;

const MaximumUploadBytes = 24 * 1024 * 1024;

let selectPlugin: ((id: string) => void) | undefined;
let pendingPlugin: string | undefined;

function createComposerActions(localView: ConversationViewState): ComposerActions {
  return {
    pluginViews: {
      list: (signal) => session.pluginViews(signal),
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
      change: (plugin, body, signal) => session.pluginView(plugin, body, signal),
      open: (plugin, signal) => session.pluginPage(plugin, signal),
    },
    complete: (text: string, cursor: number, signal: AbortSignal) =>
      session.complete(text, cursor, signal),
    loadContextCatalog: (signal: AbortSignal) => session.catalog(signal),
    selectPrompt: async (prompt: PromptChoice): Promise<boolean> => {
      const selected = await session.selectPrompt(prompt, localView.signal);
      if (
        !selected || localView.signal.aborted || view !== localView ||
        appRoot.dataset.conversationActive !== "true"
      ) return false;
      localView.input.select(selected);
      return true;
    },
    uploadFiles: async (files: readonly File[]) => {
      for (const file of files) {
        if (localView.signal.aborted || view !== localView) return;
        const label = file.name || "file";
        await localView.input.upload(label, async (signal) => {
          if (file.size > MaximumUploadBytes) {
            throw new Error("File exceeds 24 MiB.");
          }
          const prepared = await session.prepareUpload(label, file.type, file.size, signal);
          try {
            signal.throwIfAborted();
            const response = await fetch(prepared.url, {
              method: "POST",
              headers: {
                "Content-Type": "application/octet-stream",
                "X-Maieutics-Upload": prepared.grant,
              },
              redirect: "error",
              referrerPolicy: "no-referrer",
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
            const { sha256 } = await response.json() as { sha256: string };
            if (!/^[a-f0-9]{64}$/i.test(sha256)) throw new Error("Invalid attachment response");
            return {
              kind: "object" as const,
              sha256,
              name: prepared.name,
              mediaType: prepared.mediaType,
            };
          } catch (error) {
            if (!owner.signal.aborted) await session.revokeUpload(prepared.attempt);
            throw error;
          }
        });
      }
    },
    dropUris: async (uris: readonly string[]) => {
      for (const uri of uris.slice(0, 16)) {
        if (localView.signal.aborted || view !== localView) return;
        const label = decodeURIComponent(uri.split("/").pop() || "file");
        await localView.input.upload(
          label,
          (signal) => session.uploadUri(uri, signal),
        );
      }
    },
    renderPreview: (text: string, element: HTMLElement, signal: AbortSignal) =>
      renderMarkdownPreview(text, element, signal, outputThemeHref),
    stateChanged: (value) => {
      if (!localView.signal.aborted) void session.composerState(value).catch(fail);
    },
  };
}

function fail(error: unknown): void {
  state.notice = error instanceof Error ? error.message : String(error);
}

function handleFrame(value: ViewFrame): Promise<void> {
  if (++queuedFrames > 256) {
    fail(localize(messages.frameBacklog));
    owner.abort();
    return Promise.resolve();
  }
  frameQueue = frameQueue.then(() => apply(value)).catch(fail).finally(() => queuedFrames--);
  return frameQueue;
}

function handleFailure(value: { message: string }): Promise<void> {
  state.status = localize(messages.interrupted);
  fail(value.message);
  return Promise.resolve();
}

function handleActive(value: boolean): Promise<void> {
  setActive(value);
  return Promise.resolve();
}

function handleDimInactive(value: boolean): Promise<void> {
  setDimInactive(value);
  return Promise.resolve();
}

function handleProfile(value: SessionProfile): void {
  const effectiveId = value.effectiveProfileId ?? "";
  const effective = value.effectiveLabel ||
    (effectiveId ? formatProfileIdFallback(effectiveId) : "Default");
  state.profileVisible = true;
  state.profileText = value.overrideProfileId && value.overrideProfileId !== effectiveId
    ? `${formatProfileIdFallback(value.overrideProfileId)} → ${effective}`
    : effective;
}

function handleContext(value: ContextUsage): void {
  state.context = value;
}

function handleUsage(value: UsageSummary | null): void {
  state.usage = value ?? undefined;
}

function handlePlan(value: PlanState | null): void {
  state.plan = value ?? undefined;
}

function handlePlugin(value: string): Promise<void> {
  if (selectPlugin) selectPlugin(value);
  else pendingPlugin = value;
  return Promise.resolve();
}

function handlePresentation(value: unknown): Promise<void> {
  return surfaces.receive(value);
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
  state.activeRunId = frame.activeRunId;
  state.running = !!frame.activeRunId;
  state.status = localize(
    config.readonly ? messages.snapshot : frame.activeRunId ? messages.running : "",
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
        return session.page(query.offset ?? 0, query.limit ?? 80, signal);
      },
      readContent: (id, revision, signal) => session.content(id, revision, signal),
    });
    runtime = current;
    await current.loadPage(undefined, owner.signal);
    owner.signal.throwIfAborted();
    const localView = current.attachView(config.viewId);
    view = localView;
    const host: ConversationHost = markRaw({
      writeText: (text: string) => session.copy(text),
      mountBlock: surfaces.mountBlock,
      mountPresenterComponent: config.readonly
        ? undefined
        : (element, component, signal) => mountPresenterComponent(element, component, signal),
      openBranchActions: config.readonly ? undefined : (target: { runId: string }) => {
        const signal = view?.signal;
        if (signal) void session.branch(target.runId, signal).catch(fail);
      },
      switchBranch: config.readonly ? undefined : (sessionId: string) => {
        const signal = view?.signal;
        if (signal) void session.switchBranch(sessionId, signal).catch(fail);
      },
      continueTurn: config.readonly ? undefined : (runId: string) => {
        const signal = view?.signal;
        if (signal) void session.continueTurn(runId, signal).catch(fail);
      },
      find: config.readonly ? undefined : {
        search: (query, cursor, signal) => session.search(query, cursor, signal),
        locate: (hit, signal) => session.locate(hit, signal),
        hostShortcuts: true,
        highlightStylesheetUrl: document.querySelector<HTMLLinkElement>(
          'link[rel="stylesheet"]',
        )?.href,
        state: (value) => {
          void session.findState(value).catch((error) => {
            if (!owner.signal.aborted) fail(error);
          });
        },
      },
    });
    if (!config.readonly) {
      draftSync.attach(localView.input);
      stopDraft = localView.subscribe(() => draftSync.changed(localView.input));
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
    const answer = await session.submit({
      text: submission.text,
      context: submission.context ?? [],
    });
    if (runtime === submittedRuntime && view === submittedView) {
      submittedRuntime.confirmSubmission(submission.viewId, submission.revision);
    }
    if (answer?.kind === "command") {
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

async function applyQueueRecovery(
  localView: ConversationViewState,
  answer: QueueRecovery | undefined,
): Promise<boolean> {
  if (
    !answer || view !== localView || localView.signal.aborted ||
    appRoot.dataset.conversationActive !== "true"
  ) return false;
  let restoredDraft = false;
  if (answer.releaseUnknown) {
    await session.confirmAdmissionUnknown();
    if (view === localView && !localView.signal.aborted) {
      state.admissionUnknown = false;
      state.notice = "";
      restoredDraft = true;
    }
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
  if (!recovered) return restoredDraft;
  const saved = !localView.input.empty ? localView.input.snapshot() : undefined;
  localView.input.restore(recovered);
  await session.draft({
    snapshot: localView.input.snapshot(),
    saved,
    recoveredItemId: answer.itemId,
    savedDraftId: answer.savedDraftId,
  });
  return true;
}

const onSearchHistory = () => {
  if (!view || view.signal.aborted || !state.historyEnabled) return;
  requestFind("open");
};

function clickVisible(selector: string): void {
  for (const control of appRoot.querySelectorAll<HTMLButtonElement>(selector)) {
    if (control.disabled || control.hidden || control.getClientRects().length === 0) continue;
    control.click();
    return;
  }
}

function requestFind(kind: "open" | "next" | "previous" | "close"): void {
  state.findRequest = { sequence: ++findRequestSequence, kind };
}

function focusComposer(): void {
  if (!view || view.signal.aborted) return;
  globalThis.focus();
  const preview = appRoot.querySelector<HTMLElement>(".mui-composer-preview");
  if (preview && preview.getClientRects().length > 0) {
    preview.focus();
    return;
  }
  const editor = appRoot.querySelector<HTMLTextAreaElement>(".mui-editor");
  if (editor && !editor.disabled && editor.getClientRects().length > 0) editor.focus();
}

async function inspectAttachments(): Promise<void> {
  const localView = view;
  if (
    !localView || localView.signal.aborted || state.sending || state.admissionUnknown
  ) return;
  const items = localView.input.items.map((item) => ({
    id: item.id,
    label: item.label,
    state: item.state,
    ...(item.error !== undefined ? { error: item.error } : {}),
  }));
  if (!items.length) return;
  try {
    const selected = await session.pickAttachment(items, localView.signal);
    if (
      !selected || view !== localView || localView.signal.aborted ||
      appRoot.dataset.conversationActive !== "true"
    ) return;
    if (localView.input.items.some((item) => item.id === selected)) {
      localView.input.remove(selected);
    }
  } catch (error) {
    if (!localView.signal.aborted) fail(error);
  }
}

async function handleViewCommand(command: ConversationViewCommand): Promise<void> {
  if (owner.signal.aborted || config.readonly) return;
  if (appRoot.dataset.conversationActive === "false") return;
  if (command.kind === "focusComposer") {
    focusComposer();
    return;
  }
  if (command.kind === "reload") {
    void session.reload().catch(fail);
    return;
  }
  if (!view || view.signal.aborted) return;
  switch (command.kind) {
    case "selectModel": {
      const current = view;
      dismissLocalPicker();
      await nextTick();
      try {
        await management.profileQuickPick(current.signal);
      } catch (error) {
        if (!current.signal.aborted) fail(error);
      }
      return;
    }
    case "addContext": {
      const current = view;
      dismissLocalPicker();
      await nextTick();
      try {
        const selected = await session.contextQuickPick(current.signal);
        if (
          !selected || current.signal.aborted || view !== current ||
          appRoot.dataset.conversationActive !== "true"
        ) return;
        await applyContext(current, selected);
      } catch (error) {
        if (!current.signal.aborted) fail(error);
      }
      return;
    }
    case "inspectAttachments":
      await inspectAttachments();
      return;
    case "togglePreview":
      clickVisible(".mui-composer-preview-toggle");
      return;
    case "submit":
      clickVisible(".mui-submit");
      return;
    case "manageQueue":
      clickVisible("#queue");
      return;
    case "reopenInput":
      clickVisible("#reopen-input");
      return;
    case "stop":
      clickVisible("#cancel");
      return;
    case "searchHistory":
      clickVisible("#search-history");
      return;
    case "find":
      requestFind("open");
      return;
    case "findNext":
      requestFind("next");
      return;
    case "findPrevious":
      requestFind("previous");
      return;
    case "closeFind":
      requestFind("close");
      return;
    case "exportHistory":
      clickVisible("#export-history");
      return;
    case "fileChanges":
      clickVisible("#file-changes");
      return;
    case "checkpoints":
      clickVisible("#checkpoints");
      return;
  }
}

function dismissLocalPicker(): void {
  state.pickerDismissSequence = (state.pickerDismissSequence ?? 0) + 1;
}

async function applyContext(
  localView: ConversationViewState,
  selected: ContextChoice,
): Promise<PromptChoice | undefined> {
  if (
    localView.signal.aborted || view !== localView ||
    appRoot.dataset.conversationActive !== "true"
  ) return undefined;
  if (selected.kind === "prompt-args") return selected.prompt;
  if (selected.kind === "file") {
    await localView.input.upload(
      selected.name,
      (signal, itemId, attempt) => session.upload(selected.handle, itemId, attempt, signal),
    );
  } else localView.input.select(selected);
  return undefined;
}

const pickerActions: ConversationPickerActions = {
  profileOptions: (signal) => management.profileOptions(signal),
  selectProfile: (operationId, token, signal) =>
    management.selectProfile(operationId, token, signal),
  contextOptions: (signal) => session.contextOptions(signal),
  selectContext: async (operationId, token, signal) => {
    const localView = view;
    if (!localView || localView.signal.aborted) return undefined;
    const selected = await session.selectContext(operationId, token, signal);
    if (
      !selected || signal.aborted || localView.signal.aborted || view !== localView ||
      appRoot.dataset.conversationActive !== "true"
    ) return undefined;
    return await applyContext(localView, selected);
  },
  submitPromptContext: async (prompt, arguments_, signal) => {
    const localView = view;
    if (!localView || localView.signal.aborted) return false;
    const validated = await session.validatePromptContext(prompt, arguments_, signal);
    if (
      !validated || signal.aborted || localView.signal.aborted || view !== localView ||
      appRoot.dataset.conversationActive !== "true"
    ) return false;
    localView.input.select(validated);
    return true;
  },
  queueState: (signal) => session.queueState(signal),
  queueAction: async (action, signal) => {
    const localView = view;
    if (!localView || localView.signal.aborted) return false;
    const answer = await session.queueAction(action, signal);
    return await applyQueueRecovery(localView, answer);
  },
  pendingInputs: (signal) => session.pendingInputs(signal),
  savePendingInputDraft: (requestId, draft, signal) =>
    session.savePendingInputDraft(requestId, draft, signal),
  answerPendingInput: (requestId, answer, signal) =>
    session.answerPendingInput(requestId, answer, signal),
};

const app = createApp({
  render: () =>
    h(ConversationApp, {
      state,
      labels,
      localize,
      picker: pickerActions,
      onError: fail,
      onCancel: (runId?: string) => void session.cancel(runId).catch(fail),
      onSearchHistory,
      onFindCommand: (kind: "open" | "next" | "previous" | "close") => requestFind(kind),
      onExportHistory: () => void management.exportHistory().catch(fail),
      onFileChanges: () => void management.fileChanges().catch(fail),
      onCheckpoints: () => void management.checkpoints().catch(fail),
      onSubmit: (submission: ConversationSubmission) => void submit(submission).catch(fail),
    }),
});
app.mount(appRoot);

globalThis.addEventListener("message", (event: MessageEvent<unknown>) => {
  const envelope = readActorEnvelope(event.data);
  if (envelope?.generation === config.generation) {
    actorTransport.deliver(envelope[ACTOR_ENVELOPE]);
  }
}, { signal: owner.signal });

globalThis.addEventListener("pagehide", () => {
  app.unmount();
  clear();
  components.dispose();
  connection.close();
  void surfaces.dispose().catch(fail);
  owner.abort();
}, { once: true });

void session.ready().then(async (readyState) => {
  state.admissionUnknown = readyState?.admissionUnknown === true;
  state.historyEnabled = readyState?.history === true;
  state.managementEnabled = readyState?.management === true;
  if (typeof readyState?.active === "boolean") setActive(readyState.active);
  if (typeof readyState?.dimInactive === "boolean") setDimInactive(readyState.dimInactive);
  if (config.readonly || owner.signal.aborted) return;
  const refs = await connection.actor("live").subscribe();
  observeState(refs, owner.signal, {
    draft: (value) => {
      if (value) draftSync.receive(value, view?.input);
    },
    profile: (value) => {
      if (value) handleProfile(value);
    },
    context: (value) => {
      if (value) handleContext(value);
    },
    usage: handleUsage,
    plan: handlePlan,
  });
}).catch((error) => {
  if (owner.signal.aborted) return;
  state.status = localize(messages.interrupted);
  fail(error);
});
