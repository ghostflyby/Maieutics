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
