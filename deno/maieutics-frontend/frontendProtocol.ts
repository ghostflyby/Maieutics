import {
  PresentationError,
  type RenderDiagnostic,
} from "../maieutics-output-client/renderProtocol.ts";
import type { PromptChoice } from "./frontendInput.ts";
export { readRenderDiagnostics } from "../maieutics-output-client/renderProtocol.ts";
export type { RenderDiagnostic } from "../maieutics-output-client/renderProtocol.ts";
/**
 * Frontend protocol v1 wire types shared by the Maieutics frontend hosts
 * (docs/contracts/web-frontend-protocol.md). Frames are a flat versioned record: only
 * the fields named by `type` are populated and absent fields are omitted.
 * Unknown fields on received frames are tolerated.
 */

export const ProtocolVersion = 1;

export interface Capabilities {
  sessionProfile?: { version: number };
  history?: { version: number };
  management?: { version: number; checkpointFork?: boolean };
  memory?: { version: number };
  context?: { version: number };
  /** Session-owned terminal list, streaming screen frames, input, interrupt, and resize. */
  terminal?: { version: number; resize?: boolean; close?: boolean; scrollback?: boolean };
  providers?: { version: number };
  structuredInput?: { version: number; maxContextItems: number };
  protocolVersion: number;
  serverVersion: string;
  session: SessionInfo;
  /** Bound workspace root of the foreground session when already resolved; absent when unbound. */
  workspaceRoot?: string;
  /** Default managed workspaces prefix (`<DataRoot>/workspaces`). */
  workspacesRoot?: string;
  /** Multi-workspace management endpoints (`/v1/workspaces`). */
  workspaces?: { version: number };
  comm?: { version: number; maxMessageBytes: number };
  ui?: { version: number; formVersion: number };
  /** The server keeps multiple sessions live and serves every session-addressed
   * route directly; absent means the legacy single-active-server semantics. */
  multiSession?: boolean;
  /** Executable-owned paged conversation projection with an atomic socket snapshot. */
  conversationView?: { version: number };
  inputRequests?: { version: number };
  outputMedia?: { version: number; media: string[] };
  /** Input media the executable can ingest; a model still declares its own input capability. */
  inputMedia?: { version: number; media: string[] };
  /** Optional stateless, kernel-side passive Markdown SSR. */
  rendering?: {
    version: number;
    templateVersion?: number;
    vueVersion?: number;
    assistantVersion?: number;
    progressiveVersion?: number;
  };
  /** Optional editor workspace ownership on session creation and listing. */
  workspaceOwnership?: { version: number };
}

export interface SessionProfile {
  overrideProfileId: string | null;
  effectiveProfileId: string | null;
  effectiveLabel?: string | null;
}

export interface ContextUsage {
  usedTokens: number;
  capacityTokens?: number;
  ratio?: number;
  retainedTurns: number;
}

export interface HistoryEvent {
  version: number;
  removedTurns: number;
  retainedTurns: number;
  trigger: string;
  context?: ContextUsage;
}

/** One pinned checklist step recorded by the model's plan tool. */
export interface PlanStep {
  step: string;
  status: "pending" | "in_progress" | "completed";
}

/** The session-scoped plan and the revision that orders its updates. */
export interface PlanState {
  revision: number;
  explanation?: string;
  steps: PlanStep[];
}

export interface SessionInfo {
  id: string;
  turns: number;
  persistenceEnabled: boolean;
  /** Configured selection for subsequent turns; run.model identifies the actual acquired model. */
  profileId?: string;
  overrideProfileId?: string;
  effectiveProfileId?: string;
  /** The manual or automatically generated title; absent before naming. */
  title?: string;
  /** Monotonic title revision; lets replay ignore superseded metadata. */
  titleRevision?: number;
  titleMode?: "auto" | "initial" | "manual";
  titleLocked?: boolean;
  titleSource?: "preview" | "derived" | "initial" | "tool" | "manual";
  /** Estimated context-window usage at describe time; absent on older servers. */
  context?: ContextUsage;
  /** Session-total token, cache, and estimated-cost usage across visible turns. */
  usage?: UsageSummary;
  /** The user archived this session; it stays resumable. */
  archived?: boolean;
  /** The user pinned this session to the top of the session list. */
  pinned?: boolean;
  /** The model's current task checklist, absent before it plans. */
  plan?: PlanState;
  /** The editor workspace association recorded at creation, absent when unassociated. */
  workspaceId?: string;
  workspaceLabel?: string;
  /** Canonical filesystem root path of the workspace bound to this session. */
  workspaceRoot?: string;
}

export interface WorkspaceProject {
  name: string;
  path: string;
  state: string;
}

export interface WorkspaceInfo {
  rootPath: string;
  label: string;
  managed: boolean;
  createdAt: string;
  projects: WorkspaceProject[];
}

export interface WorkspaceList {
  managedRoot: string;
  workspaces: WorkspaceInfo[];
}

export interface WorkspaceCreateRequest {
  rootPath?: string;
  name?: string;
  label?: string;
}

export interface StoredSession {
  id: string;
  turns: number;
  createdAt: string;
  lastActivityAt: string;
  /** The manual or automatically generated display title. */
  title?: string;
  /** The first committed user message, truncated for display; absent before the
   * first committed turn. */
  preview?: string;
  /** The workspace root stamped when the session's row was created; absent for
   * rows written before the column existed. */
  workspaceRoot?: string;
  /** The session this one forked from; absent for root sessions. The fork's
   * history is the parent's first `forkPointSeq` turns plus its own. */
  parentSessionId?: string;
  /** How many of the parent's turns the fork keeps as its prefix; absent for
   * root sessions. */
  forkPointSeq?: number;
  /** The user archived this session; it stays resumable. */
  archived?: boolean;
  /** The user pinned this session to the top of the session list. */
  pinned?: boolean;
  /** The editor workspace association recorded at creation, absent when unassociated. */
  workspaceId?: string;
  workspaceLabel?: string;
}

export interface TranscriptMessagePart {
  kind: "text" | "data" | "tool_call" | "tool_result" | "unknown";
  text?: string;
  callId?: string;
  name?: string;
  value?: unknown;
  /** Sanitized post-invoke transform diagnostic metadata on a stored tool result. */
  note?: string;
}

export interface TranscriptMessage {
  role: string;
  parts: TranscriptMessagePart[];
  /** One-based TurnStop continuation attempt when `role` is `continuation`. */
  continuationAttempt?: number;
  /** Configured TurnStop continuation ceiling when `role` is `continuation`. */
  continuationMax?: number;
  /** Sanitized TurnStop continuation reason when `role` is `continuation`. */
  continuationReason?: string;
}

export interface TranscriptTurn {
  runId: string;
  truncated: boolean;
  /** A durable summary turn that replaced older turns in the replayed history. */
  summary?: boolean;
  /** Exact canonical coverage when available for a stored summary. */
  summaryCoverage?: { replacedRunIds: string[]; retainedRunIds: string[] };
  model?: { profileId: string; provider: string; model: string };
  messages: TranscriptMessage[];
  authoredInput?: import("./frontendInput.ts").StructuredInput;
  /** The provider-reported usage this turn accumulated; absent on older servers. */
  usage?: UsageSummary;
}

export interface Transcript {
  sessionId: string;
  version: number;
  turns: TranscriptTurn[];
}

/** Token usage a provider reported for one run, turn, or session. Cache and
 * reasoning counts stay absent when the provider reported none; cached and
 * reasoning tokens are subsets of the input and output counts they refine. */
export interface UsageSummary {
  inputTokens: number;
  outputTokens: number;
  totalTokens?: number;
  /** Input tokens served from a provider prompt cache. */
  cachedInputTokens?: number;
  /** Input tokens the provider wrote to its prompt cache. */
  cacheCreationInputTokens?: number;
  /** Reasoning tokens spent inside the output. */
  reasoningTokens?: number;
  /** Display-only cost estimate in United States dollars; absent when unpriced. */
  estimatedCostUsd?: number;
  /** The model that produced a turn's usage. */
  model?: ModelIdentity;
  /** The models a session total spans. */
  models?: ModelIdentity[];
}

/** The configured model identity that produced a run. */
export interface EndpointProbe {
  endpoint: string;
  model: string;
  probedAt: string;
  responses: boolean;
  chatCompletions: boolean;
  functionCalling: boolean;
  strictSchema: boolean;
  applyPatch: boolean;
  imageInput: boolean;
  reasoning: boolean;
  promptCaching: boolean;
  negative: readonly string[];
  detail?: string | null;
}
export interface ModelIdentity {
  profileId: string;
  provider: string;
  model: string;
}

export interface ChatGptAccount {
  account: string;
  signedIn: boolean;
  needsReauth: boolean;
  accountId?: string | null;
  email?: string | null;
  planType?: string | null;
  expiresAt?: string | null;
  updatedAt: string;
}

export interface ChatGptAccountsResponse {
  storageBackend: string;
  isNativeProtected: boolean;
  accounts: readonly ChatGptAccount[];
}

export interface ChatGptLoginStart {
  flowId: string;
  account: string;
  mode: "pkce" | "device";
  authorizeUrl?: string | null;
  verificationUrl?: string | null;
  userCode?: string | null;
  expiresAt: string;
}

export interface ChatGptLoginFlowStatus {
  flowId: string;
  account: string;
  mode: "pkce" | "device";
  status: "pending" | "completed" | "failed" | "cancelled" | "expired";
  errorCode?: string | null;
  errorDetail?: string | null;
  accountSummary?: ChatGptAccount | null;
  expiresAt: string;
}

export interface DiscoveredModelEntry {
  id: string;
  displayName?: string | null;
  contextWindow?: number | null;
  maxOutputTokens?: number | null;
}

export interface ModelProfileDisplay {
  readonly label: string;
  readonly detail: string;
  readonly inline: string;
}

/** Extracts a clean model label from a raw profile ID when catalog metadata is unavailable. */
export function formatProfileIdFallback(profileId: string): string {
  const trimmed = profileId.trim();
  if (trimmed.startsWith("@")) {
    const slash = trimmed.indexOf("/");
    if (slash > 1 && slash + 1 < trimmed.length) return trimmed.slice(slash + 1);
  }
  return trimmed;
}

/**
 * Formats any selectable model profile with a consistent model-first label across Web UI
 * dropdowns and VS Code QuickPicks, regardless of whether the entry is a synthetic default
 * (e.g. `chatgpt`), an automatic `@source/model` selector, or a custom profile.
 */
export function formatModelProfileDisplay(profile: {
  readonly id: string;
  readonly provider: string;
  readonly model: string;
}): ModelProfileDisplay {
  const model = profile.model.trim() || profile.id.trim();
  const provider = profile.provider.trim();
  const id = profile.id.trim();

  let sourceTag = "";
  let customAlias = "";
  if (id.startsWith("@")) {
    const slash = id.indexOf("/");
    if (slash > 1) sourceTag = id.slice(1, slash);
  } else if (
    id.toLowerCase() === "chatgpt" ||
    id.toLowerCase().startsWith("chatgpt-")
  ) {
    sourceTag = id;
  } else if (id.toLowerCase() !== model.toLowerCase()) {
    customAlias = id;
  }

  const detailParts: string[] = [];
  if (customAlias) detailParts.push(customAlias);
  if (sourceTag && sourceTag.toLowerCase() !== provider.toLowerCase()) {
    detailParts.push(sourceTag);
  }
  if (provider) detailParts.push(provider);

  const detail = detailParts.join(" · ");
  const inline = detail ? `${model} · ${detail}` : model;
  return { label: model, detail, inline };
}

/**
 * Resolves the label of the process-level default model profile for "Follow default" options,
 * preferring the globally selected profile over any session-scoped override fallback.
 */
export function resolveDefaultModelProfileLabel(
  profiles: readonly {
    readonly id: string;
    readonly provider: string;
    readonly model: string;
    readonly selected?: boolean;
  }[],
  fallbackProfileId?: string | null,
): string {
  const globalDefault = profiles.find((profile) => profile.selected);
  if (globalDefault) return formatModelProfileDisplay(globalDefault).label;
  if (!fallbackProfileId) return "";
  const match = profiles.find((profile) => profile.id === fallbackProfileId);
  return match
    ? formatModelProfileDisplay(match).label
    : formatProfileIdFallback(fallbackProfileId);
}

export interface ModelDiscoveryGroup {
  sourceId: string;
  provider: string;
  failure?: string | null;
  models: readonly DiscoveredModelEntry[];
}

export interface ProviderSource {
  id: string;
  provider: string;
  origin: "config" | "environment" | "chatgpt" | "plugin" | string;
  editable: boolean;
  credentialSource:
    | "secret-store"
    | "config-plaintext"
    | "environment"
    | "entra-id"
    | "oauth"
    | "plugin"
    | "none"
    | string;
  hasApiKey: boolean;
  supportsDiscovery: boolean;
  supportsProbe: boolean;
  endpoint?: string | null;
  vendor?: string | null;
  apiFlavor?: string | null;
  authentication?: string | null;
  deployment?: string | null;
  apiVersion?: string | null;
  requestReasoningSummary?: boolean | null;
  maxOutputTokens?: number | null;
  reasoningEffort?: string | null;
  thinkingBudgetTokens?: number | null;
  thinkingEffort?: string | null;
  thinkingLevel?: string | null;
  promptCaching?: boolean | null;
  includeThoughts?: boolean | null;
  googleSearch?: boolean | null;
  cachedContent?: string | null;
  cachedModels: readonly string[];
}

export interface ProviderProfile {
  id: string;
  sourceId: string;
  model: string;
  provider: string;
  isDefault: boolean;
  editable: boolean;
  synthetic: boolean;
  maxOutputTokens?: number | null;
  reasoningEffort?: string | null;
  contextWindow?: number | null;
  enableWebFetch: boolean;
  enableCodeInterpreter: boolean;
  fileSearchVectorStoreId?: string | null;
}

export interface ProviderConfigSnapshot {
  configPath?: string | null;
  writable: boolean;
  usesLegacySchema: boolean;
  storageBackend: string;
  isNativeProtected: boolean;
  defaultProfile: string;
  selectedProfile: string;
  configurationVersion: number;
  configFingerprint?: string;
  reloadOutcome: string;
  sources: readonly ProviderSource[];
  profiles: readonly ProviderProfile[];
}

export interface ProviderSourceUpsertRequest {
  provider: "OpenAI" | "Anthropic" | "Google";
  apiKey?: string | null;
  clearApiKey?: boolean;
  endpoint?: string | null;
  vendor?: string | null;
  apiFlavor?: "Responses" | "ChatCompletions" | null;
  authentication?: "ApiKey" | "EntraId" | null;
  deployment?: string | null;
  apiVersion?: string | null;
  requestReasoningSummary?: boolean | null;
  maxOutputTokens?: number | null;
  reasoningEffort?: string | null;
  thinkingBudgetTokens?: number | null;
  thinkingEffort?: string | null;
  thinkingLevel?: string | null;
  promptCaching?: boolean | null;
  includeThoughts?: boolean | null;
  googleSearch?: boolean | null;
  cachedContent?: string | null;
}

export interface ProviderProfileUpsertRequest {
  sourceId: string;
  model: string;
  maxOutputTokens?: number | null;
  reasoningEffort?: string | null;
  contextWindow?: number | null;
  enableWebFetch?: boolean;
  enableCodeInterpreter?: boolean;
  fileSearchVectorStoreId?: string | null;
  setAsDefault?: boolean;
}

export interface ProviderProfileBatchUpsert {
  readonly profileId: string;
  readonly request: ProviderProfileUpsertRequest;
  readonly createOnly?: boolean;
}

export interface ProviderProfileBatchRequest {
  readonly upserts: readonly ProviderProfileBatchUpsert[];
  readonly deletes: readonly string[];
  readonly expectedSourceId?: string;
  readonly expectedConfigFingerprint?: string;
}

export type ModelPickerValidationResult =
  | { readonly ok: true }
  | { readonly ok: false; readonly kind: "empty_id"; readonly model: string }
  | {
    readonly ok: false;
    readonly kind: "existing_conflict" | "duplicate_in_batch";
    readonly profileId: string;
  };

/**
 * Validates that every selected row in a model-picker batch has a non-empty, case-insensitively
 * unique profile ID that will not overwrite any pre-existing profile outside the current batch's
 * own deletions.
 */
export function validateModelPickerBatch(
  allProfileIds: readonly string[],
  rows: readonly {
    readonly model: string;
    readonly existingProfileId: string | null;
    readonly profileId: string;
    readonly selected: boolean;
  }[],
): ModelPickerValidationResult {
  const managedExisting = new Set<string>();
  for (const row of rows) {
    if (row.existingProfileId) {
      managedExisting.add(row.existingProfileId.trim().toLowerCase());
    }
  }

  const externalExisting = new Set<string>();
  for (const id of allProfileIds) {
    const lower = id.trim().toLowerCase();
    if (lower && !managedExisting.has(lower)) externalExisting.add(lower);
  }

  const seenInBatch = new Set<string>();
  for (const row of rows) {
    if (!row.selected) continue;
    const effectiveId = (row.existingProfileId ?? row.profileId).trim();
    if (!effectiveId) {
      return { ok: false, kind: "empty_id", model: row.model };
    }
    const lower = effectiveId.toLowerCase();
    if (row.existingProfileId === null && externalExisting.has(lower)) {
      return { ok: false, kind: "existing_conflict", profileId: effectiveId };
    }
    if (seenInBatch.has(lower)) {
      return { ok: false, kind: "duplicate_in_batch", profileId: effectiveId };
    }
    seenInBatch.add(lower);
  }

  return { ok: true };
}

/** One waiting item of the server-owned session turn queue. `text` and
 * `enqueuedAt` ride only the REST snapshot; `queue.updated` frames carry ids
 * alone. */
export interface QueueItemState {
  input?: import("./frontendInput.ts").StructuredInput;
  id: string;
  text?: string;
  enqueuedAt?: string;
}

/** The server-owned per-session turn queue as one full-state snapshot,
 * replaced wholesale on every `queue.updated` frame and `GET /queue` read.
 * `running` is the item currently executing together with the run id its
 * frames travel under; `items` are the waiting items in run order. */
export interface QueueState {
  sessionId: string;
  running: { itemId: string; runId: string } | null;
  items: QueueItemState[];
  capacity: number;
  version?: number;
  outcomes?: QueueOutcome[];
}

/** Bounded server-retained correlation, including failures before a run starts. */
export interface QueueOutcome {
  itemId: string;
  state: "queued" | "starting" | "running" | "completed" | "failed" | "cancelled";
  runId?: string;
  error?: { code: string; message: string };
}

/** The fixed task lifecycle vocabulary (ADR 0028 decision 2, the MCP tasks
 * extension's statuses). Values outside the four are tolerated: unknown task
 * kinds may add meanings later, and the client never gates on the word. */
export type TaskStatus =
  | "working"
  | "complete"
  | "fail"
  | "cancel"
  | (string & Record<never, never>);

/** Terminal one-shot detail of a `task://terminal` snapshot: the registry's
 * one-shot handle as the terminal_* tools address it. */
export interface TerminalTaskDetail {
  agentSessionId: string;
  sessionId: string;
  /** The terminal session's wire state ("running", "completed", …). */
  state: string;
  /** The child's exit code once the one-shot settled; absent before that. */
  exitCode?: number;
}

/** Provider-reported token usage of one settled subagent run. */
export interface SubagentTaskUsage {
  inputTokens?: number;
  outputTokens?: number;
  totalTokens?: number;
}

/** Subagent run detail of a `task://agent` snapshot (ADR 0030). Bounded by
 * design: a truncated report preview and usage counts — never the child
 * transcript, and the UI must not try to fetch one by runId. */
export interface AgentSubagentDetail {
  agentSessionId: string;
  /** The child run identifier; also the live child's cancel handle. */
  runId: string;
  /** The final assistant text once the child completed (preview-truncated). */
  report?: string;
  reportTruncated?: boolean;
  usage?: SubagentTaskUsage;
}

/** One fresh task snapshot, either a live resource or a settled report
 * retained by the addressed session's committed history. */
export interface TaskSnapshot {
  uri: string;
  /** The owning authority ("agent", "terminal", …); unknown kinds tolerated. */
  kind: string;
  status: TaskStatus;
  historical?: boolean;
  terminal?: TerminalTaskDetail;
  agent?: AgentSubagentDetail;
}

/** One entry of the session's task list. Entries may carry the full snapshot
 * detail or just the catalog identity, so status and details are optional and
 * every consumer degrades gracefully on their absence. */
export interface TaskListEntry {
  uri: string;
  kind: string;
  status?: TaskStatus;
  historical?: boolean;
  name?: string;
  description?: string;
  terminal?: TerminalTaskDetail;
  agent?: AgentSubagentDetail;
}

/** One live terminal session owned by the addressed Agent session. */
export interface TerminalInfo {
  sessionId: string;
  /** The terminal session's wire state ("idle", "busy", "running", "closed", …). */
  state: string;
  /** "persistent" or "oneshot". */
  kind: string;
  /** The child's exit code once a one-shot settled. */
  exitCode?: number;
}

/** The cursor address and content window of one terminal frame. */
export interface TerminalCursor {
  row: number;
  column: number;
  visible: boolean;
  style: string;
  blink: boolean;
  left: string;
  right: string;
  unambiguous: boolean;
}

/** One screen row carried by a terminal frame. */
export interface TerminalRow {
  row: number;
  text: string;
}

/** A bounded terminal screen frame. `terminal.snapshot` opens a connection,
 * `terminal.frame` redraws it, and `terminal.closed` carries the final screen
 * and exit result. A reconnect receives a new bounded full snapshot. */
export interface TerminalFrame {
  type: "terminal.snapshot" | "terminal.frame" | "terminal.closed";
  sessionId: string;
  state: string;
  exitCode?: number;
  version: number;
  columns: number;
  rows: number;
  cursor: TerminalCursor;
  alternateBuffer: boolean;
  lines: TerminalRow[];
  full: boolean;
  truncated: boolean;
  omittedCharacters: number;
}

/** Typed protocol error carried by non-2xx REST responses. */
export class FrontendError extends PresentationError {
  constructor(
    code: string,
    status: number,
    message: string,
    diagnostics?: RenderDiagnostic[],
  ) {
    super(code, status, message, diagnostics);
    this.name = "FrontendError";
  }
}

export type EventFrameType =
  | "hello"
  | "run.started"
  | "run.status"
  | "text.delta"
  | "reasoning.delta"
  | "message.completed"
  | "tool.started"
  | "tool.progress"
  | "tool.finished"
  | "turn.truncated"
  | "turn.continuation"
  | "session.updated"
  | "session.profile_changed"
  | "history.compacted"
  | "history.trimmed"
  | "run.completed"
  | "run.failed"
  | "provider.notice"
  | "run.missing"
  | "repl.display"
  | "repl.updateDisplay"
  | "repl.clear"
  | "repl.error"
  | "input.request"
  | "input.pending"
  | "input.resolved";

/** One WebSocket event frame. Unknown fields are preserved for forward compatibility. */
export interface EventFrame {
  type: EventFrameType | (string & Record<never, never>);
  runId?: string;
  /** Whether the top-level run was active when this start frame entered the subscription. */
  runActive?: boolean;
  /** One-based TurnStop continuation attempt carried by `turn.continuation` frames. */
  continuationAttempt?: number;
  /** Configured TurnStop continuation ceiling carried by `turn.continuation` frames. */
  maxContinuations?: number;
  /** Bounded verification feedback driving a `turn.continuation` frame. */
  feedback?: string;
  /** Sanitized post-invoke transform diagnostic metadata on `tool.finished` frames. */
  note?: string;
  sequence?: number;
  messageId?: string;
  text?: string;
  callId?: string;
  tool?: string;
  arguments?: unknown;
  content?: { kind: string; text?: string; value?: unknown };
  result?: unknown;
  displayId?: string;
  commId?: string;
  data?: Record<string, unknown>;
  agentMessage?: TranscriptMessage;
  truncated?: boolean;
  code?: string;
  message?: string;
  state?: "busy" | "idle" | (string & Record<never, never>);
  requestId?: string;
  scoped?: boolean;
  images?: { sha256: string; size: number; mediaType: string; href: string; uri?: string }[];
  prompt?: string;
  password?: boolean;
  /** What an `input.request` frame asks for (ADR 0044): `input` for plain REPL
   * stdin, `elicitation` for an MCP form, `approval` for a tool-approval request.
   * Absent on servers predating the discriminator, where the presence of a
   * `schema` still identifies an elicitation. */
  kind?: "input" | "elicitation" | "approval" | "request" | (string & Record<never, never>);
  requests?: Omit<EventFrame, "type" | "requests">[];
  /** Why a tool needs approval (policy text, never model output) or why a TurnStop hook
   * requested continuation. */
  reason?: string;
  allowAlways?: boolean;
  /** The MCP elicitation form schema, or an approval request's read-only argument
   * context. Shared because both ride the same `schema` field. */
  schema?: unknown;
  /** The MCP server that raised an elicitation. */
  serverId?: string;
  session?: SessionInfo;
  replayed?: boolean;
  /** Terminal run metadata: the model identity and provider-reported usage
   * (additive, absent on older servers and on failures). */
  model?: ModelIdentity;
  usage?: UsageSummary;
  /** The server-owned session queue's full state, carried by `queue.updated`
   * frames (no sequence number; idempotent replacement). */
  queue?: QueueState;
  /** Session-level history lifecycle: an explicit `history.compacted`/`history.trimmed`
   * notification carrying refreshed context usage. */
  history?: HistoryEvent;
}

/** Comm types are re-exported from the shared codec so protocol consumers have
 * one import surface (ADR 0024). */
export { CommKind, type CommMessage } from "../shared/comm_codec.ts";

export type {
  CommDescriptor,
  CommFrame,
  CommHello,
} from "../maieutics-output-client/commTransport.ts";

/** One declarative form field of a plugin's `ui` data entry (ADR 0038 stage 4). */
export interface PluginFormField {
  name: string;
  label?: string;
  type: string;
  choices?: { value: string; label: string }[];
  required?: boolean;
  placeholder?: string;
}

/** The form template a plugin declares through its `ui` data entry. */
export interface PluginFormTemplate {
  title?: string;
  fields: PluginFormField[];
  submitLabel?: string;
  cancelLabel?: string;
  values?: Record<string, unknown>;
}

/** One plugin's entry on the plugins surface (ADR 0038 stage 4): identity,
 * approval state, optional declarative form, optional approved gateway page. */
export type PluginSlot = "sidebarView" | "inspectorTab" | "composerAction" | "toolbarAction";
export interface PluginViewRequest {
  action: "mount" | "update" | "submit" | "cancel" | "unmount";
  viewId?: string;
  values?: Record<string, string | number | boolean>;
}
export interface PluginViewResponse {
  viewId: string;
  state: "mounted" | "updated" | "submitted" | "closed";
  result?: unknown;
}
export interface PluginViews {
  list(signal: AbortSignal): Promise<PluginsResponse & { selected?: string }>;
  observe?(open: (id: string) => void, signal: AbortSignal): void;
  change(
    plugin: string,
    request: PluginViewRequest,
    signal: AbortSignal,
  ): Promise<PluginViewResponse>;
  open(plugin: string, signal: AbortSignal): Promise<void>;
}

export interface PluginInfo {
  scope?: "session" | "workspace";
  slots?: PluginSlot[];
  hasSubmitTool?: boolean;
  id: string;
  name: string;
  approvalState: string;
  form?: PluginFormTemplate | null;
  formError?: string | null;
  pageUrl?: string | null;
}

/** The plugins surface snapshot: `GET /v1/plugins`. */
export interface PluginsResponse {
  plugins: PluginInfo[];
}

/** One declared argument of an active plugin prompt template. */
export interface PromptTemplateArgument {
  name: string;
  description?: string | null;
  required: boolean;
  default?: string | null;
}

/** One active plugin prompt template exposed by `GET /v1/prompts`. */
export interface PromptTemplateInfo {
  name: string;
  description: string;
  arguments: readonly PromptTemplateArgument[];
}

/** The prompt discovery response: live MCP prompts plus active plugin templates. */
export interface PromptsResponse {
  prompts: PromptChoice[];
  templates?: readonly PromptTemplateInfo[];
}

/** One runtime plugin status entry returned by management and enablement endpoints. */
export interface PluginStatus {
  id: string;
  name: string;
  state: string;
  workers: number;
  settingsSchema?: Record<string, unknown>;
  settings?: Record<string, unknown>;
  scope?: "builtin" | "user" | "workspace";
  workspaceRoot?: string;
}
