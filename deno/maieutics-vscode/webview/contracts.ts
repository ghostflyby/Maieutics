import type {
  ComposerActions,
  ConversationHost,
  ConversationViewState,
} from "../../maieutics-ui/mod.ts";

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
}
