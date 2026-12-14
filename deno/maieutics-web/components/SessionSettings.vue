<script setup lang="ts">
import { ref } from "vue";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { EndpointProbe } from "../../maieutics-frontend/frontendProtocol.ts";
import type { SettingsModel } from "../contracts.ts";
import ModelProfileSelect from "./ModelProfileSelect.vue";

const props = defineProps<{
  localize?: Localizer;
  model: SettingsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
const selectedSource = ref("");
const probeModel = ref("");
const sourceName = () => selectedSource.value || props.model.sources?.[0] || "";
const probeSummary = (probe: EndpointProbe) => {
  const supported = [
    probe.responses ? "Responses" : "",
    probe.chatCompletions ? "ChatCompletions" : "",
    probe.functionCalling ? "tools" : "",
    probe.strictSchema ? "strict schema" : "",
    probe.applyPatch ? "apply_patch" : "",
    probe.imageInput ? "images" : "",
    probe.reasoning ? "reasoning" : "",
    probe.promptCaching ? "prompt caching" : "",
  ].filter((name) => name.length > 0);
  const rejected = probe.negative.length > 0
    ? t("rejectedCapabilities", probe.negative.join(", "))
    : "";
  return [supported.join(", "), rejected].filter((part) => part.length > 0).join(" · ") ||
    probe.detail || "—";
};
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
        <select v-model="selectedSource" @change="probeModel = ''" :disabled="model.disabled">
          <option v-for="source in model.sources" :key="source" :value="source">
            {{ source }}
          </option>
        </select>
      </label>
      <label>
        <span>{{ t("probeModel") }}</span>
        <input v-model.trim="probeModel" :disabled="model.disabled" />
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
          @click="model.onProbe?.(sourceName(), probeModel || undefined)"
        >
          {{ t("probeEndpoint") }}
        </button>
      </div>
      <p v-if="model.discoveryNotice" role="status" class="mweb-muted">
        {{ model.discoveryNotice }}
      </p>
    </div>
    <div v-if="model.probes" class="mweb-endpoint-probes">
      <div class="mweb-model-source-actions">
        <button
          type="button"
          :disabled="model.disabled || !model.onRefreshProbes"
          @click="model.onRefreshProbes?.()"
        >
          {{ t("refreshProbes") }}
        </button>
        <button
          type="button"
          :disabled="model.disabled || !model.onClearProbes"
          @click="model.onClearProbes?.()"
        >
          {{ t("clearProbes") }}
        </button>
      </div>
      <ul v-if="model.probes.length">
        <li v-for="probe in model.probes" :key="`${probe.endpoint}|${probe.model}`">
          <code>{{ probe.model }}</code>
          <span class="mweb-muted">{{ probe.endpoint }}</span>
          <span>{{ probeSummary(probe) }}</span>
        </li>
      </ul>
      <p v-else class="mweb-muted">{{ t("noProbes") }}</p>
    </div>
  </section>
</template>
