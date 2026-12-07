<script setup lang="ts">
import {
  ConversationComposer,
  ConversationHistory,
  type ConversationLocalizer,
  type ConversationSubmission,
  ConversationToolbar,
  UiIcon,
} from "../../maieutics-ui/mod.ts";
import type { ConversationAppState, ConversationLabels } from "./contracts.ts";

defineProps<{
  state: ConversationAppState;
  labels: ConversationLabels;
  localize: ConversationLocalizer;
  onReload: () => void;
  onCancel: () => void;
  onQueue: () => void;
  onReopenInput: () => void;
  onProfile: () => void;
  onSearchHistory: () => void;
  onExportHistory: () => void;
  onFileChanges: () => void;
  onSubmit: (submission: ConversationSubmission) => void;
}>();
</script>

<template>
  <ConversationToolbar class="conversation-toolbar">
    <span id="status" role="status" :data-running="state.running ? 'true' : undefined">{{ state.status }}</span>
    <template v-if="!state.readonly" #actions>
      <div class="conversation-actions" role="group" :aria-label="labels.actions">
        <button id="reload" type="button" @click="onReload"><UiIcon name="refresh" :size="13" />{{ labels.reload }}</button>
        <button
          id="cancel"
          type="button"
          :hidden="!state.running"
          :disabled="!state.running"
          @click="onCancel"
        ><UiIcon name="stop" :size="13" />{{ labels.stop }}</button>
        <button id="queue" type="button" @click="onQueue"><UiIcon name="layers" :size="13" />{{ labels.queue }}</button>
        <button id="reopen-input" type="button" @click="onReopenInput">{{ labels.pendingInput }}</button>
        <button
          id="profile"
          type="button"
          :hidden="!state.profileVisible"
          @click="onProfile"
        >{{ state.profileText }}</button>
        <button
          id="search-history"
          type="button"
          :hidden="!state.historyEnabled"
          @click="onSearchHistory"
        ><UiIcon name="search" :size="13" />Search history</button>
        <button
          id="export-history"
          type="button"
          :hidden="!state.historyEnabled"
          @click="onExportHistory"
        >Export history</button>
        <button
          id="file-changes"
          type="button"
          :hidden="!state.managementEnabled"
          @click="onFileChanges"
        ><UiIcon name="file" :size="13" />Review file changes</button>
      </div>
    </template>
  </ConversationToolbar>
  <div id="history">
    <ConversationHistory
      v-if="state.view && state.host"
      :view="state.view"
      :host="state.host"
      :localize="localize"
    />
  </div>
  <div v-if="!state.readonly" id="composer">
    <ConversationComposer
      v-if="state.view"
      :view="state.view"
      :localize="localize"
      :disabled="state.sending || state.admissionUnknown"
      :submit-label="state.running ? localize('Queue') : undefined"
      :actions="state.composerActions"
      @submit="onSubmit"
    />
  </div>
  <p id="notice" role="alert">{{ state.notice }}</p>
</template>
