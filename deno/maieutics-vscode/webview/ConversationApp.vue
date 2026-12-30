<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from "vue";
import {
  type AnchoredPickerEntry,
  type ComposerActions,
  ConversationComposer,
  ConversationDock,
  ConversationHistory,
  type ConversationLocalizer,
  ConversationOptionPicker,
  ConversationPlan,
  type ConversationSubmission,
  ConversationToolbar,
  type PromptChoice,
  StatusBadge,
  UiButton,
  UiIcon,
} from "../../maieutics-ui/mod.ts";
import messages from "../../maieutics-ui/locales/en.json" with { type: "json" };
import hostMessages from "../locales/en.json" with { type: "json" };
import type {
  PendingInputAnswer,
  PendingInputDraft,
  PendingInputItem,
  QueuePopoverAction,
  QueuePopoverState,
} from "../actorProtocol.ts";
import type { ConversationViewState } from "../../maieutics-ui/mod.ts";
import { contextUsageIndicator, usageDetails } from "../../maieutics-frontend/usageDetails.ts";
import type {
  ConversationAppState,
  ConversationLabels,
  ConversationPickerActions,
} from "./contracts.ts";

const props = defineProps<{
  state: ConversationAppState;
  labels: ConversationLabels;
  localize: ConversationLocalizer;
  picker: ConversationPickerActions;
  onError: (error: unknown) => void;
  onCancel: (runId?: string) => void;
  onQueue?: () => void;
  onReopenInput?: () => void;
  onSearchHistory: () => void;
  onFindCommand?: (kind: "open" | "next" | "previous" | "close") => void;
  onExportHistory: () => void;
  onFileChanges: () => void;
  onCheckpoints: () => void;
  onSubmit: (submission: ConversationSubmission) => void;
}>();

const localize: ConversationLocalizer = (template, ...values) =>
  props.localize(template, ...values);

interface LocalPicker {
  kind: "profile" | "context";
  anchor: HTMLElement;
  loading: boolean;
  operationId?: string;
  entries: AnchoredPickerEntry[];
  currentLabel?: string;
  error?: string;
  retryable?: boolean;
  unavailableReason?: string;
}

const localPicker = shallowRef<LocalPicker>();
let pickerLoad: AbortController | undefined;
const lifetime = new AbortController();
let contextCloseResolve: ((restoreEditor: boolean) => void) | undefined;
let contextOpenPromise: Promise<boolean> | undefined;
const finishContextPicker = (restoreEditor: boolean) => {
  const resolve = contextCloseResolve;
  contextCloseResolve = undefined;
  contextOpenPromise = undefined;
  resolve?.(restoreEditor);
};
const closePicker = (restoreFocus = false, completeContext = true) => {
  const current = localPicker.value;
  if (!current) return;
  localPicker.value = undefined;
  pickerLoad?.abort();
  pickerLoad = undefined;
  if (current.kind === "context" && completeContext) finishContextPicker(restoreFocus);
  if (restoreFocus && current.kind === "profile") {
    const anchor = current.anchor;
    void nextTick(() => {
      if (anchor.isConnected) anchor.focus({ preventScroll: true });
    });
  }
};
const pickerTitle = computed(() =>
  localPicker.value?.kind === "profile"
    ? localize(messages.modelPickerTitle)
    : localize(messages.addContext)
);
const pickerSearchLabel = computed(() =>
  localPicker.value?.kind === "profile"
    ? localize(messages.searchModels)
    : localize(messages.searchContext)
);

const openPicker = async (kind: "profile" | "context", anchor: HTMLElement) => {
  const view = props.state.view;
  if (!view || view.signal.aborted) return;
  pickerLoad?.abort();
  const controller = new AbortController();
  pickerLoad = controller;
  const entry: LocalPicker = { kind, anchor, loading: true, entries: [] };
  localPicker.value = entry;
  try {
    const choices = kind === "profile"
      ? await props.picker.profileOptions(controller.signal)
      : await props.picker.contextOptions(controller.signal);
    if (controller.signal.aborted || localPicker.value !== entry || props.state.view !== view) {
      return;
    }
    if (choices.status === "stale") {
      if (localPicker.value === entry) closePicker(false);
      return;
    }
    if (choices.status === "error") {
      localPicker.value = {
        ...entry,
        loading: false,
        error: choices.message ?? localize(messages.loadChoicesFailed),
        retryable: true,
      };
      return;
    }
    if (choices.status === "unavailable") {
      localPicker.value = {
        ...entry,
        loading: false,
        unavailableReason: choices.message ?? localize(messages.unavailable),
      };
      return;
    }
    const entries = choices.choices.map((choice): AnchoredPickerEntry => ({
      token: choice.token,
      label: choice.kind === "file" ? localize(messages.selectFile) : choice.label,
      description: choice.description,
      detail: choice.detail,
      group: choice.kind === "skill"
        ? localize(messages.skillsList)
        : choice.kind === "prompt"
        ? localize(messages.promptsList)
        : undefined,
      current: choice.current,
    }));
    localPicker.value = {
      ...entry,
      loading: false,
      operationId: choices.operationId,
      entries,
      currentLabel: choices.currentLabel,
      retryable: false,
    };
  } catch (error) {
    if (controller.signal.aborted || localPicker.value !== entry) return;
    localPicker.value = {
      ...entry,
      loading: false,
      error: error instanceof Error && error.message
        ? error.message
        : localize(messages.loadChoicesFailed),
      retryable: true,
    };
  }
};

const retryPicker = () => {
  const current = localPicker.value;
  if (!current || current.loading) return;
  const { kind, anchor } = current;
  localPicker.value = undefined;
  pickerLoad?.abort();
  pickerLoad = undefined;
  void openPicker(kind, anchor);
};

const onProfileClick = (event: MouseEvent) => {
  const anchor = event.currentTarget instanceof HTMLElement ? event.currentTarget : undefined;
  if (!anchor || !props.state.profileVisible || !props.state.view || props.state.readonly) return;
  if (localPicker.value?.kind === "profile") return;
  closeAllPopovers(false);
  void openPicker("profile", anchor);
};

const openContextPicker = (anchor?: HTMLElement): Promise<boolean | void> => {
  const target = anchor ??
    document.querySelector<HTMLElement>(".mui-add-context") ??
    document.querySelector<HTMLElement>("#composer .mui-composer");
  if (!target || !props.state.view || props.state.readonly) return Promise.resolve();
  if (localPicker.value?.kind === "context") {
    return contextOpenPromise ?? Promise.resolve(false);
  }
  closeAllPopovers(false);
  contextCloseResolve?.(false);
  const promise = new Promise<boolean>((resolve) => {
    contextCloseResolve = resolve;
  });
  contextOpenPromise = promise;
  void openPicker("context", target);
  return promise;
};

const choosePickerEntry = (entry: AnchoredPickerEntry) => {
  const current = localPicker.value;
  const view = props.state.view;
  if (!current || current.loading || !current.operationId || !view || view.signal.aborted) return;
  const operationId = current.operationId;
  const anchor = current.anchor;
  const signal = AbortSignal.any([view.signal, lifetime.signal]);
  if (current.kind === "profile") {
    closePicker(true);
    void props.picker.selectProfile(operationId, entry.token, signal).catch((error) => {
      if (!signal.aborted) props.onError(error);
    });
  } else {
    closePicker(true, false);
    void props.picker.selectContext(operationId, entry.token, signal).then((prompt) => {
      if (signal.aborted || props.state.view !== view) {
        finishContextPicker(false);
        return;
      }
      if (prompt) {
        void openPromptArgsPopover(prompt, anchor).then((selected) => {
          finishContextPicker(selected);
        });
        return;
      }
      finishContextPicker(true);
    }).catch((error) => {
      if (!signal.aborted) props.onError(error);
      finishContextPicker(true);
    });
  }
};

const composerActions = computed<ComposerActions | undefined>(() => {
  const base = props.state.composerActions;
  if (!base) return undefined;
  return {
    ...base,
    pickContext: (anchor?: HTMLElement) => openContextPicker(anchor),
    ...(props.picker.submitPromptContext
      ? { selectPrompt: (prompt: PromptChoice) => openPromptArgsPopover(prompt) }
      : {}),
  };
});

interface QueuePopover {
  readonly id: number;
  readonly owner: AbortController;
  anchor: HTMLElement;
  loading: boolean;
  busy: boolean;
  data?: QueuePopoverState;
  error?: string;
}

interface PendingInputPopover {
  readonly id: number;
  readonly owner: AbortController;
  anchor: HTMLElement;
  loading: boolean;
  busyId?: string;
  items: readonly PendingInputItem[];
  textValues: Record<string, string>;
  fieldValues: Record<string, Record<string, string | boolean>>;
  error?: string;
  draftError?: string;
}

interface PromptArgsPopover {
  readonly id: number;
  readonly owner: AbortController;
  anchor: HTMLElement;
  prompt: PromptChoice;
  values: Record<string, string>;
  busy: boolean;
  error?: string;
}

let popoverSessionId = 0;

const queuePopover = shallowRef<QueuePopover>();
const queueDialog = ref<HTMLElement>();
const queueStyle = ref<Record<string, string>>({});
let queueLoad: AbortController | undefined;

const pendingInputPopover = shallowRef<PendingInputPopover>();
const pendingInputDialog = ref<HTMLElement>();
const pendingInputStyle = ref<Record<string, string>>({});
let pendingInputLoad: AbortController | undefined;

const promptArgsPopover = shallowRef<PromptArgsPopover>();
const promptArgsDialog = ref<HTMLElement>();
const promptArgsStyle = ref<Record<string, string>>({});
let promptArgsResolve: ((selected: boolean) => void) | undefined;

const usageOpen = ref(false);
const findBlocked = computed(() =>
  !!localPicker.value || usageOpen.value || !!queuePopover.value ||
  !!pendingInputPopover.value || !!promptArgsPopover.value
);
const usageAnchor = ref<HTMLElement>();
const usageDialog = ref<HTMLElement>();
const usageStyle = ref<Record<string, string>>({});
const contextIndicator = computed(() => contextUsageIndicator(props.state.context));
const usage = computed(() =>
  usageDetails({
    sessionId: props.state.sessionId,
    context: props.state.context,
    usage: props.state.usage,
  })
);

const computeAnchoredStyle = (
  anchor: HTMLElement | undefined,
  dialog: HTMLElement | undefined,
  defaultWidth = 336,
): Record<string, string> => {
  if (!anchor || !dialog) return {};
  const anchorRect = anchor.getBoundingClientRect();
  const rect = dialog.getBoundingClientRect();
  const margin = 8;
  const gap = 6;
  const viewportWidth = window.innerWidth;
  const viewportHeight = window.innerHeight;
  const preferredMaxHeight = Math.min(384, viewportHeight * 0.55);
  const width = Math.min(
    rect.width || Math.min(defaultWidth, viewportWidth - margin * 2),
    Math.max(0, viewportWidth - margin * 2),
  );
  const left = Math.min(
    Math.max(anchorRect.left, margin),
    Math.max(margin, viewportWidth - width - margin),
  );
  const naturalHeight = Math.max(dialog.scrollHeight, rect.height);
  const aboveSpace = Math.max(0, anchorRect.top - gap - margin);
  const belowSpace = Math.max(0, viewportHeight - anchorRect.bottom - gap - margin);
  let maxHeight = Math.min(naturalHeight, preferredMaxHeight);
  let above = true;
  if (aboveSpace >= maxHeight) {
    above = true;
  } else if (belowSpace >= maxHeight) {
    above = false;
  } else {
    above = aboveSpace >= belowSpace;
    maxHeight = Math.min(preferredMaxHeight, above ? aboveSpace : belowSpace);
  }
  const height = Math.min(naturalHeight, maxHeight);
  const top = above
    ? Math.max(margin, anchorRect.top - gap - height)
    : Math.min(viewportHeight - margin - height, anchorRect.bottom + gap);
  return {
    left: `${Math.round(left)}px`,
    top: `${Math.round(Math.max(0, top))}px`,
    maxHeight: `${Math.floor(Math.max(0, maxHeight))}px`,
  };
};

const closeQueuePopover = (restoreFocus = false) => {
  const current = queuePopover.value;
  if (!current) return;
  queuePopover.value = undefined;
  queueStyle.value = {};
  queueLoad?.abort();
  queueLoad = undefined;
  current.owner.abort();
  if (restoreFocus && current.anchor.isConnected) {
    void nextTick(() => current.anchor.focus({ preventScroll: true }));
  }
};

const PENDING_DRAFT_COALESCE_MS = 120;
const pendingDraftQueue = new Map<string, PendingInputDraft>();
let draftFlushTimer: ReturnType<typeof setTimeout> | undefined;
let draftFlushPromise: Promise<void> | undefined;
let draftFlushView: ConversationViewState | undefined;
let draftFlushToken = 0;

const mergePendingDraft = (
  existing: PendingInputDraft | undefined,
  incoming: PendingInputDraft,
): PendingInputDraft => {
  if (existing?.kind === "elicitation" && incoming.kind === "elicitation") {
    return { kind: "elicitation", fields: { ...existing.fields, ...incoming.fields } };
  }
  return incoming;
};

const restoreFailedDraft = (requestId: string, failed: PendingInputDraft) => {
  const newer = pendingDraftQueue.get(requestId);
  if (!newer) {
    pendingDraftQueue.set(requestId, failed);
    return;
  }
  if (failed.kind === "elicitation" && newer.kind === "elicitation") {
    pendingDraftQueue.set(requestId, {
      kind: "elicitation",
      fields: { ...failed.fields, ...newer.fields },
    });
  }
};

const clearPendingDraftSaves = () => {
  if (draftFlushTimer !== undefined) {
    clearTimeout(draftFlushTimer);
    draftFlushTimer = undefined;
  }
  draftFlushToken++;
  draftFlushPromise = undefined;
  draftFlushView = undefined;
  pendingDraftQueue.clear();
};

const readErrorMessage = (error: unknown): string | undefined =>
  typeof error === "object" && error !== null && "message" in error &&
    typeof (error as { message?: unknown }).message === "string" &&
    (error as { message: string }).message.length > 0
    ? (error as { message: string }).message
    : undefined;

const reportDraftSaveError = (
  view: ConversationViewState,
  popoverId: number | undefined,
  error: unknown,
) => {
  const reason = readErrorMessage(error) ?? localize(hostMessages.operationFailed);
  const message = localize(hostMessages.pendingDraftSaveFailed, reason);
  const current = pendingInputPopover.value;
  if (
    props.state.view === view && current &&
    (popoverId === undefined || current.id === popoverId)
  ) {
    pendingInputPopover.value = {
      ...current,
      draftError: message,
    };
    void nextTick().then(positionActivePopovers);
    return;
  }
  if (props.state.view === view && !view.signal.aborted) {
    props.onError(new Error(message));
  }
};

const flushPendingDrafts = (
  view = props.state.view,
  popoverId = pendingInputPopover.value?.id,
): Promise<void> => {
  if (draftFlushTimer !== undefined) {
    clearTimeout(draftFlushTimer);
    draftFlushTimer = undefined;
  }
  if (!view || view.signal.aborted || !props.picker.savePendingInputDraft) {
    pendingDraftQueue.clear();
    return Promise.resolve();
  }
  if (draftFlushPromise && draftFlushView === view) {
    return draftFlushPromise;
  }
  if (pendingDraftQueue.size === 0) {
    return Promise.resolve();
  }
  const saveDraft = props.picker.savePendingInputDraft;
  const signal = AbortSignal.any([view.signal, lifetime.signal]);
  const token = ++draftFlushToken;
  draftFlushView = view;
  const run = (async () => {
    try {
      while (pendingDraftQueue.size > 0) {
        if (signal.aborted || props.state.view !== view) {
          pendingDraftQueue.clear();
          return;
        }
        const nextEntry = pendingDraftQueue.entries().next().value as
          | [string, PendingInputDraft]
          | undefined;
        if (!nextEntry) return;
        const [requestId, draft] = nextEntry;
        pendingDraftQueue.delete(requestId);
        try {
          await saveDraft(requestId, draft, signal);
        } catch (error) {
          if (signal.aborted || props.state.view !== view) {
            pendingDraftQueue.clear();
            return;
          }
          restoreFailedDraft(requestId, draft);
          reportDraftSaveError(view, popoverId, error);
          return;
        }
      }
      const current = pendingInputPopover.value;
      if (
        !signal.aborted && props.state.view === view && current?.draftError &&
        (popoverId === undefined || current.id === popoverId)
      ) {
        pendingInputPopover.value = { ...current, draftError: undefined };
      }
    } finally {
      if (draftFlushToken === token) {
        draftFlushPromise = undefined;
        draftFlushView = undefined;
      }
    }
  })();
  if (draftFlushToken === token) {
    draftFlushPromise = run;
  }
  return run;
};

const enqueuePendingDraft = (requestId: string, delta: PendingInputDraft) => {
  const view = props.state.view;
  if (!props.picker.savePendingInputDraft || !view || view.signal.aborted) return;
  pendingDraftQueue.set(requestId, mergePendingDraft(pendingDraftQueue.get(requestId), delta));
  if (draftFlushPromise && draftFlushView === view) return;
  if (draftFlushTimer !== undefined) clearTimeout(draftFlushTimer);
  const popoverId = pendingInputPopover.value?.id;
  draftFlushTimer = setTimeout(() => {
    draftFlushTimer = undefined;
    void flushPendingDrafts(view, popoverId);
  }, PENDING_DRAFT_COALESCE_MS);
};

const retryPendingDraftSave = () => {
  const current = pendingInputPopover.value;
  if (!current) return;
  pendingInputPopover.value = { ...current, draftError: undefined };
  void flushPendingDrafts(props.state.view, current.id);
};

const closePendingInputPopover = (restoreFocus = false, flushDrafts = true) => {
  const current = pendingInputPopover.value;
  if (!current) return;
  pendingInputPopover.value = undefined;
  pendingInputStyle.value = {};
  pendingInputLoad?.abort();
  pendingInputLoad = undefined;
  current.owner.abort();
  if (flushDrafts) {
    void flushPendingDrafts(props.state.view, undefined);
  } else {
    clearPendingDraftSaves();
  }
  if (restoreFocus && current.anchor.isConnected) {
    void nextTick(() => current.anchor.focus({ preventScroll: true }));
  }
};

const closePromptArgsPopover = (selected = false, restoreEditor = false) => {
  const current = promptArgsPopover.value;
  if (!current) return;
  promptArgsPopover.value = undefined;
  promptArgsStyle.value = {};
  current.owner.abort();
  const resolve = promptArgsResolve;
  promptArgsResolve = undefined;
  resolve?.(selected);
  if (restoreEditor) {
    void nextTick(() => {
      document.querySelector<HTMLTextAreaElement>(".mui-editor")?.focus({ preventScroll: true });
    });
  }
};

const closeAllPopovers = (restoreFocus = false, flushDrafts = true) => {
  closePicker(restoreFocus);
  closeUsage(restoreFocus);
  closeQueuePopover(restoreFocus);
  closePendingInputPopover(restoreFocus, flushDrafts);
  closePromptArgsPopover(false, restoreFocus);
};

const positionActivePopovers = () => {
  if (usageOpen.value) {
    usageStyle.value = computeAnchoredStyle(usageAnchor.value, usageDialog.value);
  }
  if (queuePopover.value) {
    queueStyle.value = computeAnchoredStyle(queuePopover.value.anchor, queueDialog.value, 360);
  }
  if (pendingInputPopover.value) {
    pendingInputStyle.value = computeAnchoredStyle(
      pendingInputPopover.value.anchor,
      pendingInputDialog.value,
      380,
    );
  }
  if (promptArgsPopover.value) {
    promptArgsStyle.value = computeAnchoredStyle(
      promptArgsPopover.value.anchor,
      promptArgsDialog.value,
      360,
    );
  }
};

const loadQueuePopover = async (
  anchor: HTMLElement,
  existing?: { readonly id: number; readonly owner: AbortController },
) => {
  const view = props.state.view;
  if (!view || view.signal.aborted || !props.picker.queueState) return;
  if (existing && (existing.owner.signal.aborted || queuePopover.value?.id !== existing.id)) {
    return;
  }
  queueLoad?.abort();
  const controller = new AbortController();
  queueLoad = controller;
  const id = existing?.id ?? ++popoverSessionId;
  const owner = existing?.owner ?? new AbortController();
  const entry: QueuePopover = { id, owner, anchor, loading: true, busy: false };
  queuePopover.value = entry;
  await nextTick();
  positionActivePopovers();
  const signal = AbortSignal.any([controller.signal, owner.signal, view.signal, lifetime.signal]);
  try {
    const data = await props.picker.queueState(signal);
    if (signal.aborted || queuePopover.value?.id !== id || props.state.view !== view) {
      return;
    }
    queuePopover.value = { id, owner, anchor, loading: false, busy: false, data };
    await nextTick();
    positionActivePopovers();
  } catch (error) {
    if (signal.aborted || queuePopover.value?.id !== id || props.state.view !== view) return;
    queuePopover.value = {
      id,
      owner,
      anchor,
      loading: false,
      busy: false,
      error: error instanceof Error && error.message
        ? error.message
        : localize(hostMessages.operationFailed),
    };
    await nextTick();
    positionActivePopovers();
  }
};

const onQueueClick = (event: MouseEvent) => {
  const anchor = event.currentTarget instanceof HTMLElement ? event.currentTarget : undefined;
  if (!anchor || !props.state.view || props.state.readonly) return;
  if (!props.picker.queueState) {
    props.onQueue?.();
    return;
  }
  if (queuePopover.value) {
    closeQueuePopover(true);
    return;
  }
  closeAllPopovers(false);
  void loadQueuePopover(anchor);
};

const runQueueAction = async (action: QueuePopoverAction) => {
  const current = queuePopover.value;
  const view = props.state.view;
  if (!current || current.busy || !view || view.signal.aborted || !props.picker.queueAction) {
    return;
  }
  const { id, owner, anchor } = current;
  const signal = AbortSignal.any([owner.signal, view.signal, lifetime.signal]);
  queuePopover.value = { ...current, busy: true, error: undefined };
  try {
    const closeAfter = await props.picker.queueAction(action, signal);
    if (signal.aborted || props.state.view !== view || queuePopover.value?.id !== id) return;
    if (closeAfter) {
      closeQueuePopover(false);
      void nextTick(() => {
        document.querySelector<HTMLTextAreaElement>(".mui-editor")?.focus({ preventScroll: true });
      });
      return;
    }
    await loadQueuePopover(anchor, { id, owner });
  } catch (error) {
    const latest = queuePopover.value;
    if (signal.aborted || props.state.view !== view || latest?.id !== id) return;
    queuePopover.value = {
      ...latest,
      busy: false,
      error: error instanceof Error && error.message
        ? error.message
        : localize(hostMessages.operationFailed),
    };
    await nextTick();
    positionActivePopovers();
  }
};

const initialPendingState = (
  items: readonly PendingInputItem[],
  previousText?: Record<string, string>,
  previousFields?: Record<string, Record<string, string | boolean>>,
): {
  textValues: Record<string, string>;
  fieldValues: Record<string, Record<string, string | boolean>>;
} => {
  const textValues: Record<string, string> = {};
  const fieldValues: Record<string, Record<string, string | boolean>> = {};
  for (const item of items) {
    // A failed flush leaves local edits newer than the host snapshot.
    const draft = pendingDraftQueue.get(item.requestId);
    if (item.kind === "text") {
      textValues[item.requestId] = draft?.kind === "text"
        ? draft.value
        : previousText?.[item.requestId] ?? item.initialValue ?? "";
      continue;
    }
    const record: Record<string, string | boolean> = {
      ...previousFields?.[item.requestId],
      ...(draft?.kind === "elicitation" ? draft.fields : {}),
    };
    for (const field of item.fields ?? []) {
      if (record[field.name] !== undefined) continue;
      const seed = field.initialValue !== undefined ? field.initialValue : field.defaultValue;
      if (field.type === "boolean") {
        record[field.name] = seed === "true";
      } else {
        record[field.name] = seed ?? "";
      }
    }
    fieldValues[item.requestId] = record;
  }
  return { textValues, fieldValues };
};

const loadPendingInputsPopover = async (
  anchor: HTMLElement,
  existing?: { readonly id: number; readonly owner: AbortController },
) => {
  const view = props.state.view;
  if (!view || view.signal.aborted || !props.picker.pendingInputs) return;
  if (
    existing && (existing.owner.signal.aborted || pendingInputPopover.value?.id !== existing.id)
  ) return;
  pendingInputLoad?.abort();
  const controller = new AbortController();
  pendingInputLoad = controller;
  const id = existing?.id ?? ++popoverSessionId;
  const owner = existing?.owner ?? new AbortController();
  const previousText = existing ? pendingInputPopover.value?.textValues : undefined;
  const previousFields = existing ? pendingInputPopover.value?.fieldValues : undefined;
  const entry: PendingInputPopover = {
    id,
    owner,
    anchor,
    loading: true,
    items: [],
    textValues: previousText ?? {},
    fieldValues: previousFields ?? {},
  };
  pendingInputPopover.value = entry;
  await nextTick();
  positionActivePopovers();
  const signal = AbortSignal.any([controller.signal, owner.signal, view.signal, lifetime.signal]);
  try {
    if (
      (draftFlushPromise && draftFlushView === view) ||
      pendingDraftQueue.size > 0
    ) {
      await flushPendingDrafts(view, id);
      if (signal.aborted || pendingInputPopover.value?.id !== id || props.state.view !== view) {
        return;
      }
    }
    const items = await props.picker.pendingInputs(signal);
    if (
      signal.aborted || pendingInputPopover.value?.id !== id ||
      props.state.view !== view
    ) return;
    const initialized = initialPendingState(items, previousText, previousFields);
    pendingInputPopover.value = {
      id,
      owner,
      anchor,
      loading: false,
      items,
      textValues: initialized.textValues,
      fieldValues: initialized.fieldValues,
      draftError: pendingInputPopover.value?.draftError,
    };
    await nextTick();
    positionActivePopovers();
  } catch (error) {
    if (signal.aborted || pendingInputPopover.value?.id !== id || props.state.view !== view) {
      return;
    }
    pendingInputPopover.value = {
      id,
      owner,
      anchor,
      loading: false,
      items: [],
      textValues: {},
      fieldValues: {},
      error: error instanceof Error && error.message
        ? error.message
        : localize(hostMessages.operationFailed),
    };
    await nextTick();
    positionActivePopovers();
  }
};

const onPendingInputClick = (event: MouseEvent) => {
  const anchor = event.currentTarget instanceof HTMLElement ? event.currentTarget : undefined;
  if (!anchor || !props.state.view || props.state.readonly) return;
  if (!props.picker.pendingInputs) {
    props.onReopenInput?.();
    return;
  }
  if (pendingInputPopover.value) {
    closePendingInputPopover(true);
    return;
  }
  closeAllPopovers(false);
  void loadPendingInputsPopover(anchor);
};

const setPendingText = (requestId: string, value: string) => {
  const current = pendingInputPopover.value;
  if (!current) return;
  pendingInputPopover.value = {
    ...current,
    error: undefined,
    draftError: undefined,
    textValues: {
      ...current.textValues,
      [requestId]: value,
    },
  };
  enqueuePendingDraft(requestId, { kind: "text", value });
};

const setPendingField = (requestId: string, name: string, value: string | boolean) => {
  const current = pendingInputPopover.value;
  if (!current) return;
  const nextRequestValues = {
    ...(current.fieldValues[requestId] ?? {}),
    [name]: value,
  };
  pendingInputPopover.value = {
    ...current,
    error: undefined,
    draftError: undefined,
    fieldValues: {
      ...current.fieldValues,
      [requestId]: nextRequestValues,
    },
  };
  enqueuePendingDraft(requestId, { kind: "elicitation", fields: { [name]: value } });
};

const submitPendingInput = async (
  item: PendingInputItem,
  action?: PendingInputAnswer["action"],
) => {
  const current = pendingInputPopover.value;
  const view = props.state.view;
  if (
    !current || current.busyId || !view || view.signal.aborted ||
    !props.picker.answerPendingInput
  ) return;
  const { id, owner, anchor } = current;
  const signal = AbortSignal.any([owner.signal, view.signal, lifetime.signal]);
  let answer: PendingInputAnswer;
  if (item.kind === "approval" || item.kind === "process-approval") {
    answer = { action: action ?? "decline", explicit: true };
  } else if (item.kind === "text") {
    answer = action === "cancel"
      ? { action: "cancel", value: "" }
      : { action: "accept", value: current.textValues[item.requestId] ?? "" };
  } else if (action !== "accept") {
    answer = { action: action ?? "cancel" };
  } else {
    const stored = current.fieldValues[item.requestId] ?? {};
    const payload: Record<string, string | boolean> = {};
    for (const field of item.fields ?? []) {
      const value = stored[field.name];
      if (field.required && field.type !== "boolean" && !String(value ?? "").length) {
        pendingInputPopover.value = {
          ...current,
          error: localize(hostMessages.requiredField),
        };
        return;
      }
      if (value !== undefined) payload[field.name] = value;
    }
    answer = { action: "accept", value: payload };
  }
  pendingInputPopover.value = { ...current, busyId: item.requestId, error: undefined };
  try {
    await props.picker.answerPendingInput(item.requestId, answer, signal);
    if (props.state.view === view) {
      pendingDraftQueue.delete(item.requestId);
      if (pendingDraftQueue.size === 0 && draftFlushTimer !== undefined) {
        clearTimeout(draftFlushTimer);
        draftFlushTimer = undefined;
      }
    }
    if (signal.aborted || props.state.view !== view || pendingInputPopover.value?.id !== id) {
      return;
    }
    await loadPendingInputsPopover(anchor, { id, owner });
    const refreshed = pendingInputPopover.value;
    if (refreshed?.id === id && !refreshed.error && refreshed.items.length === 0) {
      closePendingInputPopover(true, false);
    }
  } catch (error) {
    const latest = pendingInputPopover.value;
    if (signal.aborted || props.state.view !== view || latest?.id !== id) return;
    pendingInputPopover.value = {
      ...latest,
      busyId: undefined,
      error: readErrorMessage(error) ?? localize(hostMessages.operationFailed),
    };
    await nextTick();
    positionActivePopovers();
  }
};

const openPromptArgsPopover = (
  prompt: PromptChoice,
  anchor?: HTMLElement,
): Promise<boolean> => {
  const target = anchor ??
    document.querySelector<HTMLElement>(".mui-add-context") ??
    document.querySelector<HTMLElement>("#composer .mui-composer");
  if (!target || !props.state.view || props.state.readonly || !props.picker.submitPromptContext) {
    return Promise.resolve(false);
  }
  closeAllPopovers(false);
  const values: Record<string, string> = {};
  for (const arg of prompt.arguments) values[arg.name] = "";
  const promise = new Promise<boolean>((resolve) => {
    promptArgsResolve = resolve;
  });
  promptArgsPopover.value = {
    id: ++popoverSessionId,
    owner: new AbortController(),
    anchor: target,
    prompt,
    values,
    busy: false,
  };
  void nextTick(() => {
    positionActivePopovers();
    promptArgsDialog.value?.querySelector<HTMLInputElement>("input")?.focus();
  });
  return promise;
};

const setPromptArg = (name: string, value: string) => {
  const current = promptArgsPopover.value;
  if (!current) return;
  promptArgsPopover.value = {
    ...current,
    error: undefined,
    values: { ...current.values, [name]: value },
  };
};

const submitPromptArgs = async () => {
  const current = promptArgsPopover.value;
  const view = props.state.view;
  if (
    !current || current.busy || !view || view.signal.aborted ||
    !props.picker.submitPromptContext
  ) return;
  for (const arg of current.prompt.arguments) {
    if (arg.required && !(current.values[arg.name] ?? "").length) {
      promptArgsPopover.value = {
        ...current,
        error: localize(hostMessages.promptArgumentRequired),
      };
      return;
    }
  }
  const { id, owner } = current;
  const signal = AbortSignal.any([owner.signal, view.signal, lifetime.signal]);
  promptArgsPopover.value = { ...current, busy: true, error: undefined };
  try {
    const selected = await props.picker.submitPromptContext(
      current.prompt,
      current.values,
      signal,
    );
    if (signal.aborted || props.state.view !== view || promptArgsPopover.value?.id !== id) return;
    closePromptArgsPopover(selected, true);
  } catch (error) {
    const latest = promptArgsPopover.value;
    if (signal.aborted || props.state.view !== view || latest?.id !== id) return;
    promptArgsPopover.value = {
      ...latest,
      busy: false,
      error: error instanceof Error && error.message
        ? error.message
        : localize(hostMessages.operationFailed),
    };
    await nextTick();
    positionActivePopovers();
  }
};

const toggleUsage = () => {
  const next = !usageOpen.value;
  if (next) closeAllPopovers(false);
  usageOpen.value = next;
};

const positionUsagePopover = () => {
  positionActivePopovers();
};

watch(usageOpen, async (open) => {
  if (open) {
    await nextTick();
    positionUsagePopover();
  } else {
    usageStyle.value = {};
  }
});
watch(usage, async () => {
  if (!usageOpen.value) return;
  await nextTick();
  positionUsagePopover();
});
watch(
  () => [props.state.view, props.state.sessionId] as const,
  () => {
    clearPendingDraftSaves();
    closeAllPopovers(false, false);
  },
);
watch(
  () => props.state.pickerDismissSequence,
  () => closeAllPopovers(false),
);

const closeUsage = (restoreFocus = false) => {
  if (!usageOpen.value) return;
  usageOpen.value = false;
  if (restoreFocus) {
    usageAnchor.value?.querySelector<HTMLElement>("#usage-indicator")?.focus();
  }
};

const onPointerDown = (event: PointerEvent) => {
  const target = event.target;
  if (!(target instanceof Node)) return;
  if (
    usageOpen.value &&
    !usageAnchor.value?.contains(target) &&
    !usageDialog.value?.contains(target)
  ) {
    closeUsage();
  }
  if (
    queuePopover.value &&
    !queuePopover.value.anchor.contains(target) &&
    !queueDialog.value?.contains(target)
  ) {
    closeQueuePopover();
  }
  if (
    pendingInputPopover.value &&
    !pendingInputPopover.value.anchor.contains(target) &&
    !pendingInputDialog.value?.contains(target)
  ) {
    closePendingInputPopover();
  }
  if (
    promptArgsPopover.value &&
    !promptArgsPopover.value.anchor.contains(target) &&
    !promptArgsDialog.value?.contains(target)
  ) {
    closePromptArgsPopover(false, false);
  }
};

const onKeyDown = (event: KeyboardEvent) => {
  if (event.isComposing || event.keyCode === 229) return;
  if (event.key === "Escape") {
    if (promptArgsPopover.value) {
      event.preventDefault();
      event.stopPropagation();
      closePromptArgsPopover(false, true);
      return;
    }
    if (queuePopover.value) {
      event.preventDefault();
      event.stopPropagation();
      closeQueuePopover(true);
      return;
    }
    if (pendingInputPopover.value) {
      event.preventDefault();
      event.stopPropagation();
      closePendingInputPopover(true);
      return;
    }
    if (usageOpen.value) {
      event.stopPropagation();
      closeUsage(true);
      return;
    }
  }
  if (props.state.readonly || !props.state.historyEnabled || !props.state.view || !props.state.host?.find) {
    return;
  }
  const key = event.key.toLowerCase();
  if ((event.metaKey || event.ctrlKey) && !event.altKey && !event.shiftKey && key === "f") {
    if (findBlocked.value) return;
    event.preventDefault();
    event.stopPropagation();
    props.onSearchHistory();
    return;
  }
  const findOpen = document.querySelector(".mui-history[data-find-open='true']") !== null;
  if (!findOpen || findBlocked.value) return;
  if ((event.metaKey || event.ctrlKey) && !event.altKey && key === "g") {
    event.preventDefault();
    event.stopPropagation();
    props.onFindCommand?.(event.shiftKey ? "previous" : "next");
    return;
  }
  if (event.key === "F3" && !event.altKey && !event.metaKey && !event.ctrlKey) {
    event.preventDefault();
    event.stopPropagation();
    props.onFindCommand?.(event.shiftKey ? "previous" : "next");
    return;
  }
  if (event.key === "Escape") {
    const target = event.target instanceof Element ? event.target : null;
    if (target?.closest(".mui-find") || !target?.closest(".mui-composer")) {
      event.preventDefault();
      event.stopPropagation();
      props.onFindCommand?.("close");
    }
  }
};

onMounted(() => {
  document.addEventListener("pointerdown", onPointerDown, true);
  document.addEventListener("keydown", onKeyDown, true);
  window.addEventListener("resize", positionUsagePopover);
});
onBeforeUnmount(() => {
  document.removeEventListener("pointerdown", onPointerDown, true);
  document.removeEventListener("keydown", onKeyDown, true);
  window.removeEventListener("resize", positionUsagePopover);
  clearPendingDraftSaves();
  closeAllPopovers(false, false);
  lifetime.abort();
});
</script>

<template>
  <ConversationToolbar class="conversation-toolbar">
    <StatusBadge
      v-if="state.status"
      id="status"
      :tone="state.running ? 'active' : 'neutral'"
    >{{ state.status }}</StatusBadge>
    <ConversationPlan id="session-plan" :plan="state.plan" :localize="localize" />
    <template v-if="!state.readonly" #actions>
      <div class="conversation-actions" role="group" :aria-label="labels.actions">
        <span id="plugin-toolbar"></span>
        <UiButton
          id="search-history"
          variant="ghost"
          icon="search"
          :hidden="!state.historyEnabled"
          @click="onSearchHistory"
        >Search history</UiButton>
        <UiButton
          id="export-history"
          variant="ghost"
          :hidden="!state.historyEnabled"
          @click="onExportHistory"
        >Export history</UiButton>
        <UiButton
          id="file-changes"
          variant="ghost"
          icon="file"
          :hidden="!state.managementEnabled"
          @click="onFileChanges"
        >Review file changes</UiButton>
        <UiButton
          id="checkpoints"
          variant="ghost"
          icon="diff"
          :hidden="!state.managementEnabled"
          @click="onCheckpoints"
        >Workspace checkpoints</UiButton>
        <UiButton
          v-if="!state.view"
          id="cancel"
          variant="danger"
          icon="stop"
          :hidden="!state.running"
          :disabled="!state.running"
          @click="onCancel(state.activeRunId)"
        >{{ labels.stop }}</UiButton>
      </div>
    </template>
  </ConversationToolbar>
  <div id="history">
    <aside id="plugin-sidebar" class="mui-plugin-rail"></aside>
    <aside id="plugin-inspector" class="mui-plugin-rail" role="tablist"></aside>
    <ConversationHistory
      v-if="state.view && state.host"
      :view="state.view"
      :host="state.host"
      :localize="localize"
      :find-blocked="findBlocked"
      :find-request="state.findRequest"
      :block-commit-sequence="state.blockCommitSequence"
    />
  </div>
  <ConversationDock v-if="!state.readonly" id="composer">
    <template #before>
      <p id="notice" role="alert">{{ state.notice }}</p>
    </template>
    <ConversationComposer
      v-if="state.view"
      :view="state.view"
      :localize="localize"
      :disabled="state.sending || state.admissionUnknown"
      :host-shortcuts="true"
      :submit-label="state.running ? localize('Queue') : undefined"
      :actions="composerActions"
      @submit="onSubmit"
    >
      <template #leading-actions>
        <UiButton
          id="profile"
          variant="composer"
          :hidden="!state.profileVisible"
          @click="onProfileClick"
        >{{ state.profileText }}</UiButton>
        <span ref="usageAnchor" class="conversation-usage-anchor">
          <UiButton
            id="usage-indicator"
            variant="composer"
            aria-haspopup="dialog"
            :aria-expanded="usageOpen ? 'true' : 'false'"
            aria-controls="usage-details"
            :title="contextIndicator?.title ?? 'Conversation usage'"
            @click="toggleUsage"
          >{{ contextIndicator?.text ?? "Context unavailable" }}</UiButton>
          <div
            v-if="usageOpen"
            id="usage-details"
            ref="usageDialog"
            class="conversation-usage-popover"
            role="dialog"
            aria-label="Conversation usage"
            tabindex="-1"
            :style="usageStyle"
          >
            <p class="conversation-usage-session">
              <span>Session</span><code>{{ usage.sessionId }}</code>
            </p>
            <section class="conversation-usage-section">
              <h3>Context</h3>
              <dl>
                <template v-for="row in usage.context" :key="row.id">
                  <dt>{{ row.label }}</dt>
                  <dd :data-available="row.available">{{ row.value }}</dd>
                </template>
              </dl>
            </section>
            <section class="conversation-usage-section">
              <h3>Session usage</h3>
              <dl>
                <template v-for="row in usage.session" :key="row.id">
                  <dt>{{ row.label }}</dt>
                  <dd :data-available="row.available">{{ row.value }}</dd>
                </template>
              </dl>
            </section>
          </div>
        </span>
        <UiButton
          id="queue"
          variant="composer"
          icon="layers"
          aria-haspopup="dialog"
          :aria-expanded="queuePopover ? 'true' : 'false'"
          aria-controls="queue-popover"
          @click="onQueueClick"
        >{{ labels.queue }}</UiButton>
        <UiButton
          id="reopen-input"
          variant="composer"
          aria-haspopup="dialog"
          :aria-expanded="pendingInputPopover ? 'true' : 'false'"
          aria-controls="pending-input-popover"
          @click="onPendingInputClick"
        >{{ labels.pendingInput }}</UiButton>
      </template>
      <template #trailing-actions>
        <UiButton
          id="cancel"
          variant="danger"
          icon="stop"
          :hidden="!state.running"
          :disabled="!state.running"
          @click="onCancel(state.activeRunId)"
        >{{ labels.stop }}</UiButton>
      </template>
    </ConversationComposer>
  </ConversationDock>
  <p v-else id="notice" role="alert">{{ state.notice }}</p>
  <ConversationOptionPicker
    v-if="localPicker"
    :anchor="localPicker.anchor"
    :title="pickerTitle"
    :search-label="pickerSearchLabel"
    :entries="localPicker.entries"
    :current-label="localPicker.currentLabel"
    :loading="localPicker.loading"
    :error="localPicker.error"
    :retryable="localPicker.retryable"
    :unavailable-reason="localPicker.unavailableReason"
    :localize="localize"
    :on-choose="choosePickerEntry"
    :on-retry="retryPicker"
    :on-close="closePicker"
  />
  <section
    v-if="queuePopover"
    id="queue-popover"
    ref="queueDialog"
    class="conversation-composer-popover"
    role="dialog"
    :aria-label="localize(hostMessages.queueTitle)"
    tabindex="-1"
    :style="queueStyle"
  >
    <header class="conversation-popover-header">
      <h2>{{ localize(hostMessages.queueTitle) }}</h2>
      <button
        type="button"
        class="mui-button mui-picker-close"
        :aria-label="localize(hostMessages.close)"
        @click="closeQueuePopover(true)"
      ><UiIcon name="close" :size="14" /></button>
    </header>
    <p v-if="queuePopover.loading" class="conversation-popover-note" role="status">
      {{ localize(messages.loading) }}
    </p>
    <template v-else-if="queuePopover.error && !queuePopover.data">
      <p class="mui-error" role="alert">{{ queuePopover.error }}</p>
      <button
        type="button"
        class="mui-button"
        @click="loadQueuePopover(queuePopover.anchor, queuePopover)"
      >{{ localize(hostMessages.retry) }}</button>
    </template>
    <template v-else-if="queuePopover.data">
      <p v-if="queuePopover.error" class="mui-error" role="alert">{{ queuePopover.error }}</p>
      <ul v-if="queuePopover.data.items.length" class="conversation-popover-list">
        <li
          v-for="item in queuePopover.data.items"
          :key="item.id"
          class="conversation-popover-row"
        >
          <span class="conversation-popover-text">{{ item.label }}</span>
          <button
            type="button"
            class="mui-button mui-button-ghost"
            :disabled="queuePopover.busy"
            @click="runQueueAction({ kind: 'remove', itemId: item.id })"
          >{{ localize(hostMessages.queueRemove) }}</button>
        </li>
      </ul>
      <p v-else class="conversation-popover-note">{{ localize(hostMessages.queueEmpty) }}</p>
      <p v-if="queuePopover.data.outcomesUnavailable" class="conversation-popover-note" role="status">
        {{ localize(hostMessages.queueRecoveryUnavailable) }}
      </p>
      <ul v-if="queuePopover.data.failedOutcomes.length" class="conversation-popover-list">
        <li
          v-for="outcome in queuePopover.data.failedOutcomes"
          :key="outcome.itemId"
          class="conversation-popover-row"
        >
          <span class="conversation-popover-text">
            {{ `${outcome.code}: ${outcome.message}` }}
          </span>
          <button
            v-if="outcome.recoverable"
            type="button"
            class="mui-button"
            :disabled="queuePopover.busy"
            @click="runQueueAction({ kind: 'restoreFailed', itemId: outcome.itemId })"
          >{{ localize(hostMessages.queueRestoreDraft) }}</button>
          <span v-else class="conversation-popover-note">
            {{ localize(hostMessages.queueDraftUnavailable) }}
          </span>
        </li>
      </ul>
      <div class="conversation-popover-actions">
        <button
          v-if="queuePopover.data.items.length"
          type="button"
          class="mui-button"
          :disabled="queuePopover.busy"
          @click="runQueueAction({ kind: 'clear' })"
        >{{ localize(hostMessages.queueClear) }}</button>
        <button
          v-if="queuePopover.data.savedDraftsCount > 0"
          type="button"
          class="mui-button"
          :disabled="queuePopover.busy"
          @click="runQueueAction({ kind: 'restoreSaved' })"
        >{{ localize(hostMessages.queueRestoreSaved) }}</button>
        <button
          v-if="queuePopover.data.admissionUnknown"
          type="button"
          class="mui-button mui-button-primary"
          :disabled="queuePopover.busy"
          @click="runQueueAction({ kind: 'releaseUnknown' })"
        >{{ localize(hostMessages.queueAllowSubmission) }}</button>
      </div>
    </template>
  </section>
  <section
    v-if="pendingInputPopover"
    id="pending-input-popover"
    ref="pendingInputDialog"
    class="conversation-composer-popover"
    role="dialog"
    :aria-label="localize(hostMessages.pendingInputTitle)"
    tabindex="-1"
    :style="pendingInputStyle"
  >
    <header class="conversation-popover-header">
      <h2>{{ localize(hostMessages.pendingInputTitle) }}</h2>
      <button
        type="button"
        class="mui-button mui-picker-close"
        :aria-label="localize(hostMessages.close)"
        @click="closePendingInputPopover(true)"
      ><UiIcon name="close" :size="14" /></button>
    </header>
    <p v-if="pendingInputPopover.loading" class="conversation-popover-note" role="status">
      {{ localize(messages.loading) }}
    </p>
    <template v-else-if="pendingInputPopover.error && !pendingInputPopover.items.length">
      <p class="mui-error" role="alert">{{ pendingInputPopover.error }}</p>
      <button
        type="button"
        class="mui-button"
        @click="loadPendingInputsPopover(pendingInputPopover.anchor, pendingInputPopover)"
      >{{ localize(hostMessages.retry) }}</button>
    </template>
    <template v-else>
      <p v-if="pendingInputPopover.error" class="mui-error" role="alert">
        {{ pendingInputPopover.error }}
      </p>
      <div
        v-if="pendingInputPopover.draftError"
        class="conversation-popover-row"
        data-draft-save-error="true"
        role="alert"
      >
        <p class="mui-error">{{ pendingInputPopover.draftError }}</p>
        <button
          type="button"
          class="mui-button"
          @click="retryPendingDraftSave"
        >{{ localize(hostMessages.retry) }}</button>
      </div>
      <p v-if="!pendingInputPopover.items.length" class="conversation-popover-note" role="status">
        {{ localize(hostMessages.pendingInputEmpty) }}
      </p>
      <form
        v-for="item in pendingInputPopover.items"
        :key="item.requestId"
        class="conversation-pending-card"
        @submit.prevent="submitPendingInput(item, 'accept')"
      >
        <h3>{{ item.title }}</h3>
        <p v-if="item.prompt && item.prompt !== item.title" class="conversation-popover-note">
          {{ item.prompt }}
        </p>
        <pre v-if="item.detail" class="conversation-popover-detail">{{ item.detail }}</pre>
        <label v-if="item.kind === 'text'" class="conversation-popover-field">
          <input
            :type="item.password ? 'password' : 'text'"
            autocomplete="off"
            maxlength="64000"
            :disabled="pendingInputPopover.busyId === item.requestId"
            :value="pendingInputPopover.textValues[item.requestId] ?? ''"
            @input="
              setPendingText(
                item.requestId,
                ($event.target as HTMLInputElement).value,
              )
            "
          >
        </label>
        <template v-else-if="item.kind === 'elicitation' && !item.unusable">
          <label
            v-for="field in item.fields ?? []"
            :key="field.name"
            class="conversation-popover-field"
          >
            <span>{{ field.title }}{{ field.required ? " *" : "" }}</span>
            <small v-if="field.description">{{ field.description }}</small>
            <input
              v-if="field.type === 'boolean'"
              type="checkbox"
              :disabled="pendingInputPopover.busyId === item.requestId"
              :checked="pendingInputPopover.fieldValues[item.requestId]?.[field.name] === true"
              @change="
                setPendingField(
                  item.requestId,
                  field.name,
                  ($event.target as HTMLInputElement).checked,
                )
              "
            >
            <select
              v-else-if="field.enumValues"
              :disabled="pendingInputPopover.busyId === item.requestId"
              :value="String(pendingInputPopover.fieldValues[item.requestId]?.[field.name] ?? '')"
              @change="
                setPendingField(
                  item.requestId,
                  field.name,
                  ($event.target as HTMLSelectElement).value,
                )
              "
            >
              <option value="" disabled>{{ localize(hostMessages.chooseOption) }}</option>
              <option v-for="option in field.enumValues" :key="option" :value="option">
                {{ option }}
              </option>
            </select>
            <input
              v-else
              :type="field.type === 'number' || field.type === 'integer' ? 'number' : 'text'"
              :step="field.type === 'integer' ? '1' : 'any'"
              maxlength="64000"
              :disabled="pendingInputPopover.busyId === item.requestId"
              :value="String(pendingInputPopover.fieldValues[item.requestId]?.[field.name] ?? '')"
              @input="
                setPendingField(
                  item.requestId,
                  field.name,
                  ($event.target as HTMLInputElement).value,
                )
              "
            >
          </label>
        </template>
        <div class="conversation-popover-actions">
          <template v-if="item.kind === 'approval' || item.kind === 'process-approval'">
            <button
              v-if="!item.unusable"
              type="submit"
              class="mui-button mui-button-primary"
              :disabled="pendingInputPopover.busyId === item.requestId"
            >
              {{
                item.kind === "process-approval"
                  ? localize(hostMessages.processApprovalAccept)
                  : localize(hostMessages.allowOnce)
              }}
            </button>
            <button
              v-if="!item.unusable && item.allowAlways"
              type="button"
              class="mui-button"
              :disabled="pendingInputPopover.busyId === item.requestId"
              @click="submitPendingInput(item, 'always')"
            >{{ localize(hostMessages.allowForSession) }}</button>
            <button
              type="button"
              class="mui-button mui-button-ghost"
              :disabled="pendingInputPopover.busyId === item.requestId"
              @click="submitPendingInput(item, 'decline')"
            >{{ localize(hostMessages.decline) }}</button>
          </template>
          <template v-else>
            <button
              v-if="!item.unusable"
              type="submit"
              class="mui-button mui-button-primary"
              :disabled="pendingInputPopover.busyId === item.requestId"
            >{{ localize(hostMessages.submit) }}</button>
            <button
              type="button"
              class="mui-button mui-button-ghost"
              :disabled="pendingInputPopover.busyId === item.requestId"
              @click="submitPendingInput(item, item.kind === 'elicitation' ? 'decline' : 'cancel')"
            >{{
              item.kind === "elicitation"
                ? localize(hostMessages.decline)
                : localize(hostMessages.cancel)
            }}</button>
          </template>
        </div>
      </form>
    </template>
  </section>
  <section
    v-if="promptArgsPopover"
    id="prompt-args-popover"
    ref="promptArgsDialog"
    class="conversation-composer-popover"
    role="dialog"
    :aria-label="localize(hostMessages.promptArgumentsTitle)"
    tabindex="-1"
    :style="promptArgsStyle"
  >
    <header class="conversation-popover-header">
      <h2>{{ promptArgsPopover.prompt.name }}</h2>
      <button
        type="button"
        class="mui-button mui-picker-close"
        :aria-label="localize(hostMessages.close)"
        @click="closePromptArgsPopover(false, true)"
      ><UiIcon name="close" :size="14" /></button>
    </header>
    <p v-if="promptArgsPopover.prompt.description" class="conversation-popover-note">
      {{ promptArgsPopover.prompt.description }}
    </p>
    <p v-if="promptArgsPopover.error" class="mui-error" role="alert">
      {{ promptArgsPopover.error }}
    </p>
    <form class="conversation-popover-form" @submit.prevent="submitPromptArgs">
      <label
        v-for="argument in promptArgsPopover.prompt.arguments"
        :key="argument.name"
        class="conversation-popover-field"
      >
        <span>{{ argument.name }}{{ argument.required ? " *" : "" }}</span>
        <small v-if="argument.description">{{ argument.description }}</small>
        <input
          type="text"
          maxlength="16000"
          :required="argument.required"
          :disabled="promptArgsPopover.busy"
          :placeholder="
            localize(
              argument.required
                ? hostMessages.promptArgumentRequiredPlaceholder
                : hostMessages.promptArgumentOptionalPlaceholder,
              argument.name,
            )
          "
          :value="promptArgsPopover.values[argument.name] ?? ''"
          @input="setPromptArg(argument.name, ($event.target as HTMLInputElement).value)"
        >
      </label>
      <div class="conversation-popover-actions">
        <button
          type="submit"
          class="mui-button mui-button-primary"
          :disabled="promptArgsPopover.busy"
        >{{ localize(hostMessages.addPrompt) }}</button>
        <button
          type="button"
          class="mui-button mui-button-ghost"
          @click="closePromptArgsPopover(false, true)"
        >{{ localize(hostMessages.cancel) }}</button>
      </div>
    </form>
  </section>
</template>
