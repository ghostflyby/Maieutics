<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";

const props = defineProps<{
  localize?: Localizer;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-shell" :aria-label="t('conversationWorkspace')">
    <slot name="navigation" />
    <slot name="header" />
    <slot name="connection" />
    <slot name="history" />
    <slot name="requests" />
    <slot name="composer" />
    <slot name="inspector" />
  </section>
</template>
