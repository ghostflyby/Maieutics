<script setup lang="ts">
import { computed } from "vue";
import { StatusBadge, type StatusTone, UiButton } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import { type RunControlsModel, runLabels } from "../contracts.ts";

const props = withDefaults(
  defineProps<{
    localize?: Localizer;
    model: RunControlsModel;
    showStop?: boolean;
  }>(),
  {
    showStop: true,
  },
);

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const canStop = computed(() =>
  props.showStop &&
  Boolean(props.model.run.runId) &&
  ["running", "waiting", "stopping"].includes(props.model.run.state)
);

const tone = computed<StatusTone>(() => {
  switch (props.model.run.state) {
    case "running":
    case "waiting":
      return "active";
    case "failed":
      return "error";
    default:
      return "neutral";
  }
});
</script>

<template>
  <section class="mweb-run-controls" :aria-label="t('runControls')">
    <StatusBadge :tone="tone"
      :data-state="model.run.state">{{ t(runLabels[model.run.state]) }}</StatusBadge>
    <UiButton
      v-if="canStop"
      variant="danger"
      icon="stop"
      class="mweb-stop"
      :disabled="model.disabled || model.run.state === 'stopping'"
      @click="model.onStop"
    >{{ t("stopRun") }}</UiButton>
  </section>
</template>
