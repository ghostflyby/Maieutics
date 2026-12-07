<script setup lang="ts">
import { computed } from "vue";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import { type RunControlsModel, runLabels } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: RunControlsModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const canStop = computed(() =>
  Boolean(props.model.run.runId) &&
  ["running", "waiting", "stopping"].includes(props.model.run.state)
);
</script>

<template>
  <section class="mweb-run-controls" :aria-label="t('runControls')">
    <span class="mweb-run-badge" role="status"
      :data-state="model.run.state">{{ t(runLabels[model.run.state]) }}</span>
    <button
      v-if="canStop"
      type="button"
      class="mweb-stop"
      :disabled="model.disabled || model.run.state === 'stopping'"
      @click="model.onStop"
    ><UiIcon name="stop" :size="13" />{{ t("stopRun") }}</button>
  </section>
</template>
