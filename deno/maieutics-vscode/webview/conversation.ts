import messages from "../locales/en.json" with { type: "json" };
import { localize } from "./localization.ts";
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
// Browser-only build entry. The extension host imports only its own wire contract.
import {
  ConversationRuntime,
  type ConversationSubmission,
  type ConversationViewState,
  mountConversationComposer,
  mountConversationHistory,
} from "../../maieutics-ui/mod.ts";
import type {
  ViewAddress,
  ViewEvent,
  ViewFrame,
  ViewPage,
  ViewRequest,
  ViewResponse,
} from "../conversationProtocol.ts";

import { createConversationSurfaces } from "./presentation.ts";

import { ViewRequests } from "./requests.ts";
import { type DraftSnapshot, readDraftSnapshot } from "../../maieutics-ui/core/draft.ts";
import type { InputContext, StructuredInput } from "../../maieutics-frontend/frontendInput.ts";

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
const surfaces = createConversationSurfaces(
  (message) => send("presentation", { message }),
  outputTheme.href,
  localize,
  config.readonly,
  (text) => request("copy", { text }),
);

const element = (id: string) => document.getElementById(id)!;
const status = element("status");
const notice = element("notice");
const cancel = document.querySelector<HTMLButtonElement>("#cancel");
const profileButton = document.querySelector<HTMLButtonElement>("#profile");
let runtime: ConversationRuntime | undefined;
let view: ConversationViewState | undefined;
let draft: DraftSnapshot = { text: "", items: [] };
let stopDraft: (() => void) | undefined;
let history: ReturnType<typeof mountConversationHistory> | undefined;
let composer: ReturnType<typeof mountConversationComposer> | undefined;
let sending = false;
let admissionUnknown = false;
let frameQueue = Promise.resolve();
let queuedFrames = 0;
let running = false;
function composerBinding(localView: ConversationViewState) {
  return {
    view: localView,
    localize,
    disabled: sending || admissionUnknown,
    submitLabel: running ? localize("Queue") : undefined,
    actions: {
      complete: (text: string, cursor: number, signal: AbortSignal) =>
        request<import("../../maieutics-frontend/frontendInput.ts").CommandCompletion>("complete", {
          text,
          cursor,
        }, signal),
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
    },
    onSubmit: (submission: ConversationSubmission) => void submit(submission).catch(fail),
  };
}

function fail(error: unknown): void {
  notice.textContent = error instanceof Error ? error.message : String(error);
}
function clear(): void {
  stopDraft?.();
  history?.unmount();
  composer?.unmount();
  view?.dispose();
  const old = runtime;
  runtime = undefined;
  view = undefined;
  if (old) void old.dispose().catch(fail);
}
async function apply(frame: ViewFrame): Promise<void> {
  if (owner.signal.aborted) return;
  running = !!frame.activeRunId;
  if (view) composer?.update(composerBinding(view));
  const state = localize(
    config.readonly ? messages.snapshot : frame.activeRunId ? messages.running : messages.connected,
  );
  if (status.textContent !== state) status.textContent = state;
  if (cancel) {
    cancel.disabled = !frame.activeRunId;
    cancel.hidden = !frame.activeRunId;
  }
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
    view = current.attachView(config.viewId);
    history = mountConversationHistory(element("history"), {
      view,
      localize,
      host: {
        writeText: (text) => request("copy", { text }),
        mountBlock: surfaces.mountBlock,
        openBranchActions: config.readonly ? undefined : (target) => {
          const signal = view?.signal;
          if (signal) void request("branch", { runId: target.runId }, signal).catch(fail);
        },
      },
    });
    if (!config.readonly) {
      view.input.restore(draft);
      const localView = view;
      stopDraft = view.subscribe(() => {
        draft = localView.input.snapshot();
        send("draft", { snapshot: draft });
      });
      composer = mountConversationComposer(element("composer"), composerBinding(localView));
    }
  } else {
    if (!runtime) throw new Error(localize(messages.missingSnapshot));
    runtime.apply(frame.change);
  }
}
async function submit(submission: ConversationSubmission): Promise<void> {
  if (sending || !runtime) return;
  sending = true;
  const submittedRuntime = runtime;
  const submittedView = view;
  if (view) composer?.update(composerBinding(view));
  notice.textContent = "";
  try {
    const answer = await request<
      { kind: "turn" | "command" | "queue"; markdown?: string; sessionId?: string }
    >("submit", { input: { text: submission.text, context: submission.context ?? [] } });
    if (runtime === submittedRuntime && view === submittedView) {
      submittedRuntime.confirmSubmission(submission.viewId, submission.revision);
    }
    if (answer.kind === "command") {
      notice.textContent = answer.markdown ?? localize(messages.commandComplete);
      if (answer.sessionId && answer.sessionId !== config.sessionId) {
        notice.textContent += "\n" + localize(messages.sessionSwitched);
      }
    }
  } catch (error) {
    const status = (error as { status?: number }).status;
    if (status === undefined || status === 0 || status >= 500) admissionUnknown = true;
    throw error;
  } finally {
    sending = false;
    if (view) composer?.update(composerBinding(view));
  }
}
document.getElementById("queue")?.addEventListener("click", () => {
  const localView = view;
  if (!localView) return;
  void request<
    | { input?: StructuredInput; draft?: DraftSnapshot; itemId?: string; releaseUnknown?: boolean }
    | undefined
  >("queue", undefined, localView.signal).then((answer) => {
    if (!answer || view !== localView || localView.signal.aborted) return;
    if (answer.releaseUnknown) {
      admissionUnknown = false;
      composer?.update(composerBinding(localView));
      notice.textContent = "";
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
}, { signal: owner.signal });
document.getElementById("reopen-input")?.addEventListener(
  "click",
  () => void request("reopenInput").catch(fail),
  { signal: owner.signal },
);
cancel?.addEventListener("click", () => {
  void request("cancel").catch(fail);
}, { signal: owner.signal });
document.getElementById("reload")?.addEventListener("click", () => send("reload"), {
  signal: owner.signal,
});
globalThis.addEventListener("message", (event: MessageEvent<ViewResponse | ViewEvent>) => {
  const message = event.data;
  if (
    !message || message.version !== 1 || message.viewId !== config.viewId ||
    message.sessionId !== config.sessionId || message.generation !== config.generation
  ) return;
  if ("id" in message) {
    requests.receive(message);
  } else if (message.event === "presentation") {
    void surfaces.receive(message.value).catch(fail);
  } else if (message.event === "profile" && profileButton) {
    const profile = message
      .value as import("../../maieutics-frontend/frontendProtocol.ts").SessionProfile;
    const effective = profile.effectiveProfileId ?? "Default";
    profileButton.hidden = false;
    profileButton.textContent = profile.overrideProfileId && profile.overrideProfileId !== effective
      ? `${profile.overrideProfileId} → ${effective}`
      : effective;
  } else if (message.event === "draft") {
    draft = typeof message.value === "string"
      ? { text: message.value, items: [] }
      : readDraftSnapshot(message.value);
    view?.input.restore(draft);
  } else if (message.event === "failure") {
    status.textContent = localize(messages.interrupted);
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
  clear();
  void surfaces.dispose().catch(fail);
  owner.abort();
}, { once: true });
void request<{ admissionUnknown?: boolean; history?: boolean; management?: boolean } | null>(
  "ready",
).then((state) => {
  admissionUnknown = state?.admissionUnknown === true;
  for (const id of ["search-history", "export-history"]) {
    const control = document.getElementById(id);
    if (control) control.hidden = state?.history !== true;
  }
  const files = document.getElementById("file-changes");
  if (files) files.hidden = state?.management !== true;
  if (view) composer?.update(composerBinding(view));
}).catch((error) => {
  if (owner.signal.aborted) return;
  status.textContent = localize(messages.interrupted);
  fail(error);
});

profileButton?.addEventListener("click", () => void request("profile").catch(fail), {
  signal: owner.signal,
});

document.getElementById("search-history")?.addEventListener("click", () => {
  const current = view;
  if (!current) return;
  void request<
    import("../../maieutics-frontend/frontendConversation.ts").HistoryLocation | undefined
  >("search", undefined, current.signal).then((target) => {
    if (!target?.available || view !== current || current.signal.aborted) return;
    if (target.epoch !== current.runtime.projection.epoch) {
      notice.textContent = "This message is outside the current view.";
      return;
    }
    current.reveal(target);
  }).catch(fail);
}, { signal: owner.signal });
document.getElementById("export-history")?.addEventListener(
  "click",
  () => void request("exportHistory").catch(fail),
  { signal: owner.signal },
);
document.getElementById("file-changes")?.addEventListener(
  "click",
  () => void request("fileChanges").catch(fail),
  { signal: owner.signal },
);
