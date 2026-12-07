<script setup lang="ts">
import { computed } from "vue";
import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";
import type { ArtifactPreviewModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: ArtifactPreviewModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const isImage = computed(() =>
  Boolean(
    props.model.url && props.model.artifact &&
      /^image\/(png|jpeg|webp|gif)$/.test(props.model.artifact.mediaType),
  )
);
</script>

<template>
  <section class="mweb-artifact-preview" :aria-label="t('attachmentPreview')">
    <h2>{{ model.artifact?.name ?? t("attachmentPreview") }}</h2>
    <p v-if="model.artifact" class="mweb-detail-meta">
      {{ `${model.artifact.mediaType} · ${model.artifact.size} B · ${model.artifact.sha256}` }}
    </p>
    <p v-if="model.busy" class="mweb-muted">{{ t("reading") }}</p>
    <p v-if="model.error" role="alert" class="mweb-error">{{ formatMessage(t, model.error) }}</p>
    <img v-if="isImage && model.url && model.artifact" :src="model.url" :alt="model.artifact.name">
    <a v-if="model.url" :href="model.url"
      :download="model.artifact?.name">{{ t("downloadAttachment") }}</a>
  </section>
</template>
