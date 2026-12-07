<script setup lang="ts">
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { ArtifactListModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: ArtifactListModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
</script>

<template>
  <section class="mweb-artifacts" :aria-label="t('conversationAttachments')">
    <h2>{{ t("recentAttachments") }}</h2>
    <ul class="mweb-artifact-items">
      <li v-for="item in model.artifacts" :key="item.sha256">
        <button
          type="button"
          class="mweb-ghost"
          @click="model.onSelect(item)"
        ><UiIcon name="file" :size="14" />{{ `${item.name} · ${item.size} B` }}</button>
      </li>
    </ul>
    <p v-if="!model.artifacts.length" class="mweb-muted">{{ t("noAttachmentReferences") }}</p>
  </section>
</template>
