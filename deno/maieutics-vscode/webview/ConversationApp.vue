<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from "vue";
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
import { contextUsageIndicator, usageDetails } from "../../maieutics-frontend/usageDetails.ts";
import type { ConversationAppState, ConversationLabels } from "./contracts.ts";

const props = defineProps<{
  state: ConversationAppState;
  labels: ConversationLabels;
  localize: ConversationLocalizer;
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

const usageOpen = ref(false);
const usageAnchor = ref<HTMLElement>();
const usageDialog = ref<HTMLElement>();
const contextIndicator = computed(() => contextUsageIndicator(props.state.context));
const usage = computed(() =>
  usageDetails({
    sessionId: props.state.sessionId,
    context: props.state.context,
    usage: props.state.usage,
  })
);
const toggleUsage = () => {
  usageOpen.value = !usageOpen.value;
};

const closeUsage = (restoreFocus = false) => {
  if (!usageOpen.value) return;
  usageOpen.value = false;
  if (restoreFocus) {
    usageAnchor.value?.querySelector<HTMLElement>("#usage-indicator")?.focus();
  }
};

const onPointerDown = (event: PointerEvent) => {
  if (!usageOpen.value) return;
  const target = event.target;
  if (!(target instanceof Node)) return;
  if (usageAnchor.value?.contains(target) || usageDialog.value?.contains(target)) return;
  closeUsage();
};

const onKeyDown = (event: KeyboardEvent) => {
  if (event.key === "Escape" && usageOpen.value) {
    event.stopPropagation();
    closeUsage(true);
  }
};

onMounted(() => {
  document.addEventListener("pointerdown", onPointerDown, true);
  document.addEventListener("keydown", onKeyDown, true);
});
onBeforeUnmount(() => {
  document.removeEventListener("pointerdown", onPointerDown, true);
  document.removeEventListener("keydown", onKeyDown, true);
});
</script>

<template>
  <ConversationToolbar class="conversation-toolbar">
    <StatusBadge
      v-if="state.status"
      id="status"
      :tone="state.running ? 'active' : 'neutral'"
    >{{ state.status }}</StatusBadge>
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
        <span ref="usageAnchor" class="conversation-usage-anchor">
          <UiButton
            id="usage-indicator"
            variant="composer"
            aria-haspopup="dialog"
            :aria-expanded="usageOpen ? 'true' : 'false'"
            aria-controls="usage-details"
            :title="contextIndicator?.title ?? 'Conversation usage'"
            @click="toggleUsage"
          >{{ contextIndicator?.text ?? "Context unavailable" }}</UiButton>
          <div
            v-if="usageOpen"
            id="usage-details"
            ref="usageDialog"
            class="conversation-usage-popover"
            role="dialog"
            aria-label="Conversation usage"
            tabindex="-1"
          >
            <p class="conversation-usage-session">
              <span>Session</span><code>{{ usage.sessionId }}</code>
            </p>
            <section class="conversation-usage-section">
              <h3>Context</h3>
              <dl>
                <template v-for="row in usage.context" :key="row.id">
                  <dt>{{ row.label }}</dt>
                  <dd :data-available="row.available">{{ row.value }}</dd>
                </template>
              </dl>
            </section>
            <section class="conversation-usage-section">
              <h3>Session usage</h3>
              <dl>
                <template v-for="row in usage.session" :key="row.id">
                  <dt>{{ row.label }}</dt>
                  <dd :data-available="row.available">{{ row.value }}</dd>
                </template>
              </dl>
            </section>
          </div>
        </span>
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
