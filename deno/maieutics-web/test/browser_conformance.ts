import { createLocalizer, defaultLocalizer, formatMessage, loadLocale } from "../localize.ts";
import { assert, equal, guarded, waitFor } from "../../maieutics-ui/test/browser_assertions.ts";
import { BrowserApplication } from "../application.ts";
import { BrowserConnection } from "../transport.ts";
import type { RequestModel } from "../contracts.ts";
import { BrowserSession } from "../session.ts";

type Components = typeof import("../mod.ts");
const button = (root: HTMLElement, label: string) => {
  const found = [...root.querySelectorAll<HTMLButtonElement>("button")].find((button) =>
    button.textContent === label
  );
  assert(found, `missing button: ${label}`);
  return found;
};
export async function runBrowserConformance(): Promise<string[]> {
  await loadLocale("zh-CN");
  const passed: string[] = [];
  const page = document.createElement("iframe");
  const loaded = new Promise<void>((resolve) =>
    page.addEventListener("load", () => resolve(), { once: true })
  );
  page.src = "/ui/";
  document.body.append(page);
  try {
    await guarded(loaded, "built Web UI document did not finish loading");
    const loadedDocument = page.contentDocument;
    assert(loadedDocument, "built Web UI document is inaccessible");
    await waitFor(
      () => !!loadedDocument.querySelector(".mweb-authorize"),
      "built Web UI HTML did not load its browser entry",
      loadedDocument,
    );
    const sheets = [...loadedDocument.styleSheets];
    equal(
      sheets.filter((sheet) => sheet.href && sheet.cssRules.length).length,
      2,
      "built Web UI did not load both external stylesheets",
    );
    passed.push("built Web UI loads its application entry and external sheets under /ui/");
  } finally {
    page.remove();
  }
  const components = await import(new URL("/components.js", location.href).href) as Components;
  const theme = document.createElement("section");
  document.body.append(theme);
  const outside = document.createElement("button");
  outside.textContent = "unrelated host";
  document.body.append(outside);
  const outsideColor = getComputedStyle(outside).color;
  const first = document.createElement("div");
  const second = document.createElement("div");
  theme.append(first, second);
  let removed = "";
  const queue = {
    sessionId: "one",
    running: null,
    items: [{ id: "a", text: "first queue item" }],
    capacity: 8,
  };
  const one = components.mountComponent(first, components.QueuePanel, {
    queue,
    onRemove: (id: string) => removed = id,
    onClear() {},
  });
  const two = components.mountComponent(second, components.QueuePanel, {
    queue: { ...queue, sessionId: "two" },
    onRemove() {},
    onClear() {},
  });
  try {
    await waitFor(() => !!first.querySelector("button"), "standalone queue did not mount");
    equal(first.children.length, 1, "independent mount added a binding wrapper");
    theme.style.setProperty("--mui-text", "rgb(17, 51, 85)");
    theme.style.setProperty("--mui-control-radius", "2px");
    equal(
      getComputedStyle(button(first, "移除等待项")).color,
      "rgb(17, 51, 85)",
      "global ancestor theme missed standalone controls",
    );
    equal(
      getComputedStyle(button(second, "移除等待项")).borderRadius,
      "2px",
      "global radius missed another mount",
    );
    equal(
      getComputedStyle(outside).color,
      outsideColor,
      "component styles changed unrelated host controls",
    );
    button(first, "移除等待项").click();
    equal(removed, "a", "queue lost its addressed callback identity");
    one.unmount();
    assert(second.querySelector("button"), "unmounting one region destroyed another");
    passed.push(
      "independent mounts have shallow roots, isolated ownership and one global style configuration",
    );
  } finally {
    one.unmount();
    two.unmount();
    theme.remove();
    outside.remove();
  }

  const localizedRoot = document.createElement("div");
  document.body.append(localizedRoot);
  const localized = components.mountComponent(localizedRoot, components.QueuePanel, {
    model: { queue, onRemove() {}, onClear() {} },
    localize: createLocalizer(() => "en"),
  }, { props: true });
  try {
    await waitFor(
      () => localizedRoot.textContent?.includes("Remove item") === true,
      "standalone locale binding required an application shell",
    );
    passed.push("independent components accept localization without a global application provider");
  } finally {
    localized.unmount();
    localizedRoot.remove();
  }
  const formRoot = document.createElement("div");
  document.body.append(formRoot);
  let answered = "";
  const form = components.mountComponent<RequestModel>(formRoot, components.RequestForm, {
    request: {
      requestId: "request-one",
      kind: "request",
      prompt: "Typed answer",
      schema: {
        type: "object",
        properties: { enabled: { type: "boolean" } },
        required: ["enabled"],
      },
    },
    onAnswer: (_action: string, value: string) => answered = value,
  });
  try {
    await waitFor(() => !!formRoot.querySelector("form"), "independent request form did not mount");
    button(formRoot, "提交回答").click();
    equal(answered, '{"enabled":false}', "unchecked required boolean was omitted instead of false");
    form.update({
      request: {
        requestId: "request-default",
        kind: "request",
        prompt: "Visible defaults",
        schema: {
          type: "object",
          properties: { enabled: { type: "boolean", default: true } },
        },
      },
      onAnswer: (_action: string, value: string) => answered = value,
    });
    await waitFor(
      () => formRoot.querySelector<HTMLInputElement>("input")?.checked === true,
      "displayed checkbox disagrees with its submitted schema default",
    );
    button(formRoot, "提交回答").click();
    equal(answered, '{"enabled":true}', "visible schema default changed during answer submission");
    form.update({
      request: {
        requestId: "request-two",
        kind: "approval",
        allowAlways: false,
        prompt: "Allow process?",
        schema: {
          description: '{"argv":["/bin/tool","argument"],"workingDirectory":"/workspace"}',
        },
      },
      onAnswer: (_action: string, value: string) => answered = value,
    });
    await waitFor(
      () => formRoot.textContent?.includes("Allow process?") === true,
      "request replacement did not update its own binding",
    );
    assert(
      !formRoot.textContent?.includes("始终允许"),
      "single-use process approval offered session consent",
    );
    assert(
      formRoot.textContent?.includes("/workspace"),
      "process approval omitted working directory",
    );
    passed.push(
      "standalone request forms preserve typed false values and single-use approval semantics",
    );
  } finally {
    form.unmount();
    formRoot.remove();
  }

  const root = document.createElement("main");
  document.body.append(root);
  const app = new BrowserApplication(root);
  app.mount();
  try {
    await app.authorize("fixture-grant");
    await waitFor(
      () =>
        root.textContent?.includes("已连接本机内核") === true && !!root.querySelector("textarea"),
      "browser failed to attach real protocol channels",
    );
    const editor = root.querySelector<HTMLTextAreaElement>("textarea");
    assert(editor, "missing independent composer");
    editor.value = "retained upload draft";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    const inputClick = HTMLInputElement.prototype.click;
    HTMLInputElement.prototype.click = function () {
      const files = new DataTransfer();
      files.items.add(new File([new Uint8Array([0, 255, 13])], "binary.dat"));
      this.files = files.files;
      this.dispatchEvent(new Event("change"));
    };
    try {
      button(root, "添加上下文").click();
      await waitFor(
        () => !!root.querySelector(".mui-context-picker"),
        "context picker did not open for the file attachment",
      );
      button(root, "选择文件…").click();
      await waitFor(
        () => root.textContent?.includes("内容超过浏览器读取上限") === true,
        "oversized upload descriptor bypassed bounded JSON reading",
      );
      equal(editor.value, "retained upload draft", "rejected upload descriptor changed the draft");
      const removeFailed = root.querySelector<HTMLButtonElement>(".mui-context button");
      assert(removeFailed, "failed upload did not remain recoverable");
      removeFailed.click();
      passed.push("native binary uploads reject oversized descriptors without changing the draft");
    } finally {
      HTMLInputElement.prototype.click = inputClick;
    }
    HTMLInputElement.prototype.click = function () {
      const files = new DataTransfer();
      files.items.add(
        new File(
          [new TextEncoder().encode("%PDF-1.7\nfixture\n%%EOF\n")],
          "doc.pdf",
          { type: "application/pdf" },
        ),
      );
      this.files = files.files;
      this.dispatchEvent(new Event("change"));
    };
    try {
      button(root, "添加上下文").click();
      await waitFor(
        () => !!root.querySelector(".mui-context-picker"),
        "context picker did not reopen for a PDF attachment",
      );
      button(root, "选择文件…").click();
      await waitFor(
        () =>
          [...root.querySelectorAll(".mui-context li")].some((item) =>
            item.textContent?.includes("doc.pdf")
          ),
        "document-capable browser upload did not accept the PDF attachment",
      );
      root.querySelector<HTMLButtonElement>(".mui-context button")?.click();
      await waitFor(
        () => root.querySelectorAll(".mui-context li").length === 0,
        "PDF attachment could not be removed from the draft",
      );
      passed.push("document-capable browser uploads accept PDF attachments");
    } finally {
      HTMLInputElement.prototype.click = inputClick;
    }
    button(root, "添加上下文").click();
    await waitFor(
      () => !!root.querySelector(".mui-context-picker"),
      "context catalog did not open",
    );
    button(root, "fixture / ask").click();
    await waitFor(
      () => root.querySelectorAll(".mui-context-picker form input").length === 4,
      "prompt argument form did not open",
    );
    const promptForm = root.querySelector<HTMLFormElement>(".mui-context-picker form");
    const promptInputs = [
      ...root.querySelectorAll<HTMLInputElement>(".mui-context-picker form input"),
    ];
    assert(promptForm, "prompt form is missing");
    for (const field of promptInputs) {
      field.value = "x".repeat(16_000);
      field.dispatchEvent(new Event("input", { bubbles: true }));
    }
    promptForm.requestSubmit();
    await waitFor(
      () => !!root.querySelector(".mui-context-picker [role=alert]"),
      "context capacity rejection did not produce a visible error",
    );
    equal(editor.value, "retained upload draft", "context rejection changed the authored message");
    equal(
      root.querySelectorAll(".mui-context li").length,
      0,
      "rejected context was added to the draft",
    );
    for (const field of promptInputs) {
      equal(field.value.length, 16_000, "context rejection erased prompt arguments");
      field.value = "short";
      field.dispatchEvent(new Event("input", { bubbles: true }));
    }
    promptForm.requestSubmit();
    await waitFor(
      () =>
        !root.querySelector(".mui-context-picker") &&
        root.querySelectorAll(".mui-context li").length === 1,
      "corrected prompt could not be added after a capacity rejection",
    );
    root.querySelector<HTMLButtonElement>(".mui-context button")?.click();
    passed.push("context capacity errors stay visible and preserve editable prompt arguments");
    button(root, "添加上下文").click();
    await waitFor(
      () => !!root.querySelector(".mui-context-picker"),
      "context picker did not reopen",
    );
    button(root, "alpha").click();
    await waitFor(
      () => root.querySelector(".mui-context")?.textContent?.includes("alpha") === true,
      "selected Skill did not stay in the draft",
    );
    editor.value = "%m";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => !!root.querySelector(".mui-completions button"),
      "command completion did not appear",
    ).catch(async (error) => {
      throw new Error(
        `${error}; state=${
          JSON.stringify(await (await fetch("/fixture/state")).json())
        }; caret=${editor.selectionStart},${editor.selectionEnd}; text=${editor.value}; notice=${
          root.textContent?.slice(-1000)
        }`,
      );
    });
    button(root, "%model").click();
    await waitFor(
      () => editor.value === "%model",
      "completion ignored the UTF-16 replacement range",
    );
    equal(document.activeElement, editor, "command completion moved focus away from composer");
    editor.value = "%-encoded URLs [example](skill://literal)";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    editor.form?.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    editor.value = "%-encoded newer draft";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.textContent?.includes("运行中") === true,
      "turn admission never published running state",
    );
    equal(editor.value, "%-encoded newer draft", "admission acknowledgement erased newer typing");
    const admitted = await (await fetch("/fixture/state")).json();
    equal(
      admitted.lastInput.text,
      "%-encoded URLs [example](skill://literal)",
      "structured submission rewrote marker-shaped authored text",
    );
    equal(
      admitted.lastInput.context[0].name,
      "alpha",
      "selected Skill was flattened instead of submitted explicitly",
    );
    await fetch("/fixture/provider-notice");
    await waitFor(
      () =>
        root.textContent?.includes(
          "提供方提示：The endpoint rejected the native apply_patch tool.",
        ) ===
          true,
      "provider notice frame did not reach the non-blocking banner",
    );
    assert(
      root.textContent?.includes("运行中") === true,
      "provider notice changed the active run status",
    );
    passed.push("provider notice frames surface as localized non-blocking diagnostics");
    await fetch("/fixture/request");
    await waitFor(
      () => root.textContent?.includes("为交付填写姓名") === true,
      "scoped input failed to reach nonvirtual request region",
    );
    const input = root.querySelector<HTMLInputElement>(".mweb-request input");
    assert(input, "missing schema input");
    input.value = "Ada";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    button(root, "提交回答").click();
    await waitFor(
      () => !root.querySelector(".mweb-request"),
      "server resolution did not close the matching request",
    );
    editor.form?.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await waitFor(
      () => root.textContent?.includes("队列 1") === true,
      "busy submission bypassed explicit server queue",
    );
    button(root, "队列 1").click();
    await waitFor(
      () => root.textContent?.includes("%-encoded newer draft") === true,
      "queue detail failed to recover authoritative item text",
    );
    editor.value = "draft typed while admission waits";
    editor.dispatchEvent(new Event("input", { bubbles: true }));
    await fetch("/fixture/fail-queue");
    await waitFor(
      () => root.textContent?.includes("skill_unknown") === true,
      "queue startup failure disappeared after acknowledgement",
    );
    button(root, "恢复草稿").click();
    await waitFor(
      () => editor.value === "%-encoded newer draft",
      "failed queue admission did not restore authored text and context",
    );
    assert(
      root.querySelector(".mui-context")?.textContent?.includes("alpha"),
      "recovery discarded original Skill selection",
    );
    button(root, "恢复保留的较新草稿").click();
    await waitFor(
      () => editor.value === "draft typed while admission waits",
      "recovery overwrote a %-encoded newer draft",
    );
    editor.form?.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await waitFor(
      () => root.textContent?.includes("队列 1") === true,
      "restored draft could not explicitly re-enter the queue",
    );
    button(root, "移除等待项").click();
    await waitFor(
      () => root.textContent?.includes("队列 0") === true,
      "queue removal failed to refresh server state",
    );
    button(root, "关闭详情").click();
    const anchorClick = HTMLAnchorElement.prototype.click;
    let downloads = 0;
    HTMLAnchorElement.prototype.click = function () {
      if (this.download) downloads++;
    };
    try {
      button(root, "搜索历史").click();
      await waitFor(
        () => !!root.querySelector(".mui-find-input"),
        "top search-history button did not open unified conversation find",
      );
      root.querySelector<HTMLInputElement>(".mui-find-input")?.dispatchEvent(
        new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }),
      );
      await waitFor(
        () => !root.querySelector(".mui-find"),
        "Escape did not close unified conversation find",
      );
      document.dispatchEvent(
        new KeyboardEvent("keydown", { key: "f", metaKey: true, bubbles: true, cancelable: true }),
      );
      await waitFor(
        () => !!root.querySelector(".mui-find-input"),
        "Cmd+F did not open unified conversation find",
      );
      button(root, "导出历史").click();
      await waitFor(
        () => !!root.querySelector(".mweb-history-actions"),
        "history dialog did not open",
      );
      const firstTurn = root.querySelector<HTMLInputElement>(
        '.mweb-history-actions input[type="number"]',
      );
      assert(firstTurn, "missing optional first-turn field");
      firstTurn.value = "2";
      firstTurn.dispatchEvent(new Event("input", { bubbles: true }));
      button(root, "下载 .maieuticsnb").click();
      await waitFor(
        () => root.textContent?.includes("已导出 1 条（durable）历史") === true,
        "first-turn-only export failed or returned the wrong range",
      );
      equal(downloads, 1, "first-turn-only export did not download a portable snapshot");
      button(root, "关闭").click();
    } finally {
      HTMLAnchorElement.prototype.click = anchorClick;
    }
    await fetch("/fixture/disconnect");
    await waitFor(
      () => root.textContent?.includes("连接中断") === true,
      "closed socket did not make run state stale",
    );
    const before = await (await fetch("/fixture/state")).json();
    button(root, "重新连接").click();
    await waitFor(
      () =>
        root.textContent?.includes("已连接本机内核") === true && !!root.querySelector("textarea"),
      "reconnect failed to install fresh projection snapshot",
    );
    equal(
      (await (await fetch("/fixture/state")).json()).turns,
      before.turns,
      "reconnect automatically resubmitted a turn",
    );
    assert(
      root.textContent?.includes("运行中") && button(root, "停止"),
      "fresh active-run snapshot failed to restore addressed run controls after disconnect",
    );
    passed.push(
      "browser application submits once, preserves newer typing, answers scoped requests, queues explicitly and reconnects without replaying actions",
    );
    button(root, "停止").click();
    await waitFor(
      () => root.textContent?.includes("已取消") === true,
      "cancellation terminal frame failed to settle the addressed run",
    );
    equal(
      (await (await fetch("/fixture/state")).json()).stopped,
      "run-1",
      "stop action lost its authoritative run identity after reconnect",
    );
    await fetch("/fixture/uncertain");
    const currentEditor = root.querySelector<HTMLTextAreaElement>("textarea");
    assert(currentEditor, "missing composer after reconnect");
    currentEditor.value = "uncertain input";
    currentEditor.dispatchEvent(new Event("input", { bubbles: true }));
    currentEditor.form?.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await waitFor(
      () => root.textContent?.includes("核对后解除提交保护") === true,
      "uncertain POST did not retain explicit admission protection",
    );
    equal(currentEditor.value, "uncertain input", "uncertain admission discarded its draft");
    assert(
      root.querySelector<HTMLButtonElement>(".mui-submit")?.disabled,
      "uncertain result allowed accidental resubmission",
    );
    const state = await (await fetch("/fixture/state")).json();
    equal(state.turns, 2, "browser admitted duplicate turns");
    equal(state.answers, 1, "browser answered request more than once");
    passed.push("uncertain POST retains draft and blocks automatic or accidental retry");
    // Validate that discovery recovery is origin-pinned even in the same live browser.
    let rejected = false;
    try {
      BrowserConnection.fromDiscovery({
        version: 1,
        url: "http://127.0.0.1:1",
        token: "a".repeat(64),
      }, location.origin);
    } catch {
      rejected = true;
    }
    assert(rejected, "discovery import accepted another process origin");
    const create = button(root, "＋ 新建对话");
    assert(
      getComputedStyle(create).backgroundColor !== "rgba(0, 0, 0, 0)",
      "primary action lost its configured background to session-list styles",
    );
    create.click();
    await waitFor(
      () =>
        root.querySelector("h1")?.textContent === "Second browser session" &&
        !!root.querySelector("textarea"),
      "new session did not open after output-target initialization",
    );
    assert(
      !root.textContent?.includes("humanRequests is required"),
      "output target update omitted the required nullable humanRequests field",
    );
    passed.push(
      "new-session admission uses the actual interaction contract and keeps its primary action visible",
    );
    const commandEditor = root.querySelector<HTMLTextAreaElement>("textarea");
    assert(commandEditor, "missing composer for addressed command");
    commandEditor.value = `%session resume ${"1".repeat(32)}`;
    commandEditor.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector<HTMLButtonElement>(".mui-submit")?.disabled === false,
      "new session did not finish its protocol handshakes before command admission",
    );
    commandEditor.form?.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await waitFor(
      () => root.querySelector("h1")?.textContent === "Browser conformance",
      "command response did not repin the browser to its returned session",
    );
    assert(root.textContent?.includes("command session resumed"), "repinning lost command output");
    equal(
      root.querySelector<HTMLTextAreaElement>("textarea")?.value,
      "uncertain input",
      "command navigation overwrote the addressed session's retained draft",
    );
    passed.push(
      "session-changing commands repin the browser while retaining addressed drafts and command output",
    );
    await app.navigate("/ui/settings");
    await waitFor(
      () => !!root.querySelector(".mweb-settings select"),
      "settings route did not load the addressed session",
    );
    equal(
      root.querySelector(".mweb-compose-area"),
      null,
      "settings page still rendered the conversation composer",
    );
    equal(
      root.querySelector("textarea"),
      null,
      "settings page still rendered a conversation editor",
    );
    const profile = [...root.querySelectorAll<HTMLSelectElement>("select")].find((select) =>
      !!select.querySelector('option[value="alternate"]')
    );
    assert(profile, "profile picker missing");
    profile.value = "alternate";
    profile.dispatchEvent(new Event("change", { bubbles: true }));
    await waitFor(
      () => root.textContent?.includes("模型配置已更新") === true,
      "profile change was not confirmed by authoritative readback",
    );
    const language = root.querySelector<HTMLSelectElement>('select:has(option[value="en"])');
    assert(language, "language preference missing");
    language.value = "en";
    language.dispatchEvent(new Event("change", { bubbles: true }));
    await waitFor(
      () => root.textContent?.includes("Appearance") === true,
      "language preference missed independent regions",
    );
    const motion = root.querySelector<HTMLSelectElement>('select:has(option[value="reduce"])');
    assert(motion, "motion preference missing");
    motion.value = "reduce";
    motion.dispatchEvent(new Event("change", { bubbles: true }));
    await waitFor(
      () => root.dataset.motion === "reduce",
      "motion preference did not reach the shared application root",
    );
    assert(
      root.textContent?.includes("Open in this tab"),
      "session grouping did not share the selected locale",
    );
    assert(
      root.textContent?.includes("Model profile updated for the next run."),
      "the active confirmation was not translated after changing locale",
    );
    await waitFor(
      () =>
        [...root.querySelectorAll<HTMLButtonElement>("button")].some((el) =>
          el.textContent === "Open plugin page" && !el.disabled
        ),
      "management panel did not render approved plugin page trigger",
    );
    const pluginReady = Promise.withResolvers<string>();
    const onPluginReady = (event: MessageEvent) => {
      if (typeof event.data === "string" && event.data.startsWith("plugin-page-ready:")) {
        pluginReady.resolve(event.data);
      }
    };
    globalThis.addEventListener("message", onPluginReady);
    try {
      button(root, "Open plugin page").click();
      await fetch("/fixture/wait-plugin-page-lease");
      equal(
        root.querySelectorAll(".mweb-plugin-page-frame").length,
        0,
        "plugin page iframe mounted before lease active confirmation",
      );
      await fetch("/fixture/activate-plugin-page");
      await waitFor(
        () => root.querySelectorAll(".mweb-plugin-page-frame").length === 1,
        "plugin page host did not mount iframe after active lease confirmation",
      );
      equal(
        root.querySelectorAll(".mweb-plugin-page-frame").length,
        1,
        "duplicate plugin page iframes mounted when recommendations were present",
      );
      const ready = await guarded(
        pluginReady.promise,
        "sandboxed plugin page did not complete MessagePort actor handshake",
      );
      assert(
        ready.startsWith("plugin-page-ready:null:demo-plugin:"),
        `unexpected plugin page handshake payload: ${ready}`,
      );
      await fetch("/fixture/revoke-plugin-page");
      await waitFor(
        () => root.querySelectorAll(".mweb-plugin-page-frame").length === 0,
        "revoking plugin page lease did not immediately destroy the iframe",
      );
    } finally {
      globalThis.removeEventListener("message", onPluginReady);
    }
    passed.push(
      "management panel gates plugin page iframe on verified lease activation, mounts once, completes handshake, and tears down on revocation",
    );
    language.value = "zh-CN";
    language.dispatchEvent(new Event("change", { bubbles: true }));
    await app.navigate(`/ui/sessions/${"1".repeat(32)}`);
    equal(
      root.querySelector<HTMLTextAreaElement>("textarea")?.value,
      "uncertain input",
      "settings navigation discarded the conversation draft",
    );
    passed.push(
      "settings read back session profiles and preserve drafts across locale and motion changes",
    );
    const slowRoute = app.navigate(`/ui/sessions/${"5".repeat(32)}`);
    await fetch("/fixture/route-started");
    await app.navigate("/ui/snapshots/missing-local-snapshot");
    await fetch("/fixture/release-route");
    await slowRoute;
    await waitFor(
      () => root.textContent?.includes("选择本地快照") === true,
      "late session response replaced the newer snapshot route",
    );
    assert(!root.querySelector("textarea"), "stale navigation reintroduced a live composer");
    passed.push(
      "snapshot navigation supersedes an in-flight session route without stale activation",
    );
  } finally {
    await app.dispose();
    root.remove();
  }
  const offlineRoot = document.createElement("main");
  document.body.append(offlineRoot);
  const offline = new BrowserApplication(offlineRoot);
  const click = HTMLInputElement.prototype.click;
  const originalFetch = globalThis.fetch;
  let apiReads = 0;
  globalThis.fetch = (input, init) => {
    const path = input instanceof Request ? input.url : String(input);
    if (new URL(path, location.href).pathname.startsWith("/v1/")) apiReads++;
    return originalFetch(input, init);
  };
  HTMLInputElement.prototype.click = function () {
    const transfer = new DataTransfer();
    transfer.items.add(
      new File(
        [JSON.stringify({
          maieutics: "maieutics-notebook",
          version: 1,
          cells: [{
            kind: "agent",
            text: "portable question",
            output: { text: "portable answer" },
          }],
        })],
        "portable.maieuticsnb",
        { type: "application/json" },
      ),
    );
    this.files = transfer.files;
    this.dispatchEvent(new Event("change"));
  };
  try {
    localStorage.setItem("maieutics.locale", "en");
    offline.mount();
    button(offlineRoot, "Open read-only snapshot").click();
    await waitFor(
      () => offlineRoot.textContent?.includes("portable question") === true,
      "snapshot could not open without kernel authorization",
    );
    await waitFor(
      () =>
        [...offlineRoot.querySelectorAll("*")].some((node) =>
          node.shadowRoot?.textContent?.includes("portable answer")
        ),
      "read-only snapshot lost its passive output",
    );
    equal(
      offlineRoot.querySelector("h1")?.textContent,
      "Read-only · portable.maieuticsnb",
      "offline snapshot lost its localized semantic heading",
    );
    assert(!offlineRoot.querySelector("textarea"), "read-only snapshot exposed a live composer");
    equal(apiReads, 0, "opening a portable snapshot touched live kernel state");
    passed.push("portable snapshots render without authorization, live API reads or a composer");
  } finally {
    HTMLInputElement.prototype.click = click;
    globalThis.fetch = originalFetch;
    localStorage.removeItem("maieutics.locale");
    await offline.dispose();
    offlineRoot.remove();
  }
  for (const stale of [false, true]) {
    const id = (stale ? "4" : "3").repeat(32);
    let onChange = () => {};
    const session = new BrowserSession(
      new BrowserConnection(location.origin, "a".repeat(64)),
      { id, turns: 0, persistenceEnabled: false },
      () => onChange(),
    );
    const until = (predicate: () => boolean, mechanism: string) =>
      guarded(
        new Promise<void>((resolve, reject) => {
          onChange = () => {
            if (session.state.connection === "offline") {
              reject(new Error(formatMessage(defaultLocalizer, session.state.error ?? "")));
            } else if (predicate()) resolve();
          };
          onChange();
        }),
        mechanism,
      );
    session.state.run = { state: "unknown", runId: "offline-root", tools: [] };
    try {
      await session.connect();
      await until(() => session.state.connection === "connected", "replay test did not attach");
      await fetch(stale ? "/fixture/replay-stale" : "/fixture/replay-completed");
      await until(
        () => session.state.info.title === "replay-finished",
        "replay fence did not arrive",
      );
      equal(
        session.state.run.runId,
        stale ? "new-active" : "completed-root",
        "replay selected the wrong root run",
      );
      equal(
        session.state.run.state,
        stale ? "running" : "completed",
        "completed replay left a stale or phantom active root",
      );
      equal(
        session.state.run.children?.length ?? 0,
        stale ? 0 : 1,
        "replay mixed top-level or stale-root events into child reports",
      );
    } finally {
      await session.dispose();
    }
  }
  passed.push(
    "completed root replay settles stale state and never replaces or contaminates a newer active projection",
  );
  for (
    const [digit, status, completedFirst] of [
      ["6", 404, false],
      ["7", 400, false],
      ["8", 503, false],
      ["9", 404, true],
    ] as const
  ) {
    const id = digit.repeat(32);
    let onChange = () => {};
    const session = new BrowserSession(
      new BrowserConnection(location.origin, "a".repeat(64)),
      { id, turns: 0, persistenceEnabled: false },
      () => onChange(),
    );
    const until = (predicate: () => boolean, mechanism: string) =>
      guarded(
        new Promise<void>((resolve) => {
          onChange = () => {
            if (predicate()) resolve();
          };
          onChange();
        }),
        mechanism,
      );
    try {
      await session.connect();
      await until(() => session.state.connection === "connected", "cancel test did not attach");
      const runId = session.state.run.runId;
      const stopping = session.stop();
      if (completedFirst) {
        await until(
          () => session.state.run.state === "completed",
          "terminal event did not precede rejected cancel reply",
        );
        await fetch("/fixture/release-cancel");
      }
      await stopping;
      if (completedFirst) {
        equal(
          session.state.error,
          undefined,
          "late expected cancel rejection left an error banner on a settled run",
        );
      } else {
        assert(session.state.error, "unsettled cancellation failure lost its diagnostic");
      }
      equal(
        session.state.connection,
        status === 503 ? "offline" : "connected",
        "typed cancel rejection tore down a healthy connection or server failure stayed live",
      );
      if (status === 503) {
        equal(
          session.state.run.state,
          "unknown",
          "ambiguous cancellation guessed a terminal state",
        );
      } else {
        equal(
          session.state.run.state,
          completedFirst ? "completed" : status === 400 ? "running" : "unknown",
          "cancel response overwrote a terminal event or left a rejected stop pending",
        );
        equal(session.state.run.runId, runId, "cancel rejection discarded late-event correlation");
        await fetch(`/fixture/cancel-late-events?id=${id}`);
        await until(
          () => session.state.requests.some((item) => item.requestId === "after-cancel"),
          "cancel rejection killed the event pump",
        );
        equal(
          session.state.run.state,
          "completed",
          "late terminal event did not settle rejected cancel",
        );
      }
    } finally {
      await session.dispose();
    }
  }
  passed.push(
    "expected cancel rejections retain live streams and late terminal correlation while ambiguous failures go offline",
  );
  {
    const host = document.createElement("div");
    document.body.append(host);
    const events: string[] = [];
    const mounted = components.mountComponent(host, components.SessionList, {
      sessions: [
        { id: "s1", title: "First session", turns: 2, lastActivityAt: "" },
        { id: "s2", title: "Second session", turns: 4, lastActivityAt: "" },
      ],
      selected: "s1",
      onSelect: (id: string) => events.push(`select:${id}`),
      onCreate: () => events.push("create"),
      onSnapshot: () => events.push("snapshot"),
      onSettings: () => events.push("settings"),
      onRename: (id: string) => events.push(`rename:${id}`),
      onCopyId: (id: string) => events.push(`copy:${id}`),
    });
    try {
      await waitFor(
        () => host.querySelectorAll(".mui-menu-trigger").length === 2,
        "session list did not render row menu triggers",
      );
      const triggers = [...host.querySelectorAll<HTMLButtonElement>(".mui-menu-trigger")];
      triggers[0].click();
      await waitFor(() => host.querySelectorAll('[role="menu"]').length === 1, "menu did not open");
      equal(events.length, 0, "opening row menu selected the session");

      triggers[1].click();
      await waitFor(
        () =>
          host.querySelectorAll('[role="menu"]').length === 1 &&
          triggers[1].getAttribute("aria-expanded") === "true" &&
          triggers[0].getAttribute("aria-expanded") === "false",
        "opening a second row menu did not close the first",
      );
      button(host, "重命名").click();
      await waitFor(
        () => host.querySelectorAll('[role="menu"]').length === 0,
        "choosing a menu item did not close the menu",
      );
      equal(events[0], "rename:s2", "rename menu action targeted the wrong session");

      triggers[1].click();
      await waitFor(
        () => host.querySelectorAll('[role="menu"]').length === 1,
        "menu did not reopen",
      );
      button(host, "复制会话 ID").click();
      await waitFor(
        () => host.querySelectorAll('[role="menu"]').length === 0,
        "copy action did not close the menu",
      );
      equal(events[1], "copy:s2", "copy menu action targeted the wrong session");
      equal(
        document.activeElement,
        triggers[1],
        "choosing copy did not return focus to the trigger",
      );

      triggers[0].click();
      await waitFor(
        () => host.querySelectorAll('[role="menu"]').length === 1,
        "menu did not open for escape",
      );
      document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
      await waitFor(
        () => host.querySelectorAll('[role="menu"]').length === 0,
        "Escape did not close the session action menu",
      );
      equal(document.activeElement, triggers[0], "Escape did not return focus to the trigger");
      passed.push(
        "session list menu button opens per-session actions and manages focus and dismissal",
      );
    } finally {
      mounted.unmount();
      host.remove();
    }
  }
  return passed;
}
