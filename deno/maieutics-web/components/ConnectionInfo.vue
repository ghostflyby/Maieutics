<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";

const props = defineProps<{
  localize?: Localizer;
  model: { workspace: string; origin: string };
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-settings">
    <h2>{{ t("connectionInfo") }}</h2>
    <p class="mweb-detail-meta">{{ model.workspace }}</p>
    <p class="mweb-detail-meta">{{ model.origin }}</p>
  </section>
</template>
