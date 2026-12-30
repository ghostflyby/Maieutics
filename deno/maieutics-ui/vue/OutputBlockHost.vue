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
      failure.value = "";
      if (
        !current || current.kind === "unavailable" ||
        (!props.host.mountBlock && isActivity(current) && !expanded.value)
      ) {
        content.value = undefined;
        return;
      }
      // Retain the previous rendered body across revision updates to prevent height collapse.
      if (content.value && content.value.entryId !== current.id) {
        content.value = undefined;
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
const collapsed = computed(() => (activity.value || nativeTool.value) && !expanded.value);
const writing = computed(() => entry.value?.state === "open");
const rich = computed(() =>
  !nativeTool.value && !!(entry.value && props.host.mountBlock && content.value?.presentation &&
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
const toolRecord = computed<Record<string, unknown> | undefined>(() => {
  const value = content.value?.presentation?.kind === "tool"
    ? content.value.presentation.value
    : undefined;
  return value && typeof value === "object" && !Array.isArray(value)
    ? value as Record<string, unknown>
    : undefined;
});
const toolPresentation = computed<Record<string, unknown> | undefined>(() => {
  const fromTool = toolRecord.value?.presentation;
  if (fromTool && typeof fromTool === "object" && !Array.isArray(fromTool)) {
    return fromTool as Record<string, unknown>;
  }
  const fromEntry = entry.value?.presentation;
  return fromEntry && typeof fromEntry === "object"
    ? fromEntry as unknown as Record<string, unknown>
    : undefined;
});
const nativeTool = computed(() =>
  entry.value?.kind === "tool" && toolPresentation.value !== undefined
);
const presentationSummary = computed(() =>
  typeof toolPresentation.value?.summary === "string" ? toolPresentation.value.summary : undefined
);
const presentationBadge = computed(() => {
  const badge = toolPresentation.value?.badge;
  if (!badge || typeof badge !== "object" || Array.isArray(badge)) return undefined;
  const record = badge as Record<string, unknown>;
  return typeof record.label === "string" && typeof record.tone === "string"
    ? { label: record.label, tone: record.tone }
    : undefined;
});
const presentationBlocks = computed(() => {
  const blocks = toolPresentation.value?.blocks;
  return Array.isArray(blocks)
    ? blocks.filter((block): block is Record<string, unknown> =>
      !!block && typeof block === "object" && !Array.isArray(block)
    ).slice(0, 32)
    : [];
});
const displayBundle = computed<Record<string, unknown> | undefined>(() => {
  const bundle = toolPresentation.value?.displayBundle ?? toolPresentation.value?.display;
  return bundle && typeof bundle === "object" && !Array.isArray(bundle)
    ? bundle as Record<string, unknown>
    : undefined;
});
const componentRef = computed(() => {
  const component = toolPresentation.value?.component;
  if (!component || typeof component !== "object" || Array.isArray(component)) return undefined;
  const record = component as Record<string, unknown>;
  if (typeof record.presenter !== "string") return undefined;
  return {
    presenter: record.presenter,
    commId: typeof record.commId === "string" ? record.commId : undefined,
    props: record.props && typeof record.props === "object" && !Array.isArray(record.props)
      ? record.props as Readonly<Record<string, unknown>>
      : Object.freeze({}),
  };
});
const componentPluginId = computed(() =>
  typeof toolPresentation.value?.pluginId === "string" ? toolPresentation.value.pluginId : undefined
);
const presentationStyle = computed(() => {
  const maxHeight = toolPresentation.value?.maxHeightPx;
  return typeof maxHeight === "number"
    ? { "--mui-output-max-height": `${Math.max(80, Math.min(2400, maxHeight))}px` }
    : undefined;
});
const componentMountKey = computed(() => {
  const component = componentRef.value;
  const pluginId = componentPluginId.value;
  return component && pluginId
    ? JSON.stringify([pluginId, component.presenter, component.commId ?? null, component.props])
    : undefined;
});
const presentationRawJson = computed(() =>
  JSON.stringify(
    {
      arguments: toolRecord.value?.arguments ?? null,
      result: toolRecord.value?.result ?? null,
    },
    null,
    2,
  )
);
const displayHost = ref<HTMLElement>();
const componentHost = ref<HTMLElement>();
const markdownHosts = new Map<number, HTMLElement>();
const bindMarkdownHost = (index: number, element: unknown) => {
  if (element instanceof HTMLElement) markdownHosts.set(index, element);
  else markdownHosts.delete(index);
};
watch(
  [
    presentationBlocks,
    () => entry.value?.id,
    () => content.value?.revision,
    () => props.host.mountBlock,
  ],
  async ([blocks, entryId, , mount], _, onCleanup) => {
    const current = entry.value;
    if (!nativeTool.value || mount === undefined || !current || entryId === undefined) return;
    const controller = new AbortController();
    const surfaces: ConversationBlockSurface[] = [];
    onCleanup(() => {
      controller.abort();
      for (const surface of surfaces) surface.dispose();
    });
    for (const [index, element] of [...markdownHosts.entries()].sort((a, b) => a[0] - b[0])) {
      const block = blocks[index];
      if (!block || block.kind !== "markdown" || typeof block.text !== "string") continue;
      const blockId = `${current.id}:block:${index}`;
      try {
        const surface = mount(element);
        surfaces.push(surface);
        await surface.render({ ...current, id: blockId }, {
          entryId: blockId,
          revision: content.value?.revision ?? current.contentRevision,
          text: block.text,
          presentation: { version: 1, kind: "markdown" },
        }, controller.signal);
      } catch {
        if (!controller.signal.aborted) element.textContent = String(block.text);
      }
    }
  },
  { flush: "post" },
);
watch(
  [displayHost, displayBundle],
  async ([element, bundle], _, onCleanup) => {
    if (!element || !bundle || !props.host.mountBlock || !entry.value) {
      element?.replaceChildren();
      return;
    }
    const controller = new AbortController();
    const surface = props.host.mountBlock(element);
    onCleanup(() => {
      controller.abort();
      surface.dispose();
    });
    const current = entry.value;
    const displayId = `${current.id}:display`;
    try {
      await surface.render({ ...current, id: displayId }, {
        entryId: displayId,
        revision: content.value?.revision ?? current.contentRevision,
        text: content.value?.text ?? "",
        presentation: { version: 1, kind: "mime", value: bundle },
      }, controller.signal);
    } catch {
      if (!controller.signal.aborted) element.dataset.unavailable = "true";
    }
  },
  { flush: "post" },
);
watch(
  [componentHost, componentMountKey, () => collapsed.value],
  async ([element, mountKey], _, onCleanup) => {
    const component = componentRef.value;
    const pluginId = componentPluginId.value;
    if (
      !element || !component || !pluginId || !mountKey || !props.host.mountPresenterComponent
    ) return;
    const controller = new AbortController();
    const hostElement = document.createElement("div");
    hostElement.className = "mui-presentation-component-isolation";
    const shadow = hostElement.attachShadow({ mode: "open" });
    const mountRoot = document.createElement("div");
    shadow.append(mountRoot);
    element.replaceChildren(hostElement);
    delete element.dataset.readonly;
    let dispose: (() => void) | undefined;
    onCleanup(() => {
      controller.abort();
      dispose?.();
    });
    try {
      const result = await props.host.mountPresenterComponent(mountRoot, {
        ...component,
        pluginId,
      }, controller.signal);
      if (controller.signal.aborted) {
        if (typeof result === "function") result();
      } else if (typeof result === "function") dispose = result;
    } catch {
      if (!controller.signal.aborted) {
        element.dataset.readonly = "true";
        element.textContent = localize(messages.presentationReadonly);
      }
    }
  },
  { flush: "post" },
);
const fetchDetails = computed(() => fetchDiagnosticText(entry.value?.fetch, localize));
const showHeading = computed(() =>
  !props.joinsPreviousTool || activity.value || writing.value || nativeTool.value
);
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
      <h3 v-if="!joinsPreviousTool || nativeTool" class="mui-role">
        <template v-if="nativeTool">
          <span
            v-if="presentationBadge"
            class="mui-presentation-badge"
            :data-tone="presentationBadge.tone"
          >{{ presentationBadge.label }}</span>
          <span
            class="mui-presentation-summary">{{ presentationSummary ?? localize(labels.tool) }}</span>
        </template>
        <template v-else>{{ localize(labels[entry.kind]) }}</template>
      </h3>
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
        v-if="activity || nativeTool"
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
    <div
      v-if="nativeTool"
      v-show="!collapsed"
      class="mui-presentation"
      :style="presentationStyle"
    >
      <template v-for="(block, blockIndex) in presentationBlocks" :key="blockIndex">
        <div
          v-if="block.kind === 'markdown'"
          :ref="(element) => bindMarkdownHost(blockIndex, element)"
          class="mui-presentation-markdown"
        >{{ block.text }}</div>
        <dl v-else-if="block.kind === 'keyValue'" class="mui-presentation-key-value">
          <template v-if="Array.isArray(block.items)">
            <template v-for="(item, itemIndex) in block.items" :key="itemIndex">
              <dt>{{ (item as Record<string, unknown>)?.key }}</dt>
              <dd>{{ (item as Record<string, unknown>)?.value }}</dd>
            </template>
          </template>
        </dl>
        <div v-else-if="block.kind === 'table'" class="mui-presentation-table">
          <table>
            <thead>
              <tr>
                <th
                  v-for="(column, columnIndex) in (Array.isArray(block.columns) ? block.columns : [])"
                  :key="columnIndex">{{ column }}</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="(row, rowIndex) in (Array.isArray(block.rows) ? block.rows : [])"
                :key="rowIndex">
                <td v-for="(cell, cellIndex) in (Array.isArray(row) ? row : [])"
                  :key="cellIndex">{{ cell }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <div v-else-if="block.kind === 'diff'" class="mui-presentation-diff">
          <div class="mui-presentation-diff-path">{{ block.path }}</div>
          <pre>{{ block.unified }}</pre>
        </div>
        <pre v-else-if="block.kind === 'code'"
          class="mui-presentation-code"><code>{{ block.code }}</code></pre>
      </template>
      <div v-if="displayBundle" ref="displayHost" class="mui-presentation-display" />
      <div
        v-if="componentRef && host.mountPresenterComponent && !collapsed"
        ref="componentHost"
        class="mui-presentation-component"
      />
      <p v-else-if="componentRef && !host.mountPresenterComponent" class="mui-note">
        {{ localize(messages.presentationReadonly) }}
      </p>
      <details class="mui-presentation-raw">
        <summary>{{ localize(messages.presentationRawJson) }}</summary>
        <pre>{{ presentationRawJson }}</pre>
      </details>
    </div>
    <div v-else-if="rich" ref="body" class="mui-rendered" />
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
