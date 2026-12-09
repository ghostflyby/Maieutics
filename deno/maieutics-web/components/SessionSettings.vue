<script setup lang="ts">
import { ref } from "vue";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { SettingsModel } from "../contracts.ts";
import ModelProfileSelect from "./ModelProfileSelect.vue";

const props = defineProps<{
  localize?: Localizer;
  model: SettingsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
const selectedSource = ref("");
const sourceName = () => selectedSource.value || props.model.sources?.[0] || "";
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
    <div v-if="model.sources?.length" class="mweb-model-sources">
      <label>
        <span>{{ t("modelSource") }}</span>
        <select v-model="selectedSource" :disabled="model.disabled">
          <option v-for="source in model.sources" :key="source" :value="source">
            {{ source }}
          </option>
        </select>
      </label>
      <div class="mweb-model-source-actions">
        <button
          type="button"
          :disabled="model.disabled || !model.onDiscover"
          @click="model.onDiscover?.(sourceName())"
        >
          {{ t("discoverModels") }}
        </button>
        <button
          type="button"
          :disabled="model.disabled || !model.onProbe"
          @click="model.onProbe?.(sourceName())"
        >
          {{ t("probeEndpoint") }}
        </button>
      </div>
      <p v-if="model.discoveryNotice" role="status" class="mweb-muted">
        {{ model.discoveryNotice }}
      </p>
    </div>
  </section>
</template>
