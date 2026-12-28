export interface ToolPresentationBadge {
  readonly label: string;
  readonly tone: "neutral" | "info" | "success" | "warning" | "error";
}
export type ToolPresentationBlock =
  | { readonly kind: "markdown"; readonly text: string }
  | {
    readonly kind: "keyValue";
    readonly items: readonly { readonly key: string; readonly value: string }[];
  }
  | {
    readonly kind: "table";
    readonly columns: readonly string[];
    readonly rows: readonly (readonly string[])[];
    readonly truncated?: boolean;
  }
  | {
    readonly kind: "diff";
    readonly path: string;
    readonly unified: string;
    readonly truncated?: boolean;
  }
  | {
    readonly kind: "code";
    readonly language?: string;
    readonly code: string;
    readonly truncated?: boolean;
  };
export interface ToolComponentRef {
  readonly presenter: string;
  readonly props: Readonly<Record<string, unknown>>;
  readonly commId?: string;
}
export interface ToolPresentation {
  readonly version: 1;
  readonly summary?: string;
  readonly badge?: ToolPresentationBadge;
  readonly blocks?: readonly ToolPresentationBlock[];
  readonly displayBundle?: Readonly<Record<string, unknown>>;
  readonly display?: Readonly<Record<string, unknown>>;
  readonly component?: ToolComponentRef;
  readonly pluginId?: string;
  readonly maxHeightPx?: number;
}
/** Conversation projection wire v1. This contract contains no Vue or VS Code objects. */
export interface ViewEntry {
  id: string;
  ordinal: number;
  interactionId: string;
  kind:
    | "input"
    | "message"
    | "tool"
    | "reasoning-summary"
    | "child-run"
    | "continuation"
    | "display"
    | "diagnostic"
    | "unavailable";
  contentRevision: string;
  preview: string;
  state: "open" | "sealed";
  /** A typed status/placeholder key the host localizes; the projection carries no display language. */
  statusKey?: string;
  /** The executable bounded this block's text; hosts append a localized notice. */
  truncated?: boolean;
  branch?: BranchTarget;
  /** The completed turn's usage, attached once the run settles. */
  usage?: import("./frontendProtocol.ts").UsageSummary;
  fetch?: FetchDiagnostics;
  /** Optional inline tool presenter snapshot carried on tool rows. */
  presentation?: ToolPresentation;
}

export interface FetchDiagnostics {
  contentType: string;
  truncated: boolean;
  bodyTruncated: boolean;
  contentTruncated: boolean;
}
export interface ViewPage {
  sessionId: string;
  epoch: string;
  revision: string;
  total: number;
  entries: ViewEntry[];
}
/** One wire operation: a full metadata replacement or a contiguous append to an open block.
 * The executable never emits `remove`, so it is absent from this contract. */
export type ViewOperation =
  | { type: "upsert"; entry: ViewEntry }
  | { type: "append"; id: string; baseRevision: string; revision: string; text: string };

export interface ViewChange {
  epoch: string;
  baseRevision: string;
  revision: string;
  total: number;
  operations: ViewOperation[];
}
export interface ViewContent {
  entryId: string;
  revision: string;
  text: string;
  presentation?: { version: 1; kind: string; value?: unknown };
}
export type ViewFrame =
  | { type: "view.snapshot"; page: ViewPage; activeRunId?: string }
  | { type: "view.change"; change: ViewChange; activeRunId?: string };

export interface BranchSibling {
  sessionId: string;
  title?: string;
  current: boolean;
}

export interface BranchNavigation {
  /** The addressed session's one-based position among the siblings. */
  position: number;
  total: number;
  options: BranchSibling[];
}

export interface BranchTarget {
  runId: string;
  keepCount: number;
  hasAuthoredInput: boolean;
  /** The turn was committed as interrupted; its partial content is canonical history. */
  truncated?: boolean;
  /** The turn is the latest interrupted turn, so a continuation can append to it. */
  canContinue?: boolean;
  navigation?: BranchNavigation;
}
export interface CommittedInput {
  target: BranchTarget;
  input?: import("./frontendInput.ts").StructuredInput;
}

export interface HistoryLocation {
  available: boolean;
  epoch?: string;
  entryId?: string;
  ordinal?: number;
  revision?: string;
  query?: string;
  occurrence?: number;
  occurrenceCount?: number;
}
export interface HistoryHit {
  runId: string;
  messageIndex: number;
  role: string;
  excerpt: string;
  query: string;
  occurrence: number;
  occurrenceCount: number;
}
export interface HistorySearchPage {
  coverage: "durable" | "retained";
  hits: HistoryHit[];
  cursor?: string;
  incomplete?: boolean;
}
export interface HistoryPage {
  coverage: "durable" | "retained";
  total: number;
  offset: number;
  turns: import("./frontendProtocol.ts").TranscriptTurn[];
  cursor?: string;
}
