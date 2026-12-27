<script setup lang="ts">
import { computed, onBeforeUnmount, ref, shallowRef, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import {
  type ConversationLocalizer,
  formatConversationMessage,
  historyErrorMessageKey,
} from "../localization.ts";
import { fetchDiagnosticText } from "../core/fetchDiagnostics.ts";
import { branchNeighbors } from "../core/branches.ts";
import { ConversationRuntime, ConversationViewState, isActivity } from "../core/runtime.ts";
import type { ConversationEntry, TextContent } from "../core/types.ts";
import type { ConversationBlockSurface, ConversationHost } from "./contracts.ts";
import UiIcon from "./UiIcon.vue";
import { usageIndicator } from "../../maieutics-frontend/usage.ts";

const labels: Record<ConversationEntry["kind"], string> = {
  input: messages.user,
  message: messages.assistant,
  tool: messages.tool,
  "reasoning-summary": messages.reasoning,
  display: messages.display,
  "child-run": messages.childRun,
  continuation: messages.continuation,
  diagnostic: messages.diagnostic,
  unavailable: messages.unavailable,
};

const props = withDefaults(
  defineProps<{
    runtime: ConversationRuntime;
    view: ConversationViewState;
    entryId: string;
    index: number;
    joinsPreviousTool?: boolean;
    joinsNextTool?: boolean;
    measure: (element: HTMLElement) => void;
    host: ConversationHost;
    localize?: ConversationLocalizer;
  }>(),
  {
    joinsPreviousTool: false,
    joinsNextTool: false,
  },
);

const emit = defineEmits<{
  rendered: [entryId: string];
}>();

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const entry = shallowRef(props.runtime.projection.find(props.entryId));
const content = shallowRef<TextContent>();
const body = shallowRef<HTMLElement>();
const failure = ref("");
const expanded = ref(props.view.isExpanded(props.entryId));

let surface: ConversationBlockSurface | undefined;
let factory: ConversationHost["mountBlock"];
let drawing: AbortController | undefined;
let request: AbortController | undefined;
let loading = false;
let reload = false;
let closed = false;

const release = () => {
  drawing?.abort();
  const previous = surface;
  surface = undefined;
  previous?.dispose();
};

const stopEntry = props.runtime.subscribeEntry(props.entryId, () => {
  entry.value = props.runtime.projection.find(props.entryId);
});
const stopView = props.view.subscribe(() => {
  expanded.value = props.view.isExpanded(props.entryId);
});

const load = async () => {
  // Coalesce revision changes while a read is in flight; aborting it would discard the text and
  // refetch every append, starving a fast cold stream.
  if (closed) return;
  if (loading) {
    reload = true;
    return;
  }
  loading = true;
  try {
    do {
      reload = false;
      request = new AbortController();
      const signal = AbortSignal.any([request.signal, props.view.signal]);
      const current = entry.value;
      // Keep the rendered extent while an open message loads its next revision.
      if (!surface && (current?.kind !== "message" || current.state !== "open")) {
        content.value = undefined;
      }
      failure.value = "";
      if (
        !current || current.kind === "unavailable" ||
        (!props.host.mountBlock && isActivity(current) && !expanded.value)
      ) {
        return;
      }
      try {
        const value = await props.runtime.readContent(current.id, current.contentRevision, signal);
        if (!signal.aborted) {
          content.value = value;
          emit("rendered", props.entryId);
        }
      } catch (error) {
        if (!signal.aborted) failure.value = messages[historyErrorMessageKey(error)];
      }
    } while (reload && !closed && !props.view.signal.aborted);
  } finally {
    loading = false;
    request = undefined;
  }
};

watch(() => [entry.value?.contentRevision, entry.value?.kind, expanded.value], load, {
  immediate: true,
});

watch(
  [body, content, entry, () => props.host.mountBlock],
  async ([element, value, current, mount]) => {
    if (factory !== mount) {
      release();
      factory = mount;
    }
    if (!element || !value?.presentation) {
      release();
      return;
    }
    if (!current || value.revision !== current.contentRevision || !mount) return;
    drawing?.abort();
    drawing = new AbortController();
    const signal = AbortSignal.any([drawing.signal, props.view.signal]);
    try {
      surface ??= mount(element);
      await surface.render(current, value, signal);
      if (!signal.aborted) emit("rendered", props.entryId);
    } catch (error) {
      if (!signal.aborted) {
        failure.value = messages[historyErrorMessageKey(error)];
        content.value = { ...value, presentation: undefined };
        emit("rendered", props.entryId);
      }
    }
  },
  { flush: "post" },
);

onBeforeUnmount(() => {
  closed = true;
  try {
    release();
  } finally {
    request?.abort();
    stopEntry();
    stopView();
  }
});

const activity = computed(() => !!entry.value && !props.host.mountBlock && isActivity(entry.value));
const collapsed = computed(() => activity.value && !expanded.value);
const writing = computed(() => entry.value?.state === "open");
const rich = computed(() =>
  !!(entry.value && props.host.mountBlock && content.value?.presentation &&
    entry.value.kind !== "unavailable" && entry.value.kind !== "continuation")
);
const continuationValue = computed(() => {
  const current = entry.value;
  const presentation = content.value?.presentation;
  if (current?.kind !== "continuation" || presentation?.kind !== "continuation") return undefined;
  const value = presentation.value;
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const record = value as Record<string, unknown>;
  const attempt = typeof record.attempt === "number" ? record.attempt : 1;
  const maximum = typeof record.maxContinuations === "number" ? record.maxContinuations : attempt;
  const lines = [
    localize(messages.continuationProgress, localize(messages.continuation), attempt, maximum),
  ];
  if (typeof record.feedback === "string" && record.feedback.trim().length > 0) {
    lines.push(record.feedback);
  }
  if (typeof record.reason === "string" && record.reason.trim().length > 0) {
    lines.push(`(${record.reason})`);
  }
  return lines.join("\n");
});
const textValue = computed(() => {
  const current = entry.value;
  if (!current) return undefined;
  if (current.statusKey && !current.preview) {
    return statusText.value ?? localize(messages.unavailable);
  }
  if (current.kind === "unavailable") return current.preview || localize(messages.removed);
  if (current.kind === "continuation" && continuationValue.value !== undefined) {
    return continuationValue.value;
  }
  if (collapsed.value) return current.preview;
  return content.value?.text;
});
const fetchDetails = computed(() => fetchDiagnosticText(entry.value?.fetch, localize));
const showHeading = computed(() => !props.joinsPreviousTool || activity.value || writing.value);
const usage = computed(() => usageIndicator(entry.value?.usage));
const navigation = computed(() => entry.value?.branch?.navigation);
const neighbors = computed(() => branchNeighbors(navigation.value));
const previousBranch = computed(() => neighbors.value.previous);
const nextBranch = computed(() => neighbors.value.next);
const statusTexts: Record<string, string> = {
  richContent: messages.richContent,
  outputCleared: messages.outputCleared,
  historyCapacity: messages.historyCapacity,
  contentCapacity: messages.contentCapacity,
  toolCall: messages.toolCall,
  toolResult: messages.toolResult,
  boundedPreview: messages.boundedPreview,
};
const statusText = computed(() => {
  const key = entry.value?.statusKey;
  return key && key in statusTexts ? localize(statusTexts[key]) : undefined;
});

const measureRef = (element: unknown) => {
  if (element instanceof HTMLElement) props.measure(element);
};
</script>

<template>
  <article
    v-if="!entry"
    :ref="measureRef"
    :class="[
      'mui-row',
      'mui-block',
      'mui-missing',
      {
        'mui-tool-joins-previous': joinsPreviousTool,
        'mui-tool-joins-next': joinsNextTool,
      },
    ]"
    :data-index="index"
  >{{ localize(messages.recycled) }}</article>
  <article
    v-else
    :ref="measureRef"
    :class="[
      'mui-row',
      'mui-block',
      `mui-${entry.kind}`,
      {
        'mui-tool-joins-previous': joinsPreviousTool,
        'mui-tool-joins-next': joinsNextTool,
      },
    ]"
    :aria-label="localize(labels[entry.kind])"
    :data-index="index"
    :data-entry-id="entry.id"
    :data-kind="entry.kind"
    :data-state="entry.state"
    :data-revision="entry.contentRevision"
    :data-ordinal="entry.ordinal"
    tabindex="-1"
  >
    <header v-if="showHeading" class="mui-block-heading">
      <h3 v-if="!joinsPreviousTool" class="mui-role">{{ localize(labels[entry.kind]) }}</h3>
      <span
        v-if="navigation && navigation.total > 1"
        class="mui-branch-switcher"
        :aria-label="localize(messages.branches)"
      >
        <button
          type="button"
          class="mui-button mui-branch-step"
          :disabled="!previousBranch || !host.switchBranch"
          :title="previousBranch?.title"
          :aria-label="localize(messages.previousBranch)"
          @click="previousBranch && host.switchBranch?.(previousBranch.sessionId)"
        >‹</button>
        <span
          class="mui-branch-position"
          :title="navigation.options[navigation.position - 1]?.title"
        >{{ navigation.position }} / {{ navigation.total }}</span>
        <button
          type="button"
          class="mui-button mui-branch-step"
          :disabled="!nextBranch || !host.switchBranch"
          :title="nextBranch?.title"
          :aria-label="localize(messages.nextBranch)"
          @click="nextBranch && host.switchBranch?.(nextBranch.sessionId)"
        >›</button>
      </span>
      <button
        v-if="entry.branch?.canContinue && host.continueTurn"
        type="button"
        class="mui-button mui-continue-turn"
        @click="entry.branch && host.continueTurn?.(entry.branch.runId)"
      ><UiIcon name="refresh" :size="13" />{{ localize(messages.continueTurn) }}</button>
      <button
        v-if="entry.branch && host.openBranchActions"
        type="button"
        class="mui-button mui-history-actions"
        @click="entry.branch && host.openBranchActions?.(entry.branch)"
      ><UiIcon name="branch" :size="13" />{{ localize(messages.turnActions) }}</button>
      <button
        v-if="activity"
        type="button"
        class="mui-button mui-expand"
        :aria-expanded="!collapsed"
        @click="view.toggle(entry.id)"
      >{{ collapsed ? localize(messages.expand) : localize(messages.collapse) }}</button>
      <span
        v-if="writing"
        class="mui-writing"
        :aria-label="localize(messages.writing)"
      >{{ localize(messages.writing) }}</span>
      <span v-if="usage" class="mui-usage" :title="usage.title">{{ usage.text }}</span>
    </header>
    <p v-if="fetchDetails" class="mui-truncated">{{ fetchDetails }}</p>
    <div v-if="rich" ref="body" class="mui-rendered" />
    <div
      v-else-if="textValue !== undefined"
      class="mui-text"
      :data-text-entry="entry.id"
      :data-text-revision="collapsed ? undefined : content?.revision"
    >{{ textValue }}</div>
    <div
      v-else-if="!failure"
      class="mui-loading"
      :aria-label="localize(messages.loadingContent)"
    >{{ localize(messages.loading) }}</div>
    <div v-if="failure" role="status" class="mui-error">{{ localize(failure) }}<button
        type="button"
        class="mui-button mui-retry"
        @click="load"
      >{{ localize(messages.retry) }}</button></div>
    <p v-if="entry.truncated" class="mui-truncated">{{ localize(messages.boundedPreview) }}</p>
  </article>
</template>
