<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";
import { type RunDetailsModel, runLabels } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: RunDetailsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-run-details" :aria-label="t('runDetails')">
    <h2>{{ t("runDetails") }}</h2>
    <p class="mweb-detail-state">{{ t(runLabels[model.state]) }}</p>
    <p v-if="model.message" class="mweb-detail-note">{{ model.message }}</p>
    <p v-if="model.model" class="mweb-detail-meta">
      {{ model.model.provider }} · {{ model.model.model }}
    </p>
    <pre v-if="model.usage">{{ JSON.stringify(model.usage, null, 2) }}</pre>
    <details v-for="tool in model.tools" :key="tool.id" class="mweb-disclosure">
      <summary>{{ tool.name }} · {{ tool.status }}</summary>
      <pre>{{ tool.detail + (tool.detailTruncated ? `\n[${t("toolDetailTruncated")}]` : "") }}</pre>
    </details>
    <details v-for="child in model.children ?? []" :key="child.runId" class="mweb-disclosure">
      <summary>{{ t("subagentStatus", child.status) }}</summary>
      <pre>{{ child.text }}</pre>
      <button
        v-if="child.status === 'running' && model.onCancelChild"
        type="button"
        class="mweb-stop"
        :disabled="model.disabled"
        @click="model.onCancelChild?.(child.runId)"
      >{{ t("stopSubagent") }}</button>
    </details>
  </section>
</template>
