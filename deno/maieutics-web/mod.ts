/// <reference path="../vue-shims.d.ts" />
import { loadLocale } from "./localize.ts";

await loadLocale("zh-CN");
/** Independently mountable, side-effect-free browser regions. Styles are loaded once by the host. */
export { default as BrowserShell } from "./components/BrowserShell.vue";
export { default as AuthorizationView } from "./components/AuthorizationView.vue";
export { default as ComposerActions } from "./components/ComposerActions.vue";
export { default as ModelProfileSelect } from "./components/ModelProfileSelect.vue";
export { default as SessionList } from "./components/SessionList.vue";
export { default as WorkspaceSidebar } from "./components/WorkspaceSidebar.vue";
export { default as ConversationHeader } from "./components/ConversationHeader.vue";
export { default as ConnectionNotice } from "./components/ConnectionNotice.vue";
export { default as RunControls } from "./components/RunControls.vue";
export { default as RunDetails } from "./components/RunDetails.vue";
export { default as RequestForm } from "./components/RequestForm.vue";
export { default as PendingRequestList } from "./components/PendingRequestList.vue";
export { default as QueuePanel } from "./components/QueuePanel.vue";
export { default as ArtifactList } from "./components/ArtifactList.vue";
export { default as ArtifactPreview } from "./components/ArtifactPreview.vue";
export { default as InspectorDrawer } from "./components/InspectorDrawer.vue";
export { default as AppearanceSettings } from "./components/AppearanceSettings.vue";
export { default as SessionSettings } from "./components/SessionSettings.vue";
export { default as ConnectionInfo } from "./components/ConnectionInfo.vue";
export { default as SnapshotReader } from "./components/SnapshotReader.vue";
export { default as ManagementPanel } from "./components/ManagementPanel.vue";
export { default as BranchActionDialog } from "./components/BranchActionDialog.vue";
export { default as HistorySearchDialog } from "./components/HistorySearchDialog.vue";
export { default as FileReviewDialog } from "./components/FileReviewDialog.vue";
export { mountComponent } from "./components/binding.ts";
export {
  createLocalizer,
  createSharedLocalizer,
  type Localizer,
  type MessageKey,
} from "./localize.ts";
export {
  ConversationComposer,
  ConversationDock,
  ConversationHistory,
  ConversationToolbar,
  mountConversationComposer,
  mountConversationHistory,
  SessionExplorer,
  StatusBadge,
  UiButton,
  UiIcon,
} from "../maieutics-ui/mod.ts";
export type * from "./contracts.ts";
