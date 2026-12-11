<script setup lang="ts">
import {
  type ConversationLocalizer,
  ConversationPlan,
  ConversationToolbar,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { HeaderModel } from "../contracts.ts";
import RunControls from "./RunControls.vue";

const props = withDefaults(
  defineProps<{
    localize?: Localizer;
    sharedLocalize?: ConversationLocalizer;
    model: HeaderModel;
    showStop?: boolean;
  }>(),
  {
    showStop: true,
  },
);

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <ConversationToolbar class="mweb-header">
    <template v-if="$slots.leading" #leading>
      <slot name="leading" />
    </template>
    <h1 class="mweb-title">{{ model.title }}</h1>
    <ConversationPlan :plan="model.plan" :localize="sharedLocalize" />
    <span
      v-if="model.contextText"
      class="mweb-context"
      :title="model.contextTitle"
    >{{ model.contextText }}</span>
    <span
      v-if="model.usageText"
      class="mweb-usage"
      :title="model.usageTitle"
    >{{ model.usageText }}</span>
    <UiButton
      v-if="!model.readonly"
      variant="ghost"
      icon="edit"
      class="mweb-ghost mweb-rename"
      @click="model.onRename"
    >{{ t("renameSession") }}</UiButton>
    <template #actions>
      <RunControls v-if="!model.readonly" :model="model" :localize="t" :show-stop="showStop" />
      <slot name="actions" />
      <UiButton
        v-if="!model.readonly"
        variant="ghost"
        icon="panelRight"
        :icon-size="14"
        class="mweb-ghost mweb-details-toggle"
        @click="model.onDetails"
      >{{ t("details") }}</UiButton>
    </template>
  </ConversationToolbar>
</template>
