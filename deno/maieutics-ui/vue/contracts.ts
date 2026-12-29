import type { ConversationEntry, TextContent } from "../core/types.ts";
import type {
  HistoryHit,
  HistoryLocation,
  HistorySearchPage,
} from "../../maieutics-frontend/frontendConversation.ts";
import type {
  CommandCompletion,
  InputContext,
  PromptChoice,
} from "../../maieutics-frontend/frontendInput.ts";
import type { ComposerContextCatalog } from "../core/completion.ts";
import type { IconName } from "./icons.ts";

/** A host-owned surface survives revisions, and is released with its virtual row. */
export interface ConversationBlockSurface {
  render(entry: ConversationEntry, content: TextContent, signal: AbortSignal): Promise<void>;
  dispose(): void;
}

/** Browser-only host capabilities. Credentials and native handles stay outside the component. */
export interface ConversationHost {
  writeText(text: string): Promise<void>;
  openBranchActions?(
    target: import("../../maieutics-frontend/frontendConversation.ts").BranchTarget,
  ): void;
  /** Opens (and resumes host-side) one sibling branch at the same fork point. */
  switchBranch?(sessionId: string): void;
  /** Appends a continuation turn after the interrupted run. */
  continueTurn?(runId: string): void;
  mountBlock?(element: HTMLElement): ConversationBlockSurface;
  /** Mounts one sandboxed interactive presenter component in a caller-provided mount root. */
  mountPresenterComponent?(
    element: HTMLElement,
    component: {
      readonly presenter: string;
      readonly pluginId?: string;
      readonly commId?: string;
      readonly props: Readonly<Record<string, unknown>>;
    },
    signal: AbortSignal,
  ): Promise<(() => void) | void> | (() => void) | void;
  /** Committed-history find support; hosts without it do not expose the find surface. */
  find?: {
    search(
      query: string,
      cursor: string | undefined,
      signal: AbortSignal,
    ): Promise<HistorySearchPage>;
    locate(hit: HistoryHit, signal: AbortSignal): Promise<HistoryLocation>;
    state?(value: { open: boolean; blocked: boolean }): void;
    hostShortcuts?: boolean;
    highlightStylesheetUrl?: string;
  };
}
/** The draft snapshot remains provisional until the host confirms acceptance. */
export interface ConversationSubmission {
  readonly viewId: string;
  readonly text: string;
  readonly revision: number;
  readonly context?: readonly InputContext[];
}

/** Host-visible availability and focus of one composer instance. */
export interface ComposerState {
  readonly focused: boolean;
  readonly composing: boolean;
  readonly canSubmit: boolean;
  readonly canPreview: boolean;
  readonly canAddContext: boolean;
  readonly hasDraft: boolean;
  readonly hasAttachments: boolean;
}

/** Explicit host actions; components receive no credentials or native file paths. */
export interface ComposerActions {
  pluginViews?: import("../../maieutics-frontend/frontendProtocol.ts").PluginViews;
  pickContext?(anchor?: HTMLElement): Promise<boolean | void>;
  complete?(text: string, cursor: number, signal: AbortSignal): Promise<CommandCompletion>;
  loadContextCatalog?(signal: AbortSignal): Promise<ComposerContextCatalog>;
  selectPrompt?(prompt: PromptChoice): Promise<boolean | void>;
  uploadFiles?(files: readonly File[]): Promise<void>;
  dropUris?(uris: readonly string[]): Promise<void>;
  renderPreview?(text: string, element: HTMLElement, signal: AbortSignal): Promise<void> | void;
  stateChanged?(state: ComposerState): void;
}

/** A projection or gesture correction applied its scroll write; unloaded anchors have no entry ID yet. */
export interface ConversationAnchorRestoration {
  readonly reason: "projection" | "gesture";
  readonly ordinal: number;
  readonly entryId?: string;
  readonly offset: number;
}

/** Host-routed find commands preserve active-panel and keyboard-binding ownership. */
export interface ConversationFindRequest {
  readonly sequence: number;
  readonly kind: "open" | "next" | "previous" | "close";
}

export type UiButtonVariant = "default" | "primary" | "ghost" | "danger" | "composer";

export interface ActionMenuItem {
  readonly id: string;
  readonly label: string;
  readonly icon?: IconName;
  readonly disabled?: boolean;
}

export type StatusTone = "neutral" | "active" | "success" | "warning" | "error";

export interface SessionExplorerItem {
  readonly id: string;
  readonly title: string;
  readonly subtitle: string;
  readonly tooltip?: string;
  readonly active?: boolean;
  readonly busy?: boolean;
  readonly state?: string;
  readonly branch?: boolean;
  readonly depth?: number;
  readonly pinned?: boolean;
  readonly archived?: boolean;
  readonly workspaceId?: string;
  readonly context?: string;
}

export interface SessionExplorerGroup {
  readonly key: string;
  readonly label?: string;
  readonly description?: string;
  readonly icon?: IconName;
  readonly tooltip?: string;
  readonly count?: number;
  readonly collapsible?: boolean;
  readonly defaultExpanded?: boolean;
  readonly current?: boolean;
  readonly items: readonly SessionExplorerItem[];
}

/** The session task plane as a passive list plus one bounded detail read. */
export interface TaskPlaneModel {
  readonly entries: readonly import("../../maieutics-frontend/frontendProtocol.ts").TaskListEntry[];
  readonly busy: boolean;
  readonly error?: string;
  readonly detail?: import("../../maieutics-frontend/frontendProtocol.ts").TaskSnapshot;
  readonly selectedUri?: string;
  readonly disabled?: boolean;
  onRefresh(): void;
  onSelect(
    entry: import("../../maieutics-frontend/frontendProtocol.ts").TaskListEntry,
  ): void;
  onCancel(
    entry: import("../../maieutics-frontend/frontendProtocol.ts").TaskListEntry,
  ): void;
  onCloseDetail(): void;
}
