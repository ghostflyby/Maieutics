/** Standalone conversation component and framework-neutral runtime. Importing opens no I/O. */
export { ConversationView } from "./vue/conversation.ts";
export { ConversationHistory } from "./vue/history.ts";
export { ConversationComposer } from "./vue/composer.ts";
export { ConversationContextPicker } from "./vue/contextPicker.ts";
export type {
  ComposerActions,
  ConversationAnchorRestoration,
  ConversationBlockSurface,
  ConversationHost,
  ConversationSubmission,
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
export { ConversationRuntime, ConversationViewState } from "./core/runtime.ts";
export { ConversationDraft, QueueDraftRecovery, snapshotFromInput } from "./core/draft.ts";
export type { DraftItem, DraftSnapshot } from "./core/draft.ts";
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
