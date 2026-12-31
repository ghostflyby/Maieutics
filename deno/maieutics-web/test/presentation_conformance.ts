import { PresentationResources } from "../../maieutics-output-client/resources.ts";
import { defaultLocalizer, formatMessage, loadLocale } from "../localize.ts";
import { BrowserPresentation, passiveHost } from "../presentation.ts";
import { BrowserConnection } from "../transport.ts";
import type { ConversationEntry, TextContent } from "../../maieutics-ui/mod.ts";
import { assert, equal, guarded } from "../../maieutics-ui/test/browser_assertions.ts";

function waitFor(predicate: () => boolean, mechanism: string): Promise<void> {
  return new Promise((resolve, reject) => {
    const observer = new MutationObserver(check);
    const timer = setTimeout(() => {
      observer.disconnect();
      reject(new Error(mechanism));
    }, 15_000);
    function check() {
      const observe = (node: Node) => {
        if (node instanceof Element && node.shadowRoot) {
          observer.observe(node.shadowRoot, {
            childList: true,
            subtree: true,
            attributes: true,
            characterData: true,
          });
          observe(node.shadowRoot);
        }
        for (const child of node.childNodes) observe(child);
      };
      observe(document.body);
      if (predicate()) {
        observer.disconnect();
        clearTimeout(timer);
        resolve();
      }
    }
    observer.observe(document.body, {
      childList: true,
      subtree: true,
      attributes: true,
      characterData: true,
    });
    check();
  });
}

/** Inspect owned shadow roots as well as ordinary DOM without depending on paint timing. */
function find(root: Node, selector: string): Element | undefined {
  if (root instanceof Element && root.matches(selector)) return root;
  if (root instanceof Element && root.shadowRoot) {
    const next = find(root.shadowRoot, selector);
    if (next) return next;
  }
  for (const child of root.childNodes) {
    const next = find(child, selector);
    if (next) return next;
  }
}
export async function runBrowserConformance(): Promise<string[]> {
  await loadLocale("zh-CN");
  const passed: string[] = [];
  const notices: string[] = [];
  const presentation = new BrowserPresentation(
    new BrowserConnection(location.origin, "a".repeat(64)),
    "1".repeat(32),
    (message) => notices.push(formatMessage(defaultLocalizer, message)),
  );
  for (const href of ["/ui/conversation.css", "/ui/styles.css"]) {
    const link = document.createElement("link");
    link.rel = "stylesheet";
    link.href = href;
    const loaded = new Promise<void>((resolve, reject) => {
      link.onload = () => resolve();
      link.onerror = () => reject(new Error(`Could not load ${href}`));
    });
    document.head.append(link);
    await loaded;
  }
  const root = document.createElement("div");
  root.className = "mweb-application";
  document.body.append(root);
  const surface = presentation.host.mountBlock?.(root);
  assert(surface, "browser presentation surface missing");
  const lifetime = new AbortController();
  let revision = 0;
  let drawing = new AbortController();
  const show = async (text: string, kind = "assistant", value?: unknown, streaming = false) => {
    drawing.abort();
    drawing = new AbortController();
    revision++;
    const entry: ConversationEntry = {
      id: "message",
      ordinal: 0,
      kind: "message",
      state: streaming ? "open" : "sealed",
      interactionId: "turn",
      contentRevision: String(revision),
      preview: "output",
    };
    const content: TextContent = {
      entryId: entry.id,
      revision: entry.contentRevision,
      text,
      presentation: { version: 1, kind, ...(value === undefined ? {} : { value }) },
    };
    await surface.render(entry, content, AbortSignal.any([lifetime.signal, drawing.signal]));
  };
  try {
    await show(
      "::: tip Content\nContainer body\n:::\n\n$x^2$\n\n~~~mermaid\nflowchart LR\n A-->B\n~~~\n\n~~~ts [example.ts]\nconst x = 1\n~~~",
      "markdown",
    );
    await waitFor(
      () =>
        !!find(root, ".math-inline math") && !!find(root, ".mermaid-diagram") &&
        !!find(root, ".language-ts .code-copy") && !!find(root, ".custom-block.tip"),
      "browser did not receive actual VitePress/math/Mermaid/fence SSR",
    ).catch(() => {
      throw new Error(JSON.stringify({
        mechanism: "browser SSR",
        notices,
        engine: find(root, "[data-render-engine]")?.getAttribute("data-render-engine"),
        math: !!find(root, ".math-inline math"),
        mermaid: !!find(root, ".mermaid-diagram"),
        fence: !!find(root, ".code-copy"),
        container: !!find(root, ".custom-block.tip"),
        text: root.textContent?.slice(0, 100),
      }));
    });
    passed.push(
      "browser uses the kernel compiler for VitePress containers, fences, math and Mermaid",
    );
    await show(
      `<script setup>import {ref} from 'vue';const count=ref(0);const name=ref('World');const step=ref('1')</script>\n\n<button class="increment" @click="count++">Count {{count}}</button><input class="name" v-model="name"><select v-model="step"><option value="1">One</option><option value="5">Five</option></select><p class="greeting">Hello {{name}} {{step}}</p>`,
    );
    await waitFor(
      () => !!find(root, '[data-vue-state="mounted"]'),
      "protected browser component did not mount",
    );
    const increment = find(root, ".increment");
    assert(increment instanceof HTMLButtonElement, "counter button missing");
    increment.click();
    await waitFor(
      () => find(root, ".increment")?.textContent === "Count 1",
      "worker click did not update reactive output",
    );
    const input = find(root, ".name");
    assert(input instanceof HTMLInputElement, "worker text input missing");
    input.value = "Safari";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => find(root, ".greeting")?.textContent?.includes("Safari") === true,
      "worker v-model did not propagate native input",
    );
    const select = find(root, "select");
    assert(select instanceof HTMLSelectElement, "worker select missing");
    select.value = "5";
    select.dispatchEvent(new Event("change", { bubbles: true }));
    await waitFor(
      () => find(root, ".greeting")?.textContent === "Hello Safari 5",
      "worker selection did not update the model",
    );
    passed.push(
      "protected components preserve Vue state and support clicks, text input and selects",
    );
    const source = `<script setup>import {ref} from 'vue';const count=ref(0)</script>

<button class="progressive" @click="count++">Value {{count}}</button>`;
    await show(source, "assistant", undefined, true);
    await waitFor(
      () => !!find(root, ".progressive")?.closest('[data-vue-state="mounted"]'),
      "progressive component did not mount",
    );
    (find(root, ".progressive") as HTMLButtonElement).click();
    await waitFor(
      () => find(root, ".progressive")?.textContent === "Value 1",
      "progressive initial state did not update",
    );
    const initialButton = find(root, ".progressive");
    await show(
      source + '\n\n<p class="appended">Appended {{count}}</p>',
      "assistant",
      undefined,
      true,
    );
    await waitFor(
      () => find(root, ".appended")?.textContent === "Appended 1",
      "content revision reset the worker setup scope",
    );
    equal(
      find(root, ".progressive"),
      initialButton,
      "progressive content remounted a live component",
    );
    passed.push(
      "progressive browser revisions preserve the mounted worker and reactive setup state",
    );
    document.documentElement.dataset.theme = "light";
    await show(
      `<script setup>import {ref} from 'vue';import {usePresenter} from '@maieutics/output-client';const {state} = usePresenter();const count = ref(0);</script>\n\n<button class="theme-count" @click="count++">{{state.theme}}:{{count}}</button>`,
    );
    await waitFor(
      () => find(root, ".theme-count")?.textContent === "light:0",
      "live presenter state component did not mount with initial theme",
    );
    const themeButton = find(root, ".theme-count");
    assert(themeButton instanceof HTMLButtonElement, "theme probe button missing");
    themeButton.click();
    await waitFor(
      () => find(root, ".theme-count")?.textContent === "light:1",
      "live presenter state button click did not increment local state",
    );
    document.documentElement.dataset.theme = "dark";
    await waitFor(
      () => find(root, ".theme-count")?.textContent === "dark:1",
      "live presenter state did not receive dark theme without remounting",
    );
    document.documentElement.dataset.theme = "high-contrast";
    await waitFor(
      () => find(root, ".theme-count")?.textContent === "high-contrast:1",
      "live presenter state did not receive high-contrast theme without remounting",
    );
    equal(
      find(root, ".theme-count"),
      themeButton,
      "theme update remounted the protected component",
    );
    delete document.documentElement.dataset.theme;
    passed.push(
      "BrowserPresentation streams live host theme changes to mounted components without remounting",
    );
    root.dataset.theme = "light";
    await show(
      `<script setup>import {ref} from 'vue';const label=ref('Ok');const hidden=ref(false)</script>\n\n` +
        `<h2 class="authored-title">Heading</h2>` +
        `<p><code class="authored-code">raw</code></p>` +
        `<button type="button" class="plain-btn">{{label}}</button>` +
        `<button type="submit" class="submit-btn">Send</button>` +
        `<button type="button" class="authored-btn">Custom</button>` +
        `<button type="button" class="vshow-btn" v-show="hidden">Hidden button</button>` +
        `<kbd class="vshow-kbd" v-show="hidden">Hidden key</kbd>` +
        `<table class="vshow-table" v-show="hidden"><tr><td>Hidden</td></tr></table>` +
        `<input class="text-field" type="text" value="abc">` +
        `<select class="select-field"><option value="1">One</option></select>` +
        `<kbd class="kbd-probe">Esc</kbd><mark class="mark-probe">Match</mark>` +
        `\n\n<style scoped>.authored-btn { background-color: rgb(12, 34, 56); color: rgb(250, 250, 250); } .authored-title { font-size: 42px; } code { padding: 0; }</style>`,
    );
    await waitFor(
      () =>
        !!find(root, ".plain-btn")?.closest('[data-vue-state="mounted"]') &&
        getComputedStyle(find(root, ".plain-btn")!).borderRadius === "8px",
      "Web output stylesheet did not style rendered controls",
    );
    const plainBtn = find(root, ".plain-btn") as HTMLButtonElement;
    const submitBtn = find(root, ".submit-btn") as HTMLButtonElement;
    const authoredBtn = find(root, ".authored-btn") as HTMLButtonElement;
    const authoredTitle = find(root, ".authored-title") as HTMLElement;
    const authoredCode = find(root, ".authored-code") as HTMLElement;
    const vshowBtn = find(root, ".vshow-btn") as HTMLButtonElement;
    const vshowKbd = find(root, ".vshow-kbd") as HTMLElement;
    const vshowTable = find(root, ".vshow-table") as HTMLElement;
    const textField = find(root, ".text-field") as HTMLInputElement;
    const selectField = find(root, ".select-field") as HTMLSelectElement;
    const kbdProbe = find(root, ".kbd-probe") as HTMLElement;
    const markProbe = find(root, ".mark-probe") as HTMLElement;
    const outputDoc = find(root, ".maieutics-output") as HTMLElement;
    equal(
      getComputedStyle(plainBtn).backgroundColor,
      "rgb(255, 255, 255)",
      "light plain button did not use Web control surface",
    );
    equal(
      getComputedStyle(submitBtn).backgroundColor,
      "rgb(31, 95, 73)",
      "light submit button did not use Web accent token",
    );
    equal(
      getComputedStyle(authoredBtn).backgroundColor,
      "rgb(12, 34, 56)",
      "Authored scoped button style was overridden by Web output defaults",
    );
    equal(
      getComputedStyle(authoredTitle).fontSize,
      "42px",
      "Authored scoped heading style was overridden by output typography",
    );
    equal(
      getComputedStyle(authoredCode).paddingLeft,
      "0px",
      "Authored scoped inline code padding was overridden by output typography",
    );
    for (
      const [label, hiddenEl] of [
        ["button", vshowBtn],
        ["kbd", vshowKbd],
        ["table", vshowTable],
      ] as const
    ) {
      assert(
        hiddenEl.hasAttribute("hidden"),
        `v-show=false ${label} did not keep hidden attribute`,
      );
      equal(
        getComputedStyle(hiddenEl).display,
        "none",
        `v-show=false ${label} remained visible instead of display:none`,
      );
      const box = hiddenEl.getBoundingClientRect();
      assert(
        box.width === 0 && box.height === 0,
        `v-show=false ${label} occupied layout space (${box.width}x${box.height})`,
      );
    }
    equal(
      getComputedStyle(textField).borderRadius,
      "8px",
      "text input did not inherit Web control radius",
    );
    equal(
      getComputedStyle(selectField).borderRadius,
      "8px",
      "select did not inherit Web control radius",
    );
    equal(
      getComputedStyle(kbdProbe).borderBottomWidth,
      "2px",
      "kbd did not receive keycap bottom border",
    );
    equal(
      getComputedStyle(markProbe).backgroundColor,
      "rgb(254, 247, 235)",
      "mark did not receive Web mark surface",
    );
    equal(
      getComputedStyle(outputDoc).getPropertyValue("--vp-c-bg").trim(),
      "#fbfbfa",
      "SSR output --vp-c-bg did not bridge to Web light surface",
    );

    root.dataset.theme = "dark";
    await waitFor(
      () => getComputedStyle(plainBtn).backgroundColor === "rgb(31, 36, 34)",
      "Web dark theme tokens did not propagate into Shadow DOM controls",
    );
    equal(
      getComputedStyle(submitBtn).backgroundColor,
      "rgb(111, 195, 156)",
      "dark submit button did not use Web dark accent",
    );
    equal(
      getComputedStyle(outputDoc).getPropertyValue("--vp-c-bg").trim(),
      "#141716",
      "SSR output --vp-c-bg did not switch to Web dark surface",
    );

    root.dataset.theme = "high-contrast";
    await waitFor(
      () => getComputedStyle(plainBtn).backgroundColor === "rgb(20, 20, 20)",
      "Web high-contrast theme tokens did not propagate into Shadow DOM controls",
    );
    equal(
      getComputedStyle(plainBtn).borderTopColor,
      "rgb(168, 179, 172)",
      "high-contrast plain button did not use Web high-contrast control border",
    );
    equal(
      getComputedStyle(submitBtn).borderTopColor,
      "rgb(0, 0, 0)",
      "high-contrast submit button did not use Web high-contrast accent border",
    );
    delete root.dataset.theme;
    // Verify Presenter shadow roots allow both plain and scoped component CSS to override host defaults.
    const presenterHost = document.createElement("div");
    const presenterShadow = presenterHost.attachShadow({ mode: "open" });
    const presenterSheet = document.createElement("link");
    presenterSheet.rel = "stylesheet";
    presenterSheet.href = "/ui/output.css";
    const presenterLoaded = new Promise<void>((resolve, reject) => {
      presenterSheet.onload = () => resolve();
      presenterSheet.onerror = () => reject(new Error("Could not load Web output stylesheet"));
    });
    const presenterStyle = document.createElement("style");
    presenterStyle.textContent =
      ".title { font-size: 42px; } code[data-v-test] { padding: 0; } a { color: rgb(200, 10, 20); }";
    const presenterBody = document.createElement("div");
    presenterBody.innerHTML =
      `<h2 class="title">Presenter</h2><p><code data-v-test>raw</code> <a href="#p">link</a></p>`;
    presenterShadow.append(presenterSheet, presenterBody, presenterStyle);
    root.append(presenterHost);
    try {
      await presenterLoaded;
      equal(
        getComputedStyle(presenterShadow.querySelector("h2.title")!).fontSize,
        "42px",
        "Presenter plain class selector on h2 was overridden by Web output typography",
      );
      equal(
        getComputedStyle(presenterShadow.querySelector("code[data-v-test]")!).paddingLeft,
        "0px",
        "Presenter scoped code padding was overridden by Web output typography",
      );
      equal(
        getComputedStyle(presenterShadow.querySelector("a")!).color,
        "rgb(200, 10, 20)",
        "Presenter plain link color was overridden by Web output typography",
      );
    } finally {
      presenterHost.remove();
    }
    passed.push(
      "Web output stylesheet themes rendered controls and SSR variables across light, dark, and high-contrast modes",
    );
    await show(
      `<script setup>import {ref} from 'vue';const values=ref([]);const choice=ref('a');const visible=ref(false)</script>

<input class="checkbox" type="checkbox" value="x" v-model="values"><input class="radio" type="radio" value="b" v-model="choice"><p class="models">{{values.join(',')}} {{choice}}</p><p class="hidden" v-show="visible">Hidden</p>`,
    );
    await waitFor(
      () => !!find(root, ".checkbox")?.closest('[data-vue-state="mounted"]'),
      "checkbox fixture did not mount",
    );
    (find(root, ".checkbox") as HTMLInputElement).click();
    (find(root, ".radio") as HTMLInputElement).click();
    await waitFor(
      () => find(root, ".models")?.textContent === "x b",
      "array checkbox or radio model did not round-trip",
    );
    assert(find(root, ".hidden")?.hasAttribute("hidden"), "v-show did not retain its hidden state");
    passed.push(
      "protected components support checkbox arrays, radio models and visibility directives",
    );
    await show(
      `<script setup>import {ref} from 'vue';const realm=typeof window==='undefined'&&typeof document==='undefined';const result=ref('pending');fetch('/canary').then(()=>result.value='network allowed',()=>result.value='network denied')</script>\n\n<p class="network">{{result}}</p><p class="realm">{{realm}}</p>`,
    );
    await waitFor(
      () => find(root, ".network")?.textContent === "network denied",
      "authored component retained ambient network access",
    );
    equal(
      await (await fetch("/canary-count")).json(),
      0,
      "worker request escaped the network-denied CSP",
    );
    equal(find(root, ".realm")?.textContent, "true", "component retained access to the page realm");
    passed.push("authored workers cannot access the kernel network or the page realm");
    await show(
      `<script setup>import {onMounted} from 'vue';onMounted(()=>postMessage({version:1,type:'dom',commands:[['create',999,'img','',''],['prop',999,'src',location.origin+'/canary']]}))</script>

<p class="policy-fallback">Readable static output</p>`,
    );
    await waitFor(
      () => !!find(root, '[data-vue-state="failed"]') && !!find(root, ".policy-fallback"),
      "forged worker DOM escaped host validation",
    );
    equal(
      await (await fetch("/canary-count")).json(),
      0,
      "forged DOM caused an ambient network request",
    );
    passed.push("forged worker DOM commands are validated and fail locally without network access");
    await show(
      `<script setup>const block=()=>{while(true){}}</script>\n\n<button class="block" @click="block">Block worker</button>`,
    );
    await waitFor(
      () => !!find(root, ".block")?.closest('[data-vue-state="mounted"]'),
      "blocking fixture did not mount",
    );
    const block = find(root, ".block");
    assert(block instanceof HTMLButtonElement, "blocking control missing");
    block.click();
    const stop = document.createElement("button");
    stop.textContent = "Host control";
    document.body.append(stop);
    let responsive = false;
    stop.addEventListener("click", () => {
      responsive = true;
    });
    stop.click();
    assert(responsive, "component execution blocked its host control");
    await waitFor(
      () => !!find(root, '[data-vue-state="failed"]'),
      "unresponsive worker was not terminated by its owner",
    );
    assert(
      find(root, ".block")?.textContent?.includes("Block worker"),
      "worker termination discarded its readable SSR",
    );
    stop.remove();
    passed.push("busy component handlers are terminated while host controls remain responsive");
    await show(
      `<script setup>import {ref} from 'vue';const n=ref(0)</script>\n\n<button>{{n}}</button>\n\n<script setup>const other=1</script>`,
    );
    await waitFor(
      () => !!find(root, "[data-component-diagnostic]"),
      "component compile failure did not expose source diagnostics",
    );
    passed.push("invalid component output retains readable source and compiler diagnostics");
    await show("temporary-render-failure", "markdown");
    await waitFor(
      () => !!find(root, "[data-render-retry]"),
      "render transport failure did not expose local retry",
    );
    const retry = find(root, "[data-render-retry] button");
    assert(retry instanceof HTMLButtonElement, "render retry missing");
    retry.click();
    await waitFor(
      () => !!find(root, '[data-render-engine="ssr"]') && !find(root, "[data-render-retry]"),
      "render retry did not recover without resubmitting a turn",
    );
    passed.push("a rendering failure can be retried locally without repeating the Agent turn");
    const canvas = document.createElement("canvas");
    canvas.width = 1;
    canvas.height = 1;
    const context = canvas.getContext("2d");
    assert(context, "image fixture canvas missing");
    context.fillRect(0, 0, 1, 1);
    const png = await guarded(
      new Promise<Blob>((resolve, reject) =>
        canvas.toBlob(
          (blob) => blob ? resolve(blob) : reject(new Error("image fixture encoding failed")),
          "image/png",
        )
      ),
      "image fixture did not encode",
    );
    const reference = await (await fetch("/fixture/object", { method: "POST", body: png })).json();
    await show("Image object", "mime", { "image/png": reference });
    const image = root.querySelector(".maieutics-object img");
    assert(image instanceof HTMLImageElement, "binary image reference was not presented inline");
    if (!image.complete) {
      await guarded(
        new Promise<void>((resolve, reject) => {
          image.onload = () => resolve();
          image.onerror = () => reject(new Error("binary image did not decode"));
        }),
        "binary image did not load",
      );
    }
    equal(image.naturalWidth, 1, "binary object bytes changed before image presentation");
    assert(
      image.src.startsWith("blob:"),
      "image presenter exposed the kernel credential or remote object URL",
    );
    equal(root.children.length, 1, "Binary-only MIME rendered an extra turn above the object");
    assert(
      root.firstElementChild?.matches("figure.maieutics-object"),
      "The image must own its row",
    );
    await show("Image object", "mime", { "text/plain": "Image caption", "image/png": reference });
    equal(
      root.querySelector(".maieutics-plain-output")?.textContent,
      "Image caption",
      "Mixed MIME lost its text",
    );
    assert(root.querySelector(".maieutics-object img"), "Mixed MIME lost its image");
    const pdf = new Blob(["%PDF-1.4\n%%EOF\n"], { type: "application/pdf" });
    const pdfReference = await (await fetch("/fixture/object", { method: "POST", body: pdf }))
      .json();
    await show("PDF object", "mime", { "application/pdf": pdfReference });
    const download = root.querySelector(".maieutics-object a[download]");
    assert(download instanceof HTMLAnchorElement, "PDF reference did not render a download link");
    equal(root.children.length, 1, "Switching to binary-only MIME left an extra turn in the row");
    let intercepted: boolean | undefined;
    root.addEventListener("click", (event) => {
      intercepted = event.defaultPrevented;
      event.preventDefault();
    }, { once: true });
    download.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    equal(intercepted, false, "The browser host blocked the native Blob download");
    // The view's presentation value contains the tool result envelope, including its images.
    await show("Tool result", "tool", {
      tool: "capture",
      status: "ok",
      result: {
        status: "ok",
        value: { sampled: true },
        images: [{
          sha256: reference.$object.split("/").at(-1),
          size: png.size,
          mediaType: "image/png",
        }],
      },
    });
    assert(
      root.querySelector(".maieutics-object img"),
      "Tool result images were dropped from the view",
    );
    passed.push("kernel-shaped MIME and tool objects produce inline images and native downloads");
    await show("Form", "mime", {
      "application/vnd.maieutics.form+json": {
        version: 1,
        modelId: "form-1",
        state: { title: "Connecting form", fields: [] },
      },
    });
    await waitFor(
      () =>
        find(root, "h3")?.textContent === "Connected form" ||
        !!find(root, 'input[aria-label="Name"]') ||
        find(root, "form")?.textContent?.includes("Connected form") === true,
      "form did not restore state through the binary comm connection",
    ).catch(() => {
      throw new Error(
        JSON.stringify({
          mechanism: "form baseline restoration",
          notices,
          text: find(root, "form")?.textContent?.slice(0, 512),
          root: root.textContent?.slice(0, 512),
        }),
      );
    });
    root.style.setProperty("--mui-accent", "rgb(17, 51, 85)");
    root.style.setProperty("--mui-control-radius", "7px");
    const themedSubmit = find(root, 'button[type="submit"]');
    assert(themedSubmit instanceof HTMLButtonElement, "themed form submit missing");
    equal(
      getComputedStyle(themedSubmit).backgroundColor,
      "rgb(17, 51, 85)",
      "live form ignored the global accent token",
    );
    equal(
      getComputedStyle(themedSubmit).borderRadius,
      "7px",
      "live form ignored the global control radius",
    );
    const field = find(root, "input");
    assert(field instanceof HTMLInputElement, "form field missing");
    equal(
      getComputedStyle(field).borderRadius,
      "7px",
      "live form input ignored the global control radius",
    );
    field.value = "Safari";
    field.dispatchEvent(new Event("input", { bubbles: true }));
    const submit = find(root, 'button[type="submit"]');
    assert(
      submit instanceof HTMLButtonElement && !submit.disabled,
      "live form submit is unavailable",
    );
    submit.click();
    await waitFor(
      () => find(root, "form")?.textContent?.includes("Received Safari") === true,
      "form submit did not round-trip to its addressed model",
    );
    await show("Back to Markdown", "markdown");
    await waitFor(
      () => !!find(root, '[data-render-engine="ssr"]') && !find(root, "form"),
      "switching away from a form left its old shadow surface attached",
    );
    passed.push(
      "live forms restore and submit over the addressed comm plane and release on MIME replacement",
    );
    const previousWidth = root.style.width;
    root.style.width = "300px";
    try {
      await show(
        `<script setup>import {ref} from 'vue';const lines=ref(Array.from({length: 60}, (_, i) => \`Line \${i + 1}\`))</script>\n\n<div class="boundary-probe"><div class="wide-probe" style="width:900px;height:24px">Wide probe</div><p v-for="line in lines" :key="line">{{ line }}</p></div>`,
        "assistant",
      );
      await waitFor(
        () =>
          !!find(root, ".boundary-probe")?.closest('[data-vue-state="mounted"]') &&
          !!find(root, '[data-render-engine="vue"]'),
        "boundary probe component did not mount",
      );
      const componentBoundary = find(root, '[data-render-engine="vue"]');
      assert(
        componentBoundary instanceof HTMLElement,
        "component boundary was not identified",
      );
      const mountedContainer = find(root, '[data-vue-state="mounted"]');
      assert(
        mountedContainer instanceof HTMLElement,
        "mounted component container was not identified",
      );
      equal(
        componentBoundary.style.getPropertyValue("max-height"),
        "",
        "protected component unexpectedly capped host max-height",
      );
      equal(
        componentBoundary.style.getPropertyValue("overflow-x"),
        "auto",
        "protected component did not enable horizontal scrolling on host boundary",
      );
      equal(
        mountedContainer.style.getPropertyValue("max-height"),
        "",
        "protected component unexpectedly capped container max-height",
      );
      equal(
        mountedContainer.style.getPropertyValue("overflow-x"),
        "auto",
        "protected component did not enable horizontal scrolling on mounted container",
      );
      equal(
        componentBoundary.style.getPropertyPriority("contain"),
        "important",
        "protected component did not contain its host boundary",
      );
      equal(
        mountedContainer.style.getPropertyPriority("isolation"),
        "important",
        "protected component did not isolate its mounted container",
      );
      assert(
        componentBoundary.getBoundingClientRect().height > 1000,
        `protected component should expand inline to its full natural height (got ${componentBoundary.getBoundingClientRect().height}px)`,
      );
      const horizontalOverflow = mountedContainer.scrollWidth - mountedContainer.clientWidth;
      assert(
        horizontalOverflow >= 500,
        `wide protected component content was clipped instead of scrolling horizontally (overflow=${horizontalOverflow}px)`,
      );
      mountedContainer.scrollLeft = 200;
      assert(
        mountedContainer.scrollLeft >= 150,
        `wide protected component did not scroll horizontally (scrollLeft=${mountedContainer.scrollLeft}px)`,
      );
      await show("Plain boundary probe", "markdown");
      await waitFor(
        () =>
          !!find(root, '[data-render-engine="ssr"]') &&
          find(root, ".maieutics-output")?.textContent?.includes("Plain boundary probe") === true &&
          !find(root, ".boundary-probe"),
        "plain Markdown did not replace the protected component",
      );
      equal(
        componentBoundary.style.getPropertyValue("max-height"),
        "",
        "component host max-height leaked into Markdown",
      );
      equal(
        componentBoundary.style.getPropertyPriority("contain"),
        "",
        "component host containment leaked into Markdown",
      );
      equal(
        componentBoundary.style.getPropertyPriority("overflow-x"),
        "",
        "component host horizontal overflow leaked into Markdown",
      );
      equal(
        componentBoundary.style.getPropertyValue("transform"),
        "",
        "component host transform leaked into Markdown",
      );
    } finally {
      root.style.width = previousWidth;
    }
    passed.push(
      "protected components render fully inline, scroll wide content horizontally, and restore host styles on leave",
    );
    const streamingIntro = "Intro paragraph\n\nHeader | Value\n| ---";
    await show(streamingIntro, "markdown", undefined, true);
    await waitFor(
      () =>
        find(root, ".maieutics-output p")?.textContent?.includes("Intro paragraph") === true &&
        !!find(root, '[data-render-engine="ssr"]'),
      "streaming intro did not commit its enhanced output",
    );
    const outputRoot = find(root, ".maieutics-output p")?.getRootNode();
    assert(outputRoot instanceof ShadowRoot, "streaming output lost its shadow boundary");
    const streamingLink = find(root, 'link[rel="stylesheet"]');
    const introParagraph = find(root, ".maieutics-output p");
    await show(streamingIntro + " | ---\n| A |", "markdown", undefined, true);
    await waitFor(
      () =>
        !!find(root, ".maieutics-output table") &&
        !!find(root, '[data-render-engine="ssr"]'),
      "streaming table did not commit",
    );
    equal(
      find(root, ".maieutics-output p"),
      introParagraph,
      "streaming table reinterpretation replaced completed content",
    );
    const streamingTable = find(root, ".maieutics-output table");
    await show(streamingIntro + " | ---\n| A | longer |", "markdown", undefined, true);
    await waitFor(
      () => find(root, ".maieutics-output table")?.textContent?.includes("longer") === true,
      "streaming table growth did not commit",
    );
    equal(
      find(root, ".maieutics-output table"),
      streamingTable,
      "streaming table growth replaced its stable table node",
    );
    equal(
      find(root, ".maieutics-output p")?.getRootNode(),
      outputRoot,
      "streaming table growth changed the render root",
    );
    equal(
      find(root, 'link[rel="stylesheet"]'),
      streamingLink,
      "streaming table growth replaced the persistent stylesheet",
    );
    await show("Back to plain Markdown", "markdown");
    passed.push(
      "the browser presentation keeps render roots, tables and theme styles stable across streamed Markdown",
    );
  } finally {
    lifetime.abort();
    surface.dispose();
    await presentation.dispose();
    root.remove();
  }
  const urls = new Set<string>();
  const revoked = new Set<string>();
  const create = URL.createObjectURL;
  const revoke = URL.revokeObjectURL;
  URL.createObjectURL = (blob) => {
    const url = create(blob);
    urls.add(url);
    return url;
  };
  URL.revokeObjectURL = (url) => {
    revoked.add(url);
    revoke(url);
  };
  let reads = 0;
  let cancelled = false;
  const resources = new PresentationResources((_hash, signal) => {
    reads++;
    const stream = new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new Uint8Array([0, 255, 13]));
        controller.close();
      },
    });
    signal.addEventListener("abort", () => {
      cancelled = true;
    }, { once: true });
    return Promise.resolve(stream);
  });
  const mediaRoot = document.createElement("div");
  document.body.append(mediaRoot);
  try {
    const ref = { sha256: "b".repeat(64), size: 3, mediaType: "application/pdf" };
    const firstDraw = new AbortController();
    await resources.render("a", [ref], mediaRoot, firstDraw.signal);
    const url = mediaRoot.querySelector("a")?.href;
    firstDraw.abort();
    await resources.render("a", [ref], mediaRoot, new AbortController().signal);
    equal(reads, 1, "content revisions duplicated a binary object transfer");
    equal(
      mediaRoot.querySelector("a")?.href,
      url,
      "content revision replaced its row's leased URL",
    );
    resources.release("a");
    for (let index = 1; index <= 17; index++) {
      const hash = index.toString(16).padStart(64, "0");
      await resources.render(
        "next",
        [{ ...ref, sha256: hash }],
        mediaRoot,
        new AbortController().signal,
      );
      resources.release("next");
    }
    assert(revoked.size >= 2, "binary object cache did not evict unpinned URLs at capacity");
    await resources.render(
      "oversized",
      [{ ...ref, size: 24 * 1024 * 1024 + 1 }],
      mediaRoot,
      new AbortController().signal,
    );
    assert(
      !mediaRoot.querySelector("a"),
      "oversized object was admitted to the presentation cache",
    );
    await resources.dispose();
    assert(cancelled, "object cache disposal did not cancel its owned reads");
    equal(revoked.size, urls.size, "object cache disposal leaked a Blob URL");
    passed.push(
      "binary presentation leases survive revisions and evict and revoke every owned URL",
    );
  } finally {
    await resources.dispose();
    URL.createObjectURL = create;
    URL.revokeObjectURL = revoke;
    mediaRoot.remove();
  }
  const offline = passiveHost();
  const passive = document.createElement("div");
  document.body.append(passive);
  const frozen = offline.host.mountBlock(passive);
  try {
    await frozen.render({
      id: "offline",
      ordinal: 0,
      kind: "message",
      state: "sealed",
      interactionId: "snapshot",
      contentRevision: "1",
      preview: "snapshot",
    }, {
      entryId: "offline",
      revision: "1",
      text: "Snapshot source",
      presentation: {
        version: 1,
        kind: "mime",
        value: {
          "application/vnd.maieutics.vue+json": {
            version: 1,
            source: "<script setup>while(true){}</script>",
            format: "sfc",
          },
          "text/plain": "Snapshot source",
        },
      },
    }, new AbortController().signal);
    equal(passive.textContent, "Snapshot source", "offline MIME marker granted executable output");
    assert(!find(passive, "[data-vue-state]"), "offline output opened a live worker");
    passed.push("portable snapshot execution markers remain passive without a live capability");
  } finally {
    frozen.dispose();
    await offline.dispose();
    passive.remove();
  }
  return passed;
}
