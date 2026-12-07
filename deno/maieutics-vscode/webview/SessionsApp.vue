<script setup lang="ts">
import { computed } from "vue";
import {
  SessionExplorer,
  type SessionExplorerGroup,
  type SessionExplorerItem,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import type { SessionsSnapshot } from "../sessionsProtocol.ts";

const props = defineProps<{
  state: SessionsSnapshot;
  filter: string;
  collapsed: ReadonlySet<string>;
  onFilter: (value: string) => void;
  onToggleGroup: (key: string, expanded: boolean) => void;
  onNew: () => void;
  onSelect: (id: string, stored: boolean) => void;
  onRename: (id: string) => void;
  onCopyId: (id: string) => void;
  onToggleCurrentOnly: () => void;
  onRefresh: () => void;
  onOpenTasks: () => void;
  onOpenPlugins: () => void;
}>();

const needle = computed(() => props.filter.trim().toLowerCase());

const itemStoredMap = computed(() => {
  const map = new Map<string, boolean>();
  for (const group of props.state.groups) {
    for (const item of group.items) map.set(item.id, item.stored);
  }
  return map;
});

const groups = computed<SessionExplorerGroup[]>(() => {
  const query = needle.value;
  return props.state.groups.flatMap((group) => {
    const groupMatches = !query ||
      `${group.label} ${group.tooltip}`.toLowerCase().includes(query);
    const matchingItems = query && !groupMatches
      ? group.items.filter((item) =>
        `${item.title} ${item.subtitle} ${item.tooltip} ${item.id}`.toLowerCase().includes(query)
      )
      : group.items;
    if (query && matchingItems.length === 0) return [];
    const items: SessionExplorerItem[] = matchingItems.map((item) => ({
      id: item.id,
      title: item.title,
      subtitle: item.subtitle,
      tooltip: item.tooltip,
      active: item.active,
      busy: item.busy,
      branch: item.branch,
      context: JSON.stringify({
        webviewSection: "session",
        sessionId: item.id,
        preventDefaultContextMenuItems: true,
      }),
    }));
    return [{
      key: group.key,
      label: group.label,
      tooltip: group.tooltip,
      count: items.length,
      collapsible: true,
      defaultExpanded: group.current || Boolean(query),
      current: group.current,
      items,
    }];
  });
});

const effectiveCollapsed = computed<ReadonlySet<string> | undefined>(() => {
  if (needle.value) return new Set<string>();
  return props.collapsed;
});

const handleSelect = (item: SessionExplorerItem) => {
  props.onSelect(item.id, itemStoredMap.value.get(item.id) === true);
};
</script>

<template>
  <SessionExplorer
    class="vscode-sessions"
    aria-label="Sessions"
    :groups="groups"
    create-label="New Session"
    :searchable="true"
    :filter="filter"
    search-label="Filter sessions or workspaces"
    search-placeholder="Filter sessions…"
    :collapsed-keys="effectiveCollapsed"
    @create="onNew"
    @select="handleSelect"
    @update:filter="onFilter"
    @toggle-group="onToggleGroup"
  >
    <template v-if="state.workspaceRoot" #toolbar>
      <div class="vscode-sidebar-filters">
        <UiButton
          variant="composer"
          icon="filter"
          class="vscode-filter-pill"
          :aria-pressed="state.currentOnly"
          :data-active="state.currentOnly ? 'true' : undefined"
          @click="onToggleCurrentOnly"
        >Current workspace</UiButton>
      </div>
    </template>
    <template #item-actions="{ item }">
      <UiButton
        variant="ghost"
        icon="edit"
        :icon-size="12"
        aria-label="Rename Session"
        title="Rename Session"
        @click.stop="onRename(item.id)"
      />
      <UiButton
        variant="ghost"
        icon="copy"
        :icon-size="12"
        aria-label="Copy Session Id"
        title="Copy Session Id"
        @click.stop="onCopyId(item.id)"
      />
    </template>
    <template #empty>
      <template v-if="state.loading">
        <span>Loading sessions…</span>
      </template>
      <template v-else-if="state.error">
        <span role="alert" class="vscode-sidebar-error">{{ state.error }}</span>
        <UiButton variant="ghost" icon="refresh" @click="onRefresh">Retry</UiButton>
      </template>
      <template v-else>
        <span>{{ filter.trim() ? "No matching sessions." : "No sessions yet." }}</span>
      </template>
    </template>
    <template #footer>
      <div class="vscode-sidebar-footer-actions">
        <UiButton variant="ghost" icon="checklist" @click="onOpenTasks">Tasks</UiButton>
        <UiButton variant="ghost" icon="plug" @click="onOpenPlugins">Plugins</UiButton>
      </div>
    </template>
  </SessionExplorer>
</template>
