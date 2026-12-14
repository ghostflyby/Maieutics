<script setup lang="ts">
import { ref, toRef } from "vue";
import { ConversationTasks, UiIcon } from "../../maieutics-ui/mod.ts";
import { defaultLocalizer, type Localizer } from "../localize.ts";
import type {
  ArtifactListModel,
  ArtifactPreviewModel,
  QueueModel,
  RunDetailsModel,
  TerminalPlaneModel,
} from "../contracts.ts";
import type { TaskPlaneModel } from "../../maieutics-ui/mod.ts";
import { useFocusTrap } from "./focus.ts";
import RunDetails from "./RunDetails.vue";
import QueuePanel from "./QueuePanel.vue";
import ArtifactList from "./ArtifactList.vue";
import ArtifactPreview from "./ArtifactPreview.vue";
import TerminalDrawer from "./TerminalDrawer.vue";

import MemoryInspector from "./MemoryInspector.vue";
import type { BrowserMemoryInspectorModel, InspectorTab } from "../appModel.ts";

const props = defineProps<{
  localize?: Localizer;
  localizeShared?: import("../../maieutics-ui/mod.ts").ConversationLocalizer;
  tab: InspectorTab;
  modal: boolean;
  runDetails: RunDetailsModel;
  queueModel: QueueModel;
  artifactList: ArtifactListModel;
  artifactPreview?: ArtifactPreviewModel;
  tasks: TaskPlaneModel;
  memory?: BrowserMemoryInspectorModel;
  terminalPlane: TerminalPlaneModel;
  terminalAvailable: boolean;
  onSelectTab: (tab: InspectorTab) => void;
  onClose: () => void;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const root = ref<HTMLElement>();
const { onKeydown } = useFocusTrap(root, toRef(props, "modal"), () => props.onClose());
</script>

<template>
  <aside
    ref="root"
    class="mweb-inspector"
    :aria-label="t('sessionDetails')"
    :role="modal ? 'dialog' : undefined"
    :aria-modal="modal ? 'true' : undefined"
    :tabindex="modal ? -1 : undefined"
    @keydown="onKeydown"
  >
    <header class="mweb-inspector-header">
      <h2>{{ t("sessionDetails") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ t("closeDetails") }}</button>
    </header>
    <nav class="mweb-tabs" :aria-label="t('detailCategories')">
      <button
        type="button"
        :aria-pressed="tab === 'run'"
        :data-active="tab === 'run' ? 'true' : undefined"
        @click="onSelectTab('run')"
      >{{ t("run") }}</button>
      <button
        type="button"
        :aria-pressed="tab === 'queue'"
        :data-active="tab === 'queue' ? 'true' : undefined"
        @click="onSelectTab('queue')"
      >{{ t("queue") }}</button>
      <button
        type="button"
        :aria-pressed="tab === 'artifacts'"
        :data-active="tab === 'artifacts' ? 'true' : undefined"
        @click="onSelectTab('artifacts')"
      >{{ t("attachments") }}</button>
      <button
        type="button"
        :aria-pressed="tab === 'tasks'"
        :data-active="tab === 'tasks' ? 'true' : undefined"
        @click="onSelectTab('tasks')"
      >{{ t("tasks") }}</button>
      <button
        v-if="terminalAvailable"
        type="button"
        :aria-pressed="tab === 'terminals'"
        :data-active="tab === 'terminals' ? 'true' : undefined"
        @click="onSelectTab('terminals')"
      >{{ t("terminals") }}</button>
      <button
        v-if="memory"
        type="button"
        :aria-pressed="tab === 'memory'"
        :data-active="tab === 'memory' ? 'true' : undefined"
        @click="onSelectTab('memory')"
      >{{ t("memory") }}</button>
      <span id="plugin-inspector" role="tablist"></span>
    </nav>
    <RunDetails v-if="tab === 'run'" :localize="t" :model="runDetails" />
    <QueuePanel v-else-if="tab === 'queue'" :localize="t" :model="queueModel" />
    <ConversationTasks
      v-else-if="tab === 'tasks'"
      :model="tasks"
      :localize="localizeShared"
    />
    <TerminalDrawer
      v-else-if="tab === 'terminals'"
      :localize="t"
      :model="terminalPlane"
    />
    <MemoryInspector
      v-else-if="tab === 'memory' && memory"
      :key="memory.sessionId"
      :localize="t"
      :model="memory"
    />
    <template v-else>
      <ArtifactList :localize="t" :model="artifactList" />
      <ArtifactPreview v-if="artifactPreview?.artifact" :localize="t" :model="artifactPreview" />
    </template>
  </aside>
</template>
