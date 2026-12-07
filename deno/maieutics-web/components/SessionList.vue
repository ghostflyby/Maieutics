<script setup lang="ts">
import { computed } from "vue";
import {
  SessionExplorer,
  type SessionExplorerGroup,
  type SessionExplorerItem,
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
  subtitle: session.state ? t(runLabels[session.state]) : t("turnCount", session.turns),
  active: props.model.selected === session.id,
  state: session.state,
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
