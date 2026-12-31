<script setup lang="ts">
import { computed, defineAsyncComponent } from "vue";
import {
  ConversationComposer,
  ConversationContextPicker,
  ConversationDock,
  ConversationHistory,
  UiButton,
} from "../../maieutics-ui/mod.ts";
import type { BrowserAppModel } from "../appModel.ts";
import type { Localizer } from "../localize.ts";
import AppearanceSettings from "./AppearanceSettings.vue";
import AuthorizationView from "./AuthorizationView.vue";
import BrowserShell from "./BrowserShell.vue";
import ChatGptAuthCard from "./ChatGptAuthCard.vue";
import ComposerActions from "./ComposerActions.vue";
import ConnectionInfo from "./ConnectionInfo.vue";
import ConnectionNotice from "./ConnectionNotice.vue";
import ConversationHeader from "./ConversationHeader.vue";
import ModelProfileSelect from "./ModelProfileSelect.vue";
import PendingRequestList from "./PendingRequestList.vue";
import SessionSettings from "./SessionSettings.vue";
import WorkspaceSidebar from "./WorkspaceSidebar.vue";

const ApiManagementView = defineAsyncComponent(() =>
  import("../../maieutics-ui/vue/ApiManagementView.vue")
);
const BranchActionDialog = defineAsyncComponent(() => import("./BranchActionDialog.vue"));
const FileReviewDialog = defineAsyncComponent(() => import("./FileReviewDialog.vue"));
const HistorySearchDialog = defineAsyncComponent(() => import("./HistorySearchDialog.vue"));
const InspectorDrawer = defineAsyncComponent(() => import("./InspectorDrawer.vue"));
const ManagementPanel = defineAsyncComponent(() => import("./ManagementPanel.vue"));
const SnapshotReader = defineAsyncComponent(() => import("./SnapshotReader.vue"));

const props = defineProps<{
  read: () => BrowserAppModel;
}>();

const model = computed(() => props.read());
const t: Localizer = (key, ...args) => model.value.localize(key, ...args);
</script>

<template>
  <section v-if="model.kind === 'offline-snapshot'" class="mweb-offline-snapshot">
    <header>
      <button
        type="button"
        @click="model.onReturnToAuthorization"
      >{{ t("returnToAuthorization") }}</button>
      <h1>
        {{
          t(
            "readOnlySnapshotTitle",
            model.snapshot?.name ?? t("selectSnapshot"),
          )
        }}
      </h1>
      <a
        v-if="model.snapshot"
        :href="model.snapshot.fileUrl"
        :download="model.snapshot.name"
      >{{ t("exportSnapshot") }}</a>
    </header>
    <SnapshotReader
      v-if="model.snapshot && model.active"
      :view="model.snapshot.view"
      :host="model.snapshot.host"
      :localize="model.localizeShared"
      :title="t('readOnlySnapshot')"
    />
    <button
      v-else
      type="button"
      @click="model.onChooseSnapshot"
    >{{ t("chooseLocalSnapshot") }}</button>
  </section>

  <AuthorizationView
    v-else-if="model.kind === 'authorization'"
    :localize="model.localize"
    :model="{
      busy: model.busy,
      error: model.error,
      onDiscovery: model.onDiscovery,
      onSnapshot: model.onSnapshot,
    }"
  />

  <BrowserShell
    v-else
    :localize="model.localize"
    :class="{
      'mweb-navigation-open': model.navigationOpen,
      'mweb-sidebar-collapsed': model.sidebarCollapsed,
      'mweb-inspector-open': model.inspectorOpen,
    }"
  >
    <template #navigation>
      <WorkspaceSidebar
        :localize="model.localize"
        :workspace="model.sidebar.workspace"
        :workspace-picker="model.sidebar.workspacePicker"
        :filter="model.sidebar.filter"
        :modal="model.sidebar.modal"
        :inert="model.sidebar.inert"
        :on-filter="model.sidebar.onFilter"
        :on-close="model.sidebar.onClose"
        :session-list="model.sidebar.sessionList"
      />
    </template>

    <template #header>
      <ConversationHeader
        :localize="model.localize"
        :shared-localize="model.localizeShared"
        :inert="model.inert"
        :show-stop="model.headerShowStop"
        :model="model.header"
      >
        <template #leading>
          <UiButton
            variant="ghost"
            icon="menu"
            :icon-size="15"
            class="mweb-mobile mweb-menu mweb-ghost"
            :aria-expanded="model.navigationOpen"
            @click="model.onToggleNavigation"
          >{{ t("sessionNavigation") }}</UiButton>
          <UiButton
            variant="ghost"
            icon="panelLeft"
            :icon-size="15"
            class="mweb-desktop-sidebar-toggle mweb-ghost"
            :aria-label="t('sessionNavigation')"
            :aria-expanded="!model.sidebarCollapsed"
            @click="model.onToggleSidebar"
          />
        </template>
        <template #actions>
          <span id="plugin-toolbar"></span>
          <UiButton
            v-if="model.onOpenFind"
            variant="ghost"
            icon="search"
            :icon-size="14"
            class="mweb-ghost"
            :disabled="model.disabled"
            @click="model.onOpenFind"
          >{{ t("searchHistory") }}</UiButton>
          <UiButton
            v-if="model.onOpenHistory"
            variant="ghost"
            class="mweb-ghost"
            :disabled="model.disabled"
            @click="model.onOpenHistory"
          >{{ t("exportHistory") }}</UiButton>
          <UiButton
            v-if="model.onOpenFileReview"
            variant="ghost"
            icon="file"
            :icon-size="14"
            class="mweb-ghost"
            :disabled="model.disabled"
            @click="model.onOpenFileReview"
          >{{ t("reviewFileChanges") }}</UiButton>
        </template>
      </ConversationHeader>
    </template>

    <template #connection>
      <section class="mweb-notices" :inert="model.inert">
        <ConnectionNotice
          v-if="model.connectionNotice"
          :localize="model.localize"
          :model="model.connectionNotice"
        />
        <p v-if="model.noticeText" role="status" class="mweb-notice-banner">
          {{ model.noticeText }}
        </p>
        <p v-if="model.chatGptOnboarding" role="status"
          class="mweb-plugin-banner mweb-chatgpt-onboarding">
          <span>{{ t("chatGptOnboardingText") }}</span>
          <button
            type="button"
            class="mweb-primary"
            :disabled="model.chatGptOnboarding.busy"
            @click="model.chatGptOnboarding.onSignIn"
          >
            {{ t("chatGptSignInBrowser") }}
          </button>
          <button
            type="button"
            class="mweb-ghost"
            @click="model.chatGptOnboarding.onConfigureApi"
          >
            {{ t("configureApiProvider") }}
          </button>
          <button type="button" class="mweb-ghost" @click="model.chatGptOnboarding.onOpenSettings">
            {{ t("openSettings") }}
          </button>
        </p>
        <p v-if="model.pluginNotice" role="status" class="mweb-plugin-banner">
          <span>{{ t("pendingPluginApprovals", model.pluginNotice.count) }}</span>
          <button type="button" class="mweb-ghost" @click="model.pluginNotice.onReview">
            {{ t("reviewPlugins") }}
          </button>
          <button type="button" class="mweb-ghost" @click="model.pluginNotice.onDismiss">
            {{ t("dismiss") }}
          </button>
        </p>
        <button
          v-if="model.onAllowUncertainSubmission"
          type="button"
          @click="model.onAllowUncertainSubmission"
        >{{ t("allowSubmissionAfterChecking") }}</button>
      </section>
    </template>

    <template #history>
      <section
        v-if="model.page === 'settings'"
        class="mweb-settings-page"
        :inert="model.inert"
        :aria-label="t('settingsPage')"
      >
        <ApiManagementView
          v-if="model.apiManagement"
          :host="model.apiManagement.host"
          :initial-tab="model.apiManagement.initialTab"
          :localize="model.localizeShared"
        />
        <ChatGptAuthCard
          v-else-if="model.chatGptAuth"
          :localize="model.localize"
          :model="model.chatGptAuth"
        />
        <AppearanceSettings :localize="model.localize" :model="model.appearance" />
        <SessionSettings
          v-if="model.sessionSettings"
          :localize="model.localize"
          :model="model.sessionSettings"
        />
        <ConnectionInfo :localize="model.localize" :model="model.connectionInfo" />
        <ManagementPanel
          v-if="model.management"
          :key="model.management.sessionId"
          :session-id="model.management.sessionId"
          :request="model.management.request"
          :fetch-lease="model.management.fetchLease"
          mode="status"
          :localize="model.localize"
          :localize-shared="model.localizeShared"
        />
        <button
          v-if="model.onReturnToConversation"
          type="button"
          class="mweb-primary"
          @click="model.onReturnToConversation"
        >{{ t("returnToConversation") }}</button>
      </section>

      <template v-else-if="model.page === 'snapshot'">
        <SnapshotReader
          v-if="model.activeSnapshot"
          :inert="model.inert"
          :view="model.activeSnapshot.view"
          :host="model.activeSnapshot.host"
          :localize="model.localizeShared"
          :title="t('readOnlySnapshot')"
        />
        <section v-else class="mweb-empty" :inert="model.inert">
          <p>{{ model.emptySnapshotMessage }}</p>
          <button
            type="button"
            class="mweb-primary"
            @click="model.onChooseSnapshot"
          >{{ t("chooseLocalSnapshot") }}</button>
        </section>
      </template>

      <ConversationHistory
        v-else-if="model.conversationHistory"
        :inert="model.inert"
        :view="model.conversationHistory.view"
        :host="model.conversationHistory.host"
        :find-blocked="model.conversationHistory.findBlocked"
        :find-request="model.conversationHistory.findRequest"
        :block-commit-sequence="model.conversationHistory.blockCommitSequence"
        :localize="model.localizeShared"
        :title="t('conversationHistory')"
      />

      <section v-else class="mweb-empty" :inert="model.inert">
        {{ t("loadingConversationSnapshot") }}
      </section>
    </template>

    <template #requests>
      <PendingRequestList
        v-if="model.pendingRequests"
        :localize="model.localize"
        :inert="model.inert"
        :model="model.pendingRequests"
      />
    </template>

    <template #composer>
      <ConversationDock
        v-if="model.composer"
        class="mweb-compose-area"
        :inert="model.inert"
        :label="t('inputAndQueue')"
      >
        <template #before>
          <button
            v-if="model.composer.onAllowNewBranch"
            type="button"
            @click="model.composer.onAllowNewBranch"
          >{{ t("refreshSessionsAllowBranch") }}</button>
          <button
            v-if="model.composer.onRestoreSavedDraft"
            type="button"
            @click="model.composer.onRestoreSavedDraft"
          >{{ t("restoreSavedDraft") }}</button>
          <BranchActionDialog
            v-if="model.composer.branchDialog"
            :localize="model.localize"
            :has-authored-input="model.composer.branchDialog.hasAuthoredInput"
            :disabled="model.composer.branchDialog.disabled"
            :can-review-files="model.composer.branchDialog.canReviewFiles"
            :profiles="model.composer.branchDialog.profiles"
            :on-branch-after="model.composer.branchDialog.onBranchAfter"
            :on-edit-in-new-branch="model.composer.branchDialog.onEditInNewBranch"
            :on-try-model="model.composer.branchDialog.onTryModel"
            :on-review-files="model.composer.branchDialog.onReviewFiles"
            :on-close="model.composer.branchDialog.onClose"
          />
          <HistorySearchDialog
            v-if="model.composer.historyDialog"
            :localize="model.localize"
            :query="model.composer.historyDialog.query"
            :start="model.composer.historyDialog.start"
            :count="model.composer.historyDialog.count"
            :busy="model.composer.historyDialog.busy"
            :results="model.composer.historyDialog.results"
            :notice="model.composer.historyDialog.notice"
            :on-query="model.composer.historyDialog.onQuery"
            :on-start="model.composer.historyDialog.onStart"
            :on-count="model.composer.historyDialog.onCount"
            :on-search="model.composer.historyDialog.onSearch"
            :on-reveal="model.composer.historyDialog.onReveal"
            :on-download="model.composer.historyDialog.onDownload"
            :on-close="model.composer.historyDialog.onClose"
          />
          <FileReviewDialog
            v-if="model.composer.fileReviewDialog"
            :localize="model.localize"
            :session-id="model.composer.fileReviewDialog.sessionId"
            :run-id="model.composer.fileReviewDialog.runId"
            :request="model.composer.fileReviewDialog.request"
            :on-fork="model.composer.fileReviewDialog.onFork"
            :on-close="model.composer.fileReviewDialog.onClose"
          />
          <ConversationContextPicker
            v-if="model.composer.contextPicker"
            :skills="model.composer.contextPicker.skills"
            :prompts="model.composer.contextPicker.prompts"
            :initial-prompt="model.composer.contextPicker.initialPrompt"
            :localize="model.localizeShared"
            :on-select="model.composer.contextPicker.onSelect"
            :on-file="model.composer.contextPicker.onFile"
            :on-close="model.composer.contextPicker.onClose"
          />
        </template>

        <ConversationComposer
          :view="model.composer.view"
          :actions="model.composer.actions"
          :localize="model.localizeShared"
          :disabled="model.composer.disabled"
          :submit-label="model.composer.submitLabel"
          @submit="model.composer.onSubmit"
        >
          <template #leading-actions>
            <ComposerActions
              :localize="model.localize"
              :model="model.composer.composerActions"
            />
            <ModelProfileSelect
              v-if="model.composer.modelProfile"
              :localize="model.localize"
              :model="model.composer.modelProfile"
            />
          </template>
          <template #trailing-actions>
            <UiButton
              v-if="model.composer.stopRun"
              variant="danger"
              icon="stop"
              class="mweb-stop"
              :disabled="model.composer.stopRun.disabled"
              @click="model.composer.stopRun.onStop"
            >{{ t("stopRun") }}</UiButton>
          </template>
        </ConversationComposer>
      </ConversationDock>
    </template>

    <template #inspector>
      <InspectorDrawer
        v-if="model.inspector"
        :localize="model.localize"
        :localize-shared="model.localizeShared"
        :tab="model.inspector.tab"
        :modal="model.inspector.modal"
        :run-details="model.inspector.runDetails"
        :queue-model="model.inspector.queueModel"
        :artifact-list="model.inspector.artifactList"
        :artifact-preview="model.inspector.artifactPreview"
        :tasks="model.inspector.tasks"
        :memory="model.inspector.memory"
        :terminal-plane="model.inspector.terminalPlane"
        :terminal-available="model.inspector.terminalAvailable"
        :on-select-tab="model.inspector.onSelectTab"
        :on-close="model.inspector.onClose"
      />
    </template>
  </BrowserShell>
</template>
