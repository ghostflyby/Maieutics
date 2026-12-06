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
}
export interface ViewPage {
  sessionId: string;
  epoch: string;
  revision: string;
  total: number;
  entries: ViewEntry[];
}
export interface ViewChange {
  epoch: string;
  baseRevision: string;
  revision: string;
  total: number;
  operations: { type: "upsert"; entry: ViewEntry }[];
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
