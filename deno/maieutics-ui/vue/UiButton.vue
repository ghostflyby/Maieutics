<script setup lang="ts">
import type { IconName } from "./icons.ts";
import type { UiButtonVariant } from "./contracts.ts";
import UiIcon from "./UiIcon.vue";

withDefaults(
  defineProps<{
    type?: "button" | "submit" | "reset";
    variant?: UiButtonVariant;
    icon?: IconName;
    iconSize?: number;
    disabled?: boolean;
  }>(),
  {
    type: "button",
    variant: "default",
    iconSize: 13,
    disabled: false,
  },
);
</script>

<template>
  <button
    :type="type"
    :disabled="disabled"
    :class="['mui-button', variant !== 'default' && `mui-button-${variant}`]"
  ><UiIcon v-if="icon" :name="icon" :size="iconSize" /><slot /></button>
</template>
