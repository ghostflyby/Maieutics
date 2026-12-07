<script setup lang="ts">
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";

export interface ComposerActionsModel {
  queueCount: number;
  onQueue(): void;
}

const props = defineProps<{
  localize?: Localizer;
  model: ComposerActionsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <footer class="mweb-composer-actions">
    <button
      type="button"
      class="mweb-queue-pill"
      :data-has-items="model.queueCount > 0 ? 'true' : undefined"
      @click="model.onQueue"
    ><UiIcon name="layers" :size="13" />{{ t("queueCount", model.queueCount) }}</button>
  </footer>
</template>
