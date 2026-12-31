import type { ToolPresentation } from "./frontendConversation.ts";
export type {
  ToolComponentRef,
  ToolPresentation,
  ToolPresentationBadge,
  ToolPresentationBlock,
} from "./frontendConversation.ts";

/** Display kinds understood by the initial passive conversation host. */
export type EntryKind =
  | "input"
  | "message"
  | "tool"
  | "reasoning-summary"
  | "display"
  | "child-run"
  | "continuation"
  | "diagnostic"
  | "unavailable";

/** An immutable catalog entry. Ordinals are navigation coordinates, never view identities. */
export interface ConversationEntry {
  readonly id: string;
  readonly ordinal: number;
  readonly interactionId: string;
  readonly kind: EntryKind;
  readonly contentRevision: string;
  readonly preview: string;
  readonly state: "open" | "sealed";
  readonly statusKey?: string;
  readonly truncated?: boolean;
  readonly fetch?: import("./frontendConversation.ts").FetchDiagnostics;
  readonly presentation?: ToolPresentation;
  readonly branch?: import("./frontendConversation.ts").BranchTarget;
  /** The settled turn's usage, when the server attached it to this row. */
  readonly usage?: import("./frontendProtocol.ts").UsageSummary;
}

/** Exact content reads must reject unavailable revisions rather than substituting unrelated text;
 * an append-only live block may answer with its newer revision. */
export interface TextContent {
  readonly entryId: string;
  readonly revision: string;
  readonly text: string;
  /** Host-selected presentation data. The core never interprets or executes it. */
  readonly presentation?: { readonly version: 1; readonly kind: string; readonly value?: unknown };
}

/** A host-owned surface survives revisions, and is released with its virtual row. */
export interface ConversationBlockSurface {
  render(entry: ConversationEntry, content: TextContent, signal: AbortSignal): Promise<void>;
  dispose(): void;
}

/** Host translation service. Message sources live in locales/en.json. */
export type ConversationLocalizer = (
  message: string,
  ...args: readonly (string | number)[]
) => string;
