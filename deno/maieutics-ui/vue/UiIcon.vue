<script setup lang="ts">
import { computed } from "vue";
import { type IconName, iconPaths } from "./icons.ts";

const props = withDefaults(
  defineProps<{
    name: IconName;
    size?: number;
  }>(),
  { size: 15 },
);

const strokes = computed(() => iconPaths[props.name]);
</script>

<template>
  <svg
    class="mui-icon"
    viewBox="0 0 24 24"
    :width="props.size"
    :height="props.size"
    :fill="props.name === 'stop' ? 'currentColor' : 'none'"
    stroke="currentColor"
    stroke-width="1.8"
    stroke-linecap="round"
    stroke-linejoin="round"
    aria-hidden="true"
  >
    <path v-for="(d, index) in strokes" :key="index" :d="d" />
  </svg>
</template>
