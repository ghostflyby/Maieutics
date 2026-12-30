import type {
  ComposerActions,
  ConversationFindRequest,
  ConversationHost,
  ConversationViewState,
  PromptChoice,
} from "../../maieutics-ui/mod.ts";
import type {
  ComposerPickerChoices,
  PendingInputAnswer,
  PendingInputDraft,
  PendingInputItem,
  QueuePopoverAction,
  QueuePopoverState,
} from "../actorProtocol.ts";

export interface ConversationLabels {
  actions: string;
  stop: string;
  queue: string;
  pendingInput: string;
}

export interface ConversationAppState {
  sessionId: string;
  readonly: boolean;
  status: string;
  notice: string;
  running: boolean;
  activeRunId?: string;
  sending: boolean;
  admissionUnknown: boolean;
  historyEnabled: boolean;
  managementEnabled: boolean;
  pickerDismissSequence: number;
  profileVisible: boolean;
  profileText: string;
  context?: import("../../maieutics-frontend/frontendProtocol.ts").ContextUsage;
  /** Session-total token, cache, and estimated-cost usage. */
  usage?: import("../../maieutics-frontend/frontendProtocol.ts").UsageSummary;
  /** The model's current checklist, pinned in the toolbar while a run progresses. */
  plan?: import("../../maieutics-frontend/frontendProtocol.ts").PlanState;
  view?: ConversationViewState;
  host?: ConversationHost;
  composerActions?: ComposerActions;
  findRequest?: ConversationFindRequest;
  blockCommitSequence?: number;
}

export interface ConversationPickerActions {
  profileOptions(signal: AbortSignal): Promise<ComposerPickerChoices>;
  selectProfile(operationId: string, token: string, signal: AbortSignal): Promise<void>;
  contextOptions(signal: AbortSignal): Promise<ComposerPickerChoices>;
  selectContext(
    operationId: string,
    token: string,
    signal: AbortSignal,
  ): Promise<PromptChoice | undefined | void>;
  submitPromptContext?(
    prompt: PromptChoice,
    arguments_: Readonly<Record<string, string>>,
    signal: AbortSignal,
  ): Promise<boolean>;
  queueState?(signal: AbortSignal): Promise<QueuePopoverState>;
  queueAction?(action: QueuePopoverAction, signal: AbortSignal): Promise<boolean>;
  pendingInputs?(signal: AbortSignal): Promise<readonly PendingInputItem[]>;
  savePendingInputDraft?(
    requestId: string,
    draft: PendingInputDraft,
    signal: AbortSignal,
  ): Promise<void>;
  answerPendingInput?(
    requestId: string,
    answer: PendingInputAnswer,
    signal: AbortSignal,
  ): Promise<void>;
}
