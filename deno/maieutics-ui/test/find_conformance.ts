import { nextTick } from "vue";
import { ConversationFindHighlights, findTextMatches } from "../core/find.ts";
import {
  type ConversationEntry,
  type ConversationHost,
  type ConversationPage,
  ConversationRuntime,
  type ConversationSource,
  type ConversationViewState,
  type mountConversationHistory,
  type TextContent,
} from "../mod.ts";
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
  const { source } = fixtureEntries();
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
      async search(query, cursor, signal): Promise<HistorySearchPage> {
        signal.throwIfAborted();
        if (query === "error") throw new Error("fixture_search_failed");
        if (query === "late") return await lateSearch.promise;
        if (query === "incomplete") {
          return {
            coverage: "durable",
            hits: Array.from({ length: 32 }, (_, index) => hits[index % hits.length]),
            cursor: cursor ?? "more",
          };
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

    handle.update({ view, host, findRequest: { sequence: 2, kind: "next" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "2 of 4",
      "next match did not advance within the same message",
    );
    handle.update({ view, host, findRequest: { sequence: 3, kind: "previous" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "previous match did not step back",
    );
    handle.update({ view, host, findRequest: { sequence: 4, kind: "previous" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "4 of 4",
      "previous match did not wrap at the start",
    );
    handle.update({ view, host, findRequest: { sequence: 5, kind: "next" } });
    await waitFor(
      () => root.querySelector(".mui-find-count")?.textContent === "1 of 4",
      "next match did not wrap at the end",
    );
    handle.update({ view, host, findRequest: { sequence: 6, kind: "close" } });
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

    handle.update({ view, host, findRequest: { sequence: 7, kind: "open" } });
    await waitFor(
      () => !!root.querySelector<HTMLInputElement>(".mui-find-input"),
      "find did not reopen",
    );
    const reopened = root.querySelector<HTMLInputElement>(".mui-find-input");
    assert(reopened, "find did not reopen");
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
    reopened.value = "incomplete";
    reopened.dispatchEvent(new Event("input", { bubbles: true }));
    await waitFor(
      () =>
        root.querySelector(".mui-find-count")?.textContent ===
          "1 of 500+ (more matches exist)",
      "find presented a capped page as a complete count",
    );
    handle.update({ view, host, findRequest: { sequence: 8, kind: "close" } });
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

export async function runFindConformance(
  artifact: { mountConversationHistory: typeof mountConversationHistory },
): Promise<string[]> {
  return [
    ...checkDomFind(),
    ...await checkFindSurface(artifact),
  ];
}
