<script setup lang="ts">
import { computed } from "vue";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { SettingsModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: Pick<
    SettingsModel,
    "profileId" | "overrideProfileId" | "typedProfile" | "profiles" | "disabled" | "onProfile"
  >;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const selectedValue = computed(() =>
  props.model.typedProfile ? props.model.overrideProfileId ?? "" : props.model.profileId ?? ""
);

const hasFallbackOption = computed(() =>
  Boolean(selectedValue.value) &&
  !props.model.profiles.some((profile) => profile.id === selectedValue.value)
);

const onChange = (event: Event) => {
  props.model.onProfile((event.target as HTMLSelectElement).value || null);
};
</script>

<template>
  <label class="mweb-profile">
    <span class="mweb-profile-label">{{ t("modelProfile") }}</span>
    <select :value="selectedValue" :disabled="model.disabled" @change="onChange">
      <option value="" :disabled="!model.typedProfile">
        {{ model.profileId ? t("defaultProfileWithId", model.profileId) : t("chooseModelProfile") }}
      </option>
      <option v-if="hasFallbackOption" :value="selectedValue">
        {{ t("profileFallbackOption", selectedValue, model.profileId ?? t("defaultProfile")) }}
      </option>
      <option v-for="profile in model.profiles" :key="profile.id" :value="profile.id">
        {{ profile.id }} · {{ profile.provider }}/{{ profile.model }}
      </option>
    </select>
  </label>
</template>
