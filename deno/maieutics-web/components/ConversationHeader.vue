<script setup lang="ts">
import { ConversationToolbar, UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { HeaderModel } from "../contracts.ts";
import RunControls from "./RunControls.vue";

const props = defineProps<{
  localize?: Localizer;
  model: HeaderModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <ConversationToolbar class="mweb-header">
    <template #leading>
      <slot name="leading" />
    </template>
    <h1 class="mweb-title">{{ model.title }}</h1>
    <button
      v-if="!model.readonly"
      type="button"
      class="mweb-ghost mweb-rename"
      @click="model.onRename"
    ><UiIcon name="edit" :size="13" />{{ t("renameSession") }}</button>
    <template #actions>
      <RunControls v-if="!model.readonly" :model="model" :localize="t" />
      <slot name="actions" />
      <button
        v-if="!model.readonly"
        type="button"
        class="mweb-ghost mweb-details-toggle"
        @click="model.onDetails"
      ><UiIcon name="panelRight" :size="14" />{{ t("details") }}</button>
    </template>
  </ConversationToolbar>
</template>
