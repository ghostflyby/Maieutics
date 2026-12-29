<script setup lang="ts">
import { computed, ref } from "vue";
import {
  type ActionMenuItem,
  type ConversationLocalizer,
  formatConversationMessage,
  type IconName,
  SessionExplorer,
  type SessionExplorerGroup,
  type SessionExplorerItem,
  UiActionMenu,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import messages from "../locales/en.json" with { type: "json" };
import { lineageDepths, orderWithLineage } from "../sessionGroups.ts";
import type {
  SessionsGroupBy,
  SessionsGroupBySetting,
  SessionsSnapshot,
  SessionsSnapshotGroup,
  SessionsSortBy,
  SessionsStatus,
} from "../sessionsProtocol.ts";
import SidebarSelector from "./SidebarSelector.vue";

const props = defineProps<{
  state: SessionsSnapshot;
  filter: string;
  collapsed: ReadonlySet<string>;
  onFilter: (value: string) => void;
  onToggleGroup: (key: string, expanded: boolean) => void;
  onNew: () => void;
  onSelect: (id: string, stored: boolean) => void;
  onSetScope: (scope: string) => void;
  onSetStatus: (status: SessionsStatus) => void;
  onSetGroupBy?: (groupBy: SessionsGroupBySetting) => void;
  onSetSortBy?: (sortBy: SessionsSortBy) => void;
  onClearFilters: () => void;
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
const showScope = computed(() =>
  props.state.workspaceId !== undefined && props.state.workspaceOwnershipSupported !== false
);
const scopeLabel = computed(() =>
  props.state.scopeOptions.find((option) => option.id === props.state.scope)?.label ??
    props.state.scope
);
const statusOptions = computed(() => [
  { id: "active", label: localize(messages.sidebarStatusActive) },
  { id: "archived", label: localize(messages.sidebarArchived) },
  { id: "all", label: localize(messages.sidebarStatusAll) },
]);
const statusLabel = computed(() => {
  if (props.state.status === "active") return localize(messages.sidebarStatusActive);
  if (props.state.status === "archived") return localize(messages.sidebarArchived);
  return localize(messages.sidebarStatusAll);
});
const groupBySetting = computed<SessionsGroupBySetting>(
  () => props.state.groupBySetting ?? props.state.groupBy,
);
const groupByName = (mode: SessionsGroupBy): string => {
  if (mode === "time") return localize(messages.sidebarGroupTime);
  if (mode === "workspace") return localize(messages.sidebarGroupWorkspace);
  return localize(messages.sidebarGroupNone);
};
const autoGroupBy = computed<SessionsGroupBy | undefined>(() =>
  props.state.autoGroupBy ?? (groupBySetting.value === "auto" ? props.state.groupBy : undefined)
);
const groupByOptions = computed(() => [
  {
    id: "auto",
    label: localize(messages.sidebarGroupAuto),
    ...(autoGroupBy.value !== undefined ? { description: groupByName(autoGroupBy.value) } : {}),
  },
  { id: "time", label: localize(messages.sidebarGroupTime) },
  { id: "workspace", label: localize(messages.sidebarGroupWorkspace) },
  { id: "none", label: localize(messages.sidebarGroupNone) },
]);
const groupByLabel = computed(() =>
  localize(messages.sidebarGroupSummary, groupByName(props.state.groupBy))
);
const groupByTooltip = computed(() =>
  groupBySetting.value === "auto"
    ? `${localize(messages.sidebarGroupBy)}: ${localize(messages.sidebarGroupAuto)} · ${
      groupByName(props.state.groupBy)
    }`
    : `${localize(messages.sidebarGroupBy)}: ${groupByName(props.state.groupBy)}`
);
const sortByOptions = computed(() => [
  { id: "lastActivity", label: localize(messages.sidebarSortLastActivity) },
  ...(props.state.creationTimeAvailable
    ? [{ id: "createdAt", label: localize(messages.sidebarSortCreatedAt) }]
    : []),
]);
const sortByLabel = computed(() =>
  localize(
    messages.sidebarSortSummary,
    props.state.sortBy === "createdAt"
      ? localize(messages.sidebarSortCreatedAt)
      : localize(messages.sidebarSortLastActivity),
  )
);
const showOrganizer = computed(() =>
  props.onSetGroupBy !== undefined ||
  (props.onSetSortBy !== undefined && props.state.creationTimeAvailable)
);
const handleSetGroupBy = (value: string) => {
  if (value === "auto" || value === "time" || value === "workspace" || value === "none") {
    props.onSetGroupBy?.(value);
  }
};
const handleSetSortBy = (value: string) => {
  if (value === "lastActivity" || value === "createdAt") {
    props.onSetSortBy?.(value);
  }
};
const groupIcon = (group: SessionsSnapshotGroup): IconName | undefined => {
  const kind = group.kind ?? (
    group.key === "pinned"
      ? "pinned"
      : group.key === "workspace:__unassigned__"
      ? "unassigned"
      : group.key.startsWith("workspace:")
      ? "workspace"
      : group.key.startsWith("time:")
      ? "time"
      : "all"
  );
  if (kind === "pinned") return "pin";
  if (kind === "workspace") return "folder";
  return undefined;
};
const filtersActive = computed(() =>
  needle.value.length > 0 || props.state.status !== "active" || props.state.scope !== "all"
);
const emptyText = computed(() => {
  if (needle.value.length > 0) return localize(messages.sidebarNoMatches);
  if (filtersActive.value) return localize(messages.sidebarNoFilteredSessions);
  return localize(messages.sidebarNoSessions);
});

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
    const matchingItems = !query
      ? group.items
      : group.items.filter((item) =>
        (item.searchTitle ?? "").toLowerCase().includes(query) ||
        item.id.toLowerCase().includes(query)
      );
    if (matchingItems.length === 0) return [];
    const byId = new Map(matchingItems.map((item) => [item.id, item]));
    const orderedRows = orderWithLineage(
      matchingItems.map((item) => ({
        ...item,
        turns: 0,
        lastActivityAt: item.sortKey ?? "",
      })),
      props.state.sortBy,
    );
    const depths = lineageDepths(orderedRows);
    const ordered = orderedRows.flatMap((entry) => {
      const item = byId.get(entry.id);
      return item ? [item] : [];
    });
    const items: SessionExplorerItem[] = ordered.map((item) => ({
      id: item.id,
      title: item.title,
      subtitle: item.subtitle,
      tooltip: item.tooltip,
      active: item.active,
      busy: item.busy,
      branch: item.branch,
      depth: depths.get(item.id) ?? 0,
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
      description: group.description,
      icon: groupIcon(group),
      tooltip: group.tooltip,
      count: items.length,
      collapsible: group.label.length > 0,
      defaultExpanded: group.defaultExpanded,
      current: group.current,
      items,
    }];
  });
});

const handleToggleGroup = (key: string, expanded: boolean) => {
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
    :searchable="true"
    :filter="filter"
    :search-label="localize(messages.sidebarSearchLabel)"
    :search-placeholder="localize(messages.sidebarSearchPlaceholder)"
    :collapsed-keys="collapsed"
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
        <SidebarSelector
          v-if="showScope"
          :label="localize(messages.sidebarScopeLabel)"
          :value="state.scope"
          :value-label="scopeLabel"
          :options="state.scopeOptions"
          icon="filter"
          @select="onSetScope"
        />
        <SidebarSelector
          :label="localize(messages.sidebarStatusLabel)"
          :value="state.status"
          :value-label="statusLabel"
          :options="statusOptions"
          icon="archive"
          @select="onSetStatus"
        />
      </div>
      <div v-if="showOrganizer" class="vscode-sidebar-organizer">
        <SidebarSelector
          v-if="onSetGroupBy"
          :label="localize(messages.sidebarGroupBy)"
          :value="groupBySetting"
          :value-label="groupByLabel"
          :tooltip="groupByTooltip"
          :options="groupByOptions"
          icon="layers"
          trigger-class="vscode-organizer-trigger"
          @select="handleSetGroupBy"
        />
        <SidebarSelector
          v-if="onSetSortBy && state.creationTimeAvailable"
          :label="localize(messages.sidebarSortBy)"
          :value="state.sortBy"
          :value-label="sortByLabel"
          :options="sortByOptions"
          icon="arrowDown"
          trigger-class="vscode-organizer-trigger"
          @select="handleSetSortBy"
        />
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
        <span>{{ emptyText }}</span>
        <UiButton
          v-if="filtersActive"
          variant="ghost"
          @click="onClearFilters"
        >{{ localize(messages.sidebarClearFilters) }}</UiButton>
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
