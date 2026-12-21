<script setup lang="ts">
import { formatModelProfileDisplay } from "../../maieutics-frontend/frontendProtocol.ts";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";

const props = defineProps<{
  localize?: Localizer;
  hasAuthoredInput: boolean;
  disabled?: boolean;
  canReviewFiles?: boolean;
  profiles: readonly { id: string; model: string; provider: string }[];
  onBranchAfter: () => void;
  onEditInNewBranch: () => void;
  onTryModel: (profileId: string) => void;
  onReviewFiles: () => void;
  onClose: () => void;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const onModelChange = (event: Event) => {
  const id = (event.target as HTMLSelectElement).value;
  if (id) props.onTryModel(id);
};
</script>

<template>
  <section role="dialog" class="mweb-dialog mweb-branch-actions" :aria-label="t('turnActions')">
    <header class="mweb-dialog-header">
      <h2>{{ t("turnActions") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ t("close") }}</button>
    </header>
    <div class="mweb-dialog-actions">
      <button
        type="button"
        :disabled="disabled"
        @click="onBranchAfter"
      ><UiIcon name="branch" :size="14" />{{ t("branchAfterTurn") }}</button>
      <button
        v-if="hasAuthoredInput"
        type="button"
        :disabled="disabled"
        @click="onEditInNewBranch"
      ><UiIcon name="edit" :size="14" />{{ t("editInNewBranch") }}</button>
      <button
        v-if="canReviewFiles"
        type="button"
        @click="onReviewFiles"
      ><UiIcon name="file" :size="14" />{{ t("reviewRunFiles") }}</button>
    </div>
    <label v-if="hasAuthoredInput" class="mweb-dialog-field">
      <span>{{ t("tryAnotherModel") }}</span>
      <select :disabled="disabled" value="" @change="onModelChange">
        <option value="">{{ t("selectModel") }}</option>
        <option v-for="profile in profiles" :key="profile.id" :value="profile.id">
          {{ formatModelProfileDisplay(profile).inline }}
        </option>
      </select>
    </label>
  </section>
</template>
