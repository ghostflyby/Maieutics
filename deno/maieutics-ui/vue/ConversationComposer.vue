<script setup lang="ts">
import { ref, watch } from "vue";
import type { ConversationLocalizer } from "../localization.ts";
import type { ConversationViewState } from "../core/runtime.ts";
import type { ComposerActions, ConversationSubmission } from "./contracts.ts";
import ConversationComposerForm from "./ConversationComposerForm.vue";

const props = withDefaults(
  defineProps<{
    actions?: ComposerActions;
    disabled?: boolean;
    hostShortcuts?: boolean;
    submitLabel?: string;
    view: ConversationViewState;
    localize?: ConversationLocalizer;
  }>(),
  {
    disabled: false,
    hostShortcuts: false,
  },
);

const emit = defineEmits<{
  submit: [submission: ConversationSubmission];
}>();

const bindingKey = ref(0);
watch(() => props.view, () => {
  bindingKey.value++;
});
</script>

<template>
  <ConversationComposerForm
    :key="bindingKey"
    :actions="actions"
    :disabled="disabled"
    :host-shortcuts="hostShortcuts"
    :submit-label="submitLabel"
    :view="view"
    :localize="localize"
    @submit="emit('submit', $event)"
  >
    <template #leading-actions><slot name="leading-actions" /></template>
    <template #trailing-actions><slot name="trailing-actions" /></template>
  </ConversationComposerForm>
</template>
