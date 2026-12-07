<script setup lang="ts">
import { UiIcon } from "../../maieutics-ui/mod.ts";
import {
  type BrowserMessage,
  defaultLocalizer,
  formatMessage,
  type Localizer,
} from "../localize.ts";

export interface AuthorizationModel {
  busy: boolean;
  error?: BrowserMessage;
  onDiscovery(): void;
  onSnapshot(): void;
}

const props = defineProps<{
  localize?: Localizer;
  model: AuthorizationModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-authorize">
    <article class="mweb-authorize-card">
      <h1>Maieutics</h1>
      <p class="mweb-authorize-lead">{{ model.busy ? t("authorizing") : t("authorizeTab") }}</p>
      <p class="mweb-authorize-hint">{{ t("authorizationInstructions") }}</p>
      <footer class="mweb-authorize-actions">
        <button
          type="button"
          class="mweb-primary"
          :disabled="model.busy"
          @click="model.onDiscovery"
        >{{ t("selectDiscoveryFile") }}</button>
        <button
          type="button"
          @click="model.onSnapshot"
        ><UiIcon name="file" :size="14" />{{ t("openReadOnlySnapshot") }}</button>
      </footer>
      <p v-if="model.error" role="alert" class="mweb-error">{{ formatMessage(t, model.error) }}</p>
    </article>
  </section>
</template>
