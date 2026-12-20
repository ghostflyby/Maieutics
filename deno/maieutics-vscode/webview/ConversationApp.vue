<script setup lang="ts">
import {
  ConversationComposer,
  ConversationDock,
  ConversationHistory,
  type ConversationLocalizer,
  ConversationPlan,
  type ConversationSubmission,
  ConversationToolbar,
  StatusBadge,
  UiButton,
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
  onCheckpoints: () => void;
  onSubmit: (submission: ConversationSubmission) => void;
}>();
</script>

<template>
  <ConversationToolbar class="conversation-toolbar">
    <StatusBadge id="status" :tone="state.running ? 'active' : 'neutral'">{{ state.status }}</StatusBadge>
    <span
      v-if="state.contextText"
      id="context-usage"
      class="conversation-context"
    >{{ state.contextText }}</span>
    <span
      v-if="state.usageText"
      id="session-usage"
      class="conversation-context"
    >{{ state.usageText }}</span>
    <ConversationPlan id="session-plan" :plan="state.plan" :localize="localize" />
    <template v-if="!state.readonly" #actions>
      <div class="conversation-actions" role="group" :aria-label="labels.actions">
        <span id="plugin-toolbar"></span>
        <UiButton
          id="search-history"
          variant="ghost"
          icon="search"
          :hidden="!state.historyEnabled"
          @click="onSearchHistory"
        >Search history</UiButton>
        <UiButton
          id="export-history"
          variant="ghost"
          :hidden="!state.historyEnabled"
          @click="onExportHistory"
        >Export history</UiButton>
        <UiButton
          id="file-changes"
          variant="ghost"
          icon="file"
          :hidden="!state.managementEnabled"
          @click="onFileChanges"
        >Review file changes</UiButton>
        <UiButton
          id="checkpoints"
          variant="ghost"
          icon="diff"
          :hidden="!state.managementEnabled"
          @click="onCheckpoints"
        >Workspace checkpoints</UiButton>
        <UiButton
          id="reload"
          variant="ghost"
          icon="refresh"
          @click="onReload"
        >{{ labels.reload }}</UiButton>
        <UiButton
          v-if="!state.view"
          id="cancel"
          variant="danger"
          icon="stop"
          :hidden="!state.running"
          :disabled="!state.running"
          @click="onCancel"
        >{{ labels.stop }}</UiButton>
      </div>
    </template>
  </ConversationToolbar>
  <div id="history">
    <aside id="plugin-sidebar" class="mui-plugin-rail"></aside>
    <aside id="plugin-inspector" class="mui-plugin-rail" role="tablist"></aside>
    <ConversationHistory
      v-if="state.view && state.host"
      :view="state.view"
      :host="state.host"
      :localize="localize"
    />
  </div>
  <ConversationDock v-if="!state.readonly" id="composer">
    <template #before>
      <p id="notice" role="alert">{{ state.notice }}</p>
    </template>
    <ConversationComposer
      v-if="state.view"
      :view="state.view"
      :localize="localize"
      :disabled="state.sending || state.admissionUnknown"
      :host-shortcuts="true"
      :submit-label="state.running ? localize('Queue') : undefined"
      :actions="state.composerActions"
      @submit="onSubmit"
    >
      <template #leading-actions>
        <UiButton
          id="profile"
          variant="composer"
          :hidden="!state.profileVisible"
          @click="onProfile"
        >{{ state.profileText }}</UiButton>
        <UiButton
          id="queue"
          variant="composer"
          icon="layers"
          @click="onQueue"
        >{{ labels.queue }}</UiButton>
        <UiButton
          id="reopen-input"
          variant="composer"
          @click="onReopenInput"
        >{{ labels.pendingInput }}</UiButton>
      </template>
      <template #trailing-actions>
        <UiButton
          id="cancel"
          variant="danger"
          icon="stop"
          :hidden="!state.running"
          :disabled="!state.running"
          @click="onCancel"
        >{{ labels.stop }}</UiButton>
      </template>
    </ConversationComposer>
  </ConversationDock>
  <p v-else id="notice" role="alert">{{ state.notice }}</p>
</template>
