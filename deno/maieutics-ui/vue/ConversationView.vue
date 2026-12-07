<script setup lang="ts">
import { shallowRef, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type { ConversationRuntime, ConversationViewState } from "../core/runtime.ts";
import type {
  ConversationAnchorRestoration,
  ConversationHost,
  ConversationSubmission,
} from "./contracts.ts";
import ConversationHistory from "./ConversationHistory.vue";
import ConversationComposer from "./ConversationComposer.vue";

const props = withDefaults(
  defineProps<{
    runtime: ConversationRuntime;
    viewId: string;
    host: ConversationHost;
    title?: string;
    localize?: ConversationLocalizer;
  }>(),
  {
    title: "",
  },
);

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const emit = defineEmits<{
  submit: [submission: ConversationSubmission];
  ready: [];
  anchorRestored: [anchor: ConversationAnchorRestoration];
}>();

const bound = shallowRef<{ key: symbol; id: string; view: ConversationViewState }>();

watch(
  () => [props.runtime, props.viewId] as const,
  ([runtime, id], _previous, onCleanup) => {
    const view = runtime.attachView(id);
    onCleanup(() => view.dispose());
    bound.value = { key: Symbol("conversation"), id, view };
  },
  { immediate: true, flush: "pre" },
);
</script>

<template>
  <section
    v-if="bound"
    :key="bound.key"
    class="mui-conversation"
    :data-view-id="bound.id"
    :aria-label="title || localize(messages.conversation)"
  >
    <ConversationHistory
      :view="bound.view"
      :localize="localize"
      :host="host"
      :title="title"
      @ready="emit('ready')"
      @anchor-restored="emit('anchorRestored', $event)"
    />
    <ConversationComposer
      :view="bound.view"
      :localize="localize"
      @submit="emit('submit', $event)"
    />
  </section>
</template>
