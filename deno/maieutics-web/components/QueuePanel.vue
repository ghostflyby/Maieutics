<script setup lang="ts">
import { computed } from "vue";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { QueueModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: QueueModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const failedOutcomes = computed(() =>
  (props.model.queue?.outcomes ?? []).filter((outcome) =>
    outcome.state === "failed" && !outcome.runId
  )
);

const recoveryExpired = computed(() =>
  Boolean(
    props.model.recoveries?.some((item) =>
      !props.model.queue?.outcomes?.some((outcome) => outcome.itemId === item.itemId)
    ),
  )
);

const hasRecovery = (itemId: string) =>
  Boolean(props.model.recoveries?.some((item) => item.itemId === itemId));
</script>

<template>
  <section class="mweb-queue" :aria-label="t('sessionQueue')">
    <h2>{{ t("queuedTurns") }}</h2>
    <p v-if="!model.queue?.items.length" class="mweb-muted">{{ t("queueEmpty") }}</p>
    <ol class="mweb-queue-list">
      <li v-for="item in model.queue?.items ?? []" :key="item.id">
        <p>{{ item.input?.text || item.input?.context?.map((selection) => selection.name).join(", ") || item.text || item.id }}</p>
        <button
          type="button"
          class="mweb-ghost"
          :disabled="model.disabled"
          @click="model.onRemove(item.id)"
        >{{ t("removeQueuedItem") }}</button>
      </li>
    </ol>
    <button
      v-if="model.queue?.items.length"
      type="button"
      class="mweb-ghost"
      :disabled="model.disabled"
      @click="model.onClear"
    >{{ t("clearQueue") }}</button>
    <ul class="mweb-queue-outcomes">
      <li v-for="outcome in failedOutcomes" :key="outcome.itemId">
        <p role="status">
          {{ `${outcome.error?.code ?? "admission_failed"}: ${outcome.error?.message ?? outcome.itemId}` }}
        </p>
        <template v-if="hasRecovery(outcome.itemId)">
          <button
            type="button"
            :disabled="model.disabled"
            @click="model.onRestore?.(outcome.itemId)"
          >{{ t("restoreDraft") }}</button>
          <button
            type="button"
            class="mweb-ghost"
            :disabled="model.disabled"
            @click="model.onDismiss?.(outcome.itemId)"
          >{{ t("dismissRecovery") }}</button>
        </template>
        <p v-else class="mweb-muted">{{ t("draftRecoveryUnavailable") }}</p>
      </li>
    </ul>
    <p v-if="model.recoveries?.length && model.queue?.outcomes === undefined" role="status">
      {{ t("queueRecoveryUnavailable") }}
    </p>
    <p v-else-if="recoveryExpired" role="status">{{ t("queueRecoveryExpired") }}</p>
  </section>
</template>
