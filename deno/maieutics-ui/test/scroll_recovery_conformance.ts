import { nextTick } from "vue";
import { ConversationRuntime, type mountConversationHistory } from "../mod.ts";
import { FixtureConversation } from "../fixtures/conversation.ts";
import { assert, equal, geometryApplied, guarded, waitFor } from "./browser_assertions.ts";

/** Boundary input without viewport movement must retain automatic live following. */
export async function checkBottomFollowing(artifact: {
  mountConversationHistory: typeof mountConversationHistory;
}): Promise<string[]> {
  const fixture = new FixtureConversation("bottom-following", 20);
  const runtime = new ConversationRuntime(fixture.sessionId, fixture);
  await runtime.loadPage();
  const unsubscribe = fixture.subscribe((change) => runtime.apply(change));
  const view = runtime.attachView("bottom-reader");
  const root = document.createElement("div");
  root.style.cssText = "height:600px;width:640px";
  document.body.append(root);
  const restored = Promise.withResolvers<void>();
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: { writeText: () => Promise.resolve() },
    onAnchorRestored(anchor) {
      if (anchor.reason === "gesture") restored.resolve();
    },
  });
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="entry-199"] .mui-text') && geometryApplied(root),
      "bottom-following fixture did not finish measuring",
    );
    await nextTick();
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "bottom-following viewport missing");
    assert(
      viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 2,
      "bottom-following fixture did not start at the live end",
    );
    for (
      const event of [
        new WheelEvent("wheel", { deltaY: 120, bubbles: true }),
        new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }),
        new KeyboardEvent("keydown", { key: "PageDown", bubbles: true }),
        new KeyboardEvent("keydown", { key: "End", bubbles: true }),
        new Event("touchstart", { bubbles: true }),
      ]
    ) {
      viewport.dispatchEvent(event);
      await nextTick();
      assert(
        !root.querySelector(".mui-latest"),
        "input without moving away from the live end exposed the latest-output button",
      );
    }
    const bottom = viewport.scrollTop;
    try {
      for (const overshoot of [80, 40, 10, 0]) {
        Object.defineProperty(viewport, "scrollTop", {
          configurable: true,
          get: () => bottom + overshoot,
        });
        viewport.dispatchEvent(new Event("scroll"));
        await nextTick();
        assert(
          !root.querySelector(".mui-latest") && viewport.dataset.scrollGesture === "idle",
          "elastic overscroll at the live end disabled following",
        );
      }
    } finally {
      Reflect.deleteProperty(viewport, "scrollTop");
    }
    const id = fixture.submit("output after boundary input");
    fixture.append(id, "\nnew live output".repeat(80));
    await waitFor(
      () =>
        root.querySelector(`[data-entry-id="${id}"] .mui-text`)?.textContent?.includes(
            "new live output",
          ) === true && geometryApplied(root),
      "output after boundary input did not finish measuring",
    );
    await nextTick();
    assert(
      viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 2,
      "boundary input disabled following for subsequent live output",
    );
    viewport.dispatchEvent(new WheelEvent("wheel", { deltaY: -8 }));
    viewport.scrollTop -= 8;
    const readingOffset = viewport.scrollTop;
    fixture.append(id, "\ncontinued streaming".repeat(30));
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    assert(root.querySelector(".mui-latest"), "leaving the live end did not expose navigation");
    viewport.dispatchEvent(new Event("scrollend"));
    await guarded(restored.promise, "leaving the live end did not settle its reading anchor");
    await waitFor(
      () =>
        root.querySelector(`[data-entry-id="${id}"] .mui-text`)?.textContent?.includes(
            "continued streaming",
          ) === true && geometryApplied(root),
      "streaming output after the small upward movement did not finish measuring",
    );
    assert(
      root.querySelector(".mui-latest"),
      "a small upward scroll resumed following during streaming",
    );
    assert(
      Math.abs(viewport.scrollTop - readingOffset) <= 2,
      `streaming moved the reading offset from ${readingOffset} to ${viewport.scrollTop}`,
    );
    fixture.seal(id);
    viewport.scrollTop = viewport.scrollHeight;
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    viewport.dispatchEvent(new Event("scrollend"));
    await nextTick();
    assert(
      !root.querySelector(".mui-latest"),
      "returning to the live end did not resume following",
    );
    return [
      "boundary input preserves live following and only actual scrolling exposes latest-output navigation",
    ];
  } finally {
    handle.unmount();
    unsubscribe();
    await runtime.dispose();
    root.remove();
  }
}

/** Earlier row height changes keep the visible history anchor and following bottom state separate. */
export async function checkAnchoredReading(artifact: {
  mountConversationHistory: typeof mountConversationHistory;
}): Promise<string[]> {
  const fixture = new FixtureConversation("anchored-reading", 3);
  const overrides = new Map<string, { revision: string; text: string }>();
  const baseReadContent = fixture.readContent.bind(fixture);
  const runtime = new ConversationRuntime(fixture.sessionId, {
    readPage: (query, signal) => fixture.readPage(query, signal),
    readContent(id, revision, signal) {
      const override = overrides.get(id);
      if (override && override.revision === revision) {
        return Promise.resolve({ entryId: id, revision, text: override.text });
      }
      return baseReadContent(id, revision, signal);
    },
  });
  await runtime.loadPage();
  const view = runtime.attachView("anchored-reader");
  const root = document.createElement("div");
  root.style.cssText = "height:600px;width:640px";
  document.body.append(root);
  let restored = Promise.withResolvers<void>();
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: { writeText: () => Promise.resolve() },
    onAnchorRestored(anchor) {
      if (anchor.reason === "gesture") restored.resolve();
    },
  });
  const updateEntry = (entryId: string, text: string): void => {
    const entry = runtime.projection.find(entryId);
    assert(entry, `missing entry ${entryId}`);
    const revision = String(BigInt(runtime.projection.revision) + 1n);
    overrides.set(entryId, { revision, text });
    runtime.apply({
      epoch: fixture.epoch,
      baseRevision: runtime.projection.revision,
      revision,
      total: runtime.projection.total,
      operations: [{
        type: "upsert",
        entry: { ...entry, contentRevision: revision, preview: "expanded earlier row" },
      }],
    });
  };
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="entry-29"] .mui-text') && geometryApplied(root),
      "anchored-reading fixture did not finish measuring",
    );
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "anchored-reading viewport missing");
    assert(
      viewport.scrollHeight > viewport.clientHeight * 2,
      "anchored-reading fixture does not overflow",
    );
    viewport.dispatchEvent(new WheelEvent("wheel", { deltaY: -120 }));
    viewport.scrollTop = Math.max(
      0,
      Math.floor((viewport.scrollHeight - viewport.clientHeight) * 0.35),
    );
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    viewport.dispatchEvent(new Event("scrollend"));
    await guarded(restored.promise, "scrolling into history did not settle its anchor");
    await waitFor(() => geometryApplied(root), "history did not settle measured geometry");
    await nextTick();
    const viewportBounds = viewport.getBoundingClientRect();
    const mounted = [...root.querySelectorAll<HTMLElement>(".mui-row[data-entry-id]")].sort(
      (left, right) => Number(left.dataset.ordinal) - Number(right.dataset.ordinal),
    );
    const visible = mounted.filter((row) => {
      const bounds = row.getBoundingClientRect();
      return bounds.bottom > viewportBounds.top + 1 && bounds.top < viewportBounds.bottom - 1;
    });
    const anchor = visible.find((row) =>
      mounted.some((other) => Number(other.dataset.ordinal) < Number(row.dataset.ordinal))
    );
    assert(anchor, "history view did not expose an anchored message with an earlier row");
    const anchorId = anchor.dataset.entryId;
    const anchorOrdinal = Number(anchor.dataset.ordinal);
    assert(anchorId, "anchored row has no identity");
    const earlier = mounted.filter((row) =>
      Number(row.dataset.ordinal) < anchorOrdinal &&
      row.dataset.entryId !== undefined
    ).at(-1);
    assert(earlier?.dataset.entryId, "anchored row has no mounted earlier row");
    const earlierId = earlier.dataset.entryId;
    const earlierHeight = earlier.getBoundingClientRect().height;
    const anchorTop = anchor.getBoundingClientRect().top - viewportBounds.top;
    updateEntry(earlierId, "Earlier expansion line\n".repeat(30));
    await waitFor(
      () =>
        root.querySelector(`[data-entry-id="${earlierId}"] .mui-text`)?.textContent?.includes(
            "Earlier expansion",
          ) === true && geometryApplied(root),
      "earlier row expansion did not finish measuring",
    );
    await nextTick();
    assert(
      root.querySelector<HTMLElement>(`[data-entry-id="${earlierId}"]`)!.getBoundingClientRect()
        .height > earlierHeight,
      "earlier row did not grow",
    );
    const current = root.querySelector<HTMLElement>(`[data-entry-id="${anchorId}"]`);
    assert(current, "history anchor row was replaced");
    const currentTop = current.getBoundingClientRect().top - viewportBounds.top;
    assert(
      Math.abs(currentTop - anchorTop) <= 2,
      `earlier row growth moved the visible anchor from ${anchorTop} to ${currentTop}`,
    );
    assert(root.querySelector(".mui-latest"), "history reading unexpectedly resumed following");
    viewport.scrollTop = viewport.scrollHeight;
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    await waitFor(
      () =>
        !root.querySelector(".mui-latest") &&
        viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 2 &&
        geometryApplied(root),
      "returning to latest before near-bottom anchor test failed",
    );
    const nearGate = Promise.withResolvers<void>();
    restored = nearGate;
    viewport.dispatchEvent(new WheelEvent("wheel", { deltaY: -30 }));
    viewport.scrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight - 40);
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    viewport.dispatchEvent(new Event("scrollend"));
    await guarded(nearGate.promise, "small upward scroll did not settle its anchor");
    await waitFor(() => geometryApplied(root), "near-bottom history did not settle geometry");
    await nextTick();
    const nearBounds = viewport.getBoundingClientRect();
    const nearRows = [...root.querySelectorAll<HTMLElement>(".mui-row[data-entry-id]")].sort(
      (left, right) => Number(left.dataset.ordinal) - Number(right.dataset.ordinal),
    );
    const nearVisible = nearRows.filter((row) => {
      const bounds = row.getBoundingClientRect();
      return bounds.bottom > nearBounds.top + 1 && bounds.top < nearBounds.bottom - 1;
    });
    const nearAnchor = nearVisible.find((row) =>
      nearRows.some((other) => Number(other.dataset.ordinal) < Number(row.dataset.ordinal))
    );
    assert(nearAnchor, "near-bottom view has no anchored message with an earlier row");
    const nearAnchorId = nearAnchor.dataset.entryId;
    const nearAnchorOrdinal = Number(nearAnchor.dataset.ordinal);
    assert(nearAnchorId, "near-bottom anchor has no identity");
    const nearEarlier = nearRows.filter((row) =>
      Number(row.dataset.ordinal) < nearAnchorOrdinal && row.dataset.entryId !== undefined
    ).at(-1);
    assert(nearEarlier?.dataset.entryId, "near-bottom anchor has no mounted earlier row");
    const nearEarlierId = nearEarlier.dataset.entryId;
    const nearRemaining = viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop;
    assert(
      nearRemaining > 2 && nearRemaining < 60,
      `near-bottom fixture has unexpected remaining extent ${nearRemaining}`,
    );
    const nearAnchorTop = nearAnchor.getBoundingClientRect().top - nearBounds.top;
    updateEntry(nearEarlierId, "Near bottom expansion line\n".repeat(40));
    await waitFor(
      () =>
        root.querySelector(`[data-entry-id="${nearEarlierId}"] .mui-text`)?.textContent?.includes(
            "Near bottom expansion",
          ) === true && geometryApplied(root),
      "near-bottom earlier row expansion did not finish measuring",
    );
    await nextTick();
    const nearCurrent = root.querySelector<HTMLElement>(`[data-entry-id="${nearAnchorId}"]`);
    assert(nearCurrent, "near-bottom anchor row was replaced");
    const nearCurrentTop = nearCurrent.getBoundingClientRect().top - nearBounds.top;
    assert(
      Math.abs(nearCurrentTop - nearAnchorTop) <= 2,
      `near-bottom growth moved the visible anchor from ${nearAnchorTop} to ${nearCurrentTop}`,
    );
    assert(root.querySelector(".mui-latest"), "near-bottom history resumed following");
    viewport.scrollTop = viewport.scrollHeight;
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    await waitFor(
      () =>
        !root.querySelector(".mui-latest") &&
        viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 2 &&
        geometryApplied(root),
      "returning to latest did not restore following",
    );
    const followingRows = [...root.querySelectorAll<HTMLElement>(".mui-row[data-entry-id]")]
      .filter((row) => row.dataset.entryId && row.querySelector(".mui-text"))
      .sort((left, right) => Number(left.dataset.ordinal) - Number(right.dataset.ordinal));
    const growRow = followingRows.find((row) =>
      Number(row.dataset.ordinal) < Number(followingRows.at(-1)?.dataset.ordinal)
    );
    assert(growRow?.dataset.entryId, "following fixture has no earlier mounted row to expand");
    const growId = growRow.dataset.entryId;
    updateEntry(growId, "Following expansion line\n".repeat(30));
    await waitFor(
      () =>
        root.querySelector(`[data-entry-id="${growId}"] .mui-text`)?.textContent?.includes(
            "Following expansion",
          ) === true && geometryApplied(root),
      "following row expansion did not finish measuring",
    );
    await nextTick();
    assert(
      viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 2,
      "following expansion left the live end below the viewport",
    );
    assert(!root.querySelector(".mui-latest"), "following expansion left history mode active");
    return [
      "earlier row height changes keep the visible history anchor and viewport offset",
      "near-bottom history anchoring is not clamped by an unflushed virtual extent",
      "following mode keeps the measured live end visible when an earlier row grows",
    ];
  } finally {
    handle.unmount();
    await runtime.dispose();
    root.remove();
  }
}

/** A measured block can be much taller than the estimate for the entire conversation. */
export async function checkShortScroll(artifact: {
  mountConversationHistory: typeof mountConversationHistory;
}): Promise<string[]> {
  const runtime = new ConversationRuntime("short-scroll", {
    readPage: () =>
      Promise.resolve({
        sessionId: "short-scroll",
        epoch: "short",
        revision: "0",
        total: 1,
        entries: [{
          id: "tall",
          ordinal: 0,
          interactionId: "turn",
          kind: "message",
          contentRevision: "0",
          preview: "long output",
          state: "sealed",
        }],
      }),
    readContent: () =>
      Promise.resolve({ entryId: "tall", revision: "0", text: "A long output line\n".repeat(200) }),
  });
  await runtime.loadPage();
  const view = runtime.attachView("short-reader");
  const root = document.createElement("div");
  root.style.cssText = "height:600px;width:640px";
  document.body.append(root);
  let restored = Promise.withResolvers<void>();
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: { writeText: () => Promise.resolve() },
    onAnchorRestored(anchor) {
      if (anchor.reason === "gesture") restored.resolve();
    },
  });
  try {
    await waitFor(
      () => !!root.querySelector(".mui-text") && geometryApplied(root),
      "short long-output fixture did not finish measuring",
    );
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "short long-output viewport missing");
    const extent = viewport.scrollHeight;
    assert(extent > viewport.clientHeight * 3, "long output fixture does not overflow");
    for (const fraction of [0.6, 0.3, 0.5]) {
      restored = Promise.withResolvers<void>();
      const bounds = viewport.getBoundingClientRect();
      viewport.dispatchEvent(
        new PointerEvent("pointerdown", {
          bubbles: true,
          pointerId: 42,
          button: 0,
          clientX: bounds.right - 2,
          clientY: bounds.top + 20,
        }),
      );
      viewport.scrollTop = Math.floor((extent - viewport.clientHeight) * fraction);
      viewport.dispatchEvent(new Event("scroll"));
      await nextTick();
      const offset = viewport.scrollTop;
      globalThis.dispatchEvent(new PointerEvent("pointerup", { pointerId: 42 }));
      await guarded(restored.promise, "short history release did not restore its anchor");
      await nextTick();
      assert(
        viewport.scrollHeight > viewport.clientHeight,
        "gesture release collapsed long output and removed its scrollbar",
      );
      assert(
        Math.abs(viewport.scrollTop - offset) <= 1,
        `gesture release jumped inside the long output by ${viewport.scrollTop - offset}px`,
      );
      equal(
        viewport.dataset.scrollGesture,
        "idle",
        "short history remained frozen after gesture release",
      );
    }
    const suppressNativeEnd = (event: Event) => event.stopImmediatePropagation();
    viewport.addEventListener("scrollend", suppressNativeEnd, true);
    try {
      for (const fraction of [0.25, 0.65, 0.4]) {
        restored = Promise.withResolvers<void>();
        const offset = Math.floor((extent - viewport.clientHeight) * fraction);
        viewport.dispatchEvent(new WheelEvent("wheel", { deltaY: offset - viewport.scrollTop }));
        viewport.scrollTop = offset;
        viewport.dispatchEvent(new Event("scroll"));
        await guarded(
          restored.promise,
          "wheel scrolling never released frozen geometry without native scrollend",
        );
        await nextTick();
        assert(
          viewport.scrollHeight > viewport.clientHeight,
          "wheel scroll recovery removed the scrollbar",
        );
        assert(
          Math.abs(viewport.scrollTop - offset) <= 1,
          "wheel scroll recovery jumped inside a long output",
        );
        equal(
          viewport.dataset.scrollGesture,
          "idle",
          "wheel scroll recovery left the viewport frozen",
        );
      }
    } finally {
      viewport.removeEventListener("scrollend", suppressNativeEnd, true);
    }
    return [
      "short conversations retain a tall block's scroll extent and reading offset across repeated gestures",
      "wheel scrolling recovers both directions when native scrollend is not delivered",
    ];
  } finally {
    handle.unmount();
    await runtime.dispose();
    root.remove();
  }
}

/** Dense tool call history keeps anchored reading steady across gestures and tool updates. */
export async function checkToolHistoryScrollStability(artifact: {
  mountConversationHistory: typeof mountConversationHistory;
}): Promise<string[]> {
  const entries = Array.from({ length: 48 }, (_, ordinal) => ({
    id: `tool-entry-${ordinal}`,
    ordinal,
    interactionId: ordinal < 40 ? "turn-tools" : "turn-reply",
    kind: ordinal < 40 ? "tool" as const : "message" as const,
    contentRevision: "0",
    preview: ordinal < 40 ? `tool call ${ordinal}` : `reply paragraph ${ordinal}\n`.repeat(6),
    state: "sealed" as const,
  }));
  const overrides = new Map<string, { revision: string; text: string }>();
  const runtime = new ConversationRuntime("tool-history-scroll", {
    readPage: () =>
      Promise.resolve({
        sessionId: "tool-history-scroll",
        epoch: "tool-epoch",
        revision: "0",
        total: entries.length,
        entries,
      }),
    readContent: (id, revision) => {
      const override = overrides.get(id);
      if (override && override.revision === revision) {
        return Promise.resolve({ entryId: id, revision, text: override.text });
      }
      const entry = entries.find((item) => item.id === id);
      return Promise.resolve({
        entryId: id,
        revision,
        text: entry?.preview ?? "",
      });
    },
  });
  await runtime.loadPage();
  const view = runtime.attachView("tool-history-reader");
  const root = document.createElement("div");
  root.style.cssText = "height:420px;width:640px";
  document.body.append(root);
  let restored = Promise.withResolvers<void>();
  const handle = artifact.mountConversationHistory(root, {
    view,
    host: { writeText: () => Promise.resolve() },
    onAnchorRestored(anchor) {
      if (anchor.reason === "gesture") restored.resolve();
    },
  });
  try {
    await waitFor(
      () => !!root.querySelector('[data-entry-id="tool-entry-47"]') && geometryApplied(root),
      "tool history fixture did not finish initial measurement",
    );
    const viewport = root.querySelector<HTMLElement>(".mui-viewport");
    assert(viewport, "tool history viewport missing");
    assert(
      viewport.scrollHeight > viewport.clientHeight * 2,
      "tool history fixture does not overflow",
    );

    // Scroll into the dense collapsed tool history region and release the gesture.
    restored = Promise.withResolvers<void>();
    viewport.dispatchEvent(new WheelEvent("wheel", { deltaY: -240 }));
    viewport.scrollTop = Math.floor((viewport.scrollHeight - viewport.clientHeight) * 0.25);
    viewport.dispatchEvent(new Event("scroll"));
    await nextTick();
    viewport.dispatchEvent(new Event("scrollend"));
    await guarded(restored.promise, "tool history scroll did not settle its anchor");
    await waitFor(() => geometryApplied(root), "tool history geometry did not settle");
    await nextTick();

    const bounds = viewport.getBoundingClientRect();
    const visible = [...root.querySelectorAll<HTMLElement>(".mui-row[data-entry-id]")]
      .filter((row) => {
        const rect = row.getBoundingClientRect();
        return rect.bottom > bounds.top + 1 && rect.top < bounds.bottom - 1;
      })
      .sort((a, b) => Number(a.dataset.ordinal) - Number(b.dataset.ordinal));
    assert(visible.length >= 2, "tool history did not render multiple visible rows");
    const anchor = visible[1];
    const anchorId = anchor.dataset.entryId!;
    const anchorTopBefore = anchor.getBoundingClientRect().top - bounds.top;

    // Updating a visible tool entry must not collapse to loading or jump the anchor below it.
    const earlier = visible[0];
    const earlierId = earlier.dataset.entryId!;
    const earlierEntry = runtime.projection.find(earlierId);
    assert(earlierEntry, "missing earlier tool entry");
    overrides.set(earlierId, { revision: "1", text: earlierEntry.preview });
    runtime.apply({
      epoch: "tool-epoch",
      baseRevision: runtime.projection.revision,
      revision: "1",
      total: runtime.projection.total,
      operations: [{
        type: "upsert",
        entry: { ...earlierEntry, contentRevision: "1" },
      }],
    });
    await nextTick();
    assert(!root.querySelector(".mui-loading"), "tool revision update collapsed back to loading");
    await waitFor(() => geometryApplied(root), "tool revision update did not settle");
    const anchorAfter = root.querySelector<HTMLElement>(`[data-entry-id="${anchorId}"]`);
    assert(anchorAfter, "tool anchor disappeared after earlier tool revision update");
    const anchorTopAfter = anchorAfter.getBoundingClientRect().top - bounds.top;
    assert(
      Math.abs(anchorTopAfter - anchorTopBefore) <= 2,
      `tool revision update bounced anchor from ${anchorTopBefore} to ${anchorTopAfter}`,
    );
    return [
      "dense tool call history settles scroll gestures without bouncing or collapsing on revision updates",
    ];
  } finally {
    handle.unmount();
    await runtime.dispose();
    root.remove();
  }
}
