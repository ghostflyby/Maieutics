import { nextTick } from "vue";
import { ConversationFindHighlights, findTextMatches } from "../core/find.ts";
import {
  type ConversationEntry,
  type ConversationHistoryBinding,
  type ConversationHost,
  type ConversationPage,
  ConversationRuntime,
  type ConversationSource,
  type ConversationViewState,
  type mountConversationHistory,
  type TextContent,
} from "../mod.ts";
import { formatConversationMessage } from "../localization.ts";
import { createConversationSurfaces } from "../../maieutics-output-client/conversation.ts";
import type { OutputMessage } from "../../maieutics-output-client/mod.ts";
import type {
  HistoryHit,
  HistorySearchPage,
} from "../../maieutics-frontend/frontendConversation.ts";
import { assert, equal, waitFor } from "./browser_assertions.ts";

function highlightRegistry(): Map<string, Set<Range> & { priority: number }> | undefined {
  return (CSS as unknown as {
    highlights?: Map<string, Set<Range> & { priority: number }>;
  }).highlights;
}

function checkDomFind(): string[] {
  const passed: string[] = [];
  const host = document.createElement("div");
  host.innerHTML = [
    "<p>Hello <strong>wo</strong>rld, 你好 World and needle needle</p>",
    "<pre><code>needle</code></pre>",
    "<table><tr><td>Needle</td><td>世界</td></tr></table>",
    "<details><summary>needle summary</summary><p>needle hidden</p></details>",
  ].join("");
  const shadowHost = document.createElement("div");
  const shadow = shadowHost.attachShadow({ mode: "open" });
  shadow.innerHTML = "<p>Shadow <em>needle</em> and 世界</p>";
  host.append(shadowHost);
  document.body.append(host);
  try {
    const world = findTextMatches(host, "world");
    equal(world.length, 2, "find did not match across inline emphasis or mixed text");
    equal(world[0].toString(), "world", "inline formatting split the matched range");
    equal(
      findTextMatches(host, "世界").length,
      2,
      "mixed Chinese and Latin text did not map table and shadow-root occurrences",
    );
    const closed = findTextMatches(host, "needle");
    equal(
      closed.length,
      6,
      "find did not skip closed-details content or include code, table and shadow roots",
    );
    equal(
      closed.filter((range) => range.startContainer.getRootNode() === shadow).length,
      1,
      "find missed the shadow-root occurrence",
    );
    host.querySelector("details")!.open = true;
    equal(
      findTextMatches(host, "needle").length,
      7,
      "opening details did not expose its second occurrence",
    );
    passed.push("find maps occurrences across inline markup, code, tables and shadow roots");

    const registry = highlightRegistry();
    const highlights = new ConversationFindHighlights();
    const ranges = findTextMatches(host, "needle");
    const supported = highlights.apply(ranges[0], ranges.slice(1));
    if (registry && supported) {
      assert(registry.has("maieutics-find-active"), "active highlight was not registered");
      const active = registry.get("maieutics-find-active");
      const secondary = registry.get("maieutics-find-secondary");
      assert(active && secondary, "secondary highlight was not registered");
      equal(active.size, 1, "active highlight must contain one range");
      equal(secondary.size, ranges.length - 1, "secondary highlight lost occurrences");
      equal(active.priority, 1, "active highlight did not outrank secondary ranges");
      assert(
        shadow.adoptedStyleSheets.length > 0,
        "shadow root did not receive the highlight stylesheet",
      );
      highlights.clear();
      assert(!registry.has("maieutics-find-active"), "active highlight survived clear");
      assert(!registry.has("maieutics-find-secondary"), "secondary highlight survived clear");
      equal(shadow.adoptedStyleSheets.length, 0, "shadow highlight stylesheet survived clear");
      passed.push("custom highlight ownership keeps active and secondary ranges distinct");
    }
    highlights.dispose();
  } finally {
    host.remove();
  }
  return passed;
}

function fixtureEntries(): {
  source: ConversationSource;
  entries: ConversationEntry[];
  texts: Map<string, TextContent>;
} {
  const entries: ConversationEntry[] = [
    {
      id: "entry-0",
      ordinal: 0,
      interactionId: "turn-1",
      kind: "message",
      contentRevision: "0",
      preview: "Alpha needle needle 你好 needle",
      state: "sealed",
    },
    {
      id: "entry-1",
      ordinal: 1,
      interactionId: "turn-1",
      kind: "message",
      contentRevision: "0",
      preview: "Second needle",
      state: "sealed",
    },
  ];
  const texts = new Map<string, TextContent>([
    ["entry-0", {
      entryId: "entry-0",
      revision: "0",
      text: "Alpha needle needle 你好 needle",
      presentation: { version: 1, kind: "markdown" },
    }],
    ["entry-1", {
      entryId: "entry-1",
      revision: "0",
      text: "Second needle",
      presentation: { version: 1, kind: "markdown" },
    }],
  ]);
  const source: ConversationSource = {
    readPage(_query, signal): Promise<ConversationPage> {
      signal.throwIfAborted();
      return Promise.resolve({
        sessionId: "find-session",
        epoch: "find-epoch",
        revision: "1",
        total: entries.length,
        entries,
      });
    },
    readContent(id, _revision, signal): Promise<TextContent> {
      signal.throwIfAborted();
      const content = texts.get(id);
      return content
        ? Promise.resolve(content)
        : Promise.reject(new Error("missing_fixture_content"));
    },
  };
  return { source, entries, texts };
}

async function checkFindSurface(
  artifact: { mountConversationHistory: typeof mountConversationHistory },
): Promise<string[]> {
  const passed: string[] = [];
  const { source, texts } = fixtureEntries();
  const runtime = new ConversationRuntime("find-session", source);
  await runtime.loadPage();
  const view: ConversationViewState = runtime.attachView("find-view");
  view.setDraft("preserved draft");
  const root = document.createElement("div");
  root.style.height = "600px";
  const focusTarget = document.createElement("button");
  focusTarget.textContent = "Focus target";
  document.body.append(focusTarget, root);
  const states: { open: boolean; blocked: boolean }[] = [];
  const hits: HistoryHit[] = [
    {
      runId: "turn-1",
      messageIndex: 0,
      role: "assistant",
      excerpt: "Alpha needle needle 你好 needle",
      query: "needle",
      occurrence: 0,
      occurrenceCount: 3,
    },
    {
      runId: "turn-1",
      messageIndex: 0,
      role: "assistant",
      excerpt: "needle needle",
      query: "needle",
      occurrence: 1,
      occurrenceCount: 3,
    },
    {
      runId: "turn-1",
      messageIndex: 0,
      role: "assistant",
      excerpt: "needle 你好 needle",
      query: "needle",
      occurrence: 2,
      occurrenceCount: 3,
    },
    {
      runId: "turn-1",
      messageIndex: 1,
      role: "assistant",
      excerpt: "Second needle",
      query: "needle",
      occurrence: 0,
      occurrenceCount: 1,
    },
  ];
  const lateSearch = Promise.withResolvers<HistorySearchPage>();
  let errorCalls = 0;
  let expiredCalls = 0;
  const host: ConversationHost = {
    writeText: () => Promise.resolve(),
    mountBlock(element) {
      const shadow = element.attachShadow({ mode: "open" });
      return {
        render(entry) {
          shadow.innerHTML = entry.id === "entry-0"
            ? "<p>Alpha <em>needle</em> needle 你好 needle</p>"
            : "<p>Second needle</p>";
          return Promise.resolve();
        },
        dispose() {
          shadow.replaceChildren();
        },
      };
    },
    find: {
      hostShortcuts: true,
      async search(query, cursor, signal): Promise<HistorySearchPage> {
        signal.throwIfAborted();
        if (query === "error") {
          errorCalls++;
          throw new Error("fixture_search_failed");
        }
        if (query === "expired") {
          expiredCalls++;
          if (expiredCalls === 2) {
            throw Object.assign(new Error("fixture_history_snapshot_expired"), {
              code: "history_snapshot_expired",
            });
          }
          if (cursor === undefined) {
            return { coverage: "durable", hits: [hits[0]], cursor: "next" };
          }
          return { coverage: "durable", hits: [hits[1]] };
        }
        if (query === "late") return await lateSearch.promise;
        if (query === "incomplete") {
          return {
            coverage: "durable",
            hits: Array.from({ length: 32 }, (_, index) => hits[index % hits.length]),
            cursor: cursor ?? "more",
            incomplete: true,
          };
        }
        if (query === "projection-incomplete") {
          return { coverage: "durable", hits: [hits[0]], incomplete: true };
        }
        if (query === "projection-empty") {
          return { coverage: "durable", hits: [], incomplete: true };
        }
        return {
          coverage: "durable",
          hits: query === "needle" ? hits : [],
        };
      },
      locate(hit, signal) {
        signal.throwIfAborted();
        return Promise.resolve({
          available: true,
          epoch: runtime.projection.epoch,
          entryId: hit.messageIndex === 0 ? "entry-0" : "entry-1",
          ordinal: hit.messageIndex,
          revision: "0",
          query: hit.query,
          occurrence: hit.occurrence,
          occurrenceCount: hit.occurrenceCount,
        });
      },
      state(value) {
        states.push(value);
      },
    },
  };
  const handle = artifact.mountConversationHistory(root, { view, host });
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="entry-0"] .mui-rendered'),
      "find fixture did not create its rich content host",
    );
    const initialShadow = root.querySelector<HTMLElement>(
      '[data-entry-id="entry-0"] .mui-rendered',
    )?.shadowRoot;
    assert(initialShadow, "find fixture did not attach its shadow root");
    await waitFor(
      () => initialShadow.textContent?.includes("needle") === true,
      "find fixture did not render its rich content",
      initialShadow,
    );
    focusTarget.focus();
    handle.update({
      view,
      host,
      findRequest: { sequence: 1, kind: "open" },
    });
    await waitFor(
      () => !!root.querySelector<HTMLInputElement>(".mui-find-input"),
      "find command did not open the editor-local widget",
    );
    const input = root.querySelector<HTMLInputElement>(".mui-find-input");
    assert(input, "find command did not open the editor-local widget");
    equal(document.activeElement, input, "opening find did not focus its input");
    input.value = "needle";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "find did not report the first occurrence count",
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    const registry = highlightRegistry();
    assert(registry, "CSS Custom Highlight API is unavailable in the browser harness");
    const active = registry.get("maieutics-find-active");
    const secondary = registry.get("maieutics-find-secondary");
    assert(active && secondary, "find highlights were not registered");
    equal(active.size, 1, "find active highlight lost its single range");
    equal(secondary.size, 3, "find secondary highlights did not cover every mounted occurrence");
    const activeRange = [...active][0];
    equal(activeRange.toString(), "needle", "find active range does not cover the query");
    const rendered = root.querySelector<HTMLElement>('[data-entry-id="entry-0"] .mui-rendered');
    assert(rendered?.shadowRoot, "find fixture lost its rendered shadow root");
    equal(
      activeRange.startContainer.getRootNode(),
      rendered.shadowRoot,
      "find active range did not map into the shadow root",
    );
    assert(
      rendered.shadowRoot.adoptedStyleSheets.length > 0,
      "find did not style highlights inside the shadow root",
    );
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "find fixture lost its viewport");
    const rangeRect = activeRange.getBoundingClientRect();
    const viewportRect = viewport.getBoundingClientRect();
    assert(
      rangeRect.bottom > viewportRect.top && rangeRect.top < viewportRect.bottom,
      "find did not scroll the actual match into view",
    );
    equal(
      document.activeElement,
      input,
      "a find hit stole focus from the find input",
    );
    passed.push("find opens, highlights repeated matches inside shadow roots and scrolls to them");

    input.value = "late";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "Searching…",
      "find did not expose its in-flight search state",
    );
    input.value = "needle";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "replacement query did not restore current results",
    );
    lateSearch.resolve({ coverage: "durable", hits });
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    equal(
      root.querySelector(".mui-find-count")?.textContent,
      "1 of 4",
      "late search response replaced the newer query results",
    );
    passed.push("find discards late search responses after a rapid query edit");

    input.dispatchEvent(
      new KeyboardEvent("keydown", {
        key: "Enter",
        isComposing: true,
        bubbles: true,
        cancelable: true,
      }),
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    equal(
      root.querySelector(".mui-find-count")?.textContent,
      "1 of 4",
      "IME confirmation advanced find",
    );
    root.querySelector(".mui-find")?.dispatchEvent(
      new Event("submit", { bubbles: true, cancelable: true }),
    );
    await nextTick();
    equal(
      root.querySelector(".mui-find-count")?.textContent,
      "1 of 4",
      "form submission advanced find during composition",
    );
    input.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }),
    );
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "2 of 4",
      "Enter did not advance within the same message",
    );
    handle.update({ view, host, findRequest: { sequence: 2, kind: "previous" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "previous match did not step back",
    );
    handle.update({ view, host, findRequest: { sequence: 3, kind: "previous" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "4 of 4",
      "previous match did not wrap at the start",
    );
    handle.update({ view, host, findRequest: { sequence: 4, kind: "next" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "next match did not wrap at the end",
    );
    input.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }),
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    assert(
      root.querySelector(".mui-find"),
      "the shared widget closed a host-owned Escape shortcut",
    );
    handle.update({ view, host, findRequest: { sequence: 5, kind: "close" } });
    await waitFor(() => !root.querySelector(".mui-find"), "close find did not dismiss the widget");
    assert(!registry.has("maieutics-find-active"), "close find retained active highlights");
    assert(!registry.has("maieutics-find-secondary"), "close find retained secondary highlights");
    equal(
      rendered.shadowRoot.adoptedStyleSheets.length,
      0,
      "close find retained its shadow stylesheet",
    );
    equal(document.activeElement, focusTarget, "close find did not restore prior focus");
    equal(view.draft, "preserved draft", "close find changed the draft");
    equal(view.selection, undefined, "close find changed message selection");
    passed.push("find navigation wraps and closing clears ranges, styles and focus state");

    view.reveal({
      available: true,
      epoch: runtime.projection.epoch,
      entryId: "entry-1",
      ordinal: 1,
      revision: "0",
      query: "needle",
      occurrence: 0,
      occurrenceCount: 1,
    });
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    await nextTick();
    equal(
      (document.activeElement as HTMLElement | null)?.dataset.entryId,
      "entry-1",
      "ordinary history search reveal no longer focuses its target",
    );
    passed.push("history search reveals with location metadata still use normal focus");

    handle.update({ view, host, findRequest: { sequence: 6, kind: "open" } });
    await waitFor(
      () => !!root.querySelector<HTMLInputElement>(".mui-find-input"),
      "find did not reopen",
    );
    const reopened = root.querySelector<HTMLInputElement>(".mui-find-input");
    assert(reopened, "find did not reopen");
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "find did not restore its query after reopening",
    );
    texts.set("entry-0", {
      entryId: "entry-0",
      revision: "1",
      text: "Alpha needle needle 你好 needle",
      presentation: { version: 1, kind: "markdown" },
    });
    const current = runtime.projection.find("entry-0");
    assert(current, "find fixture lost its target entry");
    const epoch = runtime.projection.epoch;
    assert(epoch, "find fixture lost its projection epoch");
    runtime.apply({
      epoch,
      baseRevision: runtime.projection.revision,
      revision: "2",
      total: runtime.projection.total,
      operations: [{ type: "upsert", entry: { ...current, contentRevision: "1" } }],
    });
    await waitFor(
      () =>
        root.querySelector(".mui-find-notice")?.textContent ===
          "This search result changed. Search again.",
      "find did not invalidate a result after the entry revision changed",
    );
    assert(
      !registry.has("maieutics-find-active") && !registry.has("maieutics-find-secondary"),
      "find retained highlights for a stale revision",
    );
    passed.push("find binds results to the transcript epoch, entry and revision");

    reopened.value = "missing";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "No matches",
      "find did not distinguish a query with no matches",
    );
    reopened.value = "error";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "Search failed. Try again.",
      "find did not distinguish a failed request",
    );
    const errorAttempts = errorCalls;
    reopened.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }));
    await waitFor(
      () => errorCalls > errorAttempts,
      "find did not retry a query from the error state",
    );
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "Search failed. Try again.",
      "find did not return to the failed state after retrying",
    );
    reopened.value = "expired";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 2",
      "find did not recover from an expired search cursor",
    );
    equal(expiredCalls, 4, "find did not retry an expired search once from the first page");
    reopened.value = "incomplete";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () =>
        root.querySelector(".mui-find-count")?.textContent ===
          "1 of 500+ (more matches exist)",
      "find presented a capped page as a complete count",
    );
    await waitFor(
      () =>
        root.querySelector("[data-find-quality]")?.textContent?.trim() ===
          "Some messages were searched as source text only.",
      "find hid projection quality when the result count was also truncated",
    );
    reopened.value = "projection-incomplete";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 1",
      "find did not mark a projection fallback as incomplete",
    );
    await waitFor(
      () =>
        root.querySelector("[data-find-quality]")?.textContent?.trim() ===
          "Some messages were searched as source text only.",
      "find did not show the projection quality notice",
    );
    reopened.value = "projection-empty";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "No matches",
      "find did not preserve the no-match state for a projection fallback",
    );
    await waitFor(
      () =>
        root.querySelector("[data-find-quality]")?.textContent?.trim() ===
          "Some messages were searched as source text only.",
      "find hid projection quality when there were no matches",
    );
    handle.update({ view, host, findRequest: { sequence: 7, kind: "close" } });
    await waitFor(() => !root.querySelector(".mui-find"), "find did not close after error states");
    passed.push("find distinguishes no matches, failed requests and incomplete results");
    assert(states.some((state) => state.open), "find never reported its open state");
    assert(states.at(-1)?.open === false, "find did not report its closed state");
  } finally {
    handle.unmount();
    view.dispose();
    await runtime.dispose();
    focusTarget.remove();
    root.remove();
  }
  return passed;
}

async function checkAsyncRenderCommit(
  artifact: { mountConversationHistory: typeof mountConversationHistory },
): Promise<string[]> {
  const passed: string[] = [];
  const text = "Alpha needle needle 你好 needle";
  const entry: ConversationEntry = {
    id: "entry-0",
    ordinal: 0,
    interactionId: "turn-1",
    kind: "message",
    contentRevision: "0",
    preview: text,
    state: "sealed",
  };
  const source: ConversationSource = {
    readPage(_query, signal): Promise<ConversationPage> {
      signal.throwIfAborted();
      return Promise.resolve({
        sessionId: "commit-session",
        epoch: "commit-epoch",
        revision: "1",
        total: 1,
        entries: [entry],
      });
    },
    readContent(id, _revision, signal): Promise<TextContent> {
      signal.throwIfAborted();
      return id === entry.id
        ? Promise.resolve({
          entryId: entry.id,
          revision: "0",
          text,
          presentation: { version: 1, kind: "markdown" },
        })
        : Promise.reject(new Error("missing_fixture_content"));
    },
  };
  const runtime = new ConversationRuntime("commit-session", source);
  await runtime.loadPage();
  const view = runtime.attachView("commit-view");
  const root = document.createElement("div");
  root.style.height = "600px";
  document.body.append(root);
  let commitSequence = 0;
  const mounted: {
    history?: { update(binding: ConversationHistoryBinding): void };
    host?: ConversationHost;
  } = {};
  const renders: OutputMessage[] = [];
  const surfaces = createConversationSurfaces(
    (message) => {
      const value = message as { source?: string; type?: string };
      if (value.source === "maieutics-output" && value.type === "render") {
        renders.push(message as OutputMessage);
      }
    },
    "",
    formatConversationMessage,
    false,
    undefined,
    {
      onCommit: () => {
        commitSequence++;
        if (mounted.history && mounted.host) {
          mounted.history.update({
            view,
            host: mounted.host,
            blockCommitSequence: commitSequence,
          });
        }
      },
    },
  );
  const hits: HistoryHit[] = [0, 1].map((occurrence) => ({
    runId: "turn-1",
    messageIndex: 0,
    role: "assistant",
    excerpt: text,
    query: "needle",
    occurrence,
    occurrenceCount: 3,
  }));
  const worldHit: HistoryHit = {
    runId: "turn-1",
    messageIndex: 0,
    role: "assistant",
    excerpt: "Alpha world needle needle 你好 needle",
    query: "world",
    occurrence: 0,
    occurrenceCount: 1,
  };
  const host: ConversationHost = {
    writeText: () => Promise.resolve(),
    mountBlock: surfaces.mountBlock,
    find: {
      hostShortcuts: true,
      search(query, _cursor, signal): Promise<HistorySearchPage> {
        signal.throwIfAborted();
        return Promise.resolve({
          coverage: "durable",
          hits: query === "needle" ? hits : query === "world" ? [worldHit] : [],
        });
      },
      locate(hit, signal) {
        signal.throwIfAborted();
        return Promise.resolve({
          available: true,
          epoch: runtime.projection.epoch,
          entryId: entry.id,
          ordinal: entry.ordinal,
          revision: "0",
          query: hit.query,
          occurrence: hit.occurrence,
          occurrenceCount: hit.occurrenceCount,
        });
      },
    },
  };
  mounted.host = host;
  const handle = artifact.mountConversationHistory(root, {
    view,
    host,
    blockCommitSequence: commitSequence,
  });
  mounted.history = handle;
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="entry-0"] .mui-rendered [data-markdown-index]'),
      "real output renderer did not prepare its Markdown fallback",
    );
    const markdown = root.querySelector<HTMLElement>(
      '[data-entry-id="entry-0"] .mui-rendered [data-markdown-index]',
    );
    assert(markdown?.shadowRoot, "real output renderer did not attach its Markdown shadow root");
    await waitFor(
      () => markdown.shadowRoot?.textContent?.includes("needle") === true,
      "real output renderer did not populate its Markdown fallback",
      markdown.shadowRoot,
    );
    assert(renders.length > 0, "real output renderer did not send a render request");
    handle.update({
      view,
      host,
      blockCommitSequence: commitSequence,
      findRequest: { sequence: 1, kind: "open" },
    });
    await waitFor(
      () => !!root.querySelector<HTMLInputElement>(".mui-find-input"),
      "find did not open over the real output renderer",
    );
    const input = root.querySelector<HTMLInputElement>(".mui-find-input");
    assert(input, "find input missing over the real output renderer");
    input.value = "needle";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 2",
      "find did not locate the Markdown fallback occurrence",
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    const registry = highlightRegistry();
    assert(registry, "CSS Custom Highlight API is unavailable in the browser harness");
    const before = registry.get("maieutics-find-active");
    assert(before && before.size === 1, "find did not highlight the Markdown fallback");
    const beforeRange = [...before][0];
    const beforeRoot = beforeRange.startContainer.getRootNode();
    const request = renders.at(-1);
    assert(request, "real output renderer did not retain its render request");
    await surfaces.receive({
      ...request,
      type: "rendered",
      html:
        '<div style="height: 1200px">spacer</div><div data-find-wide style="width: 240px; overflow-x: auto"><div style="width: 1200px; padding-left: 800px"><p>Alpha <em>wo</em>rld needle needle 你好 needle</p></div></div>',
      css: "",
    });
    await waitFor(
      () =>
        (root.querySelector<HTMLElement>(".mui-slot")?.getBoundingClientRect().height ?? 0) > 1000,
      "async render commit did not remeasure the taller virtual slot",
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    await nextTick();
    const historyRoot = root.querySelector<HTMLElement>(".mui-history");
    assert(historyRoot, "find fixture lost its history surface");
    await waitFor(
      () => historyRoot.dataset.findVisible === "true",
      "find did not make the async target visible inside nested clipping containers",
    );
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "find fixture lost its viewport");
    const isVisible = (range: Range): boolean => {
      const rect = range.getBoundingClientRect();
      if (!rect.width && !rect.height) return false;
      const bounds = viewport.getBoundingClientRect();
      return rect.bottom > bounds.top && rect.top < bounds.bottom;
    };
    const after = registry.get("maieutics-find-active");
    assert(after && after.size === 1, "async render commit lost the active highlight");
    const afterRange = [...after][0];
    const afterRoot = afterRange.startContainer.getRootNode();
    assert(afterRoot instanceof ShadowRoot, "async render left its shadow root");
    const wide = afterRoot.querySelector<HTMLElement>("[data-find-wide]");
    assert(wide, "find fixture lost its nested horizontal scroll container");
    assert(wide.scrollLeft > 0, "find did not scroll the nested horizontal container");
    equal(afterRange.toString(), "needle", "async render commit changed the matched text");
    assert(
      afterRange.startContainer.isConnected,
      "async render commit left the highlight attached to a detached node",
    );
    equal(
      afterRange.startContainer.getRootNode(),
      beforeRoot,
      "async render commit did not rebuild the range in its committed shadow root",
    );
    assert(afterRange !== beforeRange, "async render commit retained the obsolete range");
    assert(
      commitSequence >= 2,
      "async render commit did not notify the host after replacing visible output",
    );
    assert(
      isVisible(afterRange),
      "async render commit left the active match outside the viewport",
    );
    passed.push("async enhanced rendering rebuilds find ranges after committing its DOM");
    viewport.dispatchEvent(new WheelEvent("wheel", { bubbles: true, deltaY: -100 }));
    viewport.scrollTop = 0;
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    commitSequence++;
    handle.update({ view, host, blockCommitSequence: commitSequence });
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    const afterUserScroll = registry.get("maieutics-find-active");
    assert(afterUserScroll && afterUserScroll.size === 1, "user scroll lost the active highlight");
    assert(
      !isVisible([...afterUserScroll][0]),
      "async render commit stole the user's scroll position",
    );
    handle.update({
      view,
      host,
      blockCommitSequence: commitSequence,
      findRequest: { sequence: 2, kind: "next" },
    });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "2 of 2",
      "find did not advance after the user scrolled",
    );
    await waitFor(
      () => historyRoot.dataset.findVisible === "true",
      "find did not scroll the next match into view after user navigation",
    );
    await nextTick();
    const nextHighlight = registry.get("maieutics-find-active");
    assert(nextHighlight && nextHighlight.size === 1, "next match was not highlighted");
    assert(
      isVisible([...nextHighlight][0]),
      "find did not scroll the next match into view after user navigation",
    );
    passed.push("find keeps the target visible after layout changes without stealing user scroll");
    input.value = "world";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 1",
      "find did not search the committed Markdown projection",
    );
    await nextTick();
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    const worldHighlight = registry.get("maieutics-find-active");
    assert(worldHighlight && worldHighlight.size === 1, "cross-format hit was not highlighted");
    const worldRange = [...worldHighlight][0];
    equal(worldRange.toString(), "world", "cross-format hit did not span inline emphasis");
    assert(
      worldRange.startContainer !== worldRange.endContainer,
      "cross-format hit did not map across rendered text nodes",
    );
    passed.push("find maps a committed Markdown query across inline formatting");
  } finally {
    handle.unmount();
    view.dispose();
    await runtime.dispose();
    await surfaces.dispose();
    root.remove();
  }
  return passed;
}

export async function runFindConformance(
  artifact: { mountConversationHistory: typeof mountConversationHistory },
): Promise<string[]> {
  return [
    ...checkDomFind(),
    ...await checkFindSurface(artifact),
    ...await checkAsyncRenderCommit(artifact),
  ];
}
