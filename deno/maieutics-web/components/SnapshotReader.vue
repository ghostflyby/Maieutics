<script setup lang="ts">
import { computed } from "vue";
import {
  ConversationHistory,
  type ConversationHost,
  type ConversationLocalizer,
  type ConversationViewState,
} from "../../maieutics-ui/mod.ts";
import { defaultLocalizer } from "../localize.ts";

const props = defineProps<{
  view: ConversationViewState;
  host: ConversationHost;
  localize: ConversationLocalizer;
  title?: string;
}>();

const resolvedTitle = computed(() => props.title ?? defaultLocalizer("readOnlySnapshot"));
</script>

<template>
  <ConversationHistory
    :view="view"
    :host="host"
    :localize="localize"
    :title="resolvedTitle"
  />
</template>
