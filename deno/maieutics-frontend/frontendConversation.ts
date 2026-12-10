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
    | "display"
    | "diagnostic"
    | "unavailable";
  contentRevision: string;
  preview: string;
  state: "open" | "sealed";
  branch?: BranchTarget;
  /** The completed turn's usage, attached once the run settles. */
  usage?: import("./frontendProtocol.ts").UsageSummary;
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

export interface BranchTarget {
  runId: string;
  keepCount: number;
  hasAuthoredInput: boolean;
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
}
export interface HistoryHit {
  runId: string;
  messageIndex: number;
  role: string;
  excerpt: string;
}
export interface HistorySearchPage {
  coverage: "durable" | "retained";
  hits: HistoryHit[];
  cursor?: string;
}
export interface HistoryPage {
  coverage: "durable" | "retained";
  total: number;
  offset: number;
  turns: import("./frontendProtocol.ts").TranscriptTurn[];
  cursor?: string;
}
