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
  StatusBadge,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import messages from "../../maieutics-ui/locales/en.json" with { type: "json" };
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
  onQueue: () => void;
  onReopenInput: () => void;
  onSearchHistory: () => void;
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
  if (localPicker.value) closePicker(false);
  closeUsage(false);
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
  if (localPicker.value) closePicker(false);
  closeUsage(false);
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
  const signal = AbortSignal.any([view.signal, lifetime.signal]);
  if (current.kind === "profile") {
    closePicker(true);
    void props.picker.selectProfile(operationId, entry.token, signal).catch((error) => {
      if (!signal.aborted) props.onError(error);
    });
  } else {
    closePicker(true, false);
    void props.picker.selectContext(operationId, entry.token, signal).catch((error) => {
      if (!signal.aborted) props.onError(error);
    }).finally(() => {
      finishContextPicker(true);
    });
  }
};

const composerActions = computed<ComposerActions | undefined>(() => {
  const base = props.state.composerActions;
  if (!base) return undefined;
  return { ...base, pickContext: (anchor?: HTMLElement) => openContextPicker(anchor) };
});

const usageOpen = ref(false);
const findBlocked = computed(() => !!localPicker.value || usageOpen.value);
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
const toggleUsage = () => {
  const next = !usageOpen.value;
  if (next) closePicker(false);
  usageOpen.value = next;
};

const positionUsagePopover = () => {
  const anchor = usageAnchor.value;
  const dialog = usageDialog.value;
  if (!usageOpen.value || !anchor || !dialog) return;
  const anchorRect = anchor.getBoundingClientRect();
  const rect = dialog.getBoundingClientRect();
  const margin = 8;
  const gap = 6;
  const viewportWidth = window.innerWidth;
  const viewportHeight = window.innerHeight;
  const preferredMaxHeight = Math.min(384, viewportHeight * 0.55);
  const width = Math.min(
    rect.width || Math.min(336, viewportWidth - margin * 2),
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
  usageStyle.value = {
    left: `${Math.round(left)}px`,
    top: `${Math.round(Math.max(0, top))}px`,
    maxHeight: `${Math.floor(Math.max(0, maxHeight))}px`,
  };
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
  () => closePicker(false),
);
watch(
  () => props.state.pickerDismissSequence,
  () => {
    const current = localPicker.value;
    if (!current) return;
    closePicker(false);
  },
);

const closeUsage = (restoreFocus = false) => {
  if (!usageOpen.value) return;
  usageOpen.value = false;
  if (restoreFocus) {
    usageAnchor.value?.querySelector<HTMLElement>("#usage-indicator")?.focus();
  }
};

const onPointerDown = (event: PointerEvent) => {
  if (!usageOpen.value) return;
  const target = event.target;
  if (!(target instanceof Node)) return;
  if (usageAnchor.value?.contains(target) || usageDialog.value?.contains(target)) return;
  closeUsage();
};

const onKeyDown = (event: KeyboardEvent) => {
  if (event.key === "Escape" && usageOpen.value) {
    event.stopPropagation();
    closeUsage(true);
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
  closePicker(false);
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
          @click="onQueue"
        >{{ labels.queue }}</UiButton>
        <UiButton
          id="reopen-input"
          variant="composer"
          @click="onReopenInput"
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
</template>
