import type {
  ComposerActions,
  ConversationHost,
  ConversationViewState,
} from "../../maieutics-ui/mod.ts";

export interface ConversationLabels {
  actions: string;
  reload: string;
  stop: string;
  queue: string;
  pendingInput: string;
}

export interface ConversationAppState {
  readonly: boolean;
  status: string;
  notice: string;
  running: boolean;
  sending: boolean;
  admissionUnknown: boolean;
  historyEnabled: boolean;
  managementEnabled: boolean;
  profileVisible: boolean;
  profileText: string;
  contextText: string;
  /** Session-total token, cache, and estimated-cost usage. */
  usageText: string;
  view?: ConversationViewState;
  host?: ConversationHost;
  composerActions?: ComposerActions;
}
