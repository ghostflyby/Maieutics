import { assert, assertEquals, assertRejects, assertStrictEquals, assertThrows } from "@std/assert";
import { mountPresenterComponent } from "../presenter.ts";
import { safeHtml, sanitizeSvg } from "../sanitize.ts";
import { OutputRenderingBridge } from "../bridge.ts";
import messages from "../locales/en.json" with { type: "json" };

type OutputClient = typeof import("../mod.ts");
type RenderRequest = Extract<import("../mod.ts").OutputMessage, { type: "render" }>;

function element(): HTMLDivElement {
  const node = document.createElement("div");
  document.body.append(node);
  return node;
}

function find<T extends Element>(root: ParentNode, selector: string): T {
  const node = root.querySelector<T>(selector);
  assert(node, `No mounted control matches ${selector}`);
  return node;
}

function formRoot(node: HTMLElement): ShadowRoot {
  assert(node.shadowRoot, "Form did not attach a shadow root");
  return node.shadowRoot;
}

function renderedRoot(container: HTMLElement, selector: string): ShadowRoot {
  for (const element of container.querySelectorAll("*")) {
    if (element.shadowRoot?.querySelector(selector)) return element.shadowRoot;
  }
  throw new Error(`The renderer did not produce ${selector}`);
}

async function assertHostStylesheet(root: ShadowRoot, selector: string): Promise<void> {
  const sheet = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
  if (!sheet.sheet) {
    await new Promise<void>((resolve, reject) => {
      sheet.onload = () => resolve();
      sheet.onerror = () => reject(new Error("The supplied output stylesheet failed to load"));
    });
  }
  assertEquals(getComputedStyle(find(root, selector)).color, "rgb(10, 40, 90)");
}

async function renderedOutput(api: OutputClient): Promise<void> {
  const requests: RenderRequest[] = [];
  const copyLabel = "Test output copy label";
  const renderer = api.createOutputRenderer({
    localize: (message) => message === messages.copyCode ? copyLabel : message,
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  const native = element();
  const template = element();
  const vue = element();
  const reply = async (request: RenderRequest, html: string, component?: object) => {
    await renderer.receive({
      source: "maieutics-output",
      type: "rendered",
      documentId: request.documentId,
      requestId: request.requestId,
      html,
      css: "",
      ...(component ? { vue: component } : {}),
    });
  };
  try {
    const raw = "<script>foreign content</script>";
    const text = `# Native Markdown\n\n| Key | Value |\n| --- | --- |\n| A | B |\n\n${raw}`;
    await renderer.render({ id: "message", kind: "assistant", value: { text } }, native);
    const fallback = renderedRoot(native, "h1");
    assertEquals(find(fallback, "h1").textContent, "Native Markdown");
    assertEquals(find(fallback, "td").textContent, "A");
    await assertHostStylesheet(fallback, "h1");
    assert(!fallback.querySelector("script"), "Markdown created an authored script element");
    assert(fallback.textContent?.includes(raw), "Markdown discarded the literal authored content");
    const markdown = requests.shift();
    assert(markdown);
    assertEquals(markdown.text, text);
    await reply(
      markdown,
      '<div class="code-block"><button class="code-copy" data-code-copy="source"></button>' +
        '<pre class="shiki"><code>SSR response</code></pre></div>',
    );
    const highlighted = renderedRoot(native, ".shiki");
    assertEquals(find(highlighted, "code").textContent, "SSR response");
    const copy = find(highlighted, "button.code-copy");
    assertEquals(copy.textContent, copyLabel, "createOutputRenderer must forward its localizer");
    assertEquals(copy.getAttribute("aria-label"), copyLabel);
    assert(!highlighted.querySelector("h1"), "SSR left the native fallback attached");
    await assertHostStylesheet(highlighted, ".shiki");

    await renderer.render({
      id: "template",
      kind: "template",
      value: { version: 1, source: "{{ value }}", bindings: [] },
    }, template);
    const templateRequest = requests.shift();
    assert(templateRequest?.template, "Data template was sent as ordinary Markdown");
    await reply(templateRequest, '<p class="template-value">Resolved value</p>');
    assertEquals(
      find(renderedRoot(template, ".template-value"), "p").textContent,
      "Resolved value",
    );

    await renderer.render({
      id: "vue",
      kind: "vue",
      value: { version: 1, format: "sfc", source: "<template><button>0</button></template>" },
    }, vue);
    const vueRequest = requests.shift();
    assert(vueRequest?.vue, "Vue output was sent as ordinary Markdown");
    await reply(vueRequest, '<button class="counter">0</button>', {
      version: 1,
      scopeId: `data-v-${vueRequest.documentId}`,
      code:
        'const {h,ref}=Vue;return {setup(){const count=ref(0);return ()=>h("button",{class:"counter",onClick:()=>count.value++},String(count.value))}}',
    });
    const counter = find<HTMLButtonElement>(renderedRoot(vue, ".counter"), ".counter");
    counter.click();
    await api.vueUpdatesComplete();
    assertEquals(counter.textContent, "1", "The rendered Vue component did not hydrate");
  } finally {
    renderer.dispose();
    native.remove();
    template.remove();
    vue.remove();
  }
}

async function streamingRevisions(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  const paint = async (text: string, streaming = true) => {
    await renderer.render({
      id: "stream",
      kind: streaming ? "turn" : "assistant",
      value: { text, streaming },
    }, container);
    const request = requests.pop();
    assert(request && request.text === text, "Rendering did not dispatch the addressed source");
    return request;
  };
  const reply = (request: RenderRequest, result: string, extra = {}) =>
    renderer.receive({
      ...request,
      type: "rendered",
      html: `<p>${result}</p>`,
      css: "",
      renderedSource: request.text,
      ...extra,
    });
  const committed = () => find<HTMLElement>(container, '[data-render-engine="ssr"]');
  const content = (node: HTMLElement) => (node.shadowRoot ?? node).textContent;
  try {
    const first = await paint("Prefix");
    const second = await paint("Prefix grows");
    assert(first.streaming && !first.assistant && !first.vue, "Open streams use passive SSR");
    assertEquals(first.documentId, second.documentId, "Appends retain the document identity");
    assert(first.requestId !== second.requestId, "Appends advance the request identity");
    await reply(first, "First prefix");
    const boundary = committed();
    assert(content(boundary)?.includes("First prefix"), "An append-only ancestor can commit");
    await reply(second, "Second prefix");
    assertStrictEquals(committed(), boundary);
    await reply(first, "Regressed prefix");
    assert(content(boundary)?.includes("Second prefix"), "An older reply regressed the prefix");

    const third = await paint("Prefix grows again");
    const probe = document.documentElement.dataset;
    try {
      await reply(third, "Unsafe preview", {
        vue: {
          version: 1,
          code: 'document.documentElement.dataset.passiveFactoryRan = "yes"; throw Error("probe");',
          scopeId: `data-v-${third.documentId}`,
        },
      });
      assertEquals(probe.passiveFactoryRan, undefined, "A passive stream executed a Vue factory");
      assert(content(boundary)?.includes("Second prefix"), "A passive stream accepted a Vue reply");
    } finally {
      delete probe.passiveFactoryRan;
    }
    await paint("Rewrite");
    await paint("Prefix grows again after rewrite");
    const rewritten = committed();
    const before = content(rewritten);
    await reply(third, "Old epoch");
    assertEquals(content(rewritten), before, "A rewrite invalidates the earlier prefix epoch");

    const sealed = await paint("Sealed answer", false);
    await reply(third, "Late passive preview");
    assert(
      !container.querySelector('[data-render-engine="ssr"]') ||
        !content(committed())?.includes("Late passive preview"),
      "A late passive reply replaced the sealed answer",
    );
    await reply(sealed, "Sealed snapshot");
    assert(content(committed())?.includes("Sealed snapshot"), "The sealed revision did not commit");
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function pendingRender(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  let hold:
    | { entered: PromiseWithResolvers<void>; release: PromiseWithResolvers<void> }
    | undefined;
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
    async renderMarkdown(text, node) {
      const active = hold;
      if (active) {
        hold = undefined;
        active.entered.resolve();
        await active.release.promise;
      }
      node.textContent = text;
    },
  });
  const paint = (text: string) =>
    renderer.render({ id: "replacement", kind: "turn", value: { text } }, container);
  const request = () => {
    const latest = requests.at(-1);
    assert(latest, "No SSR request has been dispatched");
    return latest;
  };
  const reply = (request: RenderRequest, text: string) =>
    renderer.receive({ ...request, type: "rendered", html: `<p>${text}</p>`, css: "" });
  const committed = () => container.querySelector<HTMLElement>('[data-render-engine="ssr"]');
  const gate = () =>
    hold = { entered: Promise.withResolvers<void>(), release: Promise.withResolvers<void>() };
  let release: (() => void) | undefined;
  try {
    await paint("obsolete source");
    const obsolete = request();
    await paint("source");
    await reply(obsolete, "Obsolete response");
    assertEquals(committed(), null, "A stale response replaced the current fallback");
    await reply(request(), "Committed output");
    const boundary = committed();
    assert(boundary, "The initial SSR response did not commit");
    const paragraph = find(boundary.shadowRoot ?? boundary, "p");
    const submitted = requests.length;
    await paint("source");
    assertEquals(requests.length, submitted, "The same source was submitted twice");

    const slow = gate();
    release = () => slow.release.resolve();
    await paint("slow native preparation");
    assertStrictEquals(
      hold,
      slow,
      "Committed SSR should defer native preparation until unavailable",
    );
    const olderPaint = renderer.receive({ ...request(), type: "unavailable" });
    await slow.entered.promise;
    assert(paragraph.isConnected, "Pending native preparation removed committed content");
    await paint("latest source");
    assertStrictEquals(committed(), boundary, "Waiting for SSR replaced the committed boundary");
    const latest = request();
    await renderer.receive({ ...latest, type: "unavailable" });
    assertEquals(committed(), null, "An unavailable replacement retained stale SSR");
    assertEquals(
      find(container, "[data-markdown-index]").firstChild?.textContent,
      "latest source",
      "The newest fallback must be fully prepared before it is revealed",
    );
    await paint("newest source");
    await reply(request(), "Newest output");
    const newest = committed();
    assert(newest, "The replacement SSR response did not commit");
    release();
    await olderPaint;
    assertStrictEquals(committed(), newest, "Late native preparation replaced a newer revision");

    await paint("about to be disposed");
    const disposed = request();
    renderer.disposeOutput("replacement");
    await reply(disposed, "Late disposed result");
    assertStrictEquals(committed(), newest, "Disposal left a live SSR reply handler");
    assert(
      !(newest.shadowRoot ?? newest).textContent?.includes("Late disposed result"),
      "A disposed reply updated the retained boundary",
    );

    const pending = gate();
    release = () => pending.release.resolve();
    const count = requests.length;
    const disposedPaint = paint("disposed during native preparation");
    await pending.entered.promise;
    renderer.disposeOutput("replacement");
    release();
    await disposedPaint;
    assertEquals(requests.length, count, "Disposed preparation still dispatched an SSR request");
  } finally {
    release?.();
    renderer.dispose();
    container.remove();
  }
}

async function failedMarkdownPreparation(api: OutputClient): Promise<void> {
  const container = element();
  const sent: import("../mod.ts").OutputMessage[] = [];
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      sent.push(message);
    },
    renderMarkdown(_text, node) {
      node.attachShadow({ mode: "open" });
      throw new TypeError("private native renderer details");
    },
  });
  try {
    const text = "# Still readable";
    await renderer.render({ id: "native-failure", kind: "turn", value: { text } }, container);
    const request = sent.find((message) => message.type === "render");
    assert(request, "A native fallback failure prevented SSR dispatch");
    await renderer.receive({ ...request, type: "unavailable" });
    const fallback = find<HTMLElement>(container, "[data-markdown-index]");
    assertEquals(
      fallback.shadowRoot?.firstChild?.textContent,
      text,
      "Native failure left the source hidden",
    );
    assert(
      find(fallback.shadowRoot ?? fallback, "[data-render-retry] button"),
      "Failed rendering needs a local retry",
    );
    const applied = sent.findLast((message) => message.type === "applied");
    assertEquals(applied?.native?.error, "TypeError", "The diagnostic must report a category");
    assert(!JSON.stringify(sent).includes("private native renderer details"));
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function snapshotInteractions(api: OutputClient): Promise<void> {
  const container = element();
  let request: RenderRequest | undefined;
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      if (message.type === "render") request = message;
    },
  });
  const paint = async (text: string) => {
    await renderer.render({ id: "toc", kind: "assistant", value: { text } }, container);
    assert(request && request.text === text);
    const { documentId } = request;
    await renderer.receive({
      ...request,
      type: "rendered",
      html: `<a href="#${documentId}-heading">Section</a>
        <details><summary>Section</summary><h2 id="${documentId}-heading" tabindex="-1">Heading</h2></details>
        <fieldset class="vp-code-group"><input type="radio" name="${documentId}-code-group" id="${documentId}-first" checked>
        <label for="${documentId}-first">first.ts</label>
        <input type="radio" name="${documentId}-code-group" id="${documentId}-second">
        <label for="${documentId}-second">second.ts</label></fieldset>`,
      css: "",
    });
    return renderedRoot(container, "h2");
  };
  try {
    const root = await paint("First source");
    const heading = find<HTMLElement>(root, "h2");
    const anchor = find<HTMLAnchorElement>(root, "a");
    let scrolls = 0;
    heading.scrollIntoView = () => scrolls++;
    anchor.click();
    assertEquals(scrolls, 1, "A scoped anchor did not scroll its heading");
    assertStrictEquals(root.activeElement, heading, "A scoped anchor did not focus its heading");
    assert(
      find<HTMLDetailsElement>(root, "details").open,
      "A scoped anchor left its heading hidden",
    );

    find<HTMLLabelElement>(root, "label:last-child").click();
    assert(find<HTMLInputElement>(root, "input[id$=second]").checked);
    const updated = await paint("Revised source");
    const updatedAnchor = find<HTMLAnchorElement>(updated, "a");
    assertStrictEquals(updatedAnchor, anchor, "Compatible SSR anchors were not reused");
    updatedAnchor.click();
    assertEquals(scrolls, 2, "A superseded SSR listener still handled link clicks");
    assert(
      find<HTMLInputElement>(updated, "input[id$=second]").checked,
      "Replacing SSR reset the selected code example",
    );
    const currentHeading = find<HTMLElement>(updated, "h2");
    currentHeading.scrollIntoView = () => scrolls++;
    renderer.disposeOutput("toc");
    find<HTMLAnchorElement>(updated, "a").click();
    assertEquals(scrolls, 2, "A disposed SSR region still handled link clicks");
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function toolDisclosure(api: OutputClient): Promise<void> {
  const first = element();
  const second = element();
  const renderer = api.createOutputRenderer({ sendMessage() {} });
  const snapshot = (id: string, result: string) => ({
    id,
    kind: "turn" as const,
    value: {
      nodeId: "entry:0",
      timeline: [{ kind: "tool", index: 0 }],
      tools: [{ tool: "read_file", status: "ok", result: { value: result } }],
    },
  });
  try {
    await renderer.render(snapshot("first", "initial contents"), first);
    const detail = find<HTMLDetailsElement>(first, "details");
    const opened = new Promise<void>((resolve) =>
      detail.addEventListener("toggle", () => resolve(), { once: true })
    );
    detail.open = true;
    await opened;
    await renderer.render(snapshot("first", "updated contents"), first);
    await renderer.render(snapshot("second", "other contents"), second);
    assert(find<HTMLDetailsElement>(first, "details").open, "A repaint reset the user's expansion");
    assert(
      !find<HTMLDetailsElement>(second, "details").open,
      "A separate output inherited expansion",
    );
  } finally {
    renderer.dispose();
    first.remove();
    second.remove();
  }
}

async function forms(api: OutputClient): Promise<void> {
  const sent: import("../mod.ts").FormMessage[] = [];
  const submitLabel = "Test form submit label";
  const client = api.createFormRenderer({
    localize: (message) => message === messages.submit ? submitLabel : message,
    sendMessage: (message) => sent.push(message),
  });
  const first = element();
  const second = element();
  const frozen = element();
  const state = {
    title: "Original",
    fields: [
      { name: "note", type: "text", required: true },
      { name: "amount", type: "number" },
      { name: "enabled", type: "boolean" },
      { name: "choice", type: "choice", choices: ["a", "b"] },
      { name: "secret", type: "password" },
    ],
    values: { note: "initial", amount: 1, enabled: false, choice: "a", secret: "" },
  };
  const output = { version: 1, modelId: "model", state };
  const publish = (title: string) =>
    client.receive({
      source: "maieutics-form",
      type: "state",
      modelId: "model",
      state: {
        ...state,
        title,
      },
    });
  try {
    client.render("first", output, first);
    const root = formRoot(first);
    const controls = find<HTMLFieldSetElement>(root, "fieldset");
    assert(controls.disabled, "A form allows input before receiving model state");
    await publish("Updated");
    assert(!controls.disabled, "Live model state did not enable its form");
    assertEquals(
      find(root, ".submit").textContent,
      submitLabel,
      "createFormRenderer must forward its localizer",
    );
    const note = find<HTMLInputElement>(root, '[name="note"]');
    note.focus();
    for (
      const [name, value] of Object.entries({
        note: "typed",
        amount: "2.5",
        enabled: true,
        choice: "b",
        secret: "value",
      })
    ) {
      const field = find<HTMLInputElement | HTMLSelectElement>(root, `[name="${name}"]`);
      if (field instanceof HTMLInputElement && typeof value === "boolean") field.checked = value;
      else field.value = String(value);
      field.dispatchEvent(new Event(field instanceof HTMLSelectElement ? "change" : "input"));
    }
    await api.vueUpdatesComplete();
    await publish("Another revision");
    client.render("first", output, first);
    assertStrictEquals(find(root, '[name="note"]'), note, "State update remounted the editor");
    assertStrictEquals(root.activeElement, note);
    find<HTMLButtonElement>(root, ".submit").click();
    assertEquals(sent.at(-1)?.payload?.values, {
      note: "typed",
      amount: 2.5,
      enabled: true,
      choice: "b",
      secret: "value",
    });

    client.render("second", output, second);
    await publish("Shared state");
    assertEquals(find(formRoot(second), ".title").textContent, "Shared state");
    assertEquals(find(root, ".title").textContent, "Shared state");
    const detachedCancel = find<HTMLButtonElement>(root, ".cancel");
    const beforeDispose = sent.length;
    client.disposeOutput("first");
    detachedCancel.click();
    assertEquals(sent.slice(beforeDispose).map(({ type }) => type), ["unmount"]);
    find<HTMLButtonElement>(formRoot(second), ".cancel").click();
    assertEquals(sent.at(-1)?.name, "cancel");
    assertEquals(sent.at(-1)?.viewId, "second");

    await client.receive({ source: "maieutics-form", type: "closed", modelId: "model" });
    assert(find<HTMLFieldSetElement>(formRoot(second), "fieldset").disabled);
    const beforeSnapshot = sent.length;
    client.render("frozen", { ...output, snapshot: true }, frozen);
    await publish("Live update after opening a snapshot");
    assert(find<HTMLFieldSetElement>(formRoot(frozen), "fieldset").disabled);
    assertEquals(find(formRoot(frozen), ".title").textContent, "Original");
    assertEquals(sent.length, beforeSnapshot);

    client.dispose();
    client.dispose();
    assertThrows(() => client.render("late", output, first), Error);
  } finally {
    client.dispose();
    first.remove();
    second.remove();
    frozen.remove();
  }

  const cleanup = api.createFormRenderer({
    sendMessage(message) {
      if (message.type === "unmount") throw new Error("host closed");
    },
  });
  const a = element(), b = element();
  try {
    cleanup.render("a", output, a);
    cleanup.render("b", output, b);
    const failure = assertThrows(() => cleanup.dispose(), AggregateError);
    assertEquals(failure.errors.map((error: Error) => error.message), [
      "host closed",
      "host closed",
    ]);
    assertEquals([a, b].map((node) => formRoot(node).querySelector("form")), [null, null]);
  } finally {
    cleanup.dispose();
    a.remove();
    b.remove();
  }
}

async function readBytes(
  reader: ReadableStreamDefaultReader<Uint8Array>,
  expected: number[],
): Promise<void> {
  const bytes: number[] = [];
  while (bytes.length < expected.length) {
    const next = await reader.read();
    assert(!next.done, "The response ended before the expected bytes arrived");
    bytes.push(...next.value);
  }
  assertEquals(bytes, expected);
}

async function nativeFetch(api: OutputClient): Promise<void> {
  const origin = document.querySelector<HTMLMetaElement>('meta[name="fixture-origin"]')?.content;
  assert(origin);
  assert(new URL(origin).origin !== location.origin, "HTTP fixture must cross origins");
  const client = api.createPluginHttpClient(`${origin}/scoped/plugins/probe/`);
  const fetchers: import("../mod.ts").PluginFetch[] = [];
  const globals = globalThis as typeof globalThis & {
    maieuticsTestFetchers?: typeof fetchers;
  };
  globals.maieuticsTestFetchers = fetchers;
  const nodes = [element(), element()];
  const mounted: Array<ReturnType<OutputClient["mountVueIsland"]> | undefined> = [];
  const code =
    'return {setup(){globalThis.maieuticsTestFetchers.push(Maieutics.useFetch());return ()=>Vue.h("div","HTTP");}};';
  try {
    for (const node of nodes) {
      node.append(document.createElement("div"));
      mounted.push(api.mountVueIsland(node, code, undefined, client));
    }
    const [fetch, sibling] = fetchers;
    assertEquals(fetchers.length, 2, "Each Vue scope must receive its native Fetch capability");
    const echo = await fetch("/echo", {
      method: "POST",
      headers: { "content-type": "application/octet-stream" },
      body: new Uint8Array([0, 255, 128]),
    });
    assert(echo instanceof Response);
    assertEquals([...new Uint8Array(await echo.arrayBuffer())], [0, 255, 128]);

    const stream = (await fetch("/stream")).body?.getReader();
    assert(stream);
    try {
      await readBytes(stream, [0, 255]);
      await (await fetch("/release", { method: "POST" })).text();
      await readBytes(stream, [128]);
      assert((await stream.read()).done, "Stream did not end after release");
    } finally {
      stream.releaseLock();
    }

    const pending = (await fetch("/pending")).body?.getReader();
    assert(pending);
    try {
      await readBytes(pending, [42]);
      mounted[0]?.();
      mounted[0] = undefined;
      await assertRejects(() => pending.read(), DOMException, "abort");
    } finally {
      pending.releaseLock();
    }
    assertEquals(await (await sibling("/cancelled")).text(), "cancelled");
    assertEquals(await (await sibling("/api")).text(), "ok");
  } finally {
    for (const dispose of mounted) dispose?.();
    client.dispose();
    delete globals.maieuticsTestFetchers;
    for (const node of nodes) node.remove();
  }
}

async function pendingComponentMount(api: OutputClient, failFirst = false): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const entered = Promise.withResolvers<void>(), release = Promise.withResolvers<void>();
  let mountingSignal: AbortSignal | undefined;
  let mounts = 0, disposals = 0;
  const updates: string[] = [];
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
    async mountVueIsland(node, _code, _progressive, signal) {
      mounts++;
      mountingSignal = signal;
      entered.resolve();
      await release.promise;
      if (failFirst && mounts === 1) throw new Error("controlled_mount_failure");
      const dispose = () => {
        disposals++;
      };
      dispose.update = (_key: string, code: string) => {
        updates.push(code);
        const button = node.querySelector("button");
        if (button) button.textContent = code;
        return Promise.resolve(true);
      };
      return dispose;
    },
  });
  let drawing = new AbortController();
  const paint = async (text: string, streaming = true) => {
    drawing.abort();
    drawing = new AbortController();
    await renderer.render(
      { id: "mounting", kind: "assistant", value: { text, streaming } },
      container,
      drawing.signal,
    );
  };
  const reply = (request: RenderRequest, renderCode: string) =>
    renderer.receive({
      ...request,
      type: "rendered",
      renderedSource: request.text,
      html: `<button class="mounting-counter">${renderCode}</button>
        <fieldset class="vp-code-group"><input type="radio" name="${request.documentId}-tabs" id="${request.documentId}-first" checked><label for="${request.documentId}-first">first.ts</label>
        <input type="radio" name="${request.documentId}-tabs" id="${request.documentId}-second"><label for="${request.documentId}-second">second.ts</label></fieldset>`,
      css: "",
      vue: {
        version: 1,
        scopeId: `data-v-${request.documentId}`,
        code: "component",
        setupKey: "a".repeat(64),
        renderCode,
      },
    });
  try {
    await paint("prefix");
    const first = requests.at(-1);
    assert(first);
    const delivery = reply(first, "first");
    await entered.promise;
    await paint("prefix second");
    await paint("prefix second latest");
    await paint("prefix second latest", false);
    assertEquals(
      requests.at(-1)?.progressive,
      true,
      "sealing while mounting discarded the progressive setup epoch",
    );
    assertEquals(
      mountingSignal?.aborted,
      false,
      "append revisions aborted the in-flight component mount",
    );
    const counter = renderedRoot(container, ".mounting-counter").querySelector("button");
    release.resolve();
    await delivery;
    assertEquals(disposals, 0, "a superseded drawing request disposed a retained mount");
    if (failFirst) {
      find<HTMLLabelElement>(renderedRoot(container, ".mounting-counter"), "label:last-child")
        .click();
      await paint("prefix second latest extended");
    }
    const latest = requests.at(-1);
    assert(latest);
    await reply(latest, "latest");
    assertEquals(mounts, failFirst ? 2 : 1, "unexpected setup restart count");
    if (failFirst) {
      assert(
        find<HTMLInputElement>(renderedRoot(container, ".mounting-counter"), "input[id$=second]")
          .checked,
        "a superseded failed mount lost the user's code tab on the next render",
      );
    }
    assertEquals(
      updates,
      failFirst ? [] : ["latest"],
      "latest template did not reach the retained setup",
    );
    assertEquals(
      renderedRoot(container, ".mounting-counter").querySelector("button")?.textContent,
      "latest",
      "latest reply mounted into a retired, invisible boundary",
    );
    if (!failFirst) {
      assertStrictEquals(
        renderedRoot(container, "button").querySelector("button"),
        counter,
        "pending mount lost its original DOM boundary",
      );
    }
  } finally {
    release.resolve();
    renderer.dispose();
    container.remove();
  }
  assertEquals(disposals, 1, "retained component must be disposed exactly once");
}

async function replacedComponentBoundary(api: OutputClient, pendingMount: boolean): Promise<void> {
  const container = element();
  const mountEntered = Promise.withResolvers<void>();
  const mountRelease = Promise.withResolvers<void>();
  const nativeEntered = Promise.withResolvers<void>();
  const nativeRelease = Promise.withResolvers<void>();
  const admissions: Promise<void>[] = [], deliveries: Promise<void>[] = [];
  const modes: boolean[] = [];
  const bridge = new OutputRenderingBridge({
    render(documentId, text, _signal, _template, _vue, _assistant, progressive) {
      modes.push(progressive?.compileOnly === true);
      return Promise.resolve({
        version: 1,
        documentId,
        renderedSource: text,
        html: `<button class="boundary-counter">${text}</button>`,
        css: "",
        vue: {
          version: 1,
          scopeId: `data-v-${documentId}`,
          code: progressive?.compileOnly ? "" : "component",
          setupKey: "a".repeat(64),
          renderCode: text,
        },
      });
    },
    post(message) {
      deliveries.push(renderer.receive(message));
      return Promise.resolve();
    },
    log() {},
  });
  const renderer = api.createOutputRenderer({
    sendMessage(message) {
      admissions.push(bridge.handle(message));
    },
    async renderMarkdown(text, node) {
      if (text === "prefix extended") {
        nativeEntered.resolve();
        await nativeRelease.promise;
      }
      node.attachShadow({ mode: "open" }).textContent = text;
    },
    async mountVueIsland() {
      mountEntered.resolve();
      await mountRelease.promise;
      return () => {};
    },
  });
  let redraw: Promise<void> | undefined;
  try {
    await renderer.render({
      id: "boundary",
      kind: "assistant",
      value: { text: "prefix", streaming: true },
    }, container);
    await Promise.all(admissions.splice(0));
    await mountEntered.promise;
    if (!pendingMount) {
      mountRelease.resolve();
      await Promise.all(deliveries);
      await Promise.all(admissions.splice(0));
    }
    // Adding activity replaces the markup while native preparation is suspended.
    redraw = renderer.render({
      id: "boundary",
      kind: "assistant",
      value: {
        text: "prefix extended",
        streaming: true,
        tools: [{ tool: "read_file", status: "ok" }],
      },
    }, container);
    await nativeEntered.promise;
    mountRelease.resolve();
    await Promise.all(deliveries);
    await Promise.all(admissions.splice(0));
    nativeRelease.resolve();
    await redraw;
    await Promise.all(admissions.splice(0));
    await Promise.all(deliveries);
    assertEquals(modes, [false, false], "a replaced DOM boundary inherited compile-only readiness");
    assertEquals(
      find(renderedRoot(container, ".boundary-counter"), "button").textContent,
      "prefix extended",
      "the replacement boundary remained native Markdown",
    );
  } finally {
    mountRelease.resolve();
    nativeRelease.resolve();
    await redraw;
    await Promise.all(admissions);
    await Promise.all(deliveries);
    renderer.dispose();
    await bridge.dispose();
    container.remove();
  }
}

async function retiredComponentMount(api: OutputClient): Promise<void> {
  for (const retire of ["rewrite", "dispose"] as const) {
    const container = element(), requests: RenderRequest[] = [];
    const entered = Promise.withResolvers<void>(), release = Promise.withResolvers<void>();
    let mountingSignal: AbortSignal | undefined, disposals = 0;
    const renderer = api.createOutputRenderer({
      sendMessage(message) {
        if (message.type === "render") requests.push(message);
      },
      async mountVueIsland(_node, _code, _progressive, signal) {
        mountingSignal = signal;
        entered.resolve();
        await release.promise;
        return () => {
          disposals++;
        };
      },
    });
    try {
      await renderer.render({
        id: "retired",
        kind: "assistant",
        value: { text: "original", streaming: true },
      }, container);
      const request = requests.at(-1);
      assert(request);
      const delivery = renderer.receive({
        ...request,
        type: "rendered",
        renderedSource: request.text,
        html: '<p class="retired-mount">Original</p>',
        css: "",
        vue: {
          version: 1,
          scopeId: `data-v-${request.documentId}`,
          code: "component",
          setupKey: "a".repeat(64),
          renderCode: "first",
        },
      });
      await entered.promise;
      if (retire === "rewrite") {
        await renderer.render({
          id: "retired",
          kind: "assistant",
          value: { text: "original extended", streaming: true },
        }, container);
        await renderer.render({
          id: "retired",
          kind: "assistant",
          value: { text: "original rewritten", streaming: true },
        }, container);
      } else renderer.disposeOutput("retired");
      assertEquals(mountingSignal?.aborted, true, `${retire} failed to cancel the pending mount`);
      release.resolve();
      await delivery;
      assertEquals(disposals, 1, "late mount completion did not release its disposer exactly once");
      if (retire === "rewrite") {
        assert(
          !container.querySelector('[data-render-engine="vue"]'),
          "retired mount resurrected a replaced output",
        );
      }
    } finally {
      release.resolve();
      renderer.dispose();
      container.remove();
    }
  }
}

function waitForStylesheet(link: HTMLLinkElement): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    const timer = setTimeout(
      () => reject(new Error("The host stylesheet did not finish loading")),
      5_000,
    );
    link.addEventListener("load", () => {
      clearTimeout(timer);
      resolve();
    }, { once: true });
    link.addEventListener("error", () => {
      clearTimeout(timer);
      reject(new Error("The host stylesheet failed to load"));
    }, { once: true });
  });
}

async function stylesheetIdentity(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  try {
    await renderer.render({
      id: "theme",
      kind: "assistant",
      value: { text: "# Plain\n\nParagraph", streaming: true },
    }, container);
    const first = requests.at(-1);
    assert(first);
    const root = renderedRoot(container, "h1");
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    await assertHostStylesheet(root, "h1");
    const removed: Node[] = [];
    const observer = new MutationObserver((records) => {
      for (const record of records) removed.push(...record.removedNodes);
    });
    observer.observe(root, { childList: true, subtree: true });
    await renderer.receive({
      ...first,
      type: "rendered",
      streaming: true,
      renderedSource: first.text,
      html: '<div class="maieutics-output vp-doc"><h1>SSR one</h1><p>Body</p></div>',
      css: "",
    });
    assertStrictEquals(find(root, "h1").textContent, "SSR one");
    assertStrictEquals(
      find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'),
      link,
      "enhanced rendering replaced the persistent host stylesheet",
    );
    assert(link.isConnected, "the host stylesheet detached after an enhanced commit");
    assertStrictEquals(
      root.lastElementChild,
      link,
      "the host stylesheet no longer follows rendered content in cascade order",
    );
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
    await assertHostStylesheet(root, "h1");
    await renderer.render({
      id: "theme",
      kind: "assistant",
      value: { text: "# Plain\n\nParagraph\n\nSecond", streaming: true },
    }, container);
    const second = requests.at(-1);
    assert(second);
    await renderer.receive({
      ...second,
      type: "rendered",
      streaming: true,
      renderedSource: second.text,
      html: '<div class="maieutics-output vp-doc"><h1>SSR two</h1><p>Body</p></div>',
      css: "",
    });
    assertStrictEquals(find(root, "h1").textContent, "SSR two");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assert(link.isConnected);
    await assertHostStylesheet(root, "h1");
    observer.disconnect();
    assert(
      !removed.includes(link),
      "a content replacement detached the persistent host stylesheet",
    );
  } finally {
    renderer.dispose();
    container.remove();
  }

  const preview = element();
  const signal = new AbortController().signal;
  try {
    api.renderMarkdownPreview("# Preview\n\nFirst", preview, signal, "/fixture-output.css");
    const root = preview.shadowRoot;
    assert(root, "Markdown preview did not attach its shadow root");
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    const heading = find<HTMLElement>(root, "h1");
    await assertHostStylesheet(root, "h1");
    const removed: Node[] = [];
    const observer = new MutationObserver((records) => {
      for (const record of records) removed.push(...record.removedNodes);
    });
    observer.observe(root, { childList: true, subtree: true });
    api.renderMarkdownPreview("# Preview\n\nSecond", preview, signal, "/fixture-output.css");
    assertStrictEquals(
      find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'),
      link,
      "Markdown updates replaced the persistent host stylesheet",
    );
    assertStrictEquals(root.lastElementChild, link);
    assertStrictEquals(find(root, "h1"), heading, "Markdown updates replaced unchanged content");
    assert(root.textContent?.includes("Second"));
    observer.disconnect();
    assert(!removed.includes(link), "Markdown updates detached the persistent host stylesheet");
    const loaded = waitForStylesheet(link);
    api.renderMarkdownPreview("# Preview\n\nSecond", preview, signal, "/fixture-output-alt.css");
    await loaded;
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assertEquals(link.getAttribute("href"), "/fixture-output-alt.css");
    assertEquals(getComputedStyle(find(root, "h1")).color, "rgb(20, 80, 140)");
    api.renderMarkdownPreview(
      "Intro paragraph\n\nHeader | Value\n| ---",
      preview,
      signal,
      "/fixture-output-alt.css",
    );
    const intro = find<HTMLParagraphElement>(root, "p");
    const introText = intro.firstChild;
    api.renderMarkdownPreview(
      "Intro paragraph\n\nHeader | Value\n| --- | ---\n| A | B |",
      preview,
      signal,
      "/fixture-output-alt.css",
    );
    assertStrictEquals(find(root, "p"), intro, "native preview replaced completed Markdown");
    assertStrictEquals(intro.firstChild, introText);
    assert(find(root, "table"), "native preview did not reinterpret the trailing table");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
  } finally {
    preview.remove();
  }
}

async function stableStreamingDom(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  const text = [
    "Intro\n\nHeader | Value\n| ---",
    "Intro\n\nHeader | Value\n| --- | ---",
    "Intro\n\nHeader | Value\n| --- | ---\n| A |",
    "Intro\n\nHeader | Value\n| --- | ---\n| A | B |",
  ];
  const paint = async (index: number) => {
    await renderer.render({
      id: "stable",
      kind: "assistant",
      value: { text: text[index], streaming: true },
    }, container);
    const request = requests.at(-1);
    assert(request, "streaming render did not dispatch");
    return request;
  };
  const reply = (request: RenderRequest, html: string) =>
    renderer.receive({
      ...request,
      type: "rendered",
      streaming: true,
      renderedSource: request.text,
      html,
      css: "",
    });
  const wrapper = (body: string) =>
    `<div class="maieutics-output vp-doc" data-document="stable">${body}</div>`;
  const tableView = (id: string, content: string) =>
    `<table id="${id}" style="display:block;width:120px;overflow:auto"><thead><tr><th style="min-width:600px;white-space:nowrap">Header</th><th style="min-width:600px;white-space:nowrap">Value</th></tr></thead><tbody>${content}</tbody></table>`;
  const codeGroup =
    `<fieldset class="vp-code-group"><input type="radio" name="stable-tabs" id="tab-one" checked><label for="tab-one">one</label><input type="radio" name="stable-tabs" id="tab-two"><label for="tab-two">two</label></fieldset>`;
  const intro = '<p id="intro">Completed intro</p>';
  const stableView = tableView(
    "stable-table",
    '<tr><td style="min-width:600px;white-space:nowrap">wide</td><td style="min-width:600px">column</td></tr>',
  );
  const firstHtml = wrapper(
    `${intro}${stableView}<p id="trailing">Header | Value\n| ---</p>${codeGroup}`,
  );
  const secondHtml = wrapper(
    `${intro}${stableView}${
      tableView(
        "reinterpreted",
        '<tr><td style="min-width:600px;white-space:nowrap">A</td><td style="min-width:600px;white-space:nowrap">B</td></tr>',
      )
    }${codeGroup}`,
  );
  const reinterpretedThird = tableView(
    "reinterpreted",
    '<tr><td style="min-width:600px;white-space:nowrap">A longer first cell</td><td style="min-width:600px;white-space:nowrap">B</td></tr><tr><td style="min-width:600px;white-space:nowrap">Second row</td><td style="min-width:600px;white-space:nowrap">Value</td></tr>',
  );
  const thirdHtml = wrapper(`${intro}${stableView}${reinterpretedThird}${codeGroup}`);
  const fourthHtml = wrapper(
    `${intro}${stableView}${reinterpretedThird}<p id="inserted">Inserted block</p>${codeGroup}`,
  );
  try {
    await reply(await paint(0), firstHtml);
    const root = renderedRoot(container, "#intro");
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    const introNode = find<HTMLElement>(root, "#intro");
    const introText = introNode.firstChild;
    assert(introText && introText.nodeType === Node.TEXT_NODE);
    const stableTable = find<HTMLElement>(root, "#stable-table");
    stableTable.scrollLeft = 72;
    const stableScroll = stableTable.scrollLeft;
    assert(stableScroll > 0, "table fixture did not scroll horizontally");
    const tabTwo = find<HTMLInputElement>(root, "#tab-two");
    find<HTMLLabelElement>(root, 'label[for="tab-two"]').click();
    assert(tabTwo.checked, "code tab did not activate");
    const selection = document.getSelection();
    assert(selection);
    const range = document.createRange();
    range.setStart(introText, 0);
    range.setEnd(introText, introText.textContent?.length ?? 0);
    selection.removeAllRanges();
    selection.addRange(range);
    await reply(await paint(1), secondHtml);
    assertStrictEquals(find(root, "#intro"), introNode, "completed intro block was replaced");
    assertStrictEquals(introNode.firstChild, introText, "completed intro text node was replaced");
    assertStrictEquals(find(root, "#stable-table"), stableTable);
    assertStrictEquals(stableTable.scrollLeft, stableScroll, "completed table reset its scroll");
    assertStrictEquals(find<HTMLInputElement>(root, "#tab-two"), tabTwo);
    assert(tabTwo.checked, "code tab state reset during a content commit");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assert(selection.anchorNode === introText, "selection into completed content was reset");
    assertEquals(
      root.querySelector("#trailing"),
      null,
      "reinterpreted paragraph remained attached",
    );
    const reinterpreted = find<HTMLElement>(root, "#reinterpreted");
    reinterpreted.scrollLeft = 48;
    const reinterpretedScroll = reinterpreted.scrollLeft;
    assert(reinterpretedScroll > 0, "reinterpreted table did not scroll horizontally");
    await reply(await paint(2), thirdHtml);
    assertStrictEquals(find(root, "#stable-table"), stableTable);
    assertStrictEquals(stableTable.scrollLeft, stableScroll);
    assertStrictEquals(
      find(root, "#reinterpreted"),
      reinterpreted,
      "growing table was replaced instead of updated",
    );
    assertStrictEquals(reinterpreted.scrollLeft, reinterpretedScroll);
    assert(reinterpreted.textContent?.includes("A longer first cell"));
    assert(reinterpreted.textContent?.includes("Second row"));
    assertStrictEquals(find(root, "#intro"), introNode);
    assert(tabTwo.checked);
    await reply(await paint(3), fourthHtml);
    assertStrictEquals(find(root, "#stable-table"), stableTable);
    assertStrictEquals(find(root, "#reinterpreted"), reinterpreted);
    assertStrictEquals(stableTable.scrollLeft, stableScroll);
    assertStrictEquals(reinterpreted.scrollLeft, reinterpretedScroll);
    assertStrictEquals(find<HTMLInputElement>(root, "#tab-two"), tabTwo);
    assert(tabTwo.checked, "inserting an earlier block reset a later code tab");
    assertStrictEquals(find(root, "#intro"), introNode);
    assert(find(root, "#inserted").textContent === "Inserted block");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
    assertEquals(
      [...root.children].filter((child) => child.tagName === "STYLE").length,
      1,
      "streaming commits left duplicate styles",
    );
  } finally {
    document.getSelection()?.removeAllRanges();
    renderer.dispose();
    container.remove();
  }
}

async function nativeFallbackStreaming(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  const paint = async (text: string) => {
    await renderer.render({
      id: "native-stream",
      kind: "assistant",
      value: { text, streaming: true },
    }, container);
    const request = requests.at(-1);
    assert(request, "native streaming render did not dispatch");
    return request;
  };
  try {
    const introSource = "# Intro paragraph\n\nHeader | Value\n| ---";
    const first = await paint(introSource);
    const root = renderedRoot(container, "h1");
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    const intro = find(root, "h1");
    const introText = intro.firstChild;
    await assertHostStylesheet(root, "h1");
    const second = await paint(introSource + " | ---\n| A | B |");
    assertStrictEquals(find(root, "h1"), intro, "pending revision removed the visible fallback");
    await renderer.receive({ ...second, type: "unavailable" });
    assertStrictEquals(find(root, "h1"), intro, "unavailable update replaced completed content");
    assertStrictEquals(intro.firstChild, introText);
    assert(find(root, "table"), "native fallback update did not render its table");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assert(link.isConnected);
    await assertHostStylesheet(root, "h1");
    const third = await paint(
      "# Intro changed\n\nHeader | Value\n| --- | ---\n| A | B |\n| C | D |",
    );
    await renderer.receive({ ...third, type: "unavailable" });
    assert(find(root, "table")?.textContent?.includes("C"));
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assertStrictEquals(find(root, "h1"), intro);
    assertEquals(find(root, "h1").textContent, "Intro changed");
    await assertHostStylesheet(root, "h1");
    await renderer.receive({
      ...first,
      type: "rendered",
      streaming: true,
      renderedSource: first.text,
      html: '<div class="maieutics-output vp-doc"><p>Stale SSR</p></div>',
      css: "",
    });
    assert(!root.textContent?.includes("Stale SSR"), "a late reply replaced newer native content");
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function sameContentRerender(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  const paint = async (text: string) => {
    await renderer.render({
      id: "rerender",
      kind: "assistant",
      value: { text },
    }, container);
    const request = requests.at(-1);
    assert(request, "same-content render did not dispatch");
    return request;
  };
  try {
    const first = await paint("same content");
    const second = await paint("same content");
    assert(second !== first, "same-content re-render reused a superseded request identity");
    assertEquals(requests.length, 2, "same-content re-render skipped a fresh enhanced request");
    await renderer.receive({
      ...second,
      type: "rendered",
      html: '<div class="maieutics-output vp-doc"><p>Enhanced same</p></div>',
      css: "",
    });
    assertEquals(
      find(renderedRoot(container, "p"), "p").textContent,
      "Enhanced same",
    );

    const unavailable = await paint("retry candidate");
    await renderer.receive({ ...unavailable, type: "unavailable" });
    const root = renderedRoot(container, "p");
    assert(find(root, "[data-render-retry] button"), "unavailable render did not expose retry");
    const refreshed = await paint("retry candidate");
    assert(refreshed !== unavailable, "same-content retry render reused the old request");
    assert(!root.querySelector("[data-render-retry]"), "superseded retry remained interactive");
    await renderer.receive({ ...refreshed, type: "unavailable" });
    const retry = find<HTMLButtonElement>(root, "[data-render-retry] button");
    const beforeRetry = requests.length;
    retry.click();
    assertEquals(requests.length, beforeRetry + 1, "same-content re-render left retry dead");
    const retryRequest = requests.at(-1);
    assert(retryRequest?.requestId.includes(":retry-"));
    await renderer.receive({
      ...retryRequest,
      type: "rendered",
      html: '<div class="maieutics-output vp-doc"><p>Recovered</p></div>',
      css: "",
    });
    assertEquals(find(renderedRoot(container, "p"), "p").textContent, "Recovered");
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function vueTransitionResetsContainer(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  let mounts = 0;
  let disposals = 0;
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
    mountVueIsland(element) {
      mounts++;
      const boundary = element.getRootNode() instanceof ShadowRoot
        ? (element.getRootNode() as ShadowRoot).host as HTMLElement
        : element;
      element.style.contain = "layout style paint";
      element.style.overflow = "auto";
      element.style.maxHeight = "40px";
      element.dataset.vueState = "mounted";
      boundary.style.setProperty("max-height", "70vh", "important");
      boundary.style.setProperty("contain", "layout style paint", "important");
      boundary.style.setProperty("overflow", "auto", "important");
      return () => {
        disposals++;
        element.dataset.vueState = "disposed";
        boundary.style.removeProperty("max-height");
        boundary.style.removeProperty("contain");
        boundary.style.removeProperty("overflow");
      };
    },
  });
  const paint = async (text: string) => {
    await renderer.render({
      id: "vue-reset",
      kind: "assistant",
      value: { text },
    }, container);
    const request = requests.at(-1);
    assert(request, "component render did not dispatch");
    return request;
  };
  try {
    const first = await paint("first");
    await renderer.receive({
      ...first,
      type: "rendered",
      html: '<div class="maieutics-output vp-doc"><p>Component shell</p></div>',
      css: "",
      vue: {
        version: 1,
        scopeId: `data-v-${first.documentId}`,
        code: "component",
        setupKey: "a".repeat(64),
        renderCode: "first",
      },
    });
    const root = renderedRoot(container, "p");
    const oldContainer = find<HTMLElement>(root, "[data-maieutics-rendered]");
    const boundary = root.host as HTMLElement;
    assertEquals(mounts, 1);
    assertEquals(oldContainer.style.contain, "layout style paint");
    assertEquals(boundary.style.getPropertyPriority("max-height"), "important");
    const second = await paint("second");
    await renderer.receive({
      ...second,
      type: "rendered",
      html: '<div class="maieutics-output vp-doc"><p>Plain Markdown</p></div>',
      css: "",
    });
    assertEquals(disposals, 1, "component transition did not dispose the old mount once");
    const nextContainer = find<HTMLElement>(root, "[data-maieutics-rendered]");
    assert(nextContainer !== oldContainer, "component container was reused for Markdown");
    assertEquals(nextContainer.style.contain, "", "component containment leaked into Markdown");
    assertEquals(nextContainer.style.overflow, "", "component overflow leaked into Markdown");
    assertEquals(nextContainer.dataset.vueState, undefined);
    assertEquals(boundary.style.getPropertyValue("max-height"), "");
    assertEquals(boundary.style.getPropertyPriority("contain"), "");
    assertEquals(boundary.style.getPropertyPriority("overflow"), "");
    assertEquals(
      root.querySelectorAll("[data-maieutics-rendered]").length,
      1,
      "component transition left a stale rendered container",
    );
    assertEquals(find(root, "p").textContent, "Plain Markdown");
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function offlineFallbackReusesRoot(api: OutputClient): Promise<void> {
  const container = element();
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    offline: true,
    sendMessage() {},
  });
  try {
    await renderer.render({
      id: "offline",
      kind: "assistant",
      value: { text: "# Offline\n\nFirst" },
    }, container);
    const root = renderedRoot(container, "h1");
    const host = root.host;
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    const heading = find(root, "h1");
    await renderer.render({
      id: "offline",
      kind: "assistant",
      value: { text: "# Offline\n\nFirst" },
    }, container);
    assertStrictEquals(renderedRoot(container, "h1"), root);
    assertStrictEquals(find(root, "h1"), heading);
    assertStrictEquals(root.host, host);
    await renderer.render({
      id: "offline",
      kind: "assistant",
      value: { text: "# Offline\n\nSecond" },
    }, container);
    assertStrictEquals(renderedRoot(container, "h1"), root, "offline update replaced its root");
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assert(document.contains(host), "offline update rebuilt the fallback host");
    assert(root.textContent?.includes("Second"));
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function failedFallbackUpdate(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  let fail = false;
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
    renderMarkdown(text, node) {
      if (fail) {
        node.attachShadow({ mode: "open" });
        throw new TypeError("private native failure");
      }
      node.attachShadow({ mode: "open" }).textContent = text;
    },
  });
  const paint = async (text: string, streaming = true) => {
    await renderer.render({
      id: "failed-update",
      kind: "assistant",
      value: { text, streaming },
    }, container);
    const request = requests.at(-1);
    assert(request, "failed-update render did not dispatch");
    return request;
  };
  try {
    await paint("first line");
    const host = find<HTMLElement>(container, "[data-markdown-index]");
    fail = true;
    const second = await paint("second line\ncarried spacing");
    await renderer.receive({ ...second, type: "unavailable" });
    assertEquals(host.style.whiteSpace, "pre-wrap", "failed fallback host style was not retained");
    assertEquals(host.dataset.nativeRenderError, "TypeError");
    assert(host.shadowRoot?.textContent?.includes("second line\ncarried spacing"));
    fail = false;
    const third = await paint("recovered source", false);
    await renderer.receive({
      ...third,
      type: "rendered",
      html: '<div class="maieutics-output vp-doc"><p>Recovered SSR</p></div>',
      css: "",
    });
    assertEquals(host.style.whiteSpace, "", "failed fallback host style survived enhanced output");
    assertEquals(host.dataset.nativeRenderError, undefined);
    assertEquals(find(renderedRoot(container, "p"), "p").textContent, "Recovered SSR");
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function sealedModeKeepsContent(api: OutputClient): Promise<void> {
  const container = element();
  const requests: RenderRequest[] = [];
  const renderer = api.createOutputRenderer({
    stylesheetUrl: "/fixture-output.css",
    sendMessage(message) {
      if (message.type === "render") requests.push(message);
    },
  });
  try {
    await renderer.render({
      id: "seal",
      kind: "assistant",
      value: { text: "open source", streaming: true },
    }, container);
    const first = requests.at(-1);
    assert(first);
    await renderer.receive({
      ...first,
      type: "rendered",
      streaming: true,
      renderedSource: first.text,
      html: '<div class="maieutics-output vp-doc"><p class="sealed-content">Open SSR</p></div>',
      css: "",
    });
    const boundary = find<HTMLElement>(container, '[data-render-engine="ssr"]');
    const root = renderedRoot(container, ".sealed-content");
    const link = find<HTMLLinkElement>(root, 'link[rel="stylesheet"]');
    const openContent = find<HTMLElement>(root, ".sealed-content");
    await renderer.render({
      id: "seal",
      kind: "assistant",
      value: { text: "open source", streaming: false },
    }, container);
    const second = requests.at(-1);
    assert(second && second !== first, "sealing did not request its enhanced revision");
    assertStrictEquals(
      find<HTMLElement>(container, '[data-render-engine="ssr"]'),
      boundary,
      "sealing removed the visible enhanced boundary before its replacement arrived",
    );
    assertStrictEquals(find(root, ".sealed-content"), openContent);
    assertEquals(openContent.textContent, "Open SSR");
    await renderer.receive({
      ...second,
      type: "rendered",
      html:
        '<div class="maieutics-output vp-doc"><p class="sealed-content">Sealed SSR</p><p>Complete</p></div>',
      css: "",
    });
    assertStrictEquals(
      find<HTMLElement>(container, '[data-render-engine="ssr"]'),
      boundary,
      "sealing replaced the render root identity",
    );
    assertStrictEquals(find<HTMLLinkElement>(root, 'link[rel="stylesheet"]'), link);
    assertStrictEquals(find(root, ".sealed-content"), openContent);
    assertEquals(find(root, ".sealed-content").textContent, "Sealed SSR");
    assert(root.textContent?.includes("Complete"));
    assertEquals(root.querySelectorAll('link[rel="stylesheet"]').length, 1);
  } finally {
    renderer.dispose();
    container.remove();
  }
}

async function checkPresenter(): Promise<void> {
  const host = element();
  const shadow = host.attachShadow({ mode: "open" });
  const root = document.createElement("div");
  shadow.append(root);
  const controller = new AbortController();
  const actions: unknown[] = [];
  let disposed = false;
  try {
    const dispose = await mountPresenterComponent(
      root,
      {
        presenter: "demo",
        pluginId: "example",
        props: { transcriptCallId: "call" },
      },
      controller.signal,
      {
        sessionId: "session",
        stylesheet: "/fixture-output.css",
        readTheme: () => "light",
        observeTheme: () => () => {},
        load: () =>
          Promise.resolve({ version: 1, code: "fixture", css: ".example { color: red; }" }),
        action: (action) => {
          actions.push(action);
          return Promise.resolve({ ok: true, value: 42 });
        },
        components: {
          async mount(_root, code, _progressive, signal, grant) {
            assertEquals(code, "fixture");
            assertStrictEquals(signal, controller.signal);
            assertEquals(await grant?.emitAction?.("submit", undefined), 42);
            return () => {
              disposed = true;
            };
          },
        },
      },
    );
    assertEquals(actions, [{
      pluginId: "example",
      presenterName: "demo",
      transcriptCallId: "call",
      actionName: "submit",
      payload: null,
    }]);
    assert(shadow.querySelector("style"));
    dispose();
    assert(disposed);
    assertEquals(shadow.querySelector("style"), null);
    const svg = sanitizeSvg(
      '<svg><use href="#icon"/><use href="https://example.invalid"/><script/></svg>',
    );
    assertEquals(svg?.querySelector("use")?.getAttribute("href"), "#icon");
    assertEquals(svg?.querySelectorAll("[href]").length, 1);
    assertEquals(svg?.querySelector("script"), null);
    assertThrows(
      () => safeHtml('<svg><use href="https://example.invalid"/></svg>'),
      Error,
      "component_url_policy",
    );
  } finally {
    controller.abort();
    host.remove();
  }
}

/** Runs against the separately bundled shared client in Chromium. */
export async function runBrowserConformance(): Promise<string[]> {
  const artifact = "/outputClient.js";
  const api = await import(artifact) as OutputClient;
  await checkPresenter();
  await renderedOutput(api);
  await streamingRevisions(api);
  await pendingRender(api);
  await replacedComponentBoundary(api, true);
  await replacedComponentBoundary(api, false);
  await pendingComponentMount(api);
  await pendingComponentMount(api, true);
  await retiredComponentMount(api);
  await failedMarkdownPreparation(api);
  await snapshotInteractions(api);
  await toolDisclosure(api);
  await forms(api);
  await stylesheetIdentity(api);
  await stableStreamingDom(api);
  await nativeFallbackStreaming(api);
  await sameContentRerender(api);
  await vueTransitionResetsContainer(api);
  await offlineFallbackReusesRoot(api);
  await failedFallbackUpdate(api);
  await sealedModeKeepsContent(api);
  await nativeFetch(api);
  return [
    "shared Markdown is inert and template, SSR, and Vue replies replace their addressed output",
    "streaming replies preserve append order, stay passive and respect rewrites and sealing",
    "pending Markdown preparation cannot repaint a newer or disposed output",
    "structural redraws require a full factory even when an old mount completes during preparation",
    "append revisions retain one in-flight component mount and preserve failed-mount code tabs",
    "rewrites and disposal cancel pending mounts without resurrecting retired regions",
    "a failing host Markdown adapter leaves readable source and a categorized diagnostic",
    "SSR anchors and code tabs operate inside their addressed shadow boundary",
    "tool expansion survives updates and stays local to its output",
    "shared Vue forms retain focus, drafts, and scoped actions across updates and disposal",
    "the Actor form renderer forwards its host localizer to its snapshot",
    "host stylesheets persist across Markdown and SSR updates while theme updates reload in place",
    "streaming DOM updates preserve earlier blocks, table scroll, selection and code tabs",
    "native fallback updates preserve completed Markdown and reject late enhanced replies",
    "same-content re-renders keep enhanced work and retry active",
    "component-to-Markdown transitions reset the rendered container",
    "offline fallback revisions keep their root, stylesheet and completed content",
    "failed native fallback updates retain host styling until enhanced output recovers",
    "sealing keeps visible enhanced content until the replacement revision commits",
    "native browser HTTP streams binary across origins and unmount cancels only the owning request",
  ];
}
