<script setup lang="ts">
defineProps<{
  label?: string;
}>();
</script>

<template>
  <header class="mui-toolbar" :aria-label="label">
    <div v-if="$slots.leading" class="mui-toolbar-leading">
      <slot name="leading" />
    </div>
    <div class="mui-toolbar-main">
      <slot />
    </div>
    <div v-if="$slots.actions" class="mui-toolbar-actions">
      <slot name="actions" />
    </div>
  </header>
</template>
