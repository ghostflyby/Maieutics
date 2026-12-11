<script setup lang="ts">
import { UiIcon } from "../../maieutics-ui/mod.ts";
import type { ManagementRequest } from "../../maieutics-frontend/frontendManagement.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import ManagementPanel from "./ManagementPanel.vue";

const props = defineProps<{
  localize?: Localizer;
  sessionId: string;
  runId?: string;
  request: ManagementRequest;
  onFork?: (id: string) => void;
  onClose: () => void;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-dialog mweb-file-review" role="dialog" :aria-label="t('fileChanges')">
    <header class="mweb-dialog-header">
      <h2>{{ t("fileChanges") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ t("closeFileReview") }}</button>
    </header>
    <ManagementPanel
      :key="`${sessionId}:${runId ?? 'all'}`"
      :session-id="sessionId"
      :request="request"
      mode="changes"
      :run-id="runId"
      :on-fork="onFork"
      :localize="t"
    />
  </section>
</template>
