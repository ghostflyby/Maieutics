<script setup lang="ts">
import { UiIcon } from "../../maieutics-ui/mod.ts";
import type { HistoryHit, HistorySearchPage } from "../../maieutics-frontend/frontendHistory.ts";
import {
  type BrowserMessage,
  defaultLocalizer,
  formatMessage,
  type Localizer,
} from "../localize.ts";

const props = defineProps<{
  localize?: Localizer;
  query: string;
  start: string;
  count: string;
  busy: boolean;
  results?: HistorySearchPage;
  notice?: BrowserMessage;
  onQuery: (value: string) => void;
  onStart: (value: string) => void;
  onCount: (value: string) => void;
  onSearch: (cursor?: string) => void;
  onReveal: (hit: HistoryHit) => void;
  onDownload: () => void;
  onClose: () => void;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-dialog mweb-history-actions" role="dialog"
    :aria-label="t('exportHistory')">
    <header class="mweb-dialog-header">
      <h2>{{ t("exportHistory") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ t("close") }}</button>
    </header>
    <form class="mweb-dialog-form mweb-export-form" @submit.prevent="onDownload">
      <label class="mweb-dialog-field">
        <span>{{ t("firstTurnOptional") }}</span>
        <input
          type="number"
          min="1"
          :value="start"
          @input="onStart(($event.target as HTMLInputElement).value)"
        >
      </label>
      <label class="mweb-dialog-field">
        <span>{{ t("numberOfTurnsOptional") }}</span>
        <input
          type="number"
          min="1"
          max="10000"
          :value="count"
          @input="onCount(($event.target as HTMLInputElement).value)"
        >
      </label>
      <button type="submit" :disabled="busy">{{ t("downloadSnapshot") }}</button>
    </form>
    <p v-if="notice" role="status" class="mweb-muted">{{ formatMessage(t, notice) }}</p>
  </section>
</template>
