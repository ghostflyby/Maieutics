/**
 * Wire contract for the trusted Extension Host ↔ Webview Actor connection.
 *
 * Both sides are Maieutics-owned runtimes, so the connection rides the
 * structured-clone `postMessage` channel directly. Every Actor frame travels
 * inside an envelope so it cannot be mistaken for the versioned view protocol.
 */

import type {
  HistoryHit,
  HistoryLocation,
  HistorySearchPage,
  ViewContent,
  ViewFrame,
  ViewPage,
} from "../maieutics-frontend/frontendConversation.ts";
import type {
  CommandCompletion,
  InputContext,
  PromptChoice,
  StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";
import type {
  PluginInfo,
  PluginViewRequest,
  PluginViewResponse,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { ComposerContextCatalog } from "../maieutics-ui/core/completion.ts";
import type { DraftSnapshot } from "../maieutics-ui/core/draft.ts";
import type { ComposerState } from "../maieutics-ui/vue/contracts.ts";
import type { FormRendererMessage } from "../maieutics-output-client/formBridge.ts";
import type { OutputMessage, OutputResponse } from "../maieutics-output-client/types.d.ts";

/** Form lifecycle calls served by the Extension Host over the connection. */
export type FormSurfaceActions = {
  mount(modelId: string, viewId: string): Promise<void>;
  unmount(modelId: string, viewId: string): Promise<void>;
  event(
    modelId: string,
    viewId: string,
    name: "submit" | "cancel",
    payload?: unknown,
  ): Promise<void>;
};

export type SubmitAnswer =
  | { kind: "command"; markdown: string; sessionId?: string }
  | { kind: "turn"; runId: string }
  | { kind: "queue"; itemId: string };

export interface ReadyState {
  admissionUnknown: boolean;
  history: boolean;
  management: boolean;
  active?: boolean;
  dimInactive?: boolean;
}

export type ContextChoice =
  | InputContext
  | { kind: "file"; handle: string; name: string }
  | { kind: "prompt-args"; prompt: PromptChoice };

export interface QueuePopoverItem {
  readonly id: string;
  readonly label: string;
}

export interface QueuePopoverFailedOutcome {
  readonly itemId: string;
  readonly code: string;
  readonly message: string;
  readonly recoverable: boolean;
}

export interface QueuePopoverState {
  readonly items: readonly QueuePopoverItem[];
  readonly failedOutcomes: readonly QueuePopoverFailedOutcome[];
  readonly outcomesUnavailable: boolean;
  readonly savedDraftsCount: number;
  readonly admissionUnknown: boolean;
}

export type QueuePopoverAction =
  | { readonly kind: "remove"; readonly itemId: string }
  | { readonly kind: "clear" }
  | { readonly kind: "restoreFailed"; readonly itemId: string }
  | { readonly kind: "restoreSaved" }
  | { readonly kind: "releaseUnknown" };

export interface PendingInputField {
  readonly name: string;
  readonly title: string;
  readonly description?: string;
  readonly type: "string" | "number" | "integer" | "boolean";
  readonly required: boolean;
  readonly defaultValue?: string;
  readonly initialValue?: string;
  readonly enumValues?: readonly string[];
}

export interface PendingInputItem {
  readonly requestId: string;
  readonly kind: "approval" | "process-approval" | "elicitation" | "text";
  readonly title: string;
  readonly prompt: string;
  readonly detail?: string;
  readonly allowAlways?: boolean;
  readonly password?: boolean;
  readonly initialValue?: string;
  readonly fields?: readonly PendingInputField[];
  readonly unusable?: boolean;
}

export interface PendingInputAnswer {
  readonly action?: "accept" | "always" | "decline" | "cancel";
  readonly value?: string | Record<string, unknown>;
  readonly explicit?: boolean;
}

export type PendingInputDraft =
  | { readonly kind: "text"; readonly value: string }
  | {
    readonly kind: "elicitation";
    readonly fields: Readonly<Record<string, string | boolean>>;
  };

export interface QueueRecovery {
  input?: StructuredInput;
  draft?: DraftSnapshot;
  itemId?: string;
  releaseUnknown?: boolean;
  savedDraftId?: string;
}

export interface PluginViewsState {
  selected?: string;
  plugins: (PluginInfo & { pageUrl: string | null })[];
}

export interface DraftUpdate {
  snapshot?: unknown;
  text?: string;
  saved?: unknown;
  recoveredItemId?: string;
  savedDraftId?: string;
}

export interface AttachmentChoice {
  id: string;
  label: string;
  state: "pending" | "ready" | "failed";
  error?: string;
}

export type ComposerPickerKind = "profile" | "context";
export type ComposerPickerOptionKind = "profile" | "file" | "skill" | "prompt";

/** One host-issued option; the token is opaque to the Webview and consumed once. */
export interface ComposerPickerOption {
  readonly token: string;
  readonly kind: ComposerPickerOptionKind;
  readonly label: string;
  readonly description?: string;
  readonly detail?: string;
  readonly current?: boolean;
}

/** Discovery outcome shared by the anchored Webview list and the native QuickPick. */
export interface ComposerPickerChoices {
  readonly status: "ready" | "unavailable" | "error" | "stale";
  readonly operationId?: string;
  readonly choices: readonly ComposerPickerOption[];
  readonly currentLabel?: string;
  readonly message?: string;
}

/** Business failures cross as data; actor errors would lose the frontend code/status. */
export type SessionResult<T> =
  | { ok: true; value: T }
  | { ok: false; error: { code: string; message: string; status?: number } };

type Rpc<T> = Promise<SessionResult<T>>;

/** Session capabilities served by the Extension Host. */
export type SessionSurface = {
  ready(signal?: AbortSignal): Rpc<ReadyState | null>;
  reload(): Rpc<void>;
  page(offset: number, limit: number, signal?: AbortSignal): Rpc<ViewPage>;
  content(
    id: string,
    revision: string,
    signal?: AbortSignal,
  ): Rpc<ViewContent>;
  presenterComponent(
    pluginId: string,
    presenterName: string,
    signal?: AbortSignal,
  ): Rpc<{
    readonly version: 1;
    readonly code: string;
    readonly css: string;
    readonly scopeId: string;
    readonly sourceHash: string;
  }>;
  pluginAction(
    request: {
      readonly pluginId: string;
      readonly presenterName: string;
      readonly commId?: string;
      readonly transcriptCallId?: string;
      readonly actionName: string;
      readonly payload: unknown;
    },
    signal?: AbortSignal,
  ): Rpc<
    {
      readonly ok: boolean;
      readonly value?: unknown;
      readonly code?: string;
      readonly message?: string;
    }
  >;
  submit(input: StructuredInput, signal?: AbortSignal): Rpc<SubmitAnswer | null>;
  cancel(runId?: string, signal?: AbortSignal): Rpc<void>;
  copy(text: string): Rpc<void>;
  draft(update: DraftUpdate): Rpc<void>;
  contextOptions(signal?: AbortSignal): Rpc<ComposerPickerChoices>;
  selectContext(
    operationId: string,
    token: string,
    signal?: AbortSignal,
  ): Rpc<ContextChoice | undefined>;
  contextQuickPick(signal?: AbortSignal): Rpc<ContextChoice | undefined>;
  pluginViews(signal?: AbortSignal): Rpc<PluginViewsState>;
  pluginView(
    plugin: string,
    body: PluginViewRequest,
    signal?: AbortSignal,
  ): Rpc<PluginViewResponse>;
  pluginPage(plugin: string, signal?: AbortSignal): Rpc<void>;
  catalog(signal?: AbortSignal): Rpc<ComposerContextCatalog>;
  selectPrompt(prompt: PromptChoice, signal?: AbortSignal): Rpc<InputContext | undefined>;
  validatePromptContext(
    prompt: PromptChoice,
    arguments_: Readonly<Record<string, string>>,
    signal?: AbortSignal,
  ): Rpc<InputContext>;
  upload(
    handle: string,
    itemId: string,
    attempt: string,
    signal?: AbortSignal,
  ): Rpc<InputContext>;
  revokeUpload(attempt: string): Rpc<void>;
  prepareUpload(
    name: string,
    mediaType: string,
    size: number | undefined,
    signal?: AbortSignal,
  ): Rpc<{ url: string; grant: string; attempt: string; name: string; mediaType: string }>;
  uploadUri(uri: string, signal?: AbortSignal): Rpc<InputContext>;
  complete(text: string, cursor: number, signal?: AbortSignal): Rpc<CommandCompletion>;
  queue(signal?: AbortSignal): Rpc<QueueRecovery | undefined>;
  queueState(signal?: AbortSignal): Rpc<QueuePopoverState>;
  queueAction(
    action: QueuePopoverAction,
    signal?: AbortSignal,
  ): Rpc<QueueRecovery | undefined>;
  confirmAdmissionUnknown(): Rpc<void>;
  reopenInput(): Rpc<void>;
  pendingInputs(signal?: AbortSignal): Rpc<readonly PendingInputItem[]>;
  savePendingInputDraft(
    requestId: string,
    draft: PendingInputDraft,
    signal?: AbortSignal,
  ): Rpc<void>;
  answerPendingInput(
    requestId: string,
    answer: PendingInputAnswer,
    signal?: AbortSignal,
  ): Rpc<void>;
  pickAttachment(
    items: readonly AttachmentChoice[],
    signal?: AbortSignal,
  ): Rpc<string | undefined>;
  composerState(value: ComposerState): Rpc<void>;
  branch(runId: string, signal?: AbortSignal): Rpc<void>;
  switchBranch(sessionId: string, signal?: AbortSignal): Rpc<void>;
  continueTurn(runId: string, signal?: AbortSignal): Rpc<void>;
  search(
    query: string,
    cursor?: string,
    signal?: AbortSignal,
  ): Rpc<HistorySearchPage>;
  locate(hit: HistoryHit, signal?: AbortSignal): Rpc<HistoryLocation>;
  findState(value: { open: boolean; blocked: boolean }): Rpc<void>;
};

/** Session-management pickers and history actions served by the Extension Host. */
export type ManagementSurface = {
  profileOptions(signal?: AbortSignal): Rpc<ComposerPickerChoices>;
  selectProfile(
    operationId: string,
    token: string,
    signal?: AbortSignal,
  ): Rpc<void>;
  profileQuickPick(signal?: AbortSignal): Rpc<void>;
  search(signal?: AbortSignal): Rpc<HistoryLocation | undefined>;
  exportHistory(signal?: AbortSignal): Rpc<void>;
  fileChanges(signal?: AbortSignal): Rpc<void>;
  checkpoints(signal?: AbortSignal): Rpc<void>;
};

type Client<T> = {
  [K in keyof T]: T[K] extends (
    ...args: infer A
  ) => Promise<SessionResult<infer R>> ? (...args: A) => Promise<R>
    : never;
};

/** Browser-facing projection: results are unwrapped into values or typed errors. */
export type SessionClient = Client<SessionSurface>;
export type ManagementClient = Client<ManagementSurface>;

/** Browser-to-host output rendering messages. */
export type RenderingSurface = {
  deliver(message: OutputMessage): Promise<void>;
};

export type ConversationViewCommand =
  | { kind: "focusComposer" }
  | { kind: "selectModel" }
  | { kind: "addContext" }
  | { kind: "inspectAttachments" }
  | { kind: "togglePreview" }
  | { kind: "submit" }
  | { kind: "manageQueue" }
  | { kind: "reopenInput" }
  | { kind: "stop" }
  | { kind: "reload" }
  | { kind: "searchHistory" }
  | { kind: "find" }
  | { kind: "findNext" }
  | { kind: "findPrevious" }
  | { kind: "closeFind" }
  | { kind: "exportHistory" }
  | { kind: "fileChanges" }
  | { kind: "checkpoints" };

/** Host-to-Webview events and rendering responses. */
export type ViewSurface = {
  frame(value: ViewFrame): Promise<void>;
  failure(value: { message: string; code?: string }): Promise<void>;
  plugin(value: string): Promise<void>;
  presentation(value: OutputResponse): Promise<void>;
  form(value: FormRendererMessage): Promise<void>;
  active(value: boolean): Promise<void>;
  dimInactive(value: boolean): Promise<void>;
  command(value: ConversationViewCommand): Promise<void>;
};

/** Surfaces each side advertises during the connection handshake. */
export type ConversationActors = {
  session: SessionSurface;
  management: ManagementSurface;
  forms: FormSurfaceActions;
  rendering: RenderingSurface;
  view: ViewSurface;
  live: { subscribe(): import("./liveState.ts").LiveRefs };
};

/** Envelope key shared by both transports; never appears in view protocol messages. */
export const ACTOR_ENVELOPE = "__maieutics_actor";

export interface ActorEnvelope {
  readonly [ACTOR_ENVELOPE]: unknown;
  /** Panel document generation that owns the frame. */
  readonly generation: string;
}

export function actorEnvelope(frame: unknown, generation: string): ActorEnvelope {
  return { [ACTOR_ENVELOPE]: frame, generation };
}

/** Unwraps any Actor envelope, including one from another generation. */
export function readActorEnvelope(value: unknown): ActorEnvelope | undefined {
  if (typeof value !== "object" || value === null || Array.isArray(value)) return undefined;
  if (!Object.hasOwn(value, ACTOR_ENVELOPE)) return undefined;
  if (typeof (value as { generation?: unknown }).generation !== "string") return undefined;
  return value as ActorEnvelope;
}

/** Resolves the run a cancellation targets, rejecting stale or malformed displayed identities. */
export function readCancellationRunId(
  currentRunId: string | undefined,
  requestedRunId: unknown,
): string | undefined {
  if (requestedRunId === undefined) return currentRunId;
  if (
    typeof requestedRunId !== "string" || requestedRunId.length === 0 ||
    requestedRunId.length > 256
  ) return undefined;
  return requestedRunId === currentRunId ? requestedRunId : undefined;
}
