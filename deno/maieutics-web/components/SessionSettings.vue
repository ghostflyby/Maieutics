<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { SettingsModel } from "../contracts.ts";
import ModelProfileSelect from "./ModelProfileSelect.vue";

const props = defineProps<{
  localize?: Localizer;
  model: SettingsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-settings" :aria-label="t('sessionSettings')">
    <h2>{{ t("sessionSettingsNextTurn") }}</h2>
    <label>
      <span>{{ t("allowHumanRequests") }}</span>
      <input
        type="checkbox"
        :checked="model.interaction.humanRequests"
        :disabled="model.disabled"
        @change="model.onChange({ humanRequests: ($event.target as HTMLInputElement).checked })"
      >
    </label>
    <label>
      <span>{{ t("allowImageOutput") }}</span>
      <input
        type="checkbox"
        :checked="model.interaction.imageOutput"
        :disabled="model.disabled"
        @change="model.onChange({ imageOutput: ($event.target as HTMLInputElement).checked })"
      >
    </label>
    <ModelProfileSelect :localize="t" :model="model" />
  </section>
</template>
