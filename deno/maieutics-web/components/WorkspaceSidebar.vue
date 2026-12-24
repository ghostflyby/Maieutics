<script setup lang="ts">
import { ref, toRef } from "vue";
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
    readonly onCreateManaged: () => void;
    readonly onOpenPath: () => void;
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
          @click="workspacePicker.onCreateManaged()"
        >{{ t("createWorkspace") }}</button>
        <button
          type="button"
          class="mweb-ghost"
          @click="workspacePicker.onOpenPath()"
        >{{ t("openWorkspaceFolder") }}</button>
      </div>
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
