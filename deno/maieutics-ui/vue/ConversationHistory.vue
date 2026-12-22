<script setup lang="ts">
import { ref, watch } from "vue";
import type { ConversationLocalizer } from "../localization.ts";
import type { ConversationViewState } from "../core/runtime.ts";
import type {
  ConversationAnchorRestoration,
  ConversationFindRequest,
  ConversationHost,
} from "./contracts.ts";
import ConversationHistorySurface from "./ConversationHistorySurface.vue";

const props = withDefaults(
  defineProps<{
    view: ConversationViewState;
    host: ConversationHost;
    title?: string;
    localize?: ConversationLocalizer;
    findBlocked?: boolean;
    findRequest?: ConversationFindRequest;
  }>(),
  {
    title: "",
  },
);

const emit = defineEmits<{
  ready: [];
  anchorRestored: [anchor: ConversationAnchorRestoration];
}>();

const bindingKey = ref(0);
watch(() => props.view, () => {
  bindingKey.value++;
});
</script>

<template>
  <ConversationHistorySurface
    :key="bindingKey"
    :view="view"
    :host="host"
    :title="title"
    :localize="localize"
    :find-blocked="findBlocked"
    :find-request="findRequest"
    @ready="emit('ready')"
    @anchor-restored="emit('anchorRestored', $event)"
  />
</template>
