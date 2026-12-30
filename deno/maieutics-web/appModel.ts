import type {
  ApiManagementHost,
  ComposerActions as ComposerActionCallbacks,
  ConversationFindRequest,
  ConversationHost,
  ConversationLocalizer,
  ConversationSubmission,
  ConversationViewState,
  InputContext,
  PromptChoice,
  SkillChoice,
} from "../maieutics-ui/mod.ts";
import type { HistoryHit, HistorySearchPage } from "../maieutics-frontend/frontendConversation.ts";
import type { WorkspaceInfo } from "../maieutics-frontend/frontendProtocol.ts";
import type { ManagementRequest } from "../maieutics-frontend/frontendManagement.ts";
import type {
  AppearanceModel,
  ArtifactListModel,
  ArtifactPreviewModel,
  ChatGptAuthModel,
  ConnectionModel,
  HeaderModel,
  QueueModel,
  RequestListModel,
  RunDetailsModel,
  SessionListModel,
  SettingsModel,
  TerminalPlaneModel,
} from "./contracts.ts";
import type { TaskPlaneModel } from "../maieutics-ui/mod.ts";
import type { BrowserMessage, Localizer } from "./localize.ts";

export interface BrowserSnapshotView {
  readonly view: ConversationViewState;
  readonly host: ConversationHost;
  readonly name: string;
  readonly fileUrl: string;
}

export interface BrowserOfflineSnapshotModel {
  readonly kind: "offline-snapshot";
  readonly localize: Localizer;
  readonly localizeShared: ConversationLocalizer;
  readonly snapshot?: BrowserSnapshotView;
  readonly active: boolean;
  readonly onReturnToAuthorization: () => void;
  readonly onChooseSnapshot: () => void;
}

export interface BrowserAuthorizationModel {
  readonly kind: "authorization";
  readonly localize: Localizer;
  readonly busy: boolean;
  readonly error?: BrowserMessage;
  readonly onDiscovery: () => void;
  readonly onSnapshot: () => void;
}

export interface BrowserBranchDialogModel {
  readonly hasAuthoredInput: boolean;
  readonly disabled: boolean;
  readonly canReviewFiles: boolean;
  readonly profiles: readonly { id: string; model: string; provider: string }[];
  readonly onBranchAfter: () => void;
  readonly onEditInNewBranch: () => void;
  readonly onTryModel: (id: string) => void;
  readonly onReviewFiles: () => void;
  readonly onClose: () => void;
}

export interface BrowserHistoryDialogModel {
  readonly query: string;
  readonly start: string;
  readonly count: string;
  readonly busy: boolean;
  readonly results?: HistorySearchPage;
  readonly notice?: BrowserMessage;
  readonly onQuery: (value: string) => void;
  readonly onStart: (value: string) => void;
  readonly onCount: (value: string) => void;
  readonly onSearch: (cursor?: string) => void;
  readonly onReveal: (hit: HistoryHit) => void;
  readonly onDownload: () => void;
  readonly onClose: () => void;
}

export interface BrowserFileReviewDialogModel {
  readonly sessionId: string;
  readonly runId?: string;
  readonly request: ManagementRequest;
  readonly onFork?: (id: string) => void;
  readonly onClose: () => void;
}

export interface BrowserContextPickerModel {
  readonly skills: readonly SkillChoice[];
  readonly prompts: readonly PromptChoice[];
  readonly initialPrompt?: PromptChoice;
  readonly onSelect: (context: InputContext) => void;
  readonly onFile: () => void;
  readonly onClose: () => void;
}

export interface BrowserComposerSectionModel {
  readonly view: ConversationViewState;
  readonly actions: ComposerActionCallbacks;
  readonly disabled: boolean;
  readonly submitLabel: string;
  readonly onSubmit: (submission: ConversationSubmission) => void;
  readonly composerActions: {
    readonly queueCount: number;
    readonly onQueue: () => void;
  };
  readonly modelProfile?: {
    readonly profileId?: string;
    readonly overrideProfileId?: string;
    readonly typedProfile: boolean;
    readonly profiles: readonly { id: string; model: string; provider: string }[];
    readonly disabled: boolean;
    readonly onProfile: (id: string | null) => void;
  };
  readonly stopRun?: {
    readonly disabled: boolean;
    readonly onStop: () => void;
  };
  readonly onAllowNewBranch?: () => void;
  readonly onRestoreSavedDraft?: () => void;
  readonly branchDialog?: BrowserBranchDialogModel;
  readonly historyDialog?: BrowserHistoryDialogModel;
  readonly fileReviewDialog?: BrowserFileReviewDialogModel;
  readonly contextPicker?: BrowserContextPickerModel;
}

export type InspectorTab = "run" | "queue" | "artifacts" | "tasks" | "terminals" | "memory";

export interface BrowserMemoryInspectorModel {
  readonly sessionId: string;
  readonly request: ManagementRequest;
}

export interface BrowserInspectorSectionModel {
  readonly tab: InspectorTab;
  readonly modal: boolean;
  readonly runDetails: RunDetailsModel;
  readonly queueModel: QueueModel;
  readonly artifactList: ArtifactListModel;
  readonly artifactPreview: ArtifactPreviewModel;
  readonly tasks: TaskPlaneModel;
  readonly memory?: BrowserMemoryInspectorModel;
  readonly terminalPlane: TerminalPlaneModel;
  readonly terminalAvailable: boolean;
  readonly onSelectTab: (tab: InspectorTab) => void;
  readonly onClose: () => void;
}

export interface BrowserConnectedShellModel {
  readonly kind: "shell";
  readonly localize: Localizer;
  readonly localizeShared: ConversationLocalizer;
  readonly page: "conversation" | "settings" | "snapshot";
  readonly disabled: boolean;
  readonly inert: boolean;
  readonly navigationOpen: boolean;
  readonly sidebarCollapsed: boolean;
  readonly inspectorOpen: boolean;
  readonly sidebar: {
    readonly workspace: string;
    readonly workspacePicker?: {
      readonly workspaces: readonly WorkspaceInfo[];
      readonly selectedRoot?: string;
      readonly onSelect: (rootPath: string | undefined) => void;
      readonly onCreateManaged: (name?: string) => void;
      readonly onOpenPath: (rootPath: string) => void;
    };
    readonly filter: string;
    readonly modal: boolean;
    readonly inert: boolean;
    readonly sessionList: SessionListModel;
    readonly onFilter: (value: string) => void;
    readonly onClose: () => void;
  };
  readonly header: HeaderModel;
  readonly headerShowStop: boolean;
  readonly onToggleNavigation: () => void;
  readonly onToggleSidebar: () => void;
  readonly onOpenFind?: () => void;
  readonly onOpenHistory?: () => void;
  readonly onOpenFileReview?: () => void;
  readonly connectionNotice?: ConnectionModel;
  readonly noticeText?: string;
  readonly onAllowUncertainSubmission?: () => void;
  readonly appearance: AppearanceModel;
  readonly apiManagement?: {
    readonly host: ApiManagementHost;
    readonly initialTab: "chatgpt" | "providers" | "profiles";
  };
  readonly chatGptAuth?: ChatGptAuthModel;
  readonly chatGptOnboarding?: {
    readonly busy: boolean;
    readonly onSignIn: () => void;
    readonly onConfigureApi: () => void;
    readonly onOpenSettings: () => void;
  };
  readonly sessionSettings?: SettingsModel;
  readonly connectionInfo: {
    readonly workspace: string;
    readonly origin: string;
  };
  readonly management?: {
    readonly sessionId: string;
    readonly request: ManagementRequest;
    readonly fetchLease?: (path: string, signal: AbortSignal) => Promise<Response>;
  };
  readonly pluginNotice?: {
    readonly count: number;
    readonly names: readonly string[];
    readonly onReview: () => void;
    readonly onDismiss: () => void;
  };
  readonly onReturnToConversation?: () => void;
  readonly activeSnapshot?: BrowserSnapshotView;
  readonly emptySnapshotMessage: string;
  readonly onChooseSnapshot: () => void;
  readonly conversationHistory?: {
    readonly view: ConversationViewState;
    readonly host: ConversationHost;
    readonly findBlocked?: boolean;
    readonly findRequest?: ConversationFindRequest;
    readonly blockCommitSequence?: number;
  };
  readonly pendingRequests?: RequestListModel;
  readonly composer?: BrowserComposerSectionModel;
  readonly inspector?: BrowserInspectorSectionModel;
}

export type BrowserAppModel =
  | BrowserOfflineSnapshotModel
  | BrowserAuthorizationModel
  | BrowserConnectedShellModel;
