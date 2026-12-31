<script setup lang="ts">
import { computed, nextTick, onScopeDispose, ref, shallowRef, watch } from "vue";
import {
  defaultRangeExtractor,
  elementScroll,
  measureElement,
  observeElementOffset,
  useVirtualizer,
} from "@tanstack/vue-virtual";
import messages from "../locales/en.json" with { type: "json" };
import {
  type ConversationLocalizer,
  formatConversationMessage,
  historyErrorMessageKey,
} from "../localization.ts";
import { type ConversationRevealSource, ConversationViewState } from "../core/runtime.ts";
import { FrozenScrollLayout } from "../core/scroll_layout.ts";
import { ConversationFindHighlights, findTextMatches } from "../core/find.ts";
import {
  pointerInScrollableDescendant,
  rangeInViewport as findRangeInViewport,
  scrollRangeIntoAncestors,
  scrollViewportToRange,
} from "../core/findViewport.ts";
import {
  ConversationError,
  type ConversationRow,
  type PageLoadProgress,
  type TextPoint,
} from "../core/types.ts";
import type { HistoryHit, HistoryLocation } from "../../maieutics-frontend/frontendConversation.ts";
import type {
  ConversationAnchorRestoration,
  ConversationFindRequest,
  ConversationHost,
} from "./contracts.ts";
import OutputBlockHost from "./OutputBlockHost.vue";
import UiIcon from "./UiIcon.vue";

const estimatedHeight = 120;
const estimatedToolHeight = 44;
const liveEndTolerance = 1;
const maximumFindHits = 500;
const maximumFindPages = 64;

function isAtLiveEnd(scrollTop: number, bottomOffset: number): boolean {
  return Math.max(0, bottomOffset) - Math.max(0, scrollTop) <= liveEndTolerance;
}

const props = withDefaults(
  defineProps<{
    view: ConversationViewState;
    host: ConversationHost;
    title?: string;
    localize?: ConversationLocalizer;
    findBlocked?: boolean;
    findRequest?: ConversationFindRequest;
    blockCommitSequence?: number;
  }>(),
  {
    title: "",
    findBlocked: false,
  },
);

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const emit = defineEmits<{
  ready: [];
  anchorRestored: [anchor: ConversationAnchorRestoration];
}>();

const view = props.view;
const runtime = view.runtime;
const lifetime = new AbortController();
const signal = AbortSignal.any([view.signal, lifetime.signal]);
const root = ref<HTMLElement>();
const viewport = ref<HTMLElement>();
const historySpace = ref<HTMLElement>();
const rows = shallowRef(signal.aborted ? [] : runtime.projection.rows);
const status = ref(signal.aborted ? messages.closed : "");
const following = ref(true);
const frozenLayout = shallowRef<FrozenScrollLayout>();
let frozenMeasuredKeys: ReadonlySet<string> | undefined;
let heldPointer: number | undefined;
let heldMouse = false;
const initialSelection = view.selection;
const pins = shallowRef<readonly number[]>(
  initialSelection ? [initialSelection.anchor.ordinal, initialSelection.focus.ordinal] : [],
);
const focused = ref<number>();
const reveal = shallowRef(
  view.revealTarget
    ? {
      sequence: view.revealSequence,
      target: view.revealTarget,
      source: view.revealSource ?? "history",
    }
    : undefined,
);
const revealFocus = ref<string>();
const loadErrors = new Map<string, { offset: number; message: string }>();
const loadVersion = ref(0);
let viewportReady = false;
let scanFrame: number | undefined;
let lastScrollTop = 0;
let programmaticOffset: number | undefined;
let reportOffset: ((offset: number, scrolling: boolean) => void) | undefined;
let rangeRequest: {
  key: string;
  offset: number;
  controller: AbortController;
  progress: PageLoadProgress;
} | undefined;
let navigation = 0;
let geometryGeneration = 0;
const findInput = ref<HTMLInputElement>();
const findOpen = ref(false);
const findQuery = ref("");
const findHits = shallowRef<readonly HistoryHit[]>([]);
const findIndex = ref(-1);
const findIncomplete = ref(false);
const findProjectionIncomplete = ref(false);
const findActiveVisible = ref(false);
const findStatus = ref<"idle" | "searching" | "ready" | "empty" | "error">("idle");
const findNotice = ref("");
const findHighlights = new ConversationFindHighlights(
  props.host.find?.highlightStylesheetUrl,
);
let findSearch: AbortController | undefined;
let findLocate: AbortController | undefined;
let findSearchGeneration = 0;
let findLocateGeneration = 0;
let findReturnFocus: HTMLElement | undefined;
let findTarget: HistoryLocation | undefined;
let findPendingReveal: HistoryLocation | undefined;
let findScrollPending = false;
let findUserScrolled = false;
let findActiveRange: Range | undefined;
let findVisibilityGeneration = 0;
let findResizeTarget: Element | undefined;
let findResizeObserver: ResizeObserver | undefined;
let findHighlightRequest = 0;
let findHighlightGeneration = 0;
let findDisposed = false;

const estimateRowHeight = (row: ConversationRow | undefined): number => {
  if (!row) return estimatedHeight;
  if (row.type === "range") return row.count * estimatedHeight;
  const entry = runtime.projection.get(row.ordinal);
  if (entry?.kind === "tool" && !view.isExpanded(entry.id)) return estimatedToolHeight;
  return estimatedHeight;
};

const close = () => {
  rows.value = [];
  status.value = messages.closed;
  revealFocus.value = undefined;
  if (scanFrame !== undefined) cancelAnimationFrame(scanFrame);
  rangeRequest?.controller.abort();
  frozenLayout.value = undefined;
  frozenMeasuredKeys = undefined;
  virtual.value.shouldAdjustScrollPositionOnItemSizeChange = () => false;
};
signal.addEventListener("abort", close, { once: true });

const stop = signal.aborted ? () => {} : runtime.subscribe(() => {
  const offset = viewport.value?.scrollTop ?? 0;
  const anchorItem = virtual.value.getVirtualItems().find((item) =>
    item.start <= offset && item.end > offset
  );
  const anchorRow = anchorItem ? rows.value[anchorItem.index] : undefined;
  const anchor = anchorItem && anchorRow
    ? anchorRow.type === "entry"
      ? {
        type: "entry" as const,
        key: anchorRow.key,
        ordinal: anchorRow.ordinal,
        inside: offset - anchorItem.start,
      }
      : (() => {
        const perEntry = anchorItem.size / anchorRow.count;
        const step = perEntry > 0
          ? Math.min(
            anchorRow.count - 1,
            Math.max(0, Math.floor((offset - anchorItem.start) / perEntry)),
          )
          : 0;
        return {
          type: "range" as const,
          ordinal: anchorRow.from + step,
          inside: Math.max(0, offset - anchorItem.start - step * perEntry),
        };
      })()
    : undefined;
  const generation = ++geometryGeneration;
  const currentNavigation = navigation;
  rows.value = runtime.projection.rows;
  if (anchor && !following.value && !frozenLayout.value) {
    nextTick().then(() => {
      if (
        signal.aborted || generation !== geometryGeneration ||
        currentNavigation !== navigation || following.value || frozenLayout.value
      ) return;
      const index = anchor.type === "entry"
        ? rows.value.findIndex((row) => row.key === anchor.key)
        : rows.value.findIndex((row) =>
          row.type === "entry"
            ? row.ordinal === anchor.ordinal
            : row.from <= anchor.ordinal && anchor.ordinal < row.from + row.count
        );
      const position = index >= 0 ? virtual.value.getOffsetForIndex(index, "start") : undefined;
      const target = rows.value[index];
      if (!position || !target) return;
      if (target.type === "entry") {
        const size = virtual.value.measurementsCache[index]?.size;
        const inside = anchor.type === "entry"
          ? anchor.inside
          : size !== undefined && size > 0
          ? Math.min(anchor.inside, Math.max(0, size - 1))
          : 0;
        virtual.value.scrollToOffset(position[0] + inside);
        if (anchor.type === "entry") {
          emit("anchorRestored", {
            reason: "projection",
            entryId: anchor.key,
            ordinal: target.ordinal,
            offset: inside,
          });
        }
      } else {
        const size = virtual.value.measurementsCache[index]?.size ?? target.count * estimatedHeight;
        virtual.value.scrollToOffset(
          position[0] + (anchor.ordinal - target.from) * size / target.count + anchor.inside,
        );
      }
    }).catch((error) => {
      if (!signal.aborted) status.value = messages[historyErrorMessageKey(error)];
    });
  }
});

const stopView = signal.aborted ? () => {} : view.subscribe(() => {
  if (view.revealSequence !== (reveal.value?.sequence ?? 0)) {
    reveal.value = view.revealTarget
      ? {
        sequence: view.revealSequence,
        target: view.revealTarget,
        source: view.revealSource ?? "history",
      }
      : undefined;
  }
  const selection = view.selection;
  const next = selection ? [selection.anchor.ordinal, selection.focus.ordinal] : [];
  if (next.length !== pins.value.length || next.some((ordinal, i) => ordinal !== pins.value[i])) {
    pins.value = next;
  }
});

const stopSubscriptions = () => {
  stop();
  stopView();
};
signal.addEventListener("abort", stopSubscriptions, { once: true });

const reportFindState = () => {
  props.host.find?.state?.({ open: findOpen.value, blocked: props.findBlocked });
};

const clearFindHighlights = () => {
  findHighlightGeneration++;
  findHighlightRequest++;
  findVisibilityGeneration++;
  findActiveRange = undefined;
  findActiveVisible.value = false;
  findResizeObserver?.disconnect();
  findResizeTarget = undefined;
  findHighlights.clear();
};

const findStatusText = computed(() => {
  if (findStatus.value === "searching") return localize(messages.findSearching);
  if (findStatus.value === "error") return localize(messages.findFailed);
  if (findStatus.value === "empty") {
    return localize(
      findIncomplete.value ? messages.findIncompleteNoMatches : messages.findNoMatches,
    );
  }
  if (findHits.value.length && findIndex.value >= 0) {
    return localize(
      findIncomplete.value ? messages.findIncompleteCount : messages.findCount,
      findIndex.value + 1,
      findHits.value.length,
    );
  }
  return "";
});

const scrollFindRange = (range: Range): void => {
  const element = viewport.value;
  if (!element) return;
  if (!range.getClientRects().length && !range.getBoundingClientRect().width) return;
  scrollRangeIntoAncestors(range, element);
  scrollViewportToRange(range, element, (scrollTop) => {
    navigation++;
    programmaticOffset = scrollTop;
  });
};

const rangeInViewport = (range: Range): boolean => {
  const element = viewport.value;
  return element ? findRangeInViewport(range, element) : false;
};

const markFindUserScrolled = (): void => {
  if (findOpen.value && findTarget) findUserScrolled = true;
};

const rebuildFindHighlights = (): void => {
  const target = findTarget;
  const query = findQuery.value;
  if (
    !findOpen.value || !props.host.find || !target?.query || target.occurrence === undefined ||
    target.query !== query || !target.entryId || target.revision === undefined || !root.value
  ) {
    clearFindHighlights();
    return;
  }
  findActiveRange = undefined;
  findActiveVisible.value = false;
  const secondary: Range[] = [];
  let active: Range | undefined;
  let targetFound = false;
  let targetReady = false;
  let targetMismatch = false;
  let targetStale = false;
  for (const row of root.value.querySelectorAll<HTMLElement>("[data-entry-id]")) {
    const entryId = row.dataset.entryId;
    if (!entryId) continue;
    const contentRoots = [
      ...row.querySelectorAll<HTMLElement>(".mui-text, .mui-rendered, .mui-presentation"),
    ];
    const ranges = contentRoots.flatMap((content) =>
      findTextMatches(content, target.query ?? query)
    );
    if (entryId !== target.entryId) {
      secondary.push(...ranges);
      continue;
    }
    targetFound = true;
    const entry = runtime.projection.find(entryId);
    if (
      !entry || entry.contentRevision !== target.revision ||
      row.dataset.revision !== target.revision
    ) {
      targetStale = true;
      continue;
    }
    targetReady = contentRoots.length > 0;
    if (!targetReady) continue;
    const occurrence = target.occurrence;
    const mismatch = (target.occurrenceCount !== undefined &&
      ranges.length !== target.occurrenceCount) ||
      occurrence < 0 ||
      occurrence >= ranges.length;
    if (mismatch) {
      targetMismatch = true;
      continue;
    }
    active = ranges[occurrence];
    for (let index = 0; index < ranges.length; index++) {
      if (index !== occurrence) secondary.push(ranges[index]);
    }
  }
  if (targetStale) {
    findTarget = undefined;
    findPendingReveal = undefined;
    findScrollPending = false;
    clearFindHighlights();
    findNotice.value = messages.findStaleResult;
    return;
  }
  if (targetMismatch) {
    findNotice.value = messages.findHighlightUnavailable;
  } else if (active && findNotice.value === messages.findHighlightUnavailable) {
    findNotice.value = "";
  }
  if (!targetFound || !targetReady) {
    findHighlights.apply(undefined, secondary);
    return;
  }
  if (!active) {
    findHighlights.apply(undefined, secondary);
    return;
  }
  const applied = findHighlights.apply(active, secondary);
  findActiveRange = active;
  const targetElement = root.value?.querySelector<HTMLElement>(
    `[data-entry-id="${CSS.escape(target.entryId)}"]`,
  );
  if (targetElement && findResizeObserver && targetElement !== findResizeTarget) {
    findResizeObserver.disconnect();
    findResizeObserver.observe(targetElement);
    findResizeTarget = targetElement;
  }
  if (!applied) findNotice.value = messages.findHighlightUnavailable;
  if (findUserScrolled) {
    findScrollPending = false;
  } else if (findScrollPending || !rangeInViewport(active)) {
    findScrollPending = false;
    scrollFindRange(active);
  }
  findActiveVisible.value = findActiveRange ? rangeInViewport(findActiveRange) : false;
};

const scheduleFindHighlight = (): void => {
  if (!findOpen.value || !findTarget) return;
  const generation = findHighlightGeneration;
  const request = ++findHighlightRequest;
  void nextTick(() => {
    if (
      signal.aborted || generation !== findHighlightGeneration ||
      request !== findHighlightRequest
    ) return;
    rebuildFindHighlights();
  });
};

const ensureFindVisible = (): void => {
  const generation = ++findVisibilityGeneration;
  let frames = 0;
  const check = () => {
    if (
      signal.aborted || generation !== findVisibilityGeneration || !findOpen.value ||
      !findTarget || findUserScrolled
    ) return;
    if (findActiveRange && rangeInViewport(findActiveRange)) return;
    rebuildFindHighlights();
    if (++frames < 5 && generation === findVisibilityGeneration && !findUserScrolled) {
      requestAnimationFrame(check);
    }
  };
  requestAnimationFrame(check);
};

if (typeof ResizeObserver !== "undefined") {
  findResizeObserver = new ResizeObserver(() => {
    if (findOpen.value && findTarget && !findUserScrolled) ensureFindVisible();
  });
}

const selectFindIndex = (index: number): void => {
  const find = props.host.find;
  const hits = findHits.value;
  if (!findOpen.value || !find || !hits.length) return;
  const normalized = ((index % hits.length) + hits.length) % hits.length;
  const hit = hits[normalized];
  findIndex.value = normalized;
  findNotice.value = "";
  findLocate?.abort();
  const controller = new AbortController();
  findLocate = controller;
  const locateGeneration = ++findLocateGeneration;
  const searchGeneration = findSearchGeneration;
  const caller = AbortSignal.any([signal, controller.signal]);
  void (async () => {
    try {
      const location = await find.locate(hit, caller);
      caller.throwIfAborted();
      if (
        searchGeneration !== findSearchGeneration ||
        locateGeneration !== findLocateGeneration ||
        !findOpen.value || findHits.value[findIndex.value] !== hit ||
        findQuery.value !== hit.query
      ) return;
      if (
        !location.available || location.epoch !== runtime.projection.epoch ||
        location.ordinal === undefined || !location.entryId || location.revision === undefined
      ) {
        findTarget = undefined;
        findPendingReveal = undefined;
        findScrollPending = false;
        clearFindHighlights();
        findNotice.value = messages.historyLocationUnavailable;
        return;
      }
      const existing = runtime.projection.find(location.entryId);
      if (
        existing && (existing.contentRevision !== location.revision ||
          existing.ordinal !== location.ordinal)
      ) {
        findTarget = undefined;
        findPendingReveal = undefined;
        findScrollPending = false;
        clearFindHighlights();
        findNotice.value = messages.findStaleResult;
        return;
      }
      const target: HistoryLocation = {
        ...location,
        query: hit.query,
        occurrence: hit.occurrence,
        occurrenceCount: hit.occurrenceCount,
      };
      findTarget = target;
      findPendingReveal = target;
      findScrollPending = true;
      findUserScrolled = false;
      revealFocus.value = undefined;
      view.reveal(target, "find");
    } catch (error) {
      if (
        caller.aborted || searchGeneration !== findSearchGeneration ||
        locateGeneration !== findLocateGeneration
      ) return;
      findNotice.value = messages.findFailed;
    }
  })();
};

const stepFind = (direction: 1 | -1): void => {
  if (!findOpen.value) return;
  if (!findHits.value.length) {
    if (
      (findStatus.value === "idle" || findStatus.value === "error") &&
      findQuery.value.trim()
    ) void searchFind();
    return;
  }
  selectFindIndex((findIndex.value < 0 ? 0 : findIndex.value) + direction);
};

const isHistorySnapshotExpired = (error: unknown): boolean =>
  typeof error === "object" && error !== null && "code" in error &&
  error.code === "history_snapshot_expired";

let findTimer: ReturnType<typeof setTimeout> | undefined;
const cancelFindTimer = () => {
  clearTimeout(findTimer);
  findTimer = undefined;
};
const searchFind = async (retryExpired = true): Promise<void> => {
  cancelFindTimer();
  const find = props.host.find;
  const query = findQuery.value;
  findSearch?.abort();
  findLocate?.abort();
  findSearch = undefined;
  findLocate = undefined;
  const generation = ++findSearchGeneration;
  findLocateGeneration++;
  findTarget = undefined;
  findPendingReveal = undefined;
  findHits.value = [];
  findIndex.value = -1;
  findIncomplete.value = false;
  findProjectionIncomplete.value = false;
  findNotice.value = "";
  findScrollPending = false;
  findUserScrolled = false;
  clearFindHighlights();
  if (!findOpen.value || !find || !query.trim()) {
    findStatus.value = "idle";
    return;
  }
  const controller = new AbortController();
  findSearch = controller;
  findStatus.value = "searching";
  const caller = AbortSignal.any([signal, controller.signal]);
  try {
    const hits: HistoryHit[] = [];
    let cursor: string | undefined;
    let pages = 0;
    let incomplete = false;
    let projectionIncomplete = false;
    do {
      const page = await find.search(query, cursor, caller);
      caller.throwIfAborted();
      if (
        generation !== findSearchGeneration || findQuery.value !== query || !findOpen.value
      ) return;
      hits.push(...page.hits);
      projectionIncomplete ||= page.incomplete === true;
      cursor = page.cursor;
      pages++;
      if (hits.length > maximumFindHits) {
        hits.length = maximumFindHits;
        incomplete = true;
        break;
      }
      if (hits.length === maximumFindHits) {
        incomplete = cursor !== undefined;
        break;
      }
      if (cursor && pages >= maximumFindPages) {
        incomplete = true;
        break;
      }
    } while (cursor);
    if (
      generation !== findSearchGeneration || findQuery.value !== query || !findOpen.value
    ) return;
    findHits.value = hits;
    findIncomplete.value = incomplete;
    findProjectionIncomplete.value = projectionIncomplete;
    findStatus.value = hits.length ? "ready" : "empty";
    if (!hits.length) {
      findIndex.value = -1;
      clearFindHighlights();
      return;
    }
    selectFindIndex(0);
  } catch (error) {
    if (
      caller.aborted || generation !== findSearchGeneration ||
      findQuery.value !== query || !findOpen.value
    ) return;
    if (retryExpired && isHistorySnapshotExpired(error)) {
      void searchFind(false);
      return;
    }
    findHits.value = [];
    findIndex.value = -1;
    findIncomplete.value = false;
    findProjectionIncomplete.value = false;
    findStatus.value = "error";
    clearFindHighlights();
  }
};

const focusFindInput = (): void => {
  void nextTick(() => {
    const input = findInput.value;
    if (!input) return;
    input.focus();
    input.select();
  });
};

const openFind = (): void => {
  if (!props.host.find) return;
  if (!findOpen.value) {
    const active = document.activeElement;
    findReturnFocus = active instanceof HTMLElement && active !== document.body
      ? active
      : undefined;
    findOpen.value = true;
    reportFindState();
    if (findQuery.value.trim()) void searchFind();
    else findStatus.value = "idle";
  }
  focusFindInput();
};

const closeFind = (restoreFocus = false): void => {
  cancelFindTimer();
  if (!findOpen.value) return;
  findSearch?.abort();
  findLocate?.abort();
  findSearch = undefined;
  findLocate = undefined;
  findSearchGeneration++;
  findLocateGeneration++;
  findOpen.value = false;
  findHits.value = [];
  findIndex.value = -1;
  findIncomplete.value = false;
  findProjectionIncomplete.value = false;
  findStatus.value = "idle";
  findNotice.value = "";
  findTarget = undefined;
  findPendingReveal = undefined;
  findScrollPending = false;
  findUserScrolled = false;
  clearFindHighlights();
  reportFindState();
  if (restoreFocus) {
    const target = findReturnFocus;
    findReturnFocus = undefined;
    void nextTick(() => {
      if (target?.isConnected) target.focus({ preventScroll: true });
      else viewport.value?.focus({ preventScroll: true });
    });
  }
};

const onFindInput = (event: Event): void => {
  findQuery.value = (event.target as HTMLInputElement).value;
  cancelFindTimer();
  findSearch?.abort();
  findLocate?.abort();
  findTimer = setTimeout(() => void searchFind(), 120);
};

const onFindKeydown = (event: KeyboardEvent): void => {
  if (event.isComposing || event.keyCode === 229) return;
  if (event.key === "Escape") {
    if (props.host.find?.hostShortcuts === true) return;
    event.preventDefault();
    event.stopPropagation();
    closeFind(true);
  } else if (event.key === "Enter") {
    event.preventDefault();
    event.stopPropagation();
    if (findTimer !== undefined) void searchFind();
    else stepFind(event.shiftKey ? -1 : 1);
  } else if (event.key === "F3" && props.host.find?.hostShortcuts !== true) {
    event.preventDefault();
    event.stopPropagation();
    if (findTimer !== undefined) void searchFind();
    else stepFind(event.shiftKey ? -1 : 1);
  }
};

const onRowRendered = (_entryId: string): void => {
  if (findOpen.value && findTarget) scheduleFindHighlight();
};

const disposeFind = (): void => {
  cancelFindTimer();
  if (findDisposed) return;
  findDisposed = true;
  findSearch?.abort();
  findLocate?.abort();
  findSearch = undefined;
  findLocate = undefined;
  findSearchGeneration++;
  findLocateGeneration++;
  findOpen.value = false;
  findHits.value = [];
  findIndex.value = -1;
  findTarget = undefined;
  findPendingReveal = undefined;
  findScrollPending = false;
  findUserScrolled = false;
  clearFindHighlights();
  findHighlights.dispose();
  props.host.find?.state?.({ open: false, blocked: props.findBlocked });
};

signal.addEventListener("abort", disposeFind, { once: true });

watch(
  () => props.findRequest?.sequence,
  () => {
    const request = props.findRequest;
    if (!request || !props.host.find) return;
    if (request.kind === "open") openFind();
    else if (request.kind === "close") closeFind(true);
    else if (!findOpen.value) openFind();
    else stepFind(request.kind === "next" ? 1 : -1);
  },
  { immediate: true },
);
watch(() => props.findBlocked, reportFindState);
watch(() => props.blockCommitSequence, () => {
  if (findOpen.value && findTarget) {
    findActiveVisible.value = false;
    scheduleFindHighlight();
    ensureFindVisible();
  }
});

const pinIndexes = computed(() =>
  [...pins.value, ...(focused.value === undefined ? [] : [focused.value])].flatMap((ordinal) => {
    const index = rows.value.findIndex((row) => row.type === "entry" && row.ordinal === ordinal);
    return index < 0 ? [] : [index];
  })
);

const virtual = useVirtualizer<HTMLElement, HTMLElement>(computed(() => {
  const pinned = pinIndexes.value;
  return {
    count: rows.value.length,
    getScrollElement: () => viewport.value ?? null,
    getItemKey: (index: number) => rows.value[index]?.key ?? `absent-${index}`,
    estimateSize: (index: number) => {
      const row = rows.value[index];
      if (row && frozenLayout.value) return frozenLayout.value.height(row);
      return estimateRowHeight(row);
    },
    measureElement: (node, entry, instance) => {
      const row = rows.value[instance.indexFromElement(node)];
      return row && frozenLayout.value
        ? frozenLayout.value.height(row)
        : measureElement(node, entry, instance);
    },
    scrollToFn: (offset, options, instance) => {
      if (!frozenLayout.value) {
        const space = historySpace.value;
        if (space) {
          const extent = `${instance.getTotalSize()}px`;
          if (space.style.getPropertyValue("--mui-virtual-extent") !== extent) {
            space.style.setProperty("--mui-virtual-extent", extent);
          }
        }
        const scrollElement = instance.scrollElement;
        const before = scrollElement?.scrollTop;
        elementScroll(offset, options, instance);
        const after = scrollElement?.scrollTop;
        if (after !== undefined) {
          if (before === undefined || Math.abs(after - before) >= 0.5) {
            programmaticOffset = after;
          }
          if (scrollElement) {
            const bottom = Math.max(0, scrollElement.scrollHeight - scrollElement.clientHeight);
            lastScrollTop = Math.max(0, Math.min(after, bottom));
          }
          reportOffset?.(after, false);
        }
      }
    },
    observeElementOffset: (instance, onChange) => {
      const report = (offset: number, scrolling: boolean) => {
        onChange(offset, scrolling);
        if (!scrolling && heldPointer === undefined && !heldMouse) finishScrollGesture();
      };
      reportOffset = report;
      const cleanup = observeElementOffset(instance, report);
      return () => {
        if (reportOffset === report) reportOffset = undefined;
        cleanup?.();
      };
    },
    overscan: 4,
    useAnimationFrameWithResizeObserver: true,
    rangeExtractor: (range: Parameters<typeof defaultRangeExtractor>[0]) =>
      [...new Set([...defaultRangeExtractor(range).slice(0, 64), ...pinned])].sort((a, b) => a - b),
  };
}));

const adjustItemSize = (
  item: { start: number; end: number },
  delta: number,
  instance: { scrollOffset: number | null },
): boolean => {
  if (frozenLayout.value || following.value || signal.aborted) return false;
  const offset = instance.scrollOffset ?? viewport.value?.scrollTop ?? 0;
  return item.start < offset && (item.end <= offset || (delta < 0 && item.end + delta <= offset));
};
virtual.value.shouldAdjustScrollPositionOnItemSizeChange = adjustItemSize;

const items = computed(() => virtual.value.getVirtualItems());
const size = computed(() => frozenLayout.value?.extent ?? virtual.value.getTotalSize());

const renderedItems = computed(() => {
  void loadVersion.value;
  return items.value.flatMap((item) => {
    const row = rows.value[item.index];
    if (!row) return [];
    if (row.type === "range") {
      const request = rangeRequest?.key === row.key ? rangeRequest : undefined;
      const phase = request?.progress.phase;
      const loadError = loadErrors.get(row.key);
      const label = loadError
        ? localize(loadError.message)
        : phase === "waiting-for-stream"
        ? localize(messages.synchronizing)
        : request
        ? localize(messages.loadingHistory)
        : localize(messages.loadOnRead);
      return [{
        kind: "range" as const,
        item,
        row,
        request,
        phase,
        loadError,
        label,
      }];
    }
    const entry = runtime.projection.get(row.ordinal);
    const joinsTool = (ordinal: number) => {
      if (entry?.kind !== "tool") return false;
      const neighbor = runtime.projection.get(ordinal);
      return neighbor?.kind === "tool" && neighbor.interactionId === entry.interactionId;
    };
    return [{
      kind: "entry" as const,
      item,
      row,
      joinsPreviousTool: joinsTool(row.ordinal - 1),
      joinsNextTool: joinsTool(row.ordinal + 1),
    }];
  });
});

watch(reveal, (pending, _prior, cleanup) => {
  const target = pending?.target;
  if (!target) return;
  view.consumeReveal(pending.sequence);
  if (!target.available || target.ordinal === undefined || !target.entryId) return;
  if (target.epoch !== runtime.projection.epoch) {
    status.value = messages[
      historyErrorMessageKey(new ConversationError("history_location_unavailable"))
    ];
    return;
  }
  const findReveal = pending.source === "find";
  const { epoch, ordinal, entryId } = target;
  const owner = new AbortController();
  cleanup(() => {
    owner.abort();
    revealFocus.value = undefined;
  });
  const caller = AbortSignal.any([signal, owner.signal]);
  void (async () => {
    if (!runtime.projection.find(entryId)) await runtime.loadPage(ordinal, caller);
    caller.throwIfAborted();
    if (runtime.projection.epoch !== epoch) {
      throw new ConversationError("history_location_unavailable");
    }
    const entry = runtime.projection.find(entryId);
    if (!entry || entry.ordinal !== ordinal) {
      throw new ConversationError("history_location_unavailable");
    }
    if (findReveal && (!findOpen.value || findTarget !== target)) return;
    if (findReveal && entry.contentRevision !== target.revision) {
      findTarget = undefined;
      findPendingReveal = undefined;
      findScrollPending = false;
      clearFindHighlights();
      findNotice.value = messages.findStaleResult;
      return;
    }
    navigation++;
    geometryGeneration++;
    following.value = false;
    if (frozenLayout.value) {
      frozenLayout.value = undefined;
      frozenMeasuredKeys = undefined;
      virtual.value.shouldAdjustScrollPositionOnItemSizeChange = () => false;
      virtual.value.measure();
    }
    focused.value = ordinal;
    await nextTick();
    caller.throwIfAborted();
    if (findReveal && (!findOpen.value || findTarget !== target)) return;
    const index = rows.value.findIndex((row) => row.type === "entry" && row.key === entryId);
    if (index < 0) throw new ConversationError("history_location_unavailable");
    const position = virtual.value.getOffsetForIndex(index, "center");
    if (position) virtual.value.scrollToOffset(position[0]);
    if (!findReveal) revealFocus.value = entryId;
    if (findReveal && pending.target === findPendingReveal) {
      findPendingReveal = undefined;
      scheduleFindHighlight();
    }
  })().catch((error) => {
    if (!caller.aborted) status.value = messages[historyErrorMessageKey(error)];
  }).finally(() => {
    if (!signal.aborted) virtual.value.shouldAdjustScrollPositionOnItemSizeChange = adjustItemSize;
  });
}, { immediate: true });

watch([revealFocus, items], () => {
  if (!revealFocus.value || signal.aborted) return;
  const node = root.value?.querySelector<HTMLElement>(
    `[data-entry-id="${CSS.escape(revealFocus.value)}"]`,
  );
  if (!node) return;
  node.focus({ preventScroll: true });
  revealFocus.value = undefined;
}, { flush: "post" });

const beginScrollGesture = () => {
  if (frozenLayout.value || signal.aborted || !viewportReady) return;
  navigation++;
  geometryGeneration++;
  following.value = false;
  revealFocus.value = undefined;
  virtual.value.cancelScroll();
  const snapshot = virtual.value.takeSnapshot();
  frozenMeasuredKeys = new Set(snapshot.map((item) => String(item.key)));
  const measured = new Map<string, number>();
  for (const current of rows.value) {
    const fallback = current.type === "range" ? current.count * estimatedHeight : estimatedHeight;
    const estimate = estimateRowHeight(current);
    if (estimate !== fallback) measured.set(current.key, estimate);
  }
  for (const item of snapshot) measured.set(String(item.key), item.size);
  frozenLayout.value = new FrozenScrollLayout(
    rows.value,
    measured,
    estimatedHeight,
    viewport.value?.scrollHeight ?? virtual.value.getTotalSize(),
  );
  virtual.value.shouldAdjustScrollPositionOnItemSizeChange = () => false;
  virtual.value.measure();
};

const finishScrollGesture = (): void => {
  heldPointer = undefined;
  heldMouse = false;
  const layout = frozenLayout.value;
  const measuredKeys = frozenMeasuredKeys;
  const element = viewport.value;
  if (!layout || !element || signal.aborted) return;
  const atEnd = isAtLiveEnd(element.scrollTop, layout.extent - element.clientHeight);
  const item = virtual.value.getVirtualItemForOffset(element.scrollTop);
  const row = item ? rows.value[item.index] : undefined;
  const anchor = item && row ? layout.locate(row, element.scrollTop - item.start) : undefined;
  const generation = ++geometryGeneration;
  const currentNavigation = navigation;
  virtual.value.cancelScroll();
  const liveSizes = new Map(
    [...element.querySelectorAll<HTMLElement>(
      ":scope > .mui-history-space > .mui-slot > .mui-row[data-entry-id]",
    )].map((node) => [node.dataset.entryId, Math.round(node.getBoundingClientRect().height)]),
  );
  frozenLayout.value = undefined;
  frozenMeasuredKeys = undefined;
  virtual.value.measure();
  // Seed mounted and previously measured rows before Vue commits the unfrozen extent.
  virtual.value.getTotalSize();
  rows.value.forEach((current, index) => {
    const live = liveSizes.get(current.key);
    if (live !== undefined && live > 0) {
      virtual.value.resizeItem(index, live);
    } else if (measuredKeys?.has(current.key)) {
      virtual.value.resizeItem(index, layout.height(current));
    }
  });
  following.value = atEnd;
  const computeAnchorTarget = () => {
    if (!anchor) return undefined;
    const index = rows.value.findIndex((candidate) =>
      candidate.type === "entry"
        ? candidate.ordinal === anchor.ordinal
        : candidate.from <= anchor.ordinal && anchor.ordinal < candidate.from + candidate.count
    );
    const target = rows.value[index];
    const position = index >= 0 ? virtual.value.getOffsetForIndex(index, "start") : undefined;
    if (!target || !position) return undefined;
    const rowSize = target.type === "entry"
      ? (liveSizes.get(target.key) ?? virtual.value.measurementsCache[index]?.size)
      : undefined;
    const inside = target.type === "entry" && rowSize !== undefined && rowSize > 0
      ? Math.min(anchor.inside, Math.max(0, rowSize - 1))
      : anchor.inside;
    const offset = position[0] +
      (target.type === "range"
        ? (anchor.ordinal - target.from) * layout.height(target) / target.count
        : 0) +
      inside;
    return { target, inside, offset };
  };
  if (atEnd) {
    virtual.value.scrollToOffset(virtual.value.getTotalSize(), { align: "end" });
  } else {
    const immediate = computeAnchorTarget();
    if (immediate) virtual.value.scrollToOffset(immediate.offset);
  }
  virtual.value.shouldAdjustScrollPositionOnItemSizeChange = adjustItemSize;
  if (anchor && !atEnd) {
    nextTick().then(() => {
      if (
        signal.aborted || frozenLayout.value || generation !== geometryGeneration ||
        currentNavigation !== navigation
      ) return;
      const settled = computeAnchorTarget();
      if (settled) {
        if (Math.abs((viewport.value?.scrollTop ?? 0) - settled.offset) >= 1) {
          virtual.value.scrollToOffset(settled.offset);
        }
        emit("anchorRestored", {
          reason: "gesture",
          ordinal: anchor.ordinal,
          offset: settled.inside,
          ...(settled.target.type === "entry" ? { entryId: settled.target.key } : {}),
        });
      }
    }).catch((error) => {
      if (!signal.aborted) status.value = messages[historyErrorMessageKey(error)];
    });
  }
};

const onScrollbar = (event: MouseEvent): boolean => {
  const element = viewport.value;
  if (!element || event.button !== 0 || element.scrollHeight <= element.clientHeight) return false;
  const bounds = element.getBoundingClientRect();
  const gutter = Math.max(18, element.offsetWidth - element.clientWidth);
  return event.clientX >= bounds.right - gutter && event.clientX <= bounds.right &&
    event.clientY >= bounds.top && event.clientY <= bounds.bottom;
};

const releasePointer = (event: PointerEvent) => {
  if (event.pointerId === heldPointer) finishScrollGesture();
};
const releaseMouse = () => {
  if (heldMouse) finishScrollGesture();
};
const scrollEnded = () => {
  if (heldPointer === undefined && !heldMouse) finishScrollGesture();
};

const loadRange = async (row: Extract<ConversationRow, { type: "range" }>, start: number) => {
  if (signal.aborted) return;
  const rangeSize = virtual.value.getVirtualItems().find((item) => item.key === row.key)?.size;
  const entryEstimate = (rangeSize ?? row.count * estimatedHeight) / row.count;
  const ordinal = frozenLayout.value?.locate(
    row,
    Math.max(0, (viewport.value?.scrollTop ?? start) - start),
  ).ordinal ?? Math.min(
    row.from + row.count - 1,
    row.from +
      Math.max(0, Math.floor(((viewport.value?.scrollTop ?? start) - start) / entryEstimate)),
  );
  const offset = Math.max(
    row.from,
    Math.floor(ordinal / runtime.limits.pageSize) * runtime.limits.pageSize,
  );
  if (rangeRequest?.key === row.key && rangeRequest.offset === offset) return;
  if (loadErrors.get(row.key)?.offset === offset) return;
  rangeRequest?.controller.abort();
  const request = {
    key: row.key,
    offset,
    controller: new AbortController(),
    progress: { phase: "reading" } as PageLoadProgress,
  };
  rangeRequest = request;
  const requestSignal = AbortSignal.any([signal, request.controller.signal]);
  loadErrors.delete(row.key);
  loadVersion.value++;
  try {
    await runtime.loadPage(offset, requestSignal, (progress) => {
      if (rangeRequest === request && !requestSignal.aborted) {
        request.progress = progress;
        loadVersion.value++;
      }
    });
  } catch (error) {
    if (!requestSignal.aborted) {
      loadErrors.set(row.key, { offset, message: messages[historyErrorMessageKey(error)] });
      while (loadErrors.size > runtime.limits.ranges) {
        const key = loadErrors.keys().next().value;
        if (key !== undefined) loadErrors.delete(key);
      }
      loadVersion.value++;
    }
  } finally {
    if (rangeRequest === request) {
      rangeRequest = undefined;
      loadVersion.value++;
    }
    requestRangeScan();
  }
};

const requestRangeScan = () => {
  if (!viewportReady || signal.aborted || scanFrame !== undefined) return;
  scanFrame = requestAnimationFrame(() => {
    scanFrame = undefined;
    const element = viewport.value;
    if (!element || signal.aborted) return;
    const bounds = element.getBoundingClientRect();
    let target: {
      row: Extract<ConversationRow, { type: "range" }>;
      start: number;
      overlap: number;
    } | undefined;
    for (const node of element.querySelectorAll<HTMLElement>("[data-range-key]")) {
      const rect = node.getBoundingClientRect();
      const overlap = Math.min(rect.bottom, bounds.bottom) - Math.max(rect.top, bounds.top);
      if (overlap <= 1 || (target && target.overlap >= overlap)) continue;
      const row = rows.value.find((row) => row.key === node.dataset.rangeKey);
      if (row?.type === "range") {
        target = { row, start: Number(node.dataset.rangeStart), overlap };
      }
    }
    if (target) {
      if (!isAtLiveEnd(element.scrollTop, element.scrollHeight - element.clientHeight)) {
        following.value = false;
      }
      void loadRange(target.row, target.start);
    }
  });
};

watch(items, (currentItems) => {
  if (!signal.aborted) {
    view.setVisible(currentItems.flatMap((item) => {
      const row = rows.value[item.index];
      return row?.type === "entry" ? [row.ordinal] : [];
    }));
    if (viewportReady) requestRangeScan();
    if (findOpen.value && findTarget) {
      scheduleFindHighlight();
      ensureFindVisible();
    }
  }
}, { immediate: true });

const latest = async () => {
  try {
    markFindUserScrolled();
    revealFocus.value = undefined;
    await runtime.loadPage(undefined, signal);
    await nextTick();
    if (signal.aborted) return;
    following.value = true;
    virtual.value.scrollToOffset(virtual.value.getTotalSize(), { align: "end" });
  } catch (error) {
    if (!signal.aborted) status.value = messages[historyErrorMessageKey(error)];
  }
};

watch(size, async () => {
  if (following.value && viewport.value && !frozenLayout.value) {
    await nextTick();
    const element = viewport.value;
    if (!signal.aborted && following.value && element && !frozenLayout.value) {
      // The browser can apply an upward scroll before it delivers the scroll event.
      const scrollTop = Math.max(0, element.scrollTop);
      if (
        !isAtLiveEnd(scrollTop, element.scrollHeight - element.clientHeight) &&
        scrollTop < lastScrollTop - 1 &&
        (programmaticOffset === undefined || Math.abs(scrollTop - programmaticOffset) > 1)
      ) return;
      virtual.value.scrollToOffset(virtual.value.getTotalSize(), { align: "end" });
    }
  }
});

const point = (node: Node | null, offset: number): TextPoint | undefined => {
  if (!node) return;
  const element = node instanceof Element ? node : node.parentElement;
  const text = element?.closest<HTMLElement>("[data-text-entry]");
  if (!text || !root.value?.contains(text)) return;
  const id = text.dataset.textEntry;
  if (!id) return;
  const entry = runtime.projection.find(id);
  if (!entry) return;
  const range = document.createRange();
  range.selectNodeContents(text);
  try {
    range.setEnd(node, offset);
  } catch {
    return;
  }
  return {
    id,
    ordinal: entry.ordinal,
    revision: text.dataset.textRevision ?? entry.contentRevision,
    offset: range.toString().length,
  };
};

const selectionChanged = () => {
  if (signal.aborted) return;
  const selection = document.getSelection();
  if (!selection || selection.isCollapsed) {
    view.setSelection(undefined);
    return;
  }
  const anchor = point(selection.anchorNode, selection.anchorOffset);
  const focus = point(selection.focusNode, selection.focusOffset);
  const epoch = runtime.projection.epoch;
  if (anchor && focus && epoch) {
    view.setSelection({
      epoch,
      projectionRevision: runtime.projection.revision,
      anchor,
      focus,
    });
  } else view.setSelection(undefined);
};

const copy = async (event: ClipboardEvent) => {
  const selection = document.getSelection();
  if (!selection || !point(selection.anchorNode, selection.anchorOffset) || !view.selection) return;
  event.preventDefault();
  try {
    const text = await view.copySelection();
    signal.throwIfAborted();
    await props.host.writeText(text);
    status.value = messages.copied;
  } catch (error) {
    if (!signal.aborted) status.value = messages[historyErrorMessageKey(error)];
  }
};

watch(viewport, async (element) => {
  if (!element || signal.aborted) return;
  document.addEventListener("selectionchange", selectionChanged, { signal });
  const inputLifetime = { capture: true, signal };
  globalThis.addEventListener("pointerup", releasePointer, inputLifetime);
  globalThis.addEventListener("pointercancel", releasePointer, inputLifetime);
  globalThis.addEventListener("mouseup", releaseMouse, inputLifetime);
  globalThis.addEventListener("blur", finishScrollGesture, { signal });
  await nextTick();
  if (signal.aborted) return;
  if (!reveal.value && !revealFocus.value) {
    virtual.value.scrollToOffset(virtual.value.getTotalSize(), { align: "end" });
  }
  lastScrollTop = viewport.value?.scrollTop ?? 0;
  viewportReady = true;
  requestRangeScan();
  emit("ready");
}, { flush: "post", once: true });

onScopeDispose(() => {
  cancelFindTimer();
  lifetime.abort(new DOMException("History unmounted", "AbortError"));
  disposeFind();
  revealFocus.value = undefined;
  document.removeEventListener("selectionchange", selectionChanged);
  globalThis.removeEventListener("pointerup", releasePointer, true);
  globalThis.removeEventListener("pointercancel", releasePointer, true);
  globalThis.removeEventListener("mouseup", releaseMouse, true);
  globalThis.removeEventListener("blur", finishScrollGesture);
  signal.removeEventListener("abort", close);
  if (scanFrame !== undefined) cancelAnimationFrame(scanFrame);
  rangeRequest?.controller.abort();
  signal.removeEventListener("abort", stopSubscriptions);
  stopSubscriptions();
  if (!view.signal.aborted) {
    view.setVisible([]);
    view.setSelection(undefined);
  }
});

const onFocusin = (event: FocusEvent) => {
  const target = event.target;
  const article = target instanceof Element ? target.closest<HTMLElement>("[data-ordinal]") : null;
  focused.value = article ? Number(article.dataset.ordinal) : undefined;
};

const onFocusout = (event: FocusEvent) => {
  const target = event.relatedTarget;
  if (
    !(target instanceof Element) || !root.value?.contains(target) ||
    !target.closest("[data-ordinal]")
  ) focused.value = undefined;
};

const onViewportPointerdown = (event: PointerEvent) => {
  const scrollbar = onScrollbar(event);
  if (scrollbar || pointerInScrollableDescendant(event, viewport.value)) markFindUserScrolled();
  if (scrollbar) {
    heldPointer = event.pointerId;
    beginScrollGesture();
  }
};

const onViewportMousedown = (event: MouseEvent) => {
  const scrollbar = onScrollbar(event);
  if (scrollbar || pointerInScrollableDescendant(event, viewport.value)) markFindUserScrolled();
  if (scrollbar) {
    heldMouse = true;
    beginScrollGesture();
  }
};

const onViewportKeydown = (event: KeyboardEvent) => {
  if (["ArrowUp", "PageUp", "Home", "ArrowDown", "PageDown", "End"].includes(event.key)) {
    navigation++;
    markFindUserScrolled();
  }
};

const onViewportWheel = (): void => {
  navigation++;
  markFindUserScrolled();
};

const onViewportTouch = (): void => {
  navigation++;
  markFindUserScrolled();
};

const onViewportScroll = () => {
  const element = viewport.value;
  if (!element) return;
  const bottom = Math.max(0, element.scrollHeight - element.clientHeight);
  const scrollTop = Math.max(0, Math.min(element.scrollTop, bottom));
  const fromApplication = programmaticOffset !== undefined &&
    Math.abs(element.scrollTop - programmaticOffset) < 1;
  programmaticOffset = undefined;
  const atEnd = isAtLiveEnd(scrollTop, bottom);
  const movement = scrollTop - Math.min(lastScrollTop, bottom);
  // Native scrollbar controls may consume pointer events; scroll/scrollend is the fallback.
  if (!fromApplication) {
    if (movement < -1 || !atEnd && (movement > 1 || following.value && movement < 0)) {
      beginScrollGesture();
    } else if (atEnd && movement > 0) following.value = true;
  }
  if (!following.value && Math.abs(movement) > 1) navigation++;
  lastScrollTop = scrollTop;
  requestRangeScan();
};

const triggerRangeLoad = (row: Extract<ConversationRow, { type: "range" }>, start: number) => {
  if (rangeRequest?.key === row.key) {
    rangeRequest.controller.abort();
    rangeRequest = undefined;
  }
  loadErrors.delete(row.key);
  following.value = false;
  void loadRange(row, start);
};

const measureRow = (element: HTMLElement) => virtual.value.measureElement(element);
</script>

<template>
  <section
    ref="root"
    class="mui-history"
    :aria-label="title || localize(messages.history)"
    :data-history-view-id="view.id"
    :data-find-open="findOpen ? 'true' : 'false'"
    :data-find-visible="findActiveVisible ? 'true' : 'false'"
    @copy="copy"
    @focusin="onFocusin"
    @focusout="onFocusout"
  >
    <h2 class="mui-history-heading">{{ title || localize(messages.history) }}</h2>
    <form
      v-if="host.find && findOpen"
      class="mui-find"
      role="search"
      :aria-label="localize(messages.findInConversation)"
      @submit.prevent
    >
      <UiIcon name="search" :size="14" />
      <input
        ref="findInput"
        class="mui-find-input"
        type="search"
        maxlength="256"
        :value="findQuery"
        :placeholder="localize(messages.findInConversation)"
        :aria-label="localize(messages.findInConversation)"
        @input="onFindInput"
        @keydown="onFindKeydown"
      >
      <span class="mui-find-count" role="status" aria-live="polite">{{ findStatusText }}</span>
      <button
        type="button"
        class="mui-button mui-find-button"
        :aria-label="localize(messages.findPrevious)"
        :title="localize(messages.findPrevious)"
        :disabled="!findHits.length"
        @click="stepFind(-1)"
      ><UiIcon name="arrowUp" :size="13" /></button>
      <button
        type="button"
        class="mui-button mui-find-button"
        :aria-label="localize(messages.findNext)"
        :title="localize(messages.findNext)"
        :disabled="!findHits.length"
        @click="stepFind(1)"
      ><UiIcon name="arrowDown" :size="13" /></button>
      <button
        type="button"
        class="mui-button mui-find-button"
        :aria-label="localize(messages.findClose)"
        :title="localize(messages.findClose)"
        @click="closeFind(true)"
      ><UiIcon name="close" :size="13" /></button>
      <p v-if="findNotice" class="mui-find-notice" role="status">{{ localize(findNotice) }}</p>
      <p v-if="findProjectionIncomplete" class="mui-find-notice" data-find-quality role="status">
        {{ localize(messages.findProjectionIncompleteNotice) }}
      </p>
    </form>
    <div
      ref="viewport"
      class="mui-viewport"
      role="region"
      :aria-label="localize(messages.history)"
      aria-live="off"
      tabindex="0"
      :data-scroll-gesture="frozenLayout ? 'active' : 'idle'"
      @pointerdown="onViewportPointerdown"
      @mousedown="onViewportMousedown"
      @scrollend="scrollEnded"
      @wheel="onViewportWheel"
      @touchstart="onViewportTouch"
      @keydown="onViewportKeydown"
      @scroll="onViewportScroll"
    >
      <ol
        ref="historySpace"
        class="mui-history-space"
        role="list"
        :aria-label="localize(messages.entries)"
        :style="{ '--mui-virtual-extent': `${size}px` }"
      >
        <template v-for="entry in renderedItems" :key="entry.row.key">
          <li
            v-if="entry.kind === 'range'"
            class="mui-range"
            :data-range-key="entry.row.key"
            :data-range-start="entry.item.start"
            :data-range-state="entry.phase ?? (entry.loadError ? 'failed' : 'idle')"
            :aria-busy="!!entry.request"
            :aria-posinset="entry.row.from + 1"
            :aria-setsize="runtime.projection.total"
            :aria-label="
              localize(messages.unloadedRange, entry.row.from + 1, entry.row.from + entry.row.count)
            "
            :style="{
              '--mui-virtual-size': `${entry.item.size}px`,
              '--mui-virtual-offset': `${entry.item.start}px`,
            }"
            @vue:mounted="requestRangeScan"
            @vue:updated="requestRangeScan"
          >
            <div class="mui-range-label">{{ entry.label }}<button
                class="mui-button mui-range-load"
                type="button"
                @click="triggerRangeLoad(entry.row, entry.item.start)"
              >{{ entry.request ? localize(messages.cancelRetry) : localize(messages.loadRange) }}</button></div>
          </li>
          <li
            v-else
            class="mui-slot"
            :aria-posinset="entry.row.ordinal + 1"
            :aria-setsize="runtime.projection.total"
            :style="{
              '--mui-virtual-size': `${entry.item.size}px`,
              '--mui-virtual-offset': `${entry.item.start}px`,
            }"
          >
            <OutputBlockHost
              :runtime="runtime"
              :view="view"
              :host="host"
              :localize="localize"
              :entry-id="entry.row.key"
              :index="entry.item.index"
              :joins-previous-tool="entry.joinsPreviousTool"
              :joins-next-tool="entry.joinsNextTool"
              :measure="measureRow"
              @rendered="onRowRendered"
            />
          </li>
        </template>
      </ol>
    </div>
    <button
      v-if="!following"
      class="mui-button mui-latest"
      type="button"
      @click="latest"
    >{{ localize(messages.latest) }}</button>
    <p
      class="mui-status"
      role="status"
      aria-live="polite"
    >{{ status ? localize(status) : "" }}</p>
  </section>
</template>
