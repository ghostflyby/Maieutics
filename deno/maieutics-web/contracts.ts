import type { ConversationHost, ConversationViewState } from "../maieutics-ui/mod.ts";
import type {
  EventFrame,
  ModelIdentity,
  QueueState,
  SessionInfo,
  UsageSummary,
} from "../shared/frontendProtocol.ts";
import type { SubagentSnapshotView } from "../maieutics-vscode/turnView.ts";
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
  tools: readonly { id: string; name: string; status: string; detail: string }[];
}
export interface RunDetailsModel extends RunSummary {
  disabled?: boolean;
  onCancelChild?(runId: string): void;
}
export interface SessionView {
  info: SessionInfo;
  view?: ConversationViewState;
  host: ConversationHost;
  connection: "connecting" | "connected" | "offline";
  run: RunSummary;
  requests: readonly RequestItem[];
  queue?: QueueState;
  artifacts: readonly Artifact[];
  pendingAdmission: boolean;
  admissionUnknown: boolean;
  error?: string;
  notice?: string;
  uploading: number;
  profileId?: string;
  overrideProfileId?: string;
  interaction: { humanRequests: boolean; imageOutput: boolean };
}
export const runLabels: Record<RunState, string> = {
  idle: "空闲",
  running: "运行中",
  waiting: "等待你回答",
  stopping: "停止中…",
  completed: "已完成",
  cancelled: "已取消",
  failed: "运行失败",
  unknown: "状态待确认",
};
export interface SessionListModel {
  openSessionIds?: readonly string[];
  sessions: readonly (SessionInfo & { state?: RunState })[];
  selected?: string;
  onSelect(id: string): void;
  onCreate(): void;
  onSnapshot(): void;
  onSettings(): void;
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
}
export interface ConnectionModel {
  state: SessionView["connection"];
  error?: string;
  onReconnect(): void;
}
export interface RequestModel {
  request: RequestItem;
  busy?: boolean;
  error?: string;
  onAnswer(action: string, value: string): void;
}
export interface RequestListModel {
  requests: readonly RequestItem[];
  busy: ReadonlySet<string>;
  errors: ReadonlyMap<string, string>;
  onAnswer(request: RequestItem, action: string, value: string): void;
}
export interface QueueModel {
  recoveries?: readonly {
    itemId: string;
    input: import("../shared/frontendInput.ts").StructuredInput;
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
  error?: string;
}
export interface AppearanceModel {
  locale?: string;
  motion?: string;
  onLocale?(locale: string): void;
  onMotion?(motion: string): void;
  theme: string;
  onTheme(theme: string): void;
}
export interface SettingsModel {
  interaction: SessionView["interaction"];
  disabled?: boolean;
  profileId?: string;
  overrideProfileId?: string;
  typedProfile?: boolean;
  profiles: readonly { id: string; model: string; provider: string }[];
  onChange(value: Partial<SessionView["interaction"]>): void;
  onProfile(id: string | null): void;
}
