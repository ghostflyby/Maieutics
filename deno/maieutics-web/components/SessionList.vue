<script setup lang="ts">
import { computed, ref } from "vue";
import {
  type ActionMenuItem,
  SessionExplorer,
  type SessionExplorerGroup,
  type SessionExplorerItem,
  UiActionMenu,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import { runLabels, type SessionListModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: SessionListModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const toItem = (session: SessionListModel["sessions"][number]): SessionExplorerItem => ({
  id: session.id,
  title: session.title || t("untitledSession", session.id.slice(0, 8)),
  subtitle: session.state
    ? t(runLabels[session.state])
    : `${session.archived ? `${t("sessionArchived")} · ` : ""}${t("turnCount", session.turns)}`,
  active: props.model.selected === session.id,
  state: session.state,
  pinned: session.pinned,
  archived: session.archived,
});

const groups = computed<SessionExplorerGroup[]>(() => {
  const openIds = props.model.openSessionIds;
  if (!openIds) {
    return [{ key: "all", items: props.model.sessions.map(toItem) }];
  }
  return [true, false].map((open) => ({
    key: open ? "open" : "recent",
    label: t(open ? "openInThisTab" : "recentSessions"),
    items: props.model.sessions
      .filter((session) => openIds.includes(session.id) === open)
      .map(toItem),
  }));
});

const openMenuId = ref<string | null>(null);

const menuItems = (item: SessionExplorerItem): ActionMenuItem[] => {
  const items: ActionMenuItem[] = [
    { id: "open", label: t("openConversation"), icon: "file" },
  ];
  if (props.model.onRename) {
    items.push({ id: "rename", label: t("renameSession"), icon: "edit" });
  }
  if (props.model.onCopyId) {
    items.push({ id: "copyId", label: t("copySessionId"), icon: "copy" });
  }
  if (props.model.onPin) {
    items.push({
      id: "pin",
      label: item.pinned ? t("unpinSession") : t("pinSession"),
      icon: "pin",
    });
  }
  if (props.model.onArchive) {
    items.push({
      id: "archive",
      label: item.archived ? t("unarchiveSession") : t("archiveSession"),
      icon: "archive",
    });
  }
  if (props.model.onDelete) {
    items.push({ id: "delete", label: t("deleteSession"), icon: "trash" });
  }
  return items;
};

const handleMenuAction = (item: SessionExplorerItem, actionId: string) => {
  if (actionId === "open") props.model.onSelect(item.id);
  else if (actionId === "rename") props.model.onRename?.(item.id);
  else if (actionId === "copyId") props.model.onCopyId?.(item.id);
  else if (actionId === "pin") props.model.onPin?.(item.id, !item.pinned);
  else if (actionId === "archive") props.model.onArchive?.(item.id, !item.archived);
  else if (actionId === "delete") props.model.onDelete?.(item.id);
};
</script>

<template>
  <SessionExplorer
    class="mweb-sessions"
    :aria-label="t('sessionList')"
    :groups="groups"
    :create-label="t('createConversation')"
    create-class="mweb-primary mweb-new-session"
    :create-busy="model.busy"
    @create="model.onCreate"
    @select="model.onSelect($event.id)"
  >
    <template v-if="model.onToggleArchived" #toolbar>
      <UiButton
        variant="ghost"
        icon="archive"
        :icon-size="13"
        class="mweb-session-utility"
        :aria-pressed="model.showArchived === true"
        @click="model.onToggleArchived?.()"
      >{{ model.showArchived ? t("hideArchivedSessions") : t("showArchivedSessions") }}</UiButton>
    </template>
    <template #item-actions="{ item }">
      <UiActionMenu
        :label="t('sessionActions')"
        :items="menuItems(item)"
        :open="openMenuId === item.id"
        @update:open="(open) => (openMenuId = open ? item.id : openMenuId === item.id ? null : openMenuId)"
        @select="(actionId) => handleMenuAction(item, actionId)"
      />
    </template>
    <template #footer>
      <UiButton
        variant="ghost"
        icon="file"
        :icon-size="14"
        class="mweb-session-utility"
        @click="model.onSnapshot"
      >{{ t("openLocalSnapshot") }}</UiButton>
      <UiButton
        variant="ghost"
        icon="settings"
        :icon-size="14"
        class="mweb-session-utility"
        @click="model.onSettings"
      >{{ t("settings") }}</UiButton>
    </template>
  </SessionExplorer>
</template>
