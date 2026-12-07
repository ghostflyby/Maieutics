<script setup lang="ts">
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { AppearanceModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: AppearanceModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-settings" :aria-label="t('appearanceSettings')">
    <h2>{{ t("appearance") }}</h2>
    <label>
      <span>{{ t("theme") }}</span>
      <select
        :value="model.theme"
        @change="model.onTheme(($event.target as HTMLSelectElement).value)"
      >
        <option value="light">{{ t("lightTheme") }}</option>
        <option value="dark">{{ t("darkTheme") }}</option>
      </select>
    </label>
    <label v-if="model.onLocale">
      <span>{{ t("language") }}</span>
      <select
        :value="model.locale ?? 'zh-CN'"
        @change="model.onLocale?.(($event.target as HTMLSelectElement).value)"
      >
        <option value="zh-CN">简体中文</option>
        <option value="en">English</option>
      </select>
    </label>
    <label v-if="model.onMotion">
      <span>{{ t("reduceMotion") }}</span>
      <select
        :value="model.motion ?? 'auto'"
        @change="model.onMotion?.(($event.target as HTMLSelectElement).value)"
      >
        <option value="auto">{{ t("systemMotion") }}</option>
        <option value="reduce">{{ t("alwaysReduceMotion") }}</option>
        <option value="full">{{ t("fullMotion") }}</option>
      </select>
    </label>
  </section>
</template>
