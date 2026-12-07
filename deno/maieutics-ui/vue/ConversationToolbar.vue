<script setup lang="ts">
defineProps<{
  label?: string;
}>();
</script>

<template>
  <header class="mui-toolbar" :aria-label="label">
    <slot name="leading" />
    <slot />
    <slot name="actions" />
  </header>
</template>
