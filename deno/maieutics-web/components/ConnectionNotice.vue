<script setup lang="ts">
import { computed } from "vue";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";
import type { ConnectionModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: ConnectionModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const statusText = computed(() =>
  props.model.state === "connected"
    ? t("connectedToKernel")
    : props.model.state === "connecting"
    ? t("connecting")
    : t("disconnectedRunUnknown")
);
</script>

<template>
  <section
    class="mweb-connection"
    :data-state="model.state"
    :aria-label="t('connectionStatus')"
    role="status"
  >
    <span class="mweb-connection-label">{{ statusText }}</span>
    <p v-if="model.error" class="mweb-error">{{ formatMessage(t, model.error) }}</p>
    <button
      v-if="model.state === 'offline'"
      type="button"
      class="mweb-reconnect"
      @click="model.onReconnect"
    ><UiIcon name="refresh" :size="13" />{{ t("reconnect") }}</button>
  </section>
</template>
