<script setup lang="ts">
import { computed } from "vue";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import { runLabels, type SessionListModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: SessionListModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const groups = computed(() => {
  const openIds = props.model.openSessionIds;
  if (!openIds) {
    return [{ key: "all", heading: undefined, items: props.model.sessions }];
  }
  return [true, false].map((open) => ({
    key: open ? "open" : "recent",
    heading: t(open ? "openInThisTab" : "recentSessions"),
    items: props.model.sessions.filter((session) => openIds.includes(session.id) === open),
  }));
});
</script>

<template>
  <nav class="mweb-sessions" :aria-label="t('sessionList')">
    <button
      type="button"
      class="mweb-primary mweb-new-session"
      :disabled="model.busy"
      @click="model.onCreate"
    >{{ t("createConversation") }}</button>
    <template v-for="group in groups" :key="group.key">
      <h2 v-if="group.heading" class="mweb-sessions-group">{{ group.heading }}</h2>
      <button
        v-for="session in group.items"
        :key="session.id"
        type="button"
        class="mweb-session-item"
        :data-run-state="session.state"
        :aria-current="model.selected === session.id ? 'page' : undefined"
        @click="model.onSelect(session.id)"
      >
        <strong>{{ session.title || t("untitledSession", session.id.slice(0, 8)) }}</strong>
        <small>{{ session.state ? t(runLabels[session.state]) : t("turnCount", session.turns) }}</small>
      </button>
    </template>
    <footer class="mweb-sessions-footer">
      <button
        type="button"
        class="mweb-session-utility"
        @click="model.onSnapshot"
      ><UiIcon name="file" :size="14" />{{ t("openLocalSnapshot") }}</button>
      <button
        type="button"
        class="mweb-session-utility"
        @click="model.onSettings"
      ><UiIcon name="settings" :size="14" />{{ t("settings") }}</button>
    </footer>
  </nav>
</template>
