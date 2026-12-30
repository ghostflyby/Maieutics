/// <reference lib="dom" />
/// <reference lib="es2024.promise" />
import { assert, assertEquals } from "@std/assert";
import { createApp, markRaw, reactive } from "vue";
import {
  ConversationRuntime,
  formatConversationMessage,
  mountConversationComposer,
  mountConversationHistory,
} from "../../../maieutics-ui/mod.ts";
import { FixtureConversation } from "../../../maieutics-ui/fixtures/conversation.ts";
import type {
  ComposerPickerChoices,
  PendingInputAnswer,
  PendingInputDraft,
  PendingInputItem,
  QueuePopoverAction,
  QueuePopoverState,
} from "../../actorProtocol.ts";
import ConversationApp from "../../webview/ConversationApp.vue";
import type { ConversationAppState, ConversationPickerActions } from "../../webview/contracts.ts";
import {
  runSidebarConformance,
  runSidebarFullSearchConformance,
  runSidebarGroupingConformance,
  runSidebarLineageConformance,
  runSidebarManyScopesConformance,
  runSidebarResultsConformance,
  runSidebarShortViewportConformance,
  runSingleFilterConformance,
  runUnsupportedScopeConformance,
} from "./sidebarLayout.ts";
export { mountSidebarLayoutFixture } from "./sidebarLayout.ts";

function requireElement<T extends Element>(root: ParentNode, selector: string): T {
  const element = root.querySelector<T>(selector);
  assert(element, `Missing ${selector} in the conversation shell`);
  return element;
}

/** The iframe is a real viewport, including viewport units and responsive rules. */
export async function mountLayoutFixture(): Promise<void> {
  const source = new FixtureConversation("layout", 2);
  const runtime = new ConversationRuntime(source.sessionId, source);
  await runtime.loadPage();
  const view = runtime.attachView("layout");
  view.setDraft("A draft that keeps the send control available");
  const history = mountConversationHistory(requireElement(document, "#history"), {
    view,
    host: { writeText: () => Promise.resolve() },
  });
  const composer = mountConversationComposer(requireElement(document, "#composer"), { view });
  globalThis.addEventListener("pagehide", () => {
    history.unmount();
    composer.unmount();
    view.dispose();
    void runtime.dispose();
  }, { once: true });
}

async function frame(): Promise<void> {
  await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
}

export interface ConversationAppFixture {
  readonly state: ConversationAppState;
  readonly calls: { method: string; args?: readonly string[] }[];
  readonly errors: string[];
  resolveProfiles(choices: ComposerPickerChoices): void;
  resolveContexts(choices: ComposerPickerChoices): void;
  deferNextQueueAction(closeAfter: boolean): {
    resolve(): void;
    aborted(): boolean;
  };
  deferNextPendingAnswer(): {
    resolve(): void;
    reject(error: Error): void;
    answer(): PendingInputAnswer | undefined;
    aborted(): boolean;
  };
  readonly draftSaves: { requestId: string; draft: PendingInputDraft }[];
  maxConcurrentDraftSaves(): number;
  waitForDraftSave(count: number): Promise<void>;
  deferNextDraftSave(): {
    readonly started: Promise<void>;
    resolve(): void;
    reject(error: Error): void;
  };
  setPendingItems(items: PendingInputItem[]): void;
  setQueueItems(items: { id: string; label: string }[]): void;
  readonly draft: () => string;
  readonly contextLabels: () => string[];
}

export async function mountConversationAppFixture(): Promise<void> {
  const source = new FixtureConversation("app-picker", 1);
  const runtime = new ConversationRuntime(source.sessionId, source);
  await runtime.loadPage();
  const view = runtime.attachView("app-picker");
  view.setDraft("keep draft");
  view.input.select({ kind: "skill", name: "existing" });
  view.input.select({
    kind: "object",
    sha256: "a".repeat(64),
    mediaType: "text/plain",
    name: "notes.txt",
  });
  const calls: { method: string; args?: readonly string[] }[] = [];
  let resolveProfiles: ((choices: ComposerPickerChoices) => void) | undefined;
  let resolveContexts: ((choices: ComposerPickerChoices) => void) | undefined;
  const pending = (
    signal: AbortSignal,
    set: (resolve: (value: ComposerPickerChoices) => void) => void,
  ) =>
    new Promise<ComposerPickerChoices>((resolve, reject) => {
      const abort = () => reject(signal.reason ?? new DOMException("aborted", "AbortError"));
      if (signal.aborted) {
        abort();
        return;
      }
      signal.addEventListener("abort", abort, { once: true });
      set((value) => {
        signal.removeEventListener("abort", abort);
        resolve(value);
      });
    });
  let queueItems = [{ id: "q-1", label: "Queued follow-up" }];
  let pendingItems: PendingInputItem[] = [{
    requestId: "req-1",
    kind: "approval",
    title: "Allow tool run",
    prompt: "Allow read_file?",
    allowAlways: true,
  }];
  let deferredQueueAction: {
    closeAfter: boolean;
    resolve: (value: boolean) => void;
    promise: Promise<boolean>;
    aborted: boolean;
  } | undefined;
  let deferredPendingAnswer: {
    resolve: () => void;
    answer?: PendingInputAnswer;
    promise: Promise<void>;
    aborted: boolean;
  } | undefined;
  const draftSaves: { requestId: string; draft: PendingInputDraft }[] = [];
  const draftSaveWaiters: { count: number; resolve: () => void }[] = [];
  let inFlightDraftSaves = 0;
  let maxConcurrentDraftSaves = 0;
  let deferredDraftSave: {
    started: PromiseWithResolvers<void>;
    gate: PromiseWithResolvers<void>;
  } | undefined;
  const notifyDraftWaiters = () => {
    for (let i = draftSaveWaiters.length - 1; i >= 0; i--) {
      if (draftSaves.length >= draftSaveWaiters[i].count) {
        draftSaveWaiters[i].resolve();
        draftSaveWaiters.splice(i, 1);
      }
    }
  };
  let findSequence = 0;
  const picker: ConversationPickerActions = {
    profileOptions: (signal) => {
      calls.push({ method: "profileOptions" });
      return pending(signal, (resolve) => {
        resolveProfiles = resolve;
      });
    },
    selectProfile: (operationId, token, signal) => {
      calls.push({ method: "selectProfile", args: [operationId, token] });
      signal.throwIfAborted();
      state.profileText = "Model B";
      return Promise.resolve();
    },
    contextOptions: (signal) => {
      calls.push({ method: "contextOptions" });
      return pending(signal, (resolve) => {
        resolveContexts = resolve;
      });
    },
    selectContext: (operationId, token, signal) => {
      calls.push({ method: "selectContext", args: [operationId, token] });
      signal.throwIfAborted();
      if (token === "new-skill") view.input.select({ kind: "skill", name: "new-skill" });
      if (token === "prompt-with-args") {
        return Promise.resolve({
          serverId: "docs",
          name: "summarize",
          description: "Summarize a topic",
          referencable: true,
          arguments: [{ name: "topic", description: "Topic to summarize", required: true }],
        });
      }
      return Promise.resolve(undefined);
    },
    submitPromptContext: (prompt, arguments_, signal) => {
      calls.push({ method: "submitPromptContext", args: [prompt.name, arguments_.topic ?? ""] });
      signal.throwIfAborted();
      view.input.select({
        kind: "prompt",
        serverId: prompt.serverId,
        name: prompt.name,
        arguments: { ...arguments_ },
      });
      return Promise.resolve(true);
    },
    queueState: (signal): Promise<QueuePopoverState> => {
      calls.push({ method: "queueState" });
      signal.throwIfAborted();
      return Promise.resolve({
        items: [...queueItems],
        failedOutcomes: [],
        outcomesUnavailable: false,
        savedDraftsCount: 0,
        admissionUnknown: false,
      });
    },
    queueAction: (action: QueuePopoverAction, signal) => {
      calls.push({
        method: "queueAction",
        args: [action.kind, "itemId" in action ? action.itemId : ""],
      });
      if (deferredQueueAction) {
        const active = deferredQueueAction;
        deferredQueueAction = undefined;
        signal.addEventListener("abort", () => {
          active.aborted = true;
        }, { once: true });
        return active.promise;
      }
      signal.throwIfAborted();
      if (action.kind === "remove") {
        queueItems = queueItems.filter((item) => item.id !== action.itemId);
      } else if (action.kind === "clear") {
        queueItems = [];
      }
      return Promise.resolve(false);
    },
    pendingInputs: (signal) => {
      calls.push({ method: "pendingInputs" });
      signal.throwIfAborted();
      return Promise.resolve([...pendingItems]);
    },
    savePendingInputDraft: async (requestId, draft, signal) => {
      signal.throwIfAborted();
      calls.push({
        method: "savePendingInputDraft",
        args: [requestId, JSON.stringify(draft)],
      });
      draftSaves.push({ requestId, draft });
      inFlightDraftSaves++;
      maxConcurrentDraftSaves = Math.max(maxConcurrentDraftSaves, inFlightDraftSaves);
      notifyDraftWaiters();
      try {
        if (deferredDraftSave) {
          const active = deferredDraftSave;
          deferredDraftSave = undefined;
          active.started.resolve();
          await active.gate.promise;
        }
      } finally {
        inFlightDraftSaves--;
      }
    },
    answerPendingInput: (requestId: string, answer: PendingInputAnswer, signal) => {
      calls.push({ method: "answerPendingInput", args: [requestId, answer.action ?? ""] });
      if (deferredPendingAnswer) {
        const active = deferredPendingAnswer;
        active.answer = answer;
        deferredPendingAnswer = undefined;
        signal.addEventListener("abort", () => {
          active.aborted = true;
        }, { once: true });
        return active.promise.then(() => {
          pendingItems = pendingItems.filter((item) => item.requestId !== requestId);
        });
      }
      signal.throwIfAborted();
      pendingItems = pendingItems.filter((item) => item.requestId !== requestId);
      return Promise.resolve();
    },
  };
  const state: ConversationAppState = reactive({
    sessionId: view.runtime.sessionId,
    readonly: false,
    status: "",
    notice: "",
    running: false,
    sending: false,
    admissionUnknown: false,
    historyEnabled: true,
    managementEnabled: false,
    pickerDismissSequence: 0,
    profileVisible: true,
    profileText: "Model A",
    view: markRaw(view),
    host: markRaw({
      writeText: () => Promise.resolve(),
      find: {
        hostShortcuts: true,
        search: () => Promise.resolve({ coverage: "durable" as const, hits: [] }),
        locate: () => Promise.resolve({ available: false }),
      },
    }),
    composerActions: markRaw({ pickContext: () => Promise.resolve() }),
  });
  const requestFind = (kind: "open" | "next" | "previous" | "close") => {
    state.findRequest = { sequence: ++findSequence, kind };
  };
  const fixture: ConversationAppFixture = {
    state,
    calls,
    errors: [],
    resolveProfiles(choices) {
      const resolve = resolveProfiles;
      resolveProfiles = undefined;
      resolve?.(choices);
    },
    resolveContexts(choices) {
      const resolve = resolveContexts;
      resolveContexts = undefined;
      resolve?.(choices);
    },
    deferNextQueueAction(closeAfter: boolean) {
      const gate = Promise.withResolvers<boolean>();
      const state = {
        closeAfter,
        resolve: gate.resolve,
        promise: gate.promise,
        aborted: false,
      };
      deferredQueueAction = state;
      return {
        resolve: () => state.resolve(closeAfter),
        aborted: () => state.aborted,
      };
    },
    deferNextPendingAnswer() {
      const gate = Promise.withResolvers<void>();
      const state: NonNullable<typeof deferredPendingAnswer> = {
        resolve: gate.resolve,
        promise: gate.promise,
        aborted: false,
      };
      deferredPendingAnswer = state;
      return {
        resolve: () => state.resolve(),
        reject: gate.reject,
        answer: () => state.answer,
        aborted: () => state.aborted,
      };
    },
    draftSaves,
    maxConcurrentDraftSaves: () => maxConcurrentDraftSaves,
    waitForDraftSave(count: number) {
      if (draftSaves.length >= count) return Promise.resolve();
      const waiter = Promise.withResolvers<void>();
      draftSaveWaiters.push({ count, resolve: waiter.resolve });
      return waiter.promise;
    },
    deferNextDraftSave() {
      const started = Promise.withResolvers<void>();
      const gate = Promise.withResolvers<void>();
      deferredDraftSave = { started, gate };
      return {
        started: started.promise,
        resolve: () => gate.resolve(),
        reject: (error: Error) => gate.reject(error),
      };
    },
    setPendingItems(items: PendingInputItem[]) {
      pendingItems = [...items];
    },
    setQueueItems(items: { id: string; label: string }[]) {
      queueItems = [...items];
    },
    draft: () => view.draft,
    contextLabels: () => view.input.items.map((item) => item.label),
  };
  const app = createApp(ConversationApp, {
    state,
    labels: { actions: "Actions", stop: "Stop", queue: "Queue", pendingInput: "Pending" },
    localize: formatConversationMessage,
    picker,
    onError: (error: unknown) => {
      state.notice = error instanceof Error ? error.message : String(error);
    },
    onCancel: () => {},
    onQueue: () => {
      calls.push({ method: "legacyQuickPickQueue" });
    },
    onReopenInput: () => {
      calls.push({ method: "legacyQuickPickReopenInput" });
    },
    onSearchHistory: () => requestFind("open"),
    onFindCommand: (kind: "open" | "next" | "previous" | "close") => requestFind(kind),
    onExportHistory: () => {},
    onFileChanges: () => {},
    onCheckpoints: () => {},
    onSubmit: () => {},
  });
  app.config.errorHandler = (error) => {
    fixture.errors.push(String(error));
  };
  app.config.warnHandler = (message) => {
    fixture.errors.push(message);
  };
  app.mount(requireElement(document, "#app"));
  const globalFixture = globalThis as typeof globalThis & {
    __maieuticsAppFixture?: ConversationAppFixture;
  };
  globalFixture.__maieuticsAppFixture = fixture;
  globalThis.addEventListener("pagehide", () => {
    delete globalFixture.__maieuticsAppFixture;
    app.unmount();
    view.dispose();
    void runtime.dispose();
  }, { once: true });
}

function assertContained(outer: Element, element: Element, name: string): void {
  const viewport = outer.getBoundingClientRect();
  const box = element.getBoundingClientRect();
  assert(box.width > 0 && box.height > 0, `${name} is hidden`);
  assert(
    box.left >= viewport.left - 1 && box.right <= viewport.right + 1 &&
      box.top >= viewport.top - 1 && box.bottom <= viewport.bottom + 1,
    `${name} escapes its visible container`,
  );
}

async function assertOutputEdgeSpacing(): Promise<void> {
  const host = document.createElement("div");
  const root = host.attachShadow({ mode: "open" });
  // The Markdown surface attaches the host stylesheet after authored content.
  root.innerHTML = "<h2>Heading</h2><p>First paragraph</p><p>Last paragraph</p>";
  const sheet = document.createElement("link");
  sheet.rel = "stylesheet";
  sheet.href = "/output.css";
  const loaded = new Promise<void>((resolve, reject) => {
    sheet.onload = () => resolve();
    sheet.onerror = () => reject(new Error("Could not load the conversation output stylesheet"));
  });
  root.append(sheet);
  document.body.append(host);
  try {
    await loaded;
    assertEquals(getComputedStyle(requireElement(root, "h2")).marginBlockStart, "0px");
    assertEquals(getComputedStyle(requireElement(root, "p")).marginBlockEnd, "12px");
    assertEquals(
      getComputedStyle(requireElement(root, "p + p")).marginBlockEnd,
      "0px",
      "The final content paragraph must lose its trailing margin even with a stylesheet sibling",
    );
  } finally {
    host.remove();
  }
}

async function assertOutputElementStyling(
  doc: Document,
  viewport: Window,
  app: HTMLElement,
): Promise<void> {
  const host = doc.createElement("div");
  const root = host.attachShadow({ mode: "open" });
  const authored = doc.createElement("style");
  authored.textContent = ".maieutics-output.vp-doc { font-size: 16px; line-height: 1.75; }" +
    " .authored-btn { background-color: rgb(12, 34, 56); color: rgb(250, 250, 250); }" +
    " .title { font-size: 42px; }" +
    " code[data-v-test] { padding: 0; background-color: rgb(1, 2, 3); }" +
    " a.custom-link { color: rgb(200, 10, 20); }" +
    " :where(.maieutics-output) .code-copy { padding: 4px 10px; font-size: 12px; }";
  const wrapper = doc.createElement("div");
  wrapper.className = "maieutics-output vp-doc";
  wrapper.innerHTML = `<h2 class="title">Custom Title</h2>` +
    `<p><code data-v-test>raw</code> <a class="custom-link" href="#x">link</a></p>` +
    `<button type="button" class="plain-btn">Action</button>` +
    `<button type="submit" class="submit-btn">Submit</button>` +
    `<button type="button" class="authored-btn">Custom</button>` +
    `<button type="button" class="hidden-btn" hidden>Hidden</button>` +
    `<button type="button" class="code-copy">Copy</button>` +
    `<input type="text" class="text-input" value="hello">` +
    `<select class="select-input"><option>One</option></select>` +
    `<textarea class="area-input">note</textarea>` +
    `<details class="note-details"><summary>More</summary><p>Detail</p></details>` +
    `<kbd class="keycap">Ctrl</kbd><kbd class="hidden-kbd" hidden>Alt</kbd><mark class="highlight">Hit</mark>` +
    `<table class="hidden-table" hidden><tr><td>Cell</td></tr></table>` +
    `<div data-render-retry="true"><span>Offline</span><button type="button" class="retry-btn">Retry</button></div>`;
  const sheet = doc.createElement("link");
  sheet.rel = "stylesheet";
  sheet.href = "/output.css";
  const loaded = new Promise<void>((resolve, reject) => {
    sheet.onload = () => resolve();
    sheet.onerror = () => reject(new Error("Could not load VS Code output stylesheet"));
  });
  // Presenter shadow roots attach the host stylesheet before component CSS.
  root.append(sheet, authored, wrapper);
  const previousVars = [
    ["--vscode-button-secondaryBackground", "rgb(45, 55, 65)"],
    ["--vscode-button-secondaryForeground", "rgb(235, 240, 245)"],
    ["--vscode-button-background", "rgb(14, 99, 156)"],
    ["--vscode-button-foreground", "rgb(255, 255, 255)"],
    ["--vscode-input-background", "rgb(30, 34, 38)"],
    ["--vscode-dropdown-background", "rgb(36, 40, 44)"],
    ["--vscode-keybindingLabel-background", "rgb(52, 56, 60)"],
    ["--vscode-editor-findMatchHighlightBackground", "rgb(90, 72, 20)"],
    ["--vscode-contrastBorder", "rgb(111, 195, 223)"],
  ] as const;
  for (const [name, value] of previousVars) doc.documentElement.style.setProperty(name, value);
  app.append(host);
  try {
    await loaded;
    await frame();
    const plain = requireElement<HTMLButtonElement>(root, ".plain-btn");
    const submit = requireElement<HTMLButtonElement>(root, ".submit-btn");
    const custom = requireElement<HTMLButtonElement>(root, ".authored-btn");
    const hiddenBtn = requireElement<HTMLButtonElement>(root, ".hidden-btn");
    const hiddenKbd = requireElement<HTMLElement>(root, ".hidden-kbd");
    const hiddenTable = requireElement<HTMLElement>(root, ".hidden-table");
    const customHeading = requireElement<HTMLElement>(root, "h2.title");
    const customCode = requireElement<HTMLElement>(root, "code[data-v-test]");
    const customLink = requireElement<HTMLElement>(root, "a.custom-link");
    const copy = requireElement<HTMLButtonElement>(root, ".code-copy");
    const input = requireElement<HTMLInputElement>(root, ".text-input");
    const select = requireElement<HTMLSelectElement>(root, ".select-input");
    const textarea = requireElement<HTMLTextAreaElement>(root, ".area-input");
    const summary = requireElement<HTMLElement>(root, ".note-details > summary");
    const kbd = requireElement<HTMLElement>(root, ".keycap");
    const mark = requireElement<HTMLElement>(root, ".highlight");
    const retryBar = requireElement<HTMLElement>(root, "[data-render-retry]");
    assertEquals(viewport.getComputedStyle(plain).backgroundColor, "rgb(45, 55, 65)");
    assertEquals(viewport.getComputedStyle(plain).color, "rgb(235, 240, 245)");
    assertEquals(viewport.getComputedStyle(plain).borderRadius, "2px");
    assertEquals(viewport.getComputedStyle(plain).cursor, "pointer");
    assertEquals(viewport.getComputedStyle(submit).backgroundColor, "rgb(14, 99, 156)");
    assertEquals(viewport.getComputedStyle(submit).color, "rgb(255, 255, 255)");
    assertEquals(
      viewport.getComputedStyle(custom).backgroundColor,
      "rgb(12, 34, 56)",
      "Authored component button styles must override layered output defaults",
    );
    assertEquals(
      viewport.getComputedStyle(wrapper).fontSize,
      "13px",
      "VitePress document root must follow host body font size even against unlayered SSR CSS",
    );
    assertEquals(
      viewport.getComputedStyle(customHeading).fontSize,
      "42px",
      "Presenter class selector on h2 must override layered host typography",
    );
    assertEquals(
      viewport.getComputedStyle(customCode).paddingLeft,
      "0px",
      "Presenter scoped code padding must override layered host inline-code padding",
    );
    assertEquals(
      viewport.getComputedStyle(customCode).backgroundColor,
      "rgb(1, 2, 3)",
      "Presenter scoped code background must override layered VS Code code surface",
    );
    assertEquals(
      viewport.getComputedStyle(customLink).color,
      "rgb(200, 10, 20)",
      "Presenter link color must override layered VS Code link color",
    );
    for (
      const [label, hiddenEl] of [
        ["button", hiddenBtn],
        ["kbd", hiddenKbd],
        ["table", hiddenTable],
      ] as const
    ) {
      assertEquals(
        viewport.getComputedStyle(hiddenEl).display,
        "none",
        `Hidden ${label} must not be unhidden by output defaults`,
      );
      const rect = hiddenEl.getBoundingClientRect();
      assert(
        rect.width === 0 && rect.height === 0,
        `Hidden ${label} must occupy zero layout box`,
      );
    }
    assert(
      viewport.getComputedStyle(copy).minBlockSize === "0px" ||
        viewport.getComputedStyle(copy).minBlockSize === "auto",
      "Code copy button must not inherit generic button min-block-size",
    );
    assertEquals(viewport.getComputedStyle(input).backgroundColor, "rgb(30, 34, 38)");
    assertEquals(viewport.getComputedStyle(select).backgroundColor, "rgb(36, 40, 44)");
    assertEquals(viewport.getComputedStyle(textarea).backgroundColor, "rgb(30, 34, 38)");
    assertEquals(viewport.getComputedStyle(summary).cursor, "pointer");
    assertEquals(viewport.getComputedStyle(kbd).backgroundColor, "rgb(52, 56, 60)");
    assertEquals(viewport.getComputedStyle(mark).backgroundColor, "rgb(90, 72, 20)");
    assertEquals(viewport.getComputedStyle(retryBar).display, "flex");

    app.dataset.conversationActive = "false";
    await frame();
    assert(
      parseFloat(viewport.getComputedStyle(plain).opacity) < 1,
      "Shadow DOM button did not dim when editor became inactive",
    );
    plain.focus();
    await frame();
    assertEquals(parseFloat(viewport.getComputedStyle(plain).opacity), 1);
    plain.blur();
    app.dataset.conversationActive = "true";

    doc.body.classList.add("vscode-high-contrast");
    await frame();
    assertEquals(
      viewport.getComputedStyle(plain).borderTopColor,
      "rgb(111, 195, 223)",
      "High-contrast theme did not apply contrast border to Shadow DOM controls",
    );
    doc.body.classList.remove("vscode-high-contrast");
    await frame();
  } finally {
    for (const [name] of previousVars) doc.documentElement.style.removeProperty(name);
    host.remove();
  }
}

async function assertInactiveControlStyling(
  doc: Document,
  viewport: Window,
  app: HTMLElement,
  button: HTMLButtonElement,
): Promise<void> {
  const content = doc.querySelector(".mui-text") ?? requireElement(doc, "#status");
  const contentColor = viewport.getComputedStyle(content).color;
  const activeOpacity = parseFloat(viewport.getComputedStyle(button).opacity);
  app.dataset.conversationActive = "false";
  await frame();
  assert(
    parseFloat(viewport.getComputedStyle(button).opacity) < activeOpacity,
    "Inactive conversation controls were not dimmed",
  );
  assert(
    viewport.getComputedStyle(content).color === contentColor,
    "Inactive conversation styling changed message content",
  );
  button.focus();
  await frame();
  assert(button.matches(":focus-visible"), "Inactive control did not expose keyboard focus");
  assert(
    parseFloat(viewport.getComputedStyle(button).opacity) === 1,
    "Focused inactive control did not restore emphasis",
  );
  button.blur();
  app.dataset.conversationActive = "true";
  await frame();
}

async function checkConversationApp(): Promise<string[]> {
  const iframe = document.createElement("iframe");
  iframe.style.cssText = "width:360px;height:620px;border:0;display:block";
  const owner = new AbortController();
  try {
    await new Promise<void>((resolve, reject) => {
      const deadline = setTimeout(
        () => reject(new Error("Conversation app picker fixture did not mount")),
        5_000,
      );
      owner.signal.addEventListener("abort", () => clearTimeout(deadline), { once: true });
      globalThis.addEventListener("message", (event) => {
        if (event.source !== iframe.contentWindow || event.origin !== location.origin) return;
        if (event.data?.appReady === true) {
          clearTimeout(deadline);
          resolve();
        } else if (typeof event.data?.appError === "string") {
          reject(new Error(event.data.appError));
        }
      }, { signal: owner.signal });
      iframe.src = "/app";
      document.body.append(iframe);
    });
    const doc = iframe.contentDocument;
    const viewport = iframe.contentWindow;
    assert(doc && viewport);
    const fixture = (viewport as unknown as { __maieuticsAppFixture: ConversationAppFixture })
      .__maieuticsAppFixture;
    assert(fixture, "Conversation app fixture handle is missing");
    assertEquals(fixture.draft(), "keep draft");
    assertEquals(fixture.contextLabels().join(","), "existing,notes.txt");
    const profile = doc.querySelector<HTMLButtonElement>("#profile");
    assert(
      profile,
      `Missing #profile: errors=${JSON.stringify(fixture.errors)} html=${
        doc.body.innerHTML.slice(0, 900)
      }`,
    );
    const editor = requireElement<HTMLTextAreaElement>(doc, ".mui-editor");
    profile.click();
    await frame();
    await frame();
    let picker = doc.querySelectorAll(".mui-option-picker");
    assert(
      picker.length === 1,
      `Composer profile button did not open exactly one local list: count=${picker.length} calls=${
        JSON.stringify(fixture.calls)
      } errors=${JSON.stringify(fixture.errors)} html=${doc.body.innerHTML.slice(0, 900)}`,
    );
    assert(
      picker[0].textContent?.includes("Loading"),
      "Local profile list did not open while discovery was pending",
    );
    profile.click();
    await frame();
    assert(
      doc.querySelectorAll(".mui-option-picker").length === 1,
      "Repeated profile activation opened a duplicate local list",
    );
    fixture.resolveProfiles({
      status: "ready",
      operationId: "profile-op",
      currentLabel: "Model A",
      choices: [
        { token: "p1", kind: "profile", label: "Model A", current: true },
        { token: "p2", kind: "profile", label: "Model B", description: "provider" },
      ],
    });
    await frame();
    await frame();
    picker = doc.querySelectorAll(".mui-option-picker");
    assert(
      picker.length === 1 && picker[0].textContent?.includes("Current: Model A"),
      "Local profile list did not show the current profile",
    );
    const search = requireElement<HTMLInputElement>(
      picker[0],
      'input[type="search"]',
    );
    assertEquals(doc.activeElement, search);
    search.value = "Model B";
    search.dispatchEvent(new Event("input", { bubbles: true }));
    await frame();
    const options = [...doc.querySelectorAll<HTMLButtonElement>(
      '.mui-option-picker [role="option"]',
    )];
    assert(
      options.length === 1 && options[0].textContent?.includes("Model B"),
      "Local profile search did not filter the choices",
    );
    search.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }));
    await frame();
    await frame();
    assert(!doc.querySelector(".mui-option-picker"), "Profile selection did not close the list");
    assertEquals(
      fixture.calls.find((call) => call.method === "selectProfile")?.args?.join(","),
      "profile-op,p2",
    );
    assertEquals(fixture.state.profileText, "Model B");
    assertEquals(editor.value, "keep draft");
    assertEquals(fixture.draft(), "keep draft");
    assertEquals(fixture.contextLabels().join(","), "existing,notes.txt");

    profile.click();
    await frame();
    await frame();
    assertEquals(
      fixture.calls.filter((call) => call.method === "profileOptions").length,
      2,
      "Profile discovery did not start a fresh operation",
    );
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();
    assert(!doc.querySelector(".mui-option-picker"), "Escape did not dismiss the profile list");
    assert(doc.activeElement === profile, "Escape did not restore focus to the profile trigger");
    fixture.resolveProfiles({
      status: "ready",
      operationId: "late-profile",
      choices: [{ token: "late", kind: "profile", label: "Late profile" }],
    });
    await frame();
    await frame();
    assert(!doc.querySelector(".mui-option-picker"), "Late profile discovery reopened the list");
    assertEquals(
      fixture.calls.filter((call) => call.method === "selectProfile").length,
      1,
      "Late profile discovery submitted a selection",
    );

    profile.click();
    await frame();
    await frame();
    assert(doc.querySelector(".mui-option-picker"), "profile picker did not reopen");
    fixture.state.pickerDismissSequence++;
    await frame();
    await frame();
    assert(
      !doc.querySelector(".mui-option-picker"),
      "a competing surface did not dismiss the pending inline picker",
    );
    assertEquals(
      fixture.calls.filter((call) => call.method === "selectProfile").length,
      1,
      "dismissing a pending inline picker applied a stale selection",
    );

    const addContext = requireElement<HTMLButtonElement>(doc, ".mui-add-context");
    addContext.click();
    await frame();
    await frame();
    assertEquals(
      fixture.calls.filter((call) => call.method === "contextOptions").length,
      1,
    );
    fixture.resolveContexts({
      status: "ready",
      operationId: "context-op",
      choices: [{ token: "new-skill", kind: "skill", label: "new-skill" }],
    });
    await frame();
    await frame();
    const contextOption = requireElement<HTMLButtonElement>(
      doc,
      '.mui-option-picker [role="option"]',
    );
    contextOption.click();
    contextOption.click();
    await frame();
    await frame();
    assertEquals(
      fixture.calls.filter((call) => call.method === "selectContext").map((call) =>
        call.args?.join(",")
      ).join(";"),
      "context-op,new-skill",
      "Duplicate clicks attached the same context more than once",
    );
    assertEquals(fixture.draft(), "keep draft");
    assertEquals(fixture.contextLabels().join(","), "existing,notes.txt,new-skill");

    addContext.click();
    await frame();
    await frame();
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();
    await frame();
    assert(!doc.querySelector(".mui-option-picker"), "Escape did not dismiss the context list");
    assert(
      doc.activeElement === editor,
      "Closing the context list did not restore composer focus",
    );
    fixture.resolveContexts({
      status: "ready",
      operationId: "late-context",
      choices: [{ token: "late", kind: "skill", label: "late" }],
    });
    await frame();
    await frame();
    assertEquals(fixture.calls.filter((call) => call.method === "selectContext").length, 1);
    assertEquals(fixture.draft(), "keep draft");
    assertEquals(fixture.contextLabels().join(","), "existing,notes.txt,new-skill");

    // Prompt with arguments opens an in-webview popover rather than VS Code's top InputBox.
    addContext.click();
    await frame();
    await frame();
    fixture.resolveContexts({
      status: "ready",
      operationId: "prompt-op",
      choices: [{ token: "prompt-with-args", kind: "prompt", label: "summarize" }],
    });
    await frame();
    await frame();
    requireElement<HTMLButtonElement>(doc, '.mui-option-picker [role="option"]').click();
    await frame();
    await frame();
    const promptPopover = requireElement<HTMLElement>(doc, "#prompt-args-popover");
    const argInput = requireElement<HTMLInputElement>(promptPopover, "input");
    argInput.value = "architecture";
    argInput.dispatchEvent(new Event("input", { bubbles: true }));
    requireElement<HTMLFormElement>(promptPopover, "form").requestSubmit();
    await frame();
    await frame();
    assert(!doc.querySelector("#prompt-args-popover"), "Prompt arguments popover did not close");
    assertEquals(
      fixture.calls.find((call) => call.method === "submitPromptContext")?.args?.join(","),
      "summarize,architecture",
    );

    // Queue button opens an anchored in-webview popover instead of VS Code QuickPick.
    const queueButton = requireElement<HTMLButtonElement>(doc, "#queue");
    queueButton.click();
    await frame();
    await frame();
    const queuePopover = requireElement<HTMLElement>(doc, "#queue-popover");
    assert(
      queuePopover.textContent?.includes("Queued follow-up"),
      "Queue popover did not display waiting items",
    );
    requireElement<HTMLButtonElement>(queuePopover, ".conversation-popover-row button").click();
    await frame();
    await frame();
    assert(
      requireElement<HTMLElement>(doc, "#queue-popover").textContent?.includes("No queued items"),
      "Queue popover did not refresh after removing an item",
    );
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();
    assert(!doc.querySelector("#queue-popover"), "Escape did not dismiss the queue popover");

    // Pending input button opens an anchored in-webview popover instead of VS Code QuickPick.
    const pendingButton = requireElement<HTMLButtonElement>(doc, "#reopen-input");
    pendingButton.click();
    await frame();
    await frame();
    const pendingPopover = requireElement<HTMLElement>(doc, "#pending-input-popover");
    assert(
      pendingPopover.textContent?.includes("Allow tool run"),
      "Pending input popover did not display active approval request",
    );
    requireElement<HTMLButtonElement>(pendingPopover, 'button[type="submit"]').click();
    await frame();
    await frame();
    assert(
      !doc.querySelector("#pending-input-popover"),
      "Pending input popover did not close after answering the last request",
    );
    assertEquals(
      fixture.calls.find((call) => call.method === "answerPendingInput")?.args?.join(","),
      "req-1,accept",
    );
    assert(
      !fixture.calls.some((call) => call.method.startsWith("legacyQuickPick")),
      "Composer buttons fell back to VS Code top QuickPick",
    );

    // Stale queue action cannot close or overwrite a reopened queue popover.
    fixture.setQueueItems([{ id: "q-stale", label: "Stale item" }]);
    const staleQueueGate = fixture.deferNextQueueAction(true);
    queueButton.click();
    await frame();
    await frame();
    requireElement<HTMLButtonElement>(
      doc,
      "#queue-popover .conversation-popover-row button",
    ).click();
    await frame();
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();
    assert(staleQueueGate.aborted(), "Closing queue popover did not abort its in-flight action");
    fixture.setQueueItems([{ id: "q-fresh", label: "Fresh item" }]);
    queueButton.click();
    await frame();
    await frame();
    staleQueueGate.resolve();
    await frame();
    await frame();
    const reopenedQueue = requireElement<HTMLElement>(doc, "#queue-popover");
    assert(
      reopenedQueue.textContent?.includes("Fresh item"),
      "Stale queue action closed or overwrote the reopened queue popover",
    );
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();

    // Pending input popover preserves shared initialValue and ignores stale submit from prior open.
    fixture.setPendingItems([{
      requestId: "req-form",
      kind: "elicitation",
      title: "Multi-field form",
      prompt: "Multi-field form",
      fields: [
        {
          name: "first",
          title: "First",
          type: "string",
          required: true,
          initialValue: "from-quick-input",
        },
        {
          name: "input",
          title: "Input",
          type: "string",
          required: true,
        },
      ],
    }]);
    pendingButton.click();
    await frame();
    await frame();
    const formInputs = [...doc.querySelectorAll<HTMLInputElement>("#pending-input-popover input")];
    assertEquals(
      formInputs[0]?.value,
      "from-quick-input",
      "Pending input popover did not preserve pre-filled field from paused QuickInput",
    );
    // Rapid edits coalesce into a single delta-only elicitation draft (preserving fields named "input").
    const baseDraftCount = fixture.draftSaves.length;
    const firstSaveWait = fixture.waitForDraftSave(baseDraftCount + 1);
    for (const nextValue of ["a", "ab", "abc"]) {
      formInputs[1].value = nextValue;
      formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    }
    await firstSaveWait;
    assertEquals(
      fixture.draftSaves.length,
      baseDraftCount + 1,
      "Rapid keystrokes were not coalesced into a single draft save",
    );
    assertEquals(
      JSON.stringify(fixture.draftSaves.at(-1)),
      JSON.stringify({
        requestId: "req-form",
        draft: { kind: "elicitation", fields: { input: "abc" } },
      }),
      "Draft save did not send a delta-only elicitation update for the field named input",
    );

    // Concurrent edits while one save is in flight wait for single-flight completion and coalesce.
    const inflightDraft = fixture.deferNextDraftSave();
    const secondSaveWait = fixture.waitForDraftSave(baseDraftCount + 2);
    formInputs[1].value = "step-1";
    formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    await inflightDraft.started;
    await secondSaveWait;
    formInputs[1].value = "step-2";
    formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    formInputs[1].value = "step-3";
    formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    await frame();
    assertEquals(
      fixture.maxConcurrentDraftSaves(),
      1,
      "Draft saving exceeded single-flight concurrency",
    );
    assertEquals(
      fixture.draftSaves.length,
      baseDraftCount + 2,
      "Second draft RPC started before the first in-flight save finished",
    );
    const thirdSaveWait = fixture.waitForDraftSave(baseDraftCount + 3);
    inflightDraft.resolve();
    await thirdSaveWait;
    assertEquals(
      JSON.stringify(fixture.draftSaves.at(-1)),
      JSON.stringify({
        requestId: "req-form",
        draft: { kind: "elicitation", fields: { input: "step-3" } },
      }),
      "Edits during an in-flight save were not coalesced into the follow-up delta",
    );

    // Draft save failures are surfaced visibly and preserve the unsaved delta for retry.
    const failedDraft = fixture.deferNextDraftSave();
    const failedSaveWait = fixture.waitForDraftSave(baseDraftCount + 4);
    formInputs[1].value = "unsaved-value";
    formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    await failedDraft.started;
    await failedSaveWait;
    failedDraft.reject(new Error("Too many pending view requests"));
    await frame();
    await frame();
    const draftAlert = requireElement<HTMLElement>(doc, '[data-draft-save-error="true"]');
    assert(
      draftAlert.textContent?.includes("Too many pending view requests"),
      `Draft save failure was not surfaced in the popover: ${draftAlert.textContent}`,
    );
    const retrySaveWait = fixture.waitForDraftSave(baseDraftCount + 5);
    requireElement<HTMLButtonElement>(draftAlert, "button").click();
    await retrySaveWait;
    await frame();
    await frame();
    assertEquals(
      JSON.stringify(fixture.draftSaves.at(-1)),
      JSON.stringify({
        requestId: "req-form",
        draft: { kind: "elicitation", fields: { input: "unsaved-value" } },
      }),
      "Retrying a failed draft save did not resend the preserved delta",
    );
    assertEquals(
      doc.querySelector('[data-draft-save-error="true"]'),
      null,
      "Draft save error alert did not clear after retry succeeded",
    );

    const rejectedAnswer = fixture.deferNextPendingAnswer();
    const failedCloseSave = fixture.deferNextDraftSave();
    formInputs[1].value = "edited-before-submit";
    formInputs[1].dispatchEvent(new Event("input", { bubbles: true }));
    requireElement<HTMLButtonElement>(doc, '#pending-input-popover button[type="submit"]').click();
    rejectedAnswer.reject(new Error("Answer rejected"));
    await frame();
    assert(doc.querySelector('#pending-input-popover [role="alert"]')?.textContent);
    assert(!formInputs[1].disabled, "The failed answer did not remain editable");
    pendingButton.click();
    assertEquals(fixture.draftSaves.length, baseDraftCount + 6, "Rejected answer lost its draft");
    pendingButton.click();
    failedCloseSave.reject(new Error("Draft unavailable"));
    await frame();
    const reopenedFields = doc.querySelectorAll<HTMLInputElement>("#pending-input-popover input");
    assertEquals(reopenedFields[0]?.value, "from-quick-input");
    assertEquals(reopenedFields[1]?.value, "edited-before-submit");
    const retryAfterReopen = fixture.waitForDraftSave(baseDraftCount + 7);
    requireElement<HTMLButtonElement>(doc, '[data-draft-save-error="true"] button').click();
    await retryAfterReopen;
    await frame();
    assertEquals(doc.querySelector('[data-draft-save-error="true"]'), null);
    assertEquals(reopenedFields[1]?.value, "edited-before-submit");

    const stalePendingGate = fixture.deferNextPendingAnswer();
    requireElement<HTMLButtonElement>(doc, '#pending-input-popover button[type="submit"]').click();
    const submitted = stalePendingGate.answer()?.value;
    assertEquals(typeof submitted === "object" && submitted.input, "edited-before-submit");
    await frame();
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();
    assert(
      stalePendingGate.aborted(),
      "Closing pending input popover did not abort its in-flight answer",
    );
    pendingButton.click();
    await frame();
    await frame();
    stalePendingGate.resolve();
    await frame();
    await frame();
    assert(
      doc.querySelector("#pending-input-popover"),
      "Stale pending input answer closed the reopened popover",
    );
    doc.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await frame();

    // Top search-history button and Cmd+F (even from composer focus) open the unified find widget.
    editor.focus();
    editor.dispatchEvent(
      new KeyboardEvent("keydown", { key: "f", metaKey: true, bubbles: true, cancelable: true }),
    );
    await frame();
    await frame();
    const findInput = requireElement<HTMLInputElement>(doc, ".mui-find-input");
    assertEquals(doc.activeElement, findInput, "Cmd+F from composer did not focus find input");
    findInput.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }),
    );
    await frame();
    await frame();
    assert(!doc.querySelector(".mui-find"), "Escape did not close the unified find widget");
    requireElement<HTMLButtonElement>(doc, "#search-history").click();
    await frame();
    await frame();
    assert(
      doc.querySelector(".mui-find-input"),
      "Top search-history button did not open the unified find widget",
    );
    return [
      "composer buttons open one anchored picker, filter models and keep drafts and attachments across changes",
      "late picker discovery and duplicate context clicks cannot change another panel or attach twice",
      "queue, pending input, and prompt arguments stay inside anchored in-webview popovers without VS Code QuickPick",
      "rejected answers retain pending edits across reopening, failed draft saves and retry",
      "top search-history button and Cmd+F from composer open the same unified find widget",
    ];
  } finally {
    owner.abort();
    iframe.remove();
  }
}

export async function runBrowserConformance(): Promise<string[]> {
  const iframe = document.createElement("iframe");
  iframe.style.cssText = "width:320px;height:520px;border:0;display:block";
  const owner = new AbortController();
  try {
    await new Promise<void>((resolve, reject) => {
      const deadline = setTimeout(
        () => reject(new Error("Conversation layout fixture did not mount")),
        5_000,
      );
      owner.signal.addEventListener("abort", () => clearTimeout(deadline), { once: true });
      globalThis.addEventListener("message", (event) => {
        if (event.source !== iframe.contentWindow || event.origin !== location.origin) return;
        if (event.data?.layoutReady === true) {
          clearTimeout(deadline);
          resolve();
        } else if (typeof event.data?.layoutError === "string") {
          reject(new Error(event.data.layoutError));
        }
      }, { signal: owner.signal });
      iframe.src = "/layout";
      document.body.append(iframe);
    });
    const doc = iframe.contentDocument;
    const viewport = iframe.contentWindow;
    assert(doc && viewport);
    const app = requireElement<HTMLElement>(doc, "#app");
    const editor = requireElement<HTMLTextAreaElement>(doc, ".mui-editor");
    const composer = requireElement(doc, "#composer");
    const send = requireElement<HTMLButtonElement>(doc, ".mui-submit");
    const history = requireElement(doc, ".mui-viewport");
    const toolbar = requireElement(doc, ".conversation-toolbar");
    for (const width of [320, 1400]) {
      iframe.style.width = `${width}px`;
      await frame();
      assert(viewport.innerWidth === width, "Fixture did not resize the actual browsing viewport");
      assertContained(app, composer, "Composer");
      assertContained(composer, editor, "Message editor");
      assertContained(composer, send, "Send button");
      const submit = send.getBoundingClientRect();
      assert(
        doc.elementFromPoint(submit.x + submit.width / 2, submit.y + submit.height / 2) === send &&
          !send.disabled,
        "The send button is clipped, covered, or unusable",
      );
      const editorColumn = composer.getBoundingClientRect();
      const controls = toolbar.getBoundingClientRect();
      assert(Math.abs(editorColumn.left - controls.left) < 1, "Toolbar and composer do not align");
      assert(editorColumn.width <= 900, "Wide view has an unbounded message column");
      const historyBox = history.getBoundingClientRect();
      assert(
        historyBox.top >= controls.bottom + 10,
        `History viewport (${historyBox.top}) touches toolbar (${controls.bottom})`,
      );
      const firstRow = doc.querySelector<HTMLElement>("#history .mui-row");
      if (firstRow && width >= 1200) {
        const rowBox = firstRow.getBoundingClientRect();
        assert(
          Math.abs(rowBox.left - controls.left) < 1 && Math.abs(rowBox.right - controls.right) < 1,
          `History rows (${rowBox.left}..${rowBox.right}) do not align with toolbar (${controls.left}..${controls.right})`,
        );
      }
      assert(
        historyBox.height > 0 && historyBox.bottom <= editorColumn.top + 1,
        "History overlaps input",
      );
      assert(
        viewport.getComputedStyle(editor).resize === "none",
        "Editor exposes a manual resize grip",
      );
    }
    editor.focus();
    const form = requireElement(doc, ".mui-composer");
    assert(form.matches(":focus-within"), "Focusing input does not focus its containing form");
    assert(
      viewport.getComputedStyle(editor).outlineStyle === "none",
      "Input focus draws through the footer",
    );
    await assertInactiveControlStyling(
      doc,
      viewport,
      app,
      requireElement<HTMLButtonElement>(doc, ".mui-submit"),
    );
    const submit = requireElement<HTMLButtonElement>(doc, ".mui-submit");
    app.dataset.conversationActive = "false";
    await frame();
    assert(
      parseFloat(viewport.getComputedStyle(submit).opacity) < 1,
      "Inactive composer controls were not dimmed",
    );
    app.dataset.dimInactive = "false";
    await frame();
    assert(
      parseFloat(viewport.getComputedStyle(submit).opacity) === 1,
      "Disabling inactive dimming did not restore full opacity",
    );
    delete app.dataset.dimInactive;
    app.dataset.conversationActive = "true";
    await frame();
    await assertOutputEdgeSpacing();
    await assertOutputElementStyling(doc, viewport, app);
    return [
      "the conversation output stylesheet removes shadow content edge margins",
      "VS Code conversation output styles buttons, inputs, inline semantics, retries, and high-contrast borders without overriding authored component CSS",
      "the conversation shell keeps actual editor and submit control visible at narrow and wide viewport sizes",
      "inactive conversation controls dim without changing message content and restore keyboard emphasis",
      ...await checkConversationApp(),
      ...await runSidebarConformance(),
      ...await runSidebarResultsConformance(),
      ...await runSidebarLineageConformance(),
      ...await runSidebarFullSearchConformance(),
      ...await runSidebarManyScopesConformance(),
      ...await runSidebarShortViewportConformance(),
      ...await runSidebarGroupingConformance(),
      ...await runSingleFilterConformance(),
      ...await runUnsupportedScopeConformance(),
    ];
  } finally {
    owner.abort();
    iframe.remove();
  }
}
