<script setup lang="ts">
import { nextTick, ref, toRef } from "vue";
import type { WorkspaceInfo } from "../../maieutics-frontend/frontendProtocol.ts";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type { SessionListModel } from "../contracts.ts";
import { useFocusTrap } from "./focus.ts";
import SessionList from "./SessionList.vue";

const props = defineProps<{
  localize?: Localizer;
  workspace: string;
  workspacePicker?: {
    readonly workspaces: readonly WorkspaceInfo[];
    readonly selectedRoot?: string;
    readonly onSelect: (rootPath: string | undefined) => void;
    readonly onCreateManaged: (name?: string) => void;
    readonly onOpenPath: (rootPath: string) => void;
  };
  filter: string;
  modal: boolean;
  inert?: boolean;
  sessionList: SessionListModel;
  onFilter: (value: string) => void;
  onClose: () => void;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const root = ref<HTMLElement>();
const { onKeydown } = useFocusTrap(root, toRef(props, "modal"), () => props.onClose());

const pendingMode = ref<"create" | "open" | null>(null);
const pendingValue = ref("");
const pendingInput = ref<HTMLInputElement>();

async function beginWorkspaceAction(mode: "create" | "open") {
  if (pendingMode.value === mode) {
    cancelWorkspaceAction();
    return;
  }
  pendingMode.value = mode;
  pendingValue.value = "";
  await nextTick();
  pendingInput.value?.focus();
}

function cancelWorkspaceAction() {
  pendingMode.value = null;
  pendingValue.value = "";
}

function submitWorkspaceAction() {
  const picker = props.workspacePicker;
  if (!picker || !pendingMode.value) return;
  const value = pendingValue.value.trim();
  if (pendingMode.value === "open") {
    if (value.length === 0) return;
    picker.onOpenPath(value);
  } else {
    picker.onCreateManaged(value || undefined);
  }
  cancelWorkspaceAction();
}
</script>

<template>
  <aside
    ref="root"
    class="mweb-sidebar"
    :aria-label="t('sessionNavigation')"
    :inert="inert"
    :role="modal ? 'dialog' : undefined"
    :aria-modal="modal ? 'true' : undefined"
    :tabindex="modal ? -1 : undefined"
    @keydown="onKeydown"
  >
    <header class="mweb-sidebar-brand">
      <strong class="mweb-brand">maieutics</strong>
      <button
        type="button"
        class="mweb-mobile mweb-ghost"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ t("closeNavigation") }}</button>
      <span id="plugin-sidebar"></span>
    </header>
    <p class="mweb-workspace" :title="workspace">{{ workspace }}</p>
    <div v-if="workspacePicker" class="mweb-workspace-controls">
      <label class="mweb-workspace-select">
        <span class="mweb-sr-only">{{ t("workspaceSelector") }}</span>
        <select
          :aria-label="t('workspaceSelector')"
          :value="workspacePicker.selectedRoot ?? ''"
          @change="workspacePicker.onSelect(($event.target as HTMLSelectElement).value || undefined)"
        >
          <option value="">{{ t("newManagedWorkspaceOption") }}</option>
          <option
            v-for="item in workspacePicker.workspaces"
            :key="item.rootPath"
            :value="item.rootPath"
          >
            {{ item.managed ? item.label : t("workspaceManualBadge", item.label) }}
          </option>
        </select>
      </label>
      <div class="mweb-workspace-actions">
        <button
          type="button"
          class="mweb-ghost"
          :aria-expanded="pendingMode === 'create'"
          @click="beginWorkspaceAction('create')"
        >{{ t("createWorkspace") }}</button>
        <button
          type="button"
          class="mweb-ghost"
          :aria-expanded="pendingMode === 'open'"
          @click="beginWorkspaceAction('open')"
        >{{ t("openWorkspaceFolder") }}</button>
      </div>
      <form
        v-if="pendingMode"
        class="mweb-workspace-form"
        @submit.prevent="submitWorkspaceAction"
        @keydown.escape.stop="cancelWorkspaceAction"
      >
        <label class="mweb-workspace-field">
          <span>{{ t(pendingMode === "create" ? "createWorkspacePrompt" : "openWorkspacePathPrompt") }}</span>
          <input
            ref="pendingInput"
            v-model="pendingValue"
            type="text"
            :required="pendingMode === 'open'"
            :placeholder="t(pendingMode === 'create' ? 'createWorkspacePlaceholder' : 'openWorkspacePathPlaceholder')"
          >
        </label>
        <div class="mweb-workspace-actions">
          <button
            type="submit"
            class="mweb-primary"
            :disabled="pendingMode === 'open' && pendingValue.trim().length === 0"
          >{{ t("confirmWorkspaceAction") }}</button>
          <button
            type="button"
            class="mweb-ghost"
            @click="cancelWorkspaceAction"
          >{{ t("cancelWorkspaceAction") }}</button>
        </div>
      </form>
    </div>
    <label class="mweb-sidebar-search">
      <span class="mweb-sr-only">{{ t("searchLoadedTitles") }}</span>
      <input
        type="search"
        :value="filter"
        :placeholder="t('searchLoadedTitles')"
        @input="onFilter(($event.target as HTMLInputElement).value)"
      >
    </label>
    <SessionList :localize="t" :model="sessionList" />
  </aside>
</template>
