import type { ConversationHost, ConversationViewState } from "../maieutics-ui/mod.ts";
import type {
  ChatGptAccount,
  ChatGptLoginStart,
  EndpointProbe,
  EventFrame,
  ModelIdentity,
  PlanState,
  QueueState,
  SessionInfo,
  UsageSummary,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { SubagentSnapshotView } from "../maieutics-frontend/turnView.ts";
import type {
  TaskListEntry,
  TaskSnapshot,
  TerminalFrame,
  TerminalInfo,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { BrowserMessage, MessageKey } from "./localize.ts";
export type { QueueState, SessionInfo };
export type RunState =
  | "idle"
  | "running"
  | "waiting"
  | "stopping"
  | "completed"
  | "cancelled"
  | "failed"
  | "unknown";
export interface RequestItem extends Omit<EventFrame, "type" | "requests"> {
  requestId: string;
}
export interface Artifact {
  sha256: string;
  size: number;
  mediaType: string;
  name: string;
}
export interface RunSummary {
  state: RunState;
  runId?: string;
  model?: ModelIdentity;
  usage?: UsageSummary;
  message?: string;
  children?: readonly (SubagentSnapshotView & { runId: string })[];
  tools: readonly {
    id: string;
    name: string;
    status: string;
    detail: string;
    detailTruncated?: boolean;
  }[];
}
export interface TerminalViewState {
  id: string;
  frame?: TerminalFrame;
  scrollback?: readonly string[];
  error?: BrowserMessage;
  busy: boolean;
}
export interface TerminalPlaneModel {
  terminals: readonly TerminalInfo[];
  selectedId?: string;
  terminal?: TerminalViewState;
  disabled?: boolean;
  onRefresh(): void;
  onOpen(id: string): void;
  onInput(text: string): void;
  onInterrupt(): void;
  onClose(): void;
  onEnd?(id: string): void;
  onLoadScrollback?(): void;
}
export interface RunDetailsModel extends RunSummary {
  disabled?: boolean;
  onCancelChild?(runId: string): void;
}
export interface SessionView {
  info: SessionInfo;
  view?: ConversationViewState;
  host: ConversationHost;
  blockCommitSequence: number;
  connection: "connecting" | "connected" | "offline";
  run: RunSummary;
  requests: readonly RequestItem[];
  queue?: QueueState;
  artifacts: readonly Artifact[];
  pendingAdmission: boolean;
  admissionUnknown: boolean;
  error?: BrowserMessage;
  notice?: BrowserMessage;
  uploading: number;
  profileId?: string;
  overrideProfileId?: string;
  interaction: { humanRequests: boolean; imageOutput: boolean };
  tasks: readonly TaskListEntry[];
  taskDetail?: TaskSnapshot;
  taskSelectedUri?: string;
  tasksBusy: boolean;
  tasksError?: BrowserMessage;
  terminals: readonly TerminalInfo[];
  terminal?: TerminalViewState;
}
export const runLabels: Record<RunState, MessageKey> = {
  idle: "runIdle",
  running: "runRunning",
  waiting: "runWaiting",
  stopping: "stoppingRun",
  completed: "runCompleted",
  cancelled: "runCancelled",
  failed: "runFailed",
  unknown: "runUnknown",
};
export interface SessionListModel {
  openSessionIds?: readonly string[];
  sessions: readonly (SessionInfo & { state?: RunState })[];
  selected?: string;
  onSelect(id: string): void;
  onCreate(): void;
  onSnapshot(): void;
  onSettings(): void;
  onRename?(id: string): void;
  onCopyId?(id: string): void;
  onPin?(id: string, pinned: boolean): void;
  onArchive?(id: string, archived: boolean): void;
  onDelete?(id: string): void;
  /** Whether the list currently includes archived sessions. */
  showArchived?: boolean;
  onToggleArchived?(): void;
  busy?: boolean;
}
export interface RunControlsModel {
  run: RunSummary;
  disabled?: boolean;
  onStop(): void;
}
export interface HeaderModel extends RunControlsModel {
  title: string;
  readonly?: boolean;
  onRename(): void;
  onDetails(): void;
  /** Estimated context-window usage, already formatted by the application model. */
  contextText?: string;
  contextTitle?: string;
  /** Session-total token, cache, and estimated-cost usage, already formatted. */
  usageText?: string;
  usageTitle?: string;
  /** The model's current checklist, pinned in the header while a run progresses. */
  plan?: PlanState;
}
export interface ConnectionModel {
  state: SessionView["connection"];
  error?: BrowserMessage;
  onReconnect(): void;
}
export interface RequestModel {
  request: RequestItem;
  busy?: boolean;
  error?: BrowserMessage;
  onAnswer(action: string, value: string): void;
}
export interface RequestListModel {
  requests: readonly RequestItem[];
  busy: ReadonlySet<string>;
  errors: ReadonlyMap<string, BrowserMessage>;
  onAnswer(request: RequestItem, action: string, value: string): void;
}
export interface QueueModel {
  recoveries?: readonly {
    itemId: string;
    input: import("../maieutics-frontend/frontendInput.ts").StructuredInput;
  }[];
  onRestore?(id: string): void;
  onDismiss?(id: string): void;
  queue?: QueueState;
  disabled?: boolean;
  onRemove(id: string): void;
  onClear(): void;
}
export interface ArtifactListModel {
  artifacts: readonly Artifact[];
  onSelect(artifact: Artifact): void;
}
export interface ArtifactPreviewModel {
  artifact?: Artifact;
  url?: string;
  busy?: boolean;
  error?: BrowserMessage;
}
export interface AppearanceModel {
  locale?: string;
  motion?: string;
  onLocale?(locale: string): void;
  onMotion?(motion: string): void;
  theme: string;
  onTheme(theme: string): void;
}
export interface ChatGptAuthModel {
  disabled?: boolean;
  busy: boolean;
  storageBackend?: string;
  isNativeProtected?: boolean;
  accounts: readonly ChatGptAccount[];
  activeFlow?: ChatGptLoginStart;
  notice?: BrowserMessage;
  error?: BrowserMessage;
  onStartLogin(mode: "pkce" | "device", account?: string): void;
  onCancelLogin(flowId: string): void;
  onSubmitCallback(flowId: string, callbackUrl: string): void;
  onLogout(account: string): void;
  onRefresh(): void;
}
export interface SettingsModel {
  interaction: SessionView["interaction"];
  disabled?: boolean;
  profileId?: string;
  overrideProfileId?: string;
  typedProfile?: boolean;
  profiles: readonly { id: string; model: string; provider: string }[];
  sources?: readonly string[];
  discoveryNotice?: string;
  probes?: readonly EndpointProbe[];
  onChange(value: Partial<SessionView["interaction"]>): void;
  onProfile(id: string | null): void;
  onDiscover?(sourceId: string): void;
  onProbe?(sourceId: string, model?: string): void;
  onRefreshProbes?(): void;
  onClearProbes?(): void;
}
