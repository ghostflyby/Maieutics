/// <reference path="../vue-shims.d.ts" />
/** Standalone conversation component and framework-neutral runtime. Importing opens no I/O. */
export { default as ConversationView } from "./vue/ConversationView.vue";
export { default as ConversationHistory } from "./vue/ConversationHistory.vue";
export { default as ConversationPlan } from "./vue/ConversationPlan.vue";
export { default as ConversationComposer } from "./vue/ConversationComposer.vue";
export { default as PluginSettingsForm } from "./vue/PluginSettingsForm.vue";
export { default as ConversationContextPicker } from "./vue/ConversationContextPicker.vue";
export { default as ConversationOptionPicker } from "./vue/ConversationOptionPicker.vue";
export { default as ConversationDock } from "./vue/ConversationDock.vue";
export { default as ConversationTasks } from "./vue/ConversationTasks.vue";
export { default as ConversationToolbar } from "./vue/ConversationToolbar.vue";
export { default as SessionExplorer } from "./vue/SessionExplorer.vue";
export { default as ApiManagementView } from "./vue/ApiManagementView.vue";
export { default as ApiProviderListSection } from "./vue/ApiProviderListSection.vue";
export { default as ChatGptSubscriptionSection } from "./vue/ChatGptSubscriptionSection.vue";
export { default as ModelProfileListSection } from "./vue/ModelProfileListSection.vue";
export { default as ProviderModelList } from "./vue/ProviderModelList.vue";
export { default as ProviderModelPickerDialog } from "./vue/ProviderModelPickerDialog.vue";
export type { ApiManagementHost } from "./vue/providerContracts.ts";
export { default as StatusBadge } from "./vue/StatusBadge.vue";
export { default as UiActionMenu } from "./vue/UiActionMenu.vue";
export { default as UiButton } from "./vue/UiButton.vue";
export { default as UiIcon } from "./vue/UiIcon.vue";
export { type IconName, uiIcon } from "./vue/icons.ts";
export type {
  ActionMenuItem,
  ComposerActions,
  ComposerState,
  ConversationAnchorRestoration,
  ConversationBlockSurface,
  ConversationFindRequest,
  ConversationHost,
  ConversationSubmission,
  SessionExplorerGroup,
  SessionExplorerItem,
  StatusTone,
  TaskPlaneModel,
  UiButtonVariant,
} from "./vue/contracts.ts";
export {
  mountConversation,
  mountConversationComposer,
  mountConversationHistory,
} from "./vue/mount.ts";
export type {
  ConversationBinding,
  ConversationComposerBinding,
  ConversationHistoryBinding,
} from "./vue/mount.ts";
export { branchNeighbors } from "./core/branches.ts";
export type { BranchNeighbors } from "./core/branches.ts";
export { ConversationRuntime, ConversationViewState } from "./core/runtime.ts";
export { ConversationDraft, QueueDraftRecovery, snapshotFromInput } from "./core/draft.ts";
export type { DraftItem, DraftSnapshot } from "./core/draft.ts";
export type { ComposerContextCatalog } from "./core/completion.ts";
export type {
  PluginSettingsDraft,
  PluginSettingsSchema,
  PluginSettingsValidationError,
  PluginSettingsValues,
} from "./core/pluginSettings.ts";
export { pluginSettingsDraft, preparePluginSettingsPayload } from "./core/pluginSettings.ts";
export type { AnchoredPickerEntry } from "./core/optionPicker.ts";
export { placeAnchoredPicker } from "./core/optionPicker.ts";
export type {
  CommandCompletion,
  InputContext,
  PromptChoice,
  SkillChoice,
  StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";
export { ConversationError, defaultLimits } from "./core/types.ts";
export type {
  ConversationChange,
  ConversationEntry,
  ConversationLimits,
  ConversationOperation,
  ConversationPage,
  ConversationProjectionView,
  ConversationRow,
  ConversationSelection,
  ConversationSource,
  PageLoadProgress,
  TextContent,
  TextPoint,
} from "./core/types.ts";

export { type ConversationLocalizer, formatConversationMessage } from "./localization.ts";
