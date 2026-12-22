<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import { type AnchoredPickerEntry, placeAnchoredPicker } from "../core/optionPicker.ts";
import UiIcon from "./UiIcon.vue";

const props = withDefaults(
  defineProps<{
    anchor: HTMLElement;
    title: string;
    searchLabel: string;
    entries: readonly AnchoredPickerEntry[];
    currentLabel?: string;
    loading?: boolean;
    error?: string;
    retryable?: boolean;
    unavailableReason?: string;
    localize?: ConversationLocalizer;
    onChoose: (entry: AnchoredPickerEntry) => void;
    onRetry: () => void;
    onClose: (restoreFocus?: boolean) => void;
  }>(),
  {
    loading: false,
    retryable: false,
  },
);

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const listId = `mui-option-list-${crypto.randomUUID()}`;
const dialog = ref<HTMLElement>();
const searchInput = ref<HTMLInputElement>();
const retryButton = ref<HTMLButtonElement>();
const query = ref("");
const activeIndex = ref(0);
const choosing = ref(false);
const dialogStyle = ref<Record<string, string>>({ visibility: "hidden" });
let resizeObserver: ResizeObserver | undefined;
let positionFrame: number | undefined;

const filtered = computed(() => {
  const needle = query.value.trim().toLowerCase();
  if (!needle) return props.entries;
  return props.entries.filter((entry) =>
    [entry.label, entry.description, entry.detail].some((value) =>
      value?.toLowerCase().includes(needle)
    )
  );
});

const activeEntry = computed(() => filtered.value[activeIndex.value]);
const activeOptionId = computed(() =>
  activeEntry.value ? `${listId}-option-${filtered.value.indexOf(activeEntry.value)}` : undefined
);
const rows = computed(() => {
  const result:
    | { kind: "group"; key: string; label: string }
    | { kind: "option"; key: string; index: number; entry: AnchoredPickerEntry }[] = [];
  let previous = "";
  let index = 0;
  for (const entry of filtered.value) {
    const group = entry.group ?? "";
    if (group && group !== previous) {
      result.push({ kind: "group", key: `group:${group}:${result.length}`, label: group });
    }
    previous = group;
    result.push({ kind: "option", key: `option:${entry.token}`, index, entry });
    index++;
  }
  return result;
});

const schedulePosition = () => {
  if (positionFrame !== undefined) return;
  positionFrame = requestAnimationFrame(() => {
    positionFrame = undefined;
    position();
  });
};

const position = () => {
  const element = dialog.value;
  if (!element) return;
  const anchor = props.anchor.getBoundingClientRect();
  const rect = element.getBoundingClientRect();
  const placement = placeAnchoredPicker(
    anchor,
    { width: window.innerWidth, height: window.innerHeight },
    Math.max(element.scrollHeight, rect.height),
  );
  dialogStyle.value = {
    left: `${placement.left}px`,
    top: `${placement.top}px`,
    width: `${placement.width}px`,
    maxHeight: `${placement.maxHeight}px`,
  };
};

const focusInitial = () => {
  if (props.loading) dialog.value?.focus();
  else if (props.error && props.retryable) retryButton.value?.focus();
  else if (props.error || props.unavailableReason) dialog.value?.focus();
  else searchInput.value?.focus();
};

const scrollActive = () => {
  const id = activeOptionId.value;
  if (!id) return;
  document.getElementById(id)?.scrollIntoView({ block: "nearest" });
};

const choose = (entry: AnchoredPickerEntry | undefined) => {
  if (!entry || choosing.value || props.loading || props.error || props.unavailableReason) return;
  choosing.value = true;
  props.onChoose(entry);
  queueMicrotask(() => {
    choosing.value = false;
  });
};

const moveActive = (delta: number) => {
  const length = filtered.value.length;
  if (!length) return;
  activeIndex.value = (activeIndex.value + delta + length) % length;
  void nextTick(scrollActive);
};

const onSearchKeyDown = (event: KeyboardEvent) => {
  if (event.isComposing || event.keyCode === 229) return;
  if (props.loading || props.error || props.unavailableReason) return;
  if (event.key === "ArrowDown") {
    event.preventDefault();
    moveActive(1);
  } else if (event.key === "ArrowUp") {
    event.preventDefault();
    moveActive(-1);
  } else if (event.key === "Home") {
    event.preventDefault();
    activeIndex.value = 0;
    void nextTick(scrollActive);
  } else if (event.key === "End") {
    event.preventDefault();
    activeIndex.value = Math.max(0, filtered.value.length - 1);
    void nextTick(scrollActive);
  } else if (event.key === "Enter") {
    const entry = activeEntry.value;
    if (!entry) return;
    event.preventDefault();
    choose(entry);
  }
};

const onDocumentPointerDown = (event: PointerEvent) => {
  const target = event.target;
  if (!(target instanceof Node)) return;
  if (dialog.value?.contains(target) || props.anchor.contains(target)) return;
  props.onClose(false);
};

const onDocumentKeyDown = (event: KeyboardEvent) => {
  if (event.isComposing || event.keyCode === 229) return;
  if (event.key !== "Escape") return;
  event.preventDefault();
  event.stopImmediatePropagation();
  props.onClose(true);
};

const onResize = () => schedulePosition();

watch(query, () => {
  activeIndex.value = 0;
  schedulePosition();
});

watch(filtered, () => {
  if (activeIndex.value >= filtered.value.length) {
    activeIndex.value = Math.max(0, filtered.value.length - 1);
  }
  schedulePosition();
});

watch(
  () => [props.loading, props.error, props.unavailableReason, props.entries] as const,
  () => {
    activeIndex.value = 0;
    void nextTick(() => {
      schedulePosition();
      focusInitial();
    });
  },
);

onMounted(() => {
  document.addEventListener("pointerdown", onDocumentPointerDown, true);
  document.addEventListener("keydown", onDocumentKeyDown, true);
  window.addEventListener("resize", onResize);
  window.addEventListener("scroll", onResize, true);
  if (dialog.value && typeof ResizeObserver !== "undefined") {
    resizeObserver = new ResizeObserver(schedulePosition);
    resizeObserver.observe(dialog.value);
  }
  position();
  void nextTick(() => {
    focusInitial();
  });
});

onBeforeUnmount(() => {
  document.removeEventListener("pointerdown", onDocumentPointerDown, true);
  document.removeEventListener("keydown", onDocumentKeyDown, true);
  window.removeEventListener("resize", onResize);
  window.removeEventListener("scroll", onResize, true);
  resizeObserver?.disconnect();
  if (positionFrame !== undefined) cancelAnimationFrame(positionFrame);
});
</script>

<template>
  <section
    ref="dialog"
    class="mui-option-picker"
    role="dialog"
    :aria-label="title"
    :style="dialogStyle"
    tabindex="-1"
  >
    <header class="mui-picker-header">
      <div class="mui-picker-heading">
        <h2>{{ title }}</h2>
        <p v-if="currentLabel" class="mui-picker-current">
          {{ localize(messages.currentProfile, currentLabel) }}
        </p>
      </div>
      <button
        type="button"
        class="mui-button mui-picker-close"
        :aria-label="localize(messages.closeContext)"
        @click="props.onClose(true)"
      ><UiIcon name="close" :size="14" /></button>
    </header>
    <p v-if="loading" class="mui-picker-empty" role="status">{{ localize(messages.loading) }}</p>
    <template v-else-if="error">
      <p role="alert" class="mui-error mui-picker-error">{{ error }}</p>
      <button
        v-if="retryable"
        ref="retryButton"
        type="button"
        class="mui-button mui-picker-retry"
        @click="props.onRetry()"
      >{{ localize(messages.retry) }}</button>
    </template>
    <p v-else-if="unavailableReason" role="status" class="mui-picker-empty">
      {{ unavailableReason }}
    </p>
    <template v-else>
      <label class="mui-picker-search">
        {{ searchLabel }}
        <input
          ref="searchInput"
          v-model="query"
          type="search"
          role="combobox"
          autocomplete="off"
          spellcheck="false"
          :placeholder="searchLabel"
          :aria-label="searchLabel"
          :aria-expanded="filtered.length > 0"
          :aria-controls="listId"
          :aria-activedescendant="activeOptionId"
          @keydown="onSearchKeyDown"
        >
      </label>
      <div :id="listId" class="mui-option-list" role="listbox" :aria-label="title">
        <template v-for="row in rows" :key="row.key">
          <h3 v-if="row.kind === 'group'" class="mui-picker-group">{{ row.label }}</h3>
          <button
            v-else
            :id="`${listId}-option-${row.index}`"
            type="button"
            class="mui-picker-item"
            role="option"
            :aria-selected="row.index === activeIndex"
            :aria-current="row.entry.current ? 'true' : undefined"
            :data-current="row.entry.current ? 'true' : undefined"
            :data-active="row.index === activeIndex ? 'true' : undefined"
            @focus="activeIndex = row.index"
            @mouseenter="activeIndex = row.index"
            @mousemove="activeIndex = row.index"
            @click="choose(row.entry)"
          >
            <span class="mui-picker-item-label">
              {{ row.entry.label }}
              <span v-if="row.entry.current" class="mui-picker-current-badge">
                {{ localize(messages.currentChoice) }}
              </span>
            </span>
            <small v-if="row.entry.description">{{ row.entry.description }}</small>
            <small v-if="row.entry.detail">{{ row.entry.detail }}</small>
          </button>
        </template>
        <p v-if="!filtered.length" class="mui-picker-empty">
          {{ localize(messages.emptyChoices) }}
        </p>
      </div>
    </template>
  </section>
</template>
