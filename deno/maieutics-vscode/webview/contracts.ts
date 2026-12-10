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
  /** The model's current checklist, pinned in the toolbar while a run progresses. */
  plan?: import("../../maieutics-frontend/frontendProtocol.ts").PlanState;
  view?: ConversationViewState;
  host?: ConversationHost;
  composerActions?: ComposerActions;
}
