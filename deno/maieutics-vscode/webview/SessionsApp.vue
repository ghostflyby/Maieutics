<script setup lang="ts">
import { computed, ref, watch } from "vue";
import {
  type ActionMenuItem,
  type ConversationLocalizer,
  formatConversationMessage,
  SessionExplorer,
  type SessionExplorerGroup,
  type SessionExplorerItem,
  UiActionMenu,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import messages from "../locales/en.json" with { type: "json" };
import type { SessionsSnapshot } from "../sessionsProtocol.ts";

const props = defineProps<{
  state: SessionsSnapshot;
  filter: string;
  collapsed: ReadonlySet<string>;
  onFilter: (value: string) => void;
  onToggleGroup: (key: string, expanded: boolean) => void;
  onNew: () => void;
  onSelect: (id: string, stored: boolean) => void;
  onToggleCurrentOnly: () => void;
  includeArchived: boolean;
  onToggleArchived: () => void;
  onRefresh: () => void;
  onOpenTasks: () => void;
  onOpenPlugins: () => void;
  onOpenProviders: () => void;
  onPin: (id: string) => void;
  onArchive: (id: string) => void;
  onDelete: (id: string) => void;
  onAssignWorkspace: (id: string) => void;
  localize?: ConversationLocalizer;
}>();
const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const openMenuId = ref<string | null>(null);
const menuItems = (item: SessionExplorerItem): ActionMenuItem[] => [
  {
    id: "pin",
    label: item.pinned ? localize(messages.sidebarUnpin) : localize(messages.sidebarPin),
    icon: "pin",
  },
  {
    id: "archive",
    label: item.archived
      ? localize(messages.sidebarUnarchive)
      : localize(messages.sidebarArchive),
    icon: "archive",
  },
  ...(!item.workspaceId && props.state.workspaceId &&
      props.state.workspaceOwnershipSupported !== false
    ? [{
      id: "assignWorkspace",
      label: localize(messages.sidebarAssignWorkspace),
      icon: "folder" as const,
    }]
    : []),
  { id: "delete", label: localize(messages.sidebarDelete), icon: "trash" },
];
const handleMenuAction = (item: SessionExplorerItem, actionId: string) => {
  if (actionId === "pin") props.onPin(item.id);
  else if (actionId === "archive") props.onArchive(item.id);
  else if (actionId === "delete") props.onDelete(item.id);
  else if (actionId === "assignWorkspace") props.onAssignWorkspace(item.id);
};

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
      pinned: item.pinned,
      archived: item.archived,
      workspaceId: item.workspaceId,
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

const searchCollapsed = ref<ReadonlySet<string>>(new Set());

watch(needle, () => {
  searchCollapsed.value = new Set();
});

const effectiveCollapsed = computed<ReadonlySet<string> | undefined>(() => {
  if (needle.value) return searchCollapsed.value;
  return props.collapsed;
});

const handleToggleGroup = (key: string, expanded: boolean) => {
  if (needle.value) {
    const next = new Set(searchCollapsed.value);
    if (expanded) next.delete(key);
    else next.add(key);
    searchCollapsed.value = next;
    return;
  }
  props.onToggleGroup(key, expanded);
};

const handleSelect = (item: SessionExplorerItem) => {
  props.onSelect(item.id, itemStoredMap.value.get(item.id) === true);
};
</script>

<template>
  <SessionExplorer
    class="vscode-sessions"
    :aria-label="localize(messages.sidebarSessions)"
    :groups="groups"
    :create-label="localize(messages.sidebarNewSession)"
    :searchable="true"
    :filter="filter"
    :search-label="localize(messages.sidebarSearchLabel)"
    :search-placeholder="localize(messages.sidebarSearchPlaceholder)"
    :collapsed-keys="effectiveCollapsed"
    @create="onNew"
    @select="handleSelect"
    @update:filter="onFilter"
    @toggle-group="handleToggleGroup"
  >
    <template #toolbar>
      <div
        v-if="state.workspaceId && state.workspaceOwnershipSupported === false"
        class="vscode-sidebar-note"
        role="note"
      >{{ localize(messages.workspaceScopeUnavailable) }}</div>
      <div class="vscode-sidebar-filters">
        <UiButton
          v-if="state.workspaceId && state.workspaceOwnershipSupported !== false"
          variant="composer"
          icon="filter"
          class="vscode-filter-pill"
          :aria-pressed="state.currentOnly"
          :data-active="state.currentOnly ? 'true' : undefined"
          @click="onToggleCurrentOnly"
        ><span class="vscode-filter-label">{{
          localize(messages.sidebarCurrentWorkspace)
        }}</span></UiButton>
        <UiButton
          variant="composer"
          icon="archive"
          class="vscode-filter-pill"
          :aria-pressed="includeArchived"
          :data-active="includeArchived ? 'true' : undefined"
          @click="onToggleArchived"
        ><span class="vscode-filter-label">{{ localize(messages.sidebarArchived) }}</span></UiButton>
      </div>
      <div v-if="state.error && groups.length > 0" class="vscode-sidebar-alert" role="alert">
        <span class="vscode-sidebar-error">{{ state.error }}</span>
        <UiButton variant="ghost" icon="refresh" :icon-size="12" @click="onRefresh">{{
          localize(messages.retry)
        }}</UiButton>
      </div>
    </template>
    <template #item-actions="{ item }">
      <UiActionMenu
        :label="localize(messages.sidebarActionsFor, item.title)"
        :items="menuItems(item)"
        :open="openMenuId === item.id"
        @update:open="(open) =>
          openMenuId = open ? item.id : openMenuId === item.id ? null : openMenuId"
        @select="(actionId) => handleMenuAction(item, actionId)"
      />
    </template>
    <template #empty>
      <template v-if="state.loading">
        <span>{{ localize(messages.sidebarLoading) }}</span>
      </template>
      <template v-else-if="state.error">
        <span role="alert" class="vscode-sidebar-error">{{ state.error }}</span>
        <UiButton variant="ghost" icon="refresh" @click="onRefresh">{{
          localize(messages.retry)
        }}</UiButton>
      </template>
      <template v-else>
        <span>{{
          filter.trim()
            ? localize(messages.sidebarNoMatches)
            : localize(messages.sidebarNoSessions)
        }}</span>
      </template>
    </template>
    <template #footer>
      <div class="vscode-sidebar-footer-actions">
        <UiButton variant="ghost" icon="checklist" @click="onOpenTasks">{{
          localize(messages.sidebarTasks)
        }}</UiButton>
        <UiButton variant="ghost" icon="plug" @click="onOpenPlugins">{{
          localize(messages.sidebarPlugins)
        }}</UiButton>
        <UiButton variant="ghost" icon="settings" @click="onOpenProviders">{{
          localize(messages.sidebarApiModels)
        }}</UiButton>
      </div>
    </template>
  </SessionExplorer>
</template>
