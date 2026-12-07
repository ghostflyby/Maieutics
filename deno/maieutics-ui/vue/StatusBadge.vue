<script setup lang="ts">
import type { StatusTone } from "./contracts.ts";

withDefaults(
  defineProps<{
    tone?: StatusTone;
  }>(),
  {
    tone: "neutral",
  },
);
</script>

<template>
  <span class="mui-badge" role="status" :data-tone="tone"><slot /></span>
</template>
