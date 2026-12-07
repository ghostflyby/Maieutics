<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { RequestListModel } from "../contracts.ts";
import RequestForm from "./RequestForm.vue";

const props = defineProps<{
  localize?: Localizer;
  model: RequestListModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-requests" :aria-label="t('pendingRequests')">
    <RequestForm
      v-for="request in model.requests"
      :key="request.requestId"
      :localize="t"
      :model="{
        request,
        busy: model.busy.has(request.requestId),
        error: model.errors.get(request.requestId),
        onAnswer: (action: string, value: string) => model.onAnswer(request, action, value),
      }"
    />
  </section>
</template>
