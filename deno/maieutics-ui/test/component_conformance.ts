import { createApp, defineComponent, h } from "vue";
import { type ConversationEntry, ConversationRuntime, PluginSettingsForm } from "../mod.ts";
import type { ToolPresentation } from "../core/types.ts";
import { FixtureConversation } from "../fixtures/conversation.ts";
import {
  abortable,
  assert,
  equal,
  geometryApplied,
  guarded,
  waitFor,
} from "./browser_assertions.ts";

type Artifact = Pick<
  typeof import("../mod.ts"),
  "mountConversation" | "mountConversationHistory" | "mountConversationComposer"
>;

/** Exercise the public DOM/CSS contract through the separately bundled mounts. */
export async function runComponentConformance(artifact: Artifact): Promise<string[]> {
  const passed: string[] = [];
  const source = new FixtureConversation("themes", 10);
  const runtime = new ConversationRuntime(source.sessionId, source);
  await runtime.loadPage();
  const themeRoot = document.createElement("div");
  themeRoot.className = "test-mui-theme";
  themeRoot.style.cssText = "display:grid;grid-template-columns:1fr 1fr;gap:16px";
  const outside = document.createElement("button");
  outside.textContent = "Host control";
  const isolated = document.createElement("div");
  const reference = document.createElement("button");
  reference.textContent = "Host control";
  isolated.attachShadow({ mode: "open" }).append(reference);
  document.body.append(outside, isolated, themeRoot);
  const sheet = document.createElement("style");
  sheet.textContent = `
    .test-mui-theme[data-theme="night"] {
      --mui-text: rgb(231, 233, 241);
      --mui-surface: rgb(21, 25, 34);
      --mui-editor-surface: rgb(32, 36, 48);
      --mui-accent: rgb(150, 185, 238);
      --mui-accent-text: rgb(20, 30, 45);
      --mui-font-family: monospace;
      --mui-body-font-size: 17px;
      --mui-body-line-height: 1.6;
      --mui-block-inset: 14px;
    }
    .test-mui-theme[data-theme="night"] .mui-submit { border-radius: 0; }
  `;
  document.head.append(sheet);
  const translated: Record<string, string> = {
    "Conversation history": "[history label]",
    "Send a message…": "[editor placeholder]",
  };
  const localize = (message: string) => translated[message] ?? message;
  const panels = [0, 1].map((index) => {
    const submissions: string[] = [];
    const view = runtime.attachView(`theme-${index}`);
    const panel = document.createElement("div");
    const historyRoot = document.createElement("div");
    historyRoot.style.height = "500px";
    const inputRoot = document.createElement("div");
    panel.append(historyRoot, inputRoot);
    themeRoot.append(panel);
    return {
      view,
      historyRoot,
      inputRoot,
      submissions,
      history: artifact.mountConversationHistory(historyRoot, {
        view,
        host: { writeText: () => Promise.resolve() },
        localize: index === 0 ? localize : undefined,
      }),
      input: artifact.mountConversationComposer(inputRoot, {
        view,
        localize: index === 0 ? localize : undefined,
        onSubmit: (submission) => submissions.push(submission.text),
      }),
    };
  });
  try {
    await waitFor(
      () =>
        panels.every(({ historyRoot }) =>
          !!historyRoot.querySelector('[data-entry-id="entry-99"] .mui-text') &&
          geometryApplied(historyRoot)
        ),
      "themed component fixtures did not finish natural row measurement",
    );
    equal(
      panels[0].historyRoot.querySelector(".mui-viewport")?.getAttribute("aria-label"),
      "[history label]",
      "the history ignored the host's accessible label",
    );
    equal(
      panels[0].inputRoot.querySelector("textarea")?.placeholder,
      "[editor placeholder]",
      "the independent composer ignored the host's placeholder",
    );
    equal(
      panels[1].inputRoot.querySelector("textarea")?.placeholder,
      "Send a message…",
      "the host's translation leaked to another mount",
    );
    passed.push("independently mounted components accept scoped host translations");
    for (
      const property of [
        "font",
        "padding",
        "borderRadius",
        "boxSizing",
        "backgroundColor",
        "color",
      ] as const
    ) {
      equal(
        getComputedStyle(outside)[property],
        getComputedStyle(reference)[property],
        `component CSS leaked ${property} into an unrelated host button`,
      );
    }
    passed.push("component CSS leaves unrelated host controls unchanged");
    for (const { historyRoot, inputRoot } of panels) {
      const list = historyRoot.querySelector("ol.mui-history-space");
      assert(list, "history has no semantic ordered list");
      const viewport = historyRoot.querySelector<HTMLElement>(".mui-viewport");
      assert(viewport?.tabIndex === 0, "history scroll region is not keyboard focusable");
      equal(viewport.getAttribute("role"), "region", "history has no named scroll region");
      equal(viewport.getAttribute("aria-live"), "off", "history replay became a live announcement");
      for (const slot of list.querySelectorAll<HTMLElement>(":scope > .mui-slot")) {
        equal(slot.tagName, "LI", "history entry lost list-item semantics");
        const article = slot.firstElementChild;
        assert(
          article && article.matches("article.mui-row.mui-block"),
          "entry has redundant row/article wrappers",
        );
        equal(slot.children.length, 1, "virtual slot has extra presentation wrappers");
        assert(article.querySelector("header > h3"), "message has no semantic heading");
        equal(
          Number(slot.getAttribute("aria-posinset")),
          Number(article.getAttribute("data-ordinal")) + 1,
          "virtual item accessibility position does not match its logical ordinal",
        );
        equal(
          Number(slot.getAttribute("aria-setsize")),
          runtime.projection.total,
          "virtual item accessibility count describes only mounted rows",
        );
      }
      const form = inputRoot.querySelector("form.mui-composer");
      assert(
        form && form.querySelector(":scope > textarea.mui-editor"),
        "input editor has an unnecessary wrapper",
      );
      assert(
        form.querySelector(':scope > button.mui-submit[type="submit"]'),
        "submit control has an unnecessary wrapper",
      );
      assert(!inputRoot.querySelector("style"), "input injected its own stylesheet");
      assert(!historyRoot.querySelector("style"), "history injected its own stylesheet");
      for (const element of historyRoot.querySelectorAll<HTMLElement>("[style]")) {
        for (const property of element.style) {
          assert(
            property.startsWith("--mui-virtual-"),
            `component embedded non-geometric inline style: ${property}`,
          );
        }
      }
    }
    passed.push(
      "semantic history entries and composer controls use a shallow DOM with only dynamic geometry inline",
    );
    const shortcutEditor = panels[0].inputRoot.querySelector<HTMLTextAreaElement>("textarea");
    assert(shortcutEditor, "shortcut fixture has no editor");
    shortcutEditor.value = "快捷键发送";
    shortcutEditor.dispatchEvent(new Event("input", { bubbles: true }));
    shortcutEditor.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }));
    shortcutEditor.dispatchEvent(
      new KeyboardEvent("keydown", {
        key: "Enter",
        ctrlKey: true,
        isComposing: true,
        bubbles: true,
      }),
    );
    equal(panels[0].submissions.length, 0, "newline or IME composition submitted a message");
    shortcutEditor.dispatchEvent(new CompositionEvent("compositionend", { bubbles: true }));
    for (const modifier of ["ctrlKey", "metaKey"]) {
      const confirming = new KeyboardEvent("keydown", {
        key: "Enter",
        [modifier]: true,
        isComposing: false,
        keyCode: 229,
        bubbles: true,
        cancelable: true,
      });
      shortcutEditor.dispatchEvent(confirming);
      assert(!confirming.defaultPrevented, "the shortcut cancelled WebKit's IME confirmation");
    }
    equal(panels[0].submissions.length, 0, "WebKit's post-composition Enter submitted a message");
    for (const modifier of ["ctrlKey", "metaKey"]) {
      shortcutEditor.dispatchEvent(
        new KeyboardEvent("keydown", {
          key: "Enter",
          [modifier]: true,
          bubbles: true,
        }),
      );
    }
    equal(
      panels[0].submissions.join(","),
      "快捷键发送,快捷键发送",
      "send shortcuts lost the captured draft",
    );
    equal(
      panels[0].view.draft,
      "快捷键发送",
      "shortcut cleared a draft before host acknowledgement",
    );
    passed.push(
      "composer send shortcuts preserve newline, WebKit IME confirmation and host-owned draft acknowledgement",
    );
    const editors = panels.map(({ inputRoot }) => {
      const editor = inputRoot.querySelector<HTMLTextAreaElement>(".mui-editor");
      assert(editor, "theme fixture editor missing");
      editor.value = "主题切换期间继续编辑";
      editor.dispatchEvent(new Event("input", { bubbles: true }));
      return editor;
    });
    const editor = editors[0];
    editor.focus();
    editor.setSelectionRange(2, 4);
    const tail = panels[0].historyRoot.querySelector('[data-entry-id="entry-99"]');
    themeRoot.dataset.theme = "night";
    await waitFor(
      () =>
        panels.every(({ historyRoot, inputRoot }) => {
          const history = historyRoot.querySelector(".mui-history");
          const composer = inputRoot.querySelector(".mui-composer");
          return history && composer &&
            getComputedStyle(history).backgroundColor === "rgb(21, 25, 34)" &&
            getComputedStyle(composer).backgroundColor === "rgb(32, 36, 48)" &&
            geometryApplied(historyRoot);
        }),
      "one external theme did not update all history/editor roots and their measured geometry",
    );
    for (const [index, { historyRoot, inputRoot, view }] of panels.entries()) {
      const text = historyRoot.querySelector(".mui-text");
      const submit = inputRoot.querySelector(".mui-submit");
      assert(text && submit, "themed content or submit control missing");
      equal(
        getComputedStyle(text).fontSize,
        "17px",
        "external typography token did not reach message text",
      );
      equal(
        getComputedStyle(submit).backgroundColor,
        "rgb(150, 185, 238)",
        "external accent did not reach the editor",
      );
      equal(
        getComputedStyle(submit).borderRadius,
        "0px",
        "ordinary host CSS could not override the component layer",
      );
      assert(
        inputRoot.querySelector(".mui-editor") === editors[index],
        "theme change remounted the input editor",
      );
      equal(view.draft, "主题切换期间继续编辑", "theme change discarded the caller-owned draft");
    }
    equal(
      panels[0].historyRoot.querySelector('[data-entry-id="entry-99"]'),
      tail,
      "theme change remounted the visible output block",
    );
    assert(document.activeElement === editor, "theme change stole editor focus");
    equal(editor.selectionStart, 2, "theme change moved the editor selection start");
    equal(editor.selectionEnd, 4, "theme change moved the editor selection end");
    sheet.remove();
    await waitFor(
      () =>
        panels.every(({ historyRoot }) => {
          const text = historyRoot.querySelector(".mui-text");
          return text && getComputedStyle(text).fontSize === "13px" && geometryApplied(historyRoot);
        }),
      "removing the one injected theme did not restore default typography and row geometry",
    );
    passed.push(
      "one external stylesheet themes separate views and editors without remounting or losing input",
    );
    const replacementSource = new FixtureConversation("binding-replacement", 10);
    const replacement = new ConversationRuntime(replacementSource.sessionId, replacementSource);
    await replacement.loadPage();
    const reserved = replacement.attachView("old-id");
    reserved.setDraft("reserved sibling draft");
    const combinedRoot = document.createElement("div");
    combinedRoot.style.height = "500px";
    themeRoot.append(combinedRoot);
    let ready = 0;
    const common = {
      host: { writeText: () => Promise.resolve() },
      onReady: () => ready++,
    };
    const combined = artifact.mountConversation(combinedRoot, {
      ...common,
      runtime,
      viewId: "old-id",
    });
    try {
      await waitFor(() => ready === 1, "initial combined view did not initialize");
      combined.update({ ...common, runtime: replacement, viewId: "new-id" });
      await waitFor(
        () => ready === 2 && !!combinedRoot.querySelector('[data-view-id="new-id"]'),
        "runtime/viewId replacement created an intermediate conflicting attachment",
      );
      equal(runtime.statistics.views, 2, "combined replacement retained its previous view");
      equal(
        replacement.statistics.views,
        2,
        "combined replacement did not attach exactly its final view",
      );
      assert(!reserved.signal.aborted, "combined replacement closed a destination sibling");
      equal(
        reserved.draft,
        "reserved sibling draft",
        "combined replacement borrowed a destination sibling's state",
      );
      passed.push(
        "flattened components bind a complete runtime/viewId pair without an intermediate attachment",
      );
    } finally {
      combined.unmount();
      reserved.dispose();
      await replacement.dispose();
      combinedRoot.remove();
    }
  } finally {
    for (const { history, input, view } of panels) {
      input.unmount();
      history.unmount();
      view.dispose();
    }
    await runtime.dispose();
    sheet.remove();
    themeRoot.remove();
    outside.remove();
    isolated.remove();
  }
  const streamingSource = new FixtureConversation("surfaces", 100);
  let failContent = false;
  const streaming = new ConversationRuntime(streamingSource.sessionId, {
    readPage: streamingSource.readPage.bind(streamingSource),
    async readContent(id, revision, signal) {
      if (failContent) throw new Error("injected content failure");
      return {
        ...await streamingSource.readContent(id, revision, signal),
        presentation: { version: 1, kind: "markdown" },
      };
    },
  });
  const stop = streamingSource.subscribe((change) =>
    streaming.apply({
      ...change,
      operations: change.operations.map((operation) => {
        if (operation.type !== "append") return operation;
        const previous = streaming.projection.find(operation.id);
        assert(previous, "stream fixture lost its message");
        return {
          type: "upsert" as const,
          entry: { ...previous, contentRevision: operation.revision },
        };
      }),
    })
  );
  await streaming.loadPage();
  const attachment = streaming.attachView("surface-view");
  attachment.setDraft("keep draft");
  const container = document.createElement("div");
  container.style.height = "500px";
  document.body.append(container);
  const counts = new Map<
    string,
    { mounts: number; draws: number; disposed: number; lastSignal?: AbortSignal }
  >();
  const mounted = artifact.mountConversationHistory(container, {
    view: attachment,
    host: {
      writeText: () => Promise.resolve(),
      mountBlock(element) {
        let id: string | undefined;
        return {
          render(entry, content, signal) {
            if (!id) {
              id = entry.id;
              const count = counts.get(id) ?? { mounts: 0, draws: 0, disposed: 0 };
              count.mounts++;
              counts.set(id, count);
            }
            const count = counts.get(entry.id);
            assert(count, "surface lost its owning entry");
            count.draws++;
            count.lastSignal = signal;
            element.textContent = content.text;
            return Promise.resolve();
          },
          dispose() {
            if (id) {
              const count = counts.get(id);
              if (count) count.disposed++;
            }
          },
        };
      },
    },
  });
  try {
    const id = streamingSource.submit("stream into an existing surface");
    await waitFor(() => (counts.get(id)?.draws ?? 0) === 1, "new rich row did not mount");
    const first = container.querySelector(`[data-entry-id="${id}"] .mui-rendered`);
    const initialSignal = counts.get(id)?.lastSignal;
    streamingSource.append(id, "\nsecond revision");
    await waitFor(
      () => (counts.get(id)?.draws ?? 0) >= 2,
      "stream append lost its presentation descriptor",
    );
    equal(counts.get(id)?.mounts, 1, "a streamed revision remounted its existing surface");
    equal(
      container.querySelector(`[data-entry-id="${id}"] .mui-rendered`),
      first,
      "streaming replaced the surface root",
    );
    assert(initialSignal?.aborted, "a new surface revision did not cancel stale preparation");
    failContent = true;
    streamingSource.append(id, "\nretry revision");
    await waitFor(
      () => !!container.querySelector(`[data-entry-id="${id}"] .mui-error`),
      "failed rich revision hid its retry behind the previous surface",
    );
    equal(
      container.querySelector(`[data-entry-id="${id}"] .mui-rendered`),
      first,
      "a transient read failure discarded the last rendered surface",
    );
    failContent = false;
    const retry = container.querySelector<HTMLButtonElement>(`[data-entry-id="${id}"] .mui-retry`);
    assert(retry, "failed rich revision has no recovery action");
    retry.click();
    await waitFor(
      () =>
        (counts.get(id)?.draws ?? 0) >= 3 &&
        !container.querySelector(`[data-entry-id="${id}"] .mui-error`),
      "retry did not recover the current rich revision",
    );
    const viewport = container.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "surface fixture has no viewport");
    viewport.scrollTop = 0;
    viewport.dispatchEvent(new Event("scroll"));
    await waitFor(
      () => (counts.get(id)?.disposed ?? 0) === 1,
      "virtual row recycling did not dispose its renderer",
    );
    assert(counts.get(id)?.lastSignal?.aborted, "recycled surface retained pending rendering work");
    equal(attachment.draft, "keep draft", "history recycling discarded independent input state");
    passed.push(
      "streamed blocks retain their host surface and virtual recycling disposes its exact rendering scope",
    );
  } finally {
    mounted.unmount();
    attachment.dispose();
    stop();
    await streaming.dispose();
    container.remove();
  }
  await checkPendingPlainRevision(artifact);
  passed.push(
    "an open message keeps its displayed text and revision until the replacement read completes",
  );
  await checkToolGroups(artifact);
  passed.push("adjacent tool calls share a heading and keep independent disclosure across appends");
  await checkToolPresentations(artifact);
  passed.push(
    "tool presenters render native cards, raw JSON and sandboxed components with degraded replay",
  );
  await checkDraftContext(artifact);
  passed.push(
    "context-only submissions share draft revisions, cancel pending uploads and preserve editor focus",
  );
  await checkComposerEnhancements(artifact);
  passed.push(
    "composer supports inline skill/prompt completion, drag-and-drop uploads, and markdown preview",
  );
  await checkHostComposerShortcuts(artifact);
  passed.push("host-owned shortcuts suppress local submission and IME confirmation");
  await checkPluginSettings();
  passed.push(
    "plugin settings use empty password secret controls for write-only fields and preserve required markers",
  );
  return passed;
}

async function checkPluginSettings(): Promise<void> {
  const root = document.createElement("div");
  document.body.append(root);
  let submitted: Record<string, unknown> | undefined;
  const app = createApp(defineComponent({
    setup() {
      return () =>
        h(PluginSettingsForm, {
          schema: {
            type: "object",
            required: ["nested"],
            properties: {
              nested: {
                type: "object",
                required: ["label"],
                properties: {
                  label: { type: "string" },
                  secret: { type: "string", writeOnly: true },
                },
              },
              secretObject: {
                type: "object",
                writeOnly: true,
                properties: { token: { type: "string" } },
              },
              secretJson: { type: "object", writeOnly: true },
              secretEnum: { type: "string", enum: ["one", "two"], writeOnly: true },
              secretBool: { type: "boolean", writeOnly: true },
              secretList: {
                type: "array",
                items: { type: "string", writeOnly: true },
              },
            },
          },
          settings: { nested: { label: "shown" } },
          onSubmit: (settings: Record<string, unknown>) => {
            submitted = settings;
          },
        });
    },
  }));
  app.mount(root);
  try {
    await waitFor(() => !!root.querySelector("form"), "plugin settings form did not mount");
    const passwords = [...root.querySelectorAll<HTMLInputElement>('input[type="password"]')];
    equal(passwords.length, 4, "write-only scalar fields did not use password inputs");
    assert(passwords.every((input) => input.value === ""), "a stored secret value was rendered");
    const secretJson = root.querySelector<HTMLTextAreaElement>("textarea.mui-settings-secret");
    assert(secretJson && secretJson.value === "", "write-only JSON secret did not start empty");
    const nestedLabel = [...root.querySelectorAll(".mui-settings-label")]
      .find((label) => label.textContent?.startsWith("label"));
    assert(nestedLabel?.textContent?.includes("*"), "nested required field lost its marker");
    const clearSecrets = [...root.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent?.includes("Clear stored entries"));
    assert(clearSecrets, "write-only array lacked an explicit clear control");
    clearSecrets.click();
    await waitFor(() => clearSecrets.isConnected === false, "clear stored entries did not apply");
    root.querySelector("form")?.dispatchEvent(
      new Event("submit", { bubbles: true, cancelable: true }),
    );
    await waitFor(() => submitted !== undefined, "plugin settings form did not submit");
    const nested = submitted?.nested as Record<string, unknown> | undefined;
    assert(nested, "nested settings were not submitted");
    assert(Object.keys(nested).join(",") === "label", "nested values changed on submit");
    assert(nested.label === "shown", "nested label changed on submit");
    equal(Object.hasOwn(submitted ?? {}, "secretObject"), false, "write-only object was submitted");
    equal(Object.hasOwn(submitted ?? {}, "secretJson"), false, "write-only JSON was submitted");
    equal(Object.hasOwn(submitted ?? {}, "secretEnum"), false, "write-only enum was submitted");
    equal(Object.hasOwn(submitted ?? {}, "secretBool"), false, "write-only boolean was submitted");
    assert(
      Array.isArray(submitted?.secretList) && submitted.secretList.length === 0,
      "explicit clear of write-only array was not submitted",
    );
  } finally {
    app.unmount();
    root.remove();
  }
}

async function checkDraftContext(artifact: Artifact): Promise<void> {
  const runtime = new ConversationRuntime(
    "draft-context",
    new FixtureConversation("draft-context", 1),
  );
  const view = runtime.attachView("draft-context");
  const root = document.createElement("div");
  document.body.append(root);
  const submissions: import("../mod.ts").ConversationSubmission[] = [];
  const mounted = artifact.mountConversationComposer(root, {
    view,
    onSubmit: (value) => submissions.push(value),
    actions: {
      complete: (text, cursor) =>
        Promise.resolve({
          tokenStart: 0,
          tokenEnd: cursor,
          matches: text.startsWith("/") ? ["%status"] : ["%model"],
        }),
      pickContext: () => {
        view.input.select({ kind: "skill", name: "alpha" });
        return Promise.resolve();
      },
    },
  });
  try {
    await waitFor(() => !!root.querySelector("textarea"), "context composer did not mount");
    const editor = root.querySelector<HTMLTextAreaElement>("textarea");
    const add = root.querySelector<HTMLButtonElement>(".mui-add-context");
    assert(editor && add, "context host action did not mount");
    editor.value = "/st";
    editor.setSelectionRange(3, 3);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-completions button")?.textContent === "%status",
      "slash discovery completion did not appear",
    );
    editor.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await waitFor(
      () => !root.querySelector(".mui-completions"),
      "Escape did not dismiss composer completions",
    );
    editor.value = "";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    add.click();
    await waitFor(
      () => root.querySelector(".mui-context li")?.textContent?.includes("alpha") === true,
      "selection did not reach shared context list",
    );
    root.querySelector("form")?.dispatchEvent(
      new Event("submit", { bubbles: true, cancelable: true }),
    );
    equal(submissions.length, 1, "context-only draft could not submit");
    equal(
      submissions[0].context?.[0].kind,
      "skill",
      "submission flattened explicit context to markers",
    );
    view.setDraft("[literal](skill://absent)");
    view.confirmSubmission(submissions[0].revision);
    equal(view.input.items.length, 1, "old acceptance erased newer context revision");
    const result = Promise.withResolvers<import("../mod.ts").InputContext>();
    const started = Promise.withResolvers<AbortSignal>();
    const task = view.input.upload("pending.bin", (signal) => {
      started.resolve(signal);
      return result.promise;
    });
    const signal = await started.promise;
    await waitFor(
      () => root.querySelector<HTMLButtonElement>(".mui-submit")?.disabled === true,
      "pending upload did not block submission",
    );
    const remove = root.querySelector<HTMLButtonElement>(
      '.mui-context [data-context-state="pending"] button',
    );
    assert(remove, "pending upload cannot be removed");
    remove.click();
    assert(signal.aborted, "removal did not cancel upload ownership");
    result.resolve({ kind: "skill", name: "obsolete" });
    await task;
    await waitFor(
      () => root.querySelectorAll(".mui-context li").length === 1,
      "late upload reinserted removed context",
    );
    equal(root.querySelector("textarea"), editor, "context updates remounted the text editor");
    equal(
      editor.value,
      "[literal](skill://absent)",
      "context operation changed marker-shaped authored text",
    );
    for (const size of [32_001, 64_000]) {
      editor.value = "x".repeat(size);
      editor.dispatchEvent(new Event("input", { bubbles: true }));
      root.querySelector("form")?.requestSubmit();
      await waitFor(
        () =>
          root.querySelector('[role="status"]')?.textContent?.includes("submission exceeds") ===
            true,
        "oversized submission disappeared into the host console",
      );
      equal(submissions.length, 1, "invalid draft reached the host submission path");
      equal(view.draft.length, size, "local rejection discarded the recoverable text");
      equal(view.input.items.length, 1, "local rejection discarded selected context");
    }
    editor.value = "valid after correction";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    root.querySelector("form")?.requestSubmit();
    await waitFor(
      () => !root.querySelector('[role="status"]'),
      "valid retry retained stale rejection",
    );
    equal(submissions.length, 2, "correcting the draft did not permit an explicit retry");
  } finally {
    mounted.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}

async function checkComposerEnhancements(artifact: Artifact): Promise<void> {
  const runtime = new ConversationRuntime(
    "composer-enhancements",
    new FixtureConversation("composer-enhancements", 1),
  );
  const view = runtime.attachView("composer-enhancements");
  const root = document.createElement("div");
  document.body.append(root);
  const uploaded: string[] = [];
  const droppedUris: string[] = [];
  const prompted: string[] = [];
  const rendered: string[] = [];
  const submitted: string[] = [];
  let pendingPrompt: PromiseWithResolvers<boolean> | undefined;
  let allowPromptSelection = false;
  const mounted = artifact.mountConversationComposer(root, {
    view,
    actions: {
      complete: (text, cursor) =>
        Promise.resolve({
          tokenStart: 0,
          tokenEnd: cursor,
          matches: text.startsWith("/") ? ["%status"] : [],
        }),
      loadContextCatalog: () =>
        Promise.resolve({
          skills: [{ name: "review-pr", description: "Review pull requests" }],
          prompts: [
            {
              serverId: "github",
              name: "summarize",
              description: "Summarize changes",
              referencable: true,
              arguments: [],
            },
            {
              serverId: "github",
              name: "issue",
              description: "Draft an issue",
              referencable: true,
              arguments: [{ name: "title", required: true }],
            },
          ],
          templates: [{
            name: "review-pr",
            description: "Review a branch",
            arguments: [{
              name: "base",
              description: "Target branch",
              required: false,
              default: "main",
            }],
          }],
        }),
      selectPrompt: (prompt) => {
        prompted.push(`${prompt.serverId}/${prompt.name}`);
        if (pendingPrompt) return pendingPrompt.promise;
        return Promise.resolve(allowPromptSelection);
      },
      uploadFiles: (files) => {
        uploaded.push(...files.map((file) => file.name));
        return Promise.resolve();
      },
      dropUris: (uris) => {
        droppedUris.push(...uris);
        return Promise.resolve();
      },
      renderPreview: (text, element) => {
        rendered.push(text);
        const shadow = element.shadowRoot ?? element.attachShadow({ mode: "open" });
        shadow.textContent = `rendered:${text}`;
      },
    },
    onSubmit: (submission) => submitted.push(submission.text),
  });
  try {
    await waitFor(() => !!root.querySelector("textarea"), "enhanced composer did not mount");
    const editor = root.querySelector<HTMLTextAreaElement>("textarea");
    const form = root.querySelector<HTMLFormElement>("form");
    assert(editor && form, "composer elements missing");

    editor.value = "please use $rev:Explain this";
    editor.setSelectionRange(15, 15);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelectorAll(".mui-completions button").length === 1,
      "inline skill completion did not appear",
    );
    root.querySelector<HTMLButtonElement>(".mui-completions button")?.click();
    await waitFor(
      () =>
        view.draft === "please use :Explain this" &&
        view.input.items.some((item) => item.label === "review-pr"),
      "selecting an inline skill did not strip trigger and attach skill chip",
    );

    editor.value = "@sum";
    editor.setSelectionRange(4, 4);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelectorAll(".mui-completions button").length === 1,
      "inline prompt completion did not appear",
    );
    root.querySelector<HTMLButtonElement>(".mui-completions button")?.click();
    await waitFor(
      () =>
        view.draft === "" &&
        view.input.items.some((item) => item.label.includes("summarize")),
      "selecting a parameterless prompt did not attach prompt chip",
    );

    const submitButton = root.querySelector<HTMLButtonElement>(".mui-submit");
    assert(submitButton, "composer submit button missing");

    pendingPrompt = Promise.withResolvers<boolean>();
    editor.value = "@iss";
    editor.setSelectionRange(4, 4);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelectorAll(".mui-completions button").length === 1,
      "parameterized prompt completion did not appear",
    );
    root.querySelector<HTMLButtonElement>(".mui-completions button")?.click();
    await waitFor(
      () => prompted.length === 1 && prompted[0] === "github/issue" && submitButton.disabled,
      "selecting a parameterized prompt did not invoke selectPrompt and block submission",
    );
    editor.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Enter", ctrlKey: true, bubbles: true }),
    );
    form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    equal(submitted.length, 0, "submission was allowed while prompt arguments were pending");
    pendingPrompt.resolve(false);
    pendingPrompt = undefined;
    await waitFor(
      () => !submitButton.disabled,
      "submit button stayed disabled after cancelling prompt arguments",
    );
    equal(view.draft, "@iss", "cancelling prompt selection modified the draft");

    allowPromptSelection = true;
    editor.setSelectionRange(4, 4);
    editor.dispatchEvent(new Event("click", { bubbles: true }));
    await waitFor(
      () => root.querySelectorAll(".mui-completions button").length === 1,
      "parameterized prompt completion did not reopen",
    );
    root.querySelector<HTMLButtonElement>(".mui-completions button")?.click();
    await waitFor(
      () => prompted.length === 2 && view.draft === "",
      "confirming prompt selection did not strip the trigger token",
    );

    const itemsBeforeTemplate = view.input.items.length;
    editor.value = "/rev";
    editor.setSelectionRange(4, 4);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () =>
        Array.from(root.querySelectorAll(".mui-completions button")).some((button) =>
          button.querySelector(".mui-completion-label")?.textContent === "/review-pr"
        ),
      "prompt template completion did not appear",
    );
    const templateButton = Array.from(
      root.querySelectorAll<HTMLButtonElement>(".mui-completions button"),
    )
      .find((button) =>
        button.querySelector(".mui-completion-label")?.textContent === "/review-pr"
      );
    assert(templateButton, "prompt template completion button missing");
    templateButton.click();
    await waitFor(
      () => !!root.querySelector(".mui-template-picker input"),
      "selecting a prompt template did not open the argument picker",
    );
    equal(view.draft, "/rev", "opening the template picker mutated the draft");
    equal(
      document.activeElement,
      root.querySelector(".mui-template-picker input"),
      "opening the template picker did not focus its first argument",
    );
    const cancelTemplate = root.querySelector<HTMLButtonElement>(
      ".mui-template-picker-actions .mui-button:not(.mui-primary)",
    );
    assert(cancelTemplate, "prompt template cancel button missing");
    cancelTemplate.click();
    await waitFor(
      () => !root.querySelector(".mui-template-picker"),
      "cancelling the template picker did not close it",
    );
    equal(view.draft, "/rev", "cancelling the template picker mutated the draft");

    editor.value = "/rev";
    editor.setSelectionRange(4, 4);
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () =>
        Array.from(root.querySelectorAll(".mui-completions button")).some((button) =>
          button.querySelector(".mui-completion-label")?.textContent === "/review-pr"
        ),
      "prompt template completion did not reopen",
    );
    Array.from(root.querySelectorAll<HTMLButtonElement>(".mui-completions button"))
      .find((button) => button.querySelector(".mui-completion-label")?.textContent === "/review-pr")
      ?.click();
    await waitFor(
      () => !!root.querySelector(".mui-template-picker input"),
      "reopening the argument picker failed",
    );
    const templateArgument = root.querySelector<HTMLInputElement>(".mui-template-picker input");
    assert(templateArgument, "prompt template argument input missing");
    equal(templateArgument.value, "main", "prompt template default argument was not prefilled");
    templateArgument.value = "release";
    templateArgument.dispatchEvent(new Event("input", { bubbles: true }));
    const insertTemplate = root.querySelector<HTMLButtonElement>(
      ".mui-template-picker-actions .mui-primary",
    );
    assert(insertTemplate, "prompt template insert button missing");
    templateArgument.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }),
    );
    await waitFor(
      () => view.draft === "/review-pr base=release ",
      "confirming template arguments did not insert the slash invocation",
    );
    equal(submitted.length, 0, "confirming template arguments submitted the composer");
    equal(
      view.input.items.length,
      itemsBeforeTemplate,
      "a prompt template was selected as a structured prompt context",
    );

    const fileTransfer = new DataTransfer();
    fileTransfer.items.add(new File(["hello"], "notes.txt", { type: "text/plain" }));
    form.dispatchEvent(
      new DragEvent("drop", { bubbles: true, cancelable: true, dataTransfer: fileTransfer }),
    );
    await waitFor(() => uploaded[0] === "notes.txt", "dropping a file did not call uploadFiles");

    const uriTransfer = new DataTransfer();
    uriTransfer.setData("text/uri-list", "file:///workspace/README.md\n");
    form.dispatchEvent(
      new DragEvent("drop", { bubbles: true, cancelable: true, dataTransfer: uriTransfer }),
    );
    await waitFor(
      () => droppedUris[0] === "file:///workspace/README.md",
      "dropping a URI list did not call dropUris",
    );

    editor.value = "**Bold preview**";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    const previewButton = root.querySelector<HTMLButtonElement>(".mui-composer-preview-toggle");
    assert(previewButton, "preview toggle button missing");
    await waitFor(
      () => !previewButton.disabled,
      "preview button stayed disabled for non-empty draft",
    );
    previewButton.click();
    await waitFor(
      () =>
        rendered.at(-1) === "**Bold preview**" &&
        root.querySelector(".mui-composer-preview-body")?.shadowRoot?.textContent ===
          "rendered:**Bold preview**",
      "composer preview did not render markdown into shadow root",
    );
    equal(root.querySelector("textarea"), editor, "entering preview remounted the text editor");
    previewButton.click();
    await waitFor(
      () => !root.querySelector(".mui-composer-preview") && document.activeElement === editor,
      "leaving preview did not restore focus to the editor",
    );
  } finally {
    mounted.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}

async function checkHostComposerShortcuts(artifact: Artifact): Promise<void> {
  const runtime = new ConversationRuntime(
    "host-composer-shortcuts",
    new FixtureConversation("host-composer-shortcuts", 1),
  );
  const view = runtime.attachView("host-composer-shortcuts");
  const root = document.createElement("div");
  document.body.append(root);
  const submitted: string[] = [];
  const states: import("../mod.ts").ComposerState[] = [];
  const paint = () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
  const mounted = artifact.mountConversationComposer(root, {
    view,
    hostShortcuts: true,
    actions: { stateChanged: (state) => states.push(state) },
    onSubmit: (submission) => submitted.push(submission.text),
  });
  try {
    await waitFor(() => !!root.querySelector("textarea"), "host-shortcut composer did not mount");
    const editor = root.querySelector<HTMLTextAreaElement>("textarea");
    const form = root.querySelector<HTMLFormElement>("form");
    const submit = root.querySelector<HTMLButtonElement>(".mui-submit");
    assert(editor && form && submit, "host-shortcut composer elements missing");
    equal(
      root.querySelector(".mui-composer-hint"),
      null,
      "the host-owned shortcut still rendered the browser hint",
    );
    await paint();
    equal(states.at(-1)?.focused, false, "the composer did not report initial focus");
    equal(states.at(-1)?.canSubmit, false, "the composer did not report initial availability");
    editor.value = "host shortcut draft";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await paint();
    equal(states.at(-1)?.canSubmit, true, "the composer did not report a submittable draft");
    equal(states.at(-1)?.hasDraft, true, "the composer did not report its draft");
    editor.focus();
    await paint();
    equal(states.at(-1)?.focused, true, "composer focus was not reported");
    editor.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Enter", ctrlKey: true, bubbles: true }),
    );
    equal(submitted.length, 0, "a host-owned shortcut still submitted inside the component");

    editor.dispatchEvent(new CompositionEvent("compositionstart", { bubbles: true }));
    await paint();
    equal(states.at(-1)?.composing, true, "composition was not reported");
    equal(states.at(-1)?.canSubmit, false, "composition did not disable submission");
    form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    equal(submitted.length, 0, "submission ran while composing");
    editor.dispatchEvent(new CompositionEvent("compositionend", { bubbles: true }));
    form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    equal(submitted.length, 0, "IME-confirming Enter submitted the draft");
    await paint();
    await paint();
    equal(states.at(-1)?.composing, false, "composition completion was not reported");
    equal(states.at(-1)?.canSubmit, true, "composition completion did not restore submission");
    submit.click();
    await waitFor(() => submitted.length === 1, "the submit control did not submit once");
  } finally {
    mounted.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}

async function checkToolPresentations(artifact: Artifact): Promise<void> {
  const presentation: ToolPresentation = {
    version: 1,
    summary: "Trace card",
    badge: { label: "ok", tone: "success" },
    blocks: [
      { kind: "markdown", text: "**important**" },
      { kind: "keyValue", items: [{ key: "path", value: "a.ts" }] },
      { kind: "table", columns: ["name", "value"], rows: [["rows", "2"]] },
      { kind: "diff", path: "a.ts", unified: "@@ -1 +1 @@\n-old\n+new" },
      { kind: "code", language: "json", code: '{"ok":true}' },
    ],
    component: { presenter: "trace-card", props: { title: "Hello" }, commId: "comm-1" },
    pluginId: "demo",
    maxHeightPx: 320,
  };
  const entry: ConversationEntry = {
    id: "presentation-tool",
    ordinal: 0,
    interactionId: "turn-1",
    kind: "tool",
    contentRevision: "0",
    preview: "Trace card",
    state: "sealed",
    presentation,
  };
  const tool = {
    callId: "call-1",
    tool: "analyze_trace",
    status: "ok",
    arguments: { path: "a.ts" },
    result: { status: "ok", value: { ok: true } },
    presentation,
  };
  const runtime = new ConversationRuntime("presentation", {
    readPage: () =>
      Promise.resolve({
        sessionId: "presentation",
        epoch: "presentation",
        revision: "0",
        total: 1,
        entries: [entry],
      }),
    readContent: (_id, revision) =>
      Promise.resolve({
        entryId: entry.id,
        revision,
        text: entry.preview,
        presentation: { version: 1, kind: "tool", value: tool },
      }),
  });
  await runtime.loadPage();
  const view = runtime.attachView("presentation");
  const mounted: Array<{
    readonly presenter: string;
    readonly pluginId?: string;
    readonly commId?: string;
    readonly props: Readonly<Record<string, unknown>>;
  }> = [];
  const renderedText: string[] = [];
  let disposed = 0;
  const root = document.createElement("div");
  root.style.cssText = "height:500px;width:640px";
  document.body.append(root);
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: {
      writeText: () => Promise.resolve(),
      mountBlock(element) {
        return {
          render(_entry, content) {
            renderedText.push(content.text);
            const paragraph = document.createElement("p");
            paragraph.textContent = content.text;
            element.replaceChildren(paragraph);
            return Promise.resolve();
          },
          dispose() {
            element.replaceChildren();
          },
        };
      },
      mountPresenterComponent(element, component, signal) {
        mounted.push(component);
        const button = document.createElement("button");
        button.textContent = "Run action";
        element.append(button);
        signal.addEventListener("abort", () => button.remove(), { once: true });
        return () => {
          disposed++;
          button.remove();
        };
      },
    },
  });
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="presentation-tool"] .mui-presentation'),
      "native tool presentation row did not load",
    );
    const row = root.querySelector<HTMLElement>('[data-entry-id="presentation-tool"]');
    assert(row, "presentation tool row is missing");
    const expand = row.querySelector<HTMLButtonElement>(".mui-expand");
    assert(expand, "native presentation tool row has no expand toggle");
    equal(
      row.querySelector<HTMLElement>(".mui-presentation")?.style.display,
      "none",
      "collapsed native presentation exposed its body",
    );
    equal(mounted.length, 0, "a collapsed native presentation mounted its component worker");
    expand.click();
    await waitFor(
      () => row.querySelector<HTMLElement>(".mui-presentation")?.style.display !== "none",
      "expanding the native presentation did not reveal its body",
    );
    await waitFor(
      () =>
        !!root.querySelector<HTMLElement>(".mui-presentation-component-isolation")
          ?.shadowRoot?.querySelector("button"),
      "native tool presentation did not mount its component",
    );
    await waitFor(
      () => renderedText.includes("**important**"),
      "native tool presentation did not render its markdown block",
    );
    equal(
      row.querySelector(".mui-presentation-summary")?.textContent,
      "Trace card",
      "presentation summary was not used as the tool heading",
    );
    equal(
      row.querySelector(".mui-presentation-badge")?.textContent,
      "ok",
      "presentation badge was not rendered",
    );
    equal(
      row.querySelector<HTMLElement>(".mui-presentation")?.style.getPropertyValue(
        "--mui-output-max-height",
      ),
      "320px",
      "presentation maxHeightPx was not propagated",
    );
    const raw = row.querySelector(".mui-presentation-raw pre")?.textContent ?? "";
    assert(
      raw.includes('"path": "a.ts"') && raw.includes('"ok": true'),
      "raw JSON toggle omitted tool arguments or result",
    );
    equal(mounted[0].presenter, "trace-card", "component presenter identity was lost");
    equal(mounted[0].pluginId, "demo", "component plugin identity was lost");
    equal(mounted[0].commId, "comm-1", "component comm identity was lost");
    equal(mounted[0].props.title, "Hello", "component props were not forwarded");
    assert(
      row.querySelector<HTMLElement>(".mui-presentation-component-isolation")?.shadowRoot
        ?.querySelector("button"),
      "component did not mount inside the Shadow DOM isolation host",
    );
    handle.unmount();
    equal(disposed, 1, "unmounting the row did not dispose the mounted presenter component");

    const degradedRoot = document.createElement("div");
    degradedRoot.style.cssText = "height:500px;width:640px";
    document.body.append(degradedRoot);
    const degraded = artifact.mountConversationHistory(degradedRoot, {
      view,
      host: { writeText: () => Promise.resolve() },
    });
    try {
      await waitFor(
        () =>
          degradedRoot.querySelector(".mui-note")?.textContent ===
            "Interactive view unavailable" &&
          !!degradedRoot.querySelector(".mui-presentation"),
        "degraded presentation did not retain its static card",
      );
      assert(
        degradedRoot.querySelector(".mui-presentation-summary")?.textContent === "Trace card",
        "degraded presentation lost its static summary",
      );
    } finally {
      degraded.unmount();
      degradedRoot.remove();
    }
  } finally {
    if (root.isConnected) handle.unmount();
    root.remove();
    view.dispose();
    await runtime.dispose();
  }
}

async function checkPendingPlainRevision(artifact: Artifact): Promise<void> {
  const id = "streaming";
  const sessionId = "pending-plain-revision";
  const initialText = "Previous lines\n".repeat(80);
  const replacementText = `${initialText}A newly loaded line`;
  const entry: ConversationEntry = {
    id,
    ordinal: 0,
    interactionId: "turn",
    kind: "message",
    contentRevision: "0",
    preview: "Previous lines",
    state: "open",
  };
  const started = Promise.withResolvers<void>();
  const replacement = Promise.withResolvers<string>();
  const runtime = new ConversationRuntime(sessionId, {
    readPage: () =>
      Promise.resolve({ sessionId, epoch: "epoch", revision: "0", total: 1, entries: [entry] }),
    async readContent(entryId, revision, signal) {
      if (revision === "0") return { entryId, revision, text: initialText };
      started.resolve();
      return { entryId, revision, text: await abortable(replacement.promise, signal) };
    },
  });
  await runtime.loadPage();
  const view = runtime.attachView("pending-plain-view");
  const root = document.createElement("div");
  root.style.cssText = "height:500px;width:640px";
  document.body.append(root);
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: { writeText: () => Promise.resolve() },
  });
  try {
    const body = () => root.querySelector<HTMLElement>(".mui-text");
    await waitFor(
      () => body()?.textContent === initialText && geometryApplied(root),
      "initial plain output did not settle",
    );
    const previous = body();
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport && previous, "open message was not rendered in its viewport");
    const extent = viewport.scrollHeight;
    runtime.apply({
      epoch: "epoch",
      baseRevision: "0",
      revision: "1",
      total: 1,
      operations: [{ type: "upsert", entry: { ...entry, contentRevision: "1" } }],
    });
    await guarded(started.promise, "the next revision was not requested");
    await waitFor(
      () => !!root.querySelector('[data-entry-id="streaming"][data-revision="1"]'),
      "the next revision did not reach the row",
    );
    equal(body(), previous, "a pending read discarded the rendered plain text");
    equal(previous.textContent, initialText, "a pending read cleared the prior text");
    equal(previous.dataset.textRevision, "0", "the prior text was labeled with the new revision");
    equal(viewport.scrollHeight, extent, "a pending read collapsed the measured scroll extent");
    replacement.resolve(replacementText);
    await waitFor(
      () => body()?.textContent === replacementText,
      "the completed read did not replace the prior text",
    );
    equal(body()?.dataset.textRevision, "1", "new text did not expose its own revision");
  } finally {
    handle.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}

async function checkToolGroups(artifact: Artifact): Promise<void> {
  const entries: ConversationEntry[] = (["tool", "tool", "message", "tool", "tool"] as const)
    .map((kind, ordinal) => ({
      kind,
      ordinal,
      id: `group-entry-${ordinal}`,
      interactionId: ordinal < 4 ? "first-turn" : "second-turn",
      contentRevision: "0",
      preview: `Entry ${ordinal}`,
      state: "sealed",
    }));
  const runtime = new ConversationRuntime("tool-groups", {
    readPage: () =>
      Promise.resolve({
        sessionId: "tool-groups",
        epoch: "groups",
        revision: "0",
        total: entries.length,
        entries,
      }),
    readContent(id, revision) {
      const entry = entries.find((entry) => entry.id === id);
      return Promise.resolve({
        entryId: id,
        revision,
        text: entry?.preview ?? "",
        presentation: entry?.kind === "tool" ? { version: 1, kind: "tool" } : undefined,
      });
    },
  });
  await runtime.loadPage();
  const view = runtime.attachView("tool-groups");
  const root = document.createElement("div");
  root.style.height = "620px";
  document.body.append(root);
  const history = artifact.mountConversationHistory(root, {
    view,
    host: {
      writeText: () => Promise.resolve(),
      mountBlock(element) {
        const details = document.createElement("details");
        const summary = details.appendChild(document.createElement("summary"));
        const body = details.appendChild(document.createElement("p"));
        body.textContent = "Tool result";
        element.append(details);
        return {
          render(entry) {
            summary.textContent = entry.preview;
            return Promise.resolve();
          },
          dispose: () => details.remove(),
        };
      },
    },
  });
  const row = (ordinal: number) => root.querySelector<HTMLElement>(`[data-ordinal="${ordinal}"]`);
  const headingOrdinals = () =>
    [...root.querySelectorAll(".mui-tool h3")].map((heading) =>
      heading.closest("[data-ordinal]")?.getAttribute("data-ordinal")
    ).join(",");
  try {
    await waitFor(
      () => root.querySelectorAll(".mui-tool details").length === 4 && geometryApplied(root),
      "the tool group fixture did not render and measure its calls",
    );
    equal(
      headingOrdinals(),
      "0,3,4",
      "tool headings must follow non-tool and interaction boundaries",
    );
    const first = row(0)?.querySelector("details");
    const firstSummary = first?.querySelector("summary");
    const second = row(1)?.querySelector("details");
    const secondSummary = second?.querySelector("summary");
    assert(
      first && firstSummary && second && secondSummary,
      "each tool call needs its own disclosure",
    );
    const gap = secondSummary.getBoundingClientRect().top -
      firstSummary.getBoundingClientRect().bottom;
    assert(gap >= -1 && gap <= 12, "consecutive tools have excess spacing or overlap");
    secondSummary.click();
    assert(second.open && !first.open, "expanding a tool changed another tool's disclosure");

    const priorTail = row(4);
    const next: ConversationEntry = {
      ...entries[4],
      id: "group-entry-5",
      ordinal: 5,
      state: "open",
    };
    entries.push(next);
    runtime.apply({
      epoch: "groups",
      baseRevision: "0",
      revision: "1",
      total: entries.length,
      operations: [{ type: "upsert", entry: next }],
    });
    await waitFor(
      () => !!row(5)?.querySelector("details") && geometryApplied(root),
      "the appended tool did not settle into its group",
    );
    equal(headingOrdinals(), "0,3,4", "an appended tool duplicated its group's heading");
    assert(row(5)?.querySelector(".mui-writing"), "grouping hid the open call's status");
    equal(row(4), priorTail, "adding a tool remounted the preceding row");
    assert(second.isConnected && second.open, "adding a tool reset the earlier expanded call");
  } finally {
    history.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}
