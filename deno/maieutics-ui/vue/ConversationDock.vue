<script setup lang="ts">
defineProps<{
  label?: string;
}>();
</script>

<template>
  <section class="mui-dock" :aria-label="label">
    <slot name="before" />
    <slot />
  </section>
</template>
