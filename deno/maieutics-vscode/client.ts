import { probeRequest } from "../maieutics-frontend/modelProbes.ts";
import type { CommittedInput } from "../maieutics-frontend/frontendConversation.ts";
import { managementClient } from "../maieutics-frontend/frontendManagement.ts";
import { memoryClient } from "../maieutics-frontend/frontendMemory.ts";
import { openCommSocket } from "../maieutics-output-client/commTransport.ts";
import {
  connectRelayedPluginActor,
  type PluginActorRelayOptions,
  type RelayedPluginActorClient,
} from "../maieutics-output-client/pluginActorRelay.ts";
import { readRenderedMarkdown, RenderStyles } from "../maieutics-output-client/renderProtocol.ts";
import { readRenderDiagnostics } from "./protocol.ts";
import type { ViewContent, ViewFrame, ViewPage } from "./conversationProtocol.ts";
import type { WorkspaceAssociation } from "./workspaceIdentity.ts";
import type {
  CommandCompletion,
  PromptChoice,
  SkillChoice,
  StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";
/**
 * HTTP + WebSocket client for the Maieutics frontend protocol (version 1).
 * Web platform standards only — `fetch` and `WebSocket` — so the module runs
 * in the VSCode extension host and under `deno test` unchanged.
 *
 * Reconnect semantics: run event sequences are strictly run-local, so the
 * events socket reconnects with `sinceSequence` set to the last sequence
 * observed for the run that is still live (0 when no run is live — a settled
 * run's numbers say nothing about the next one); sequenced frames are
 * deduplicated against each run's high-water mark, so replay overlap is
 * harmless without keeping a key per delivered frame. Terminal frames may
 * repeat across reconnects and consumers must treat them idempotently.
 */

import type {
  Capabilities,
  ChatGptAccountsResponse,
  ChatGptLoginFlowStatus,
  ChatGptLoginStart,
  CommFrame,
  CommHello,
  CommMessage,
  EndpointProbe,
  EventFrame,
  PluginsResponse,
  ProviderConfigSnapshot,
  ProviderProfileBatchRequest,
  ProviderProfileUpsertRequest,
  ProviderSourceUpsertRequest,
  QueueState,
  SessionInfo,
  SessionProfile,
  StoredSession,
  TaskListEntry,
  TaskSnapshot,
  TerminalFrame,
  TerminalInfo,
  Transcript,
  WorkspaceCreateRequest,
  WorkspaceInfo,
  WorkspaceList,
} from "./protocol.ts";
import { FrontendError, ProtocolVersion } from "./protocol.ts";
import { IdeCapabilityVersion, IdeRequestOwner } from "./ide.ts";
import type { RenderedMarkdown, TemplateContext, VueRequest } from "./outputRendering.ts";

export interface DiscoveryFile {
  version: number;
  url: string;
  token: string;
  pid: number;
}

export type CommandAnswer = {
  kind: "command";
  markdown: string;
  /** The addressed session, or the new foreground when this command moved it. */
  sessionId?: string;
};
export type TurnAnswer = { kind: "turn"; runId: string };
export type QueueAnswer = { kind: "queue"; itemId: string };
export type SubmitAnswer = CommandAnswer | TurnAnswer | QueueAnswer;

/** The session comms socket (ADR 0024). The hello carries the live-comm
 * snapshot; `messages` yields sequenced comm frames and typed errors until
 * the socket closes. */
export interface CommSocket {
  hello: CommHello;
  /** Sends an uplink comm frame; the server assigns ordering. */
  send(message: CommMessage): void;
  messages: AsyncGenerator<CommFrame>;
  close(): void;
}

export interface EventsOptions {
  /** Scope replay to an accepted run, including a run that already completed. */
  runId?: string;
  sinceSequence?: number;
  /** A live run known to the frontend before its first events frame is received. */
  observedRunId?: () => string | undefined;
  inputRequests?: boolean;
  media?: readonly ("text" | "image")[];
  signal?: AbortSignal;
}

export class FrontendClient {
  readonly #styles = new RenderStyles();
  /** Shared by every observer of this connection; disposed before its transport. */
  readonly ideRequests = new IdeRequestOwner();
  private constructor(
    readonly baseUrl: string,
    private readonly token: string,
  ) {}

  static fromDiscovery(value: unknown): FrontendClient {
    if (typeof value !== "object" || value === null) {
      throw new FrontendError("protocol_error", 0, "The discovery file is not an object.");
    }
    const record = value as Record<string, unknown>;
    if (record.version !== ProtocolVersion) {
      throw new FrontendError(
        "protocol_error",
        0,
        `Unsupported discovery file version ${String(record.version)}.`,
      );
    }
    const url = record.url;
    const token = record.token;
    if (typeof url !== "string" || !url.startsWith("http://127.0.0.1:")) {
      throw new FrontendError("protocol_error", 0, "The discovery URL is not a loopback endpoint.");
    }
    if (typeof token !== "string" || token.length === 0) {
      throw new FrontendError("protocol_error", 0, "The discovery token is missing.");
    }
    return new FrontendClient(url.replace(/\/$/, ""), token);
  }

  async capabilities(signal?: AbortSignal): Promise<Capabilities> {
    return await this.get("/v1/agent/capabilities", signal);
  }

  /** Opens the authenticated binary stream for an image attachment. */
  async openImage(sha256: string, signal?: AbortSignal): Promise<ReadableStream<Uint8Array>> {
    if (!/^[0-9a-f]{64}$/.test(sha256)) {
      throw new FrontendError("protocol_error", 0, "The image attachment digest is invalid.");
    }
    const response = await this.fetchJson("GET", `/v1/objects/${sha256}`, undefined, signal);
    if (!response.ok) throw await this.errorOf(response);
    if (!response.body) {
      throw new FrontendError("protocol_error", response.status, "The image response has no body.");
    }
    return response.body;
  }

  /** Reads a real server index page, never a complete transcript. */
  async conversationPage(
    sessionId: string,
    epoch: string,
    offset: number | undefined,
    limit: number,
    signal: AbortSignal,
  ): Promise<ViewPage> {
    const query = new URLSearchParams({ epoch, limit: String(limit) });
    if (offset !== undefined) query.set("offset", String(offset));
    return await this.get(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/view/entries?${query}`,
      signal,
    );
  }

  async conversationContent(
    sessionId: string,
    epoch: string,
    id: string,
    revision: string,
    signal: AbortSignal,
  ): Promise<ViewContent> {
    const query = new URLSearchParams({ epoch, revision });
    return await this.get(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/view/blocks/${
        encodeURIComponent(id)
      }?${query}`,
      signal,
    );
  }

  /** A view owns this socket. Reopening starts with a fresh atomic snapshot, never a guessed cursor. */
  async *conversationEvents(sessionId: string, signal: AbortSignal): AsyncGenerator<ViewFrame> {
    signal.throwIfAborted();
    const url = new URL(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/view/events`,
      this.baseUrl,
    );
    url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
    url.searchParams.set("token", this.token);
    const socket = new WebSocket(url);
    const queue: ViewFrame[] = [];
    let wake: (() => void) | undefined;
    let failure: unknown;
    let closed = false;
    const stop = (error?: unknown) => {
      closed = true;
      failure ??= error;
      wake?.();
    };
    const abort = () => {
      stop(signal.reason);
      socket.close();
    };
    signal.addEventListener("abort", abort, { once: true });
    const timeout = setTimeout(() => {
      stop(new FrontendError("unreachable", 0, "Conversation connection timed out"));
      socket.close();
    }, 15_000);
    socket.onopen = () => clearTimeout(timeout);
    socket.onmessage = (event) => {
      try {
        if (
          typeof event.data !== "string" || event.data.length > 2_000_000 || queue.length >= 256
        ) throw new Error("Conversation stream capacity exceeded");
        const frame = JSON.parse(event.data) as ViewFrame;
        if (frame.type !== "view.snapshot" && frame.type !== "view.change") return;
        queue.push(frame);
        wake?.();
      } catch {
        stop(new FrontendError("protocol_error", 0, "Invalid conversation stream frame"));
        socket.close();
      }
    };
    socket.onerror = () =>
      stop(new FrontendError("unreachable", 0, "Conversation connection failed"));
    socket.onclose = () =>
      stop(new FrontendError("disconnected", 0, "Conversation disconnected; reload this view"));
    try {
      while (true) {
        if (signal.aborted) throw signal.reason;
        const next = queue.shift();
        if (next) {
          yield next;
          continue;
        }
        if (closed) throw failure;
        await new Promise<void>((resolve) => wake = resolve);
        wake = undefined;
      }
    } finally {
      clearTimeout(timeout);
      signal.removeEventListener("abort", abort);
      socket.close();
    }
  }

  /** Requests a display snapshot; an explicit template context selects data expression evaluation. */
  async renderMarkdown(
    documentId: string,
    source: string,
    signal?: AbortSignal,
    template?: TemplateContext,
    vue?: VueRequest,
    assistant = false,
    progressive?: { compileOnly: boolean },
    replyId?: string,
    attribution?: {
      readonly sessionId?: string;
      readonly interactionId?: string;
      readonly messageId?: string;
      readonly theme?: string;
    },
  ): Promise<RenderedMarkdown> {
    const body = await this.post<unknown>(
      assistant
        ? "/v1/render/assistant"
        : vue
        ? "/v1/render/vue"
        : template
        ? "/v1/render/template"
        : "/v1/render/markdown",
      {
        version: 1,
        externalStyles: true,
        documentId,
        source,
        ...(template ? { template } : {}),
        ...(vue ? { vue } : {}),
        ...(progressive ? { progressive: true, compileOnly: progressive.compileOnly } : {}),
        ...(replyId ? { replyId } : {}),
        ...(attribution?.sessionId ? { sessionId: attribution.sessionId } : {}),
        ...(attribution?.interactionId ? { interactionId: attribution.interactionId } : {}),
        ...(attribution?.messageId ? { messageId: attribution.messageId } : {}),
        ...(attribution?.theme ? { theme: attribution.theme } : {}),
      },
      signal,
    );
    return readRenderedMarkdown(
      await this.#styles.expand(body, (path, token) => this.get(path, token), signal),
      documentId,
      source,
      {
        vue: vue !== undefined,
        assistant,
        progressive: progressive !== undefined,
      },
      (message) => new FrontendError("protocol_error", 0, message),
    );
  }

  async session(signal?: AbortSignal): Promise<SessionInfo> {
    return await this.get("/v1/agent/session", signal);
  }

  /** Reads metadata for one session without moving the process foreground. */
  async sessionInfo(sessionId: string, signal?: AbortSignal): Promise<SessionInfo> {
    return await this.get(`/v1/agent/sessions/${sessionId}`, signal);
  }

  async listSessions(
    signal?: AbortSignal,
    includeArchived = false,
  ): Promise<StoredSession[]> {
    return await this.get(
      `/v1/agent/sessions${includeArchived ? "?includeArchived=1" : ""}`,
      signal,
    );
  }

  async newSession(
    signal?: AbortSignal,
    workspace?: WorkspaceAssociation,
    workspaceRoot?: string,
  ): Promise<SessionInfo> {
    const body = workspace === undefined && workspaceRoot === undefined ? undefined : {
      ...(workspace === undefined
        ? {}
        : { workspaceId: workspace.id, workspaceLabel: workspace.label }),
      ...(workspaceRoot === undefined ? {} : { workspaceRoot }),
    };
    return await this.post("/v1/agent/sessions", body, signal);
  }

  /** Lists all known managed and manually located workspaces on the kernel. */
  async listWorkspaces(signal?: AbortSignal): Promise<WorkspaceList> {
    return await this.get("/v1/workspaces", signal);
  }

  /** Creates a managed workspace or opens/creates a workspace at an explicit path. */
  async createOrOpenWorkspace(
    request: WorkspaceCreateRequest,
    signal?: AbortSignal,
  ): Promise<WorkspaceInfo> {
    return await this.post("/v1/workspaces", request, signal);
  }

  /** Mounts one external directory into an explicitly addressed workspace. */
  async mountWorkspaceProject(
    workspaceRoot: string,
    path: string,
    alias?: string,
    signal?: AbortSignal,
  ): Promise<WorkspaceInfo> {
    return await this.post(
      "/v1/workspaces/projects/mount",
      { workspaceRoot, path, ...(alias ? { alias } : {}) },
      signal,
    );
  }

  /** Unmounts one project link from an explicitly addressed workspace. */
  async unmountWorkspaceProject(
    workspaceRoot: string,
    name: string,
    signal?: AbortSignal,
  ): Promise<WorkspaceInfo> {
    return await this.post(
      "/v1/workspaces/projects/unmount",
      { workspaceRoot, name },
      signal,
    );
  }

  /** Assigns an unassociated session to the current editor workspace. */
  async assignWorkspace(
    sessionId: string,
    workspace: WorkspaceAssociation,
    signal?: AbortSignal,
    workspaceRoot?: string,
  ): Promise<SessionInfo> {
    return await this.post(
      `/v1/agent/sessions/${sessionId}/workspace`,
      {
        workspaceId: workspace.id,
        workspaceLabel: workspace.label,
        ...(workspaceRoot === undefined ? {} : { workspaceRoot }),
      },
      signal,
    );
  }

  async resumeSession(sessionId: string, signal?: AbortSignal): Promise<SessionInfo> {
    return await this.post(`/v1/agent/sessions/${sessionId}/resume`, undefined, signal);
  }

  /** Sets or clears one stored session's title (not active-session-gated). An
   * empty title clears; the answer carries the stored, normalized title. */
  async renameSession(
    sessionId: string,
    title: string,
    signal?: AbortSignal,
  ): Promise<string | undefined> {
    const body = await this.post<{ id?: string; title?: string }>(
      `/v1/agent/sessions/${sessionId}/rename`,
      { title },
      signal,
    );
    return body.title;
  }

  /** Changes user-owned title policy independently of conversation execution. */
  async titlePolicy(
    sessionId: string,
    policy: { mode?: "auto" | "initial" | "manual"; regenerate?: boolean },
    signal?: AbortSignal,
  ): Promise<SessionInfo> {
    return await this.post(`/v1/agent/sessions/${sessionId}/title-policy`, policy, signal);
  }

  /** Prunes unreferenced objects of the given session (grace in hours). */
  async pruneObjects(
    sessionId: string,
    graceHours = 24,
    signal?: AbortSignal,
  ): Promise<string> {
    return await this.commandAnswer(
      "POST",
      `/v1/agent/sessions/${sessionId}/gc?graceHours=${graceHours}`,
      signal,
    );
  }

  /** Rebuilds the derived object view of the given session. */
  async repairObjectView(sessionId: string, signal?: AbortSignal): Promise<string> {
    return await this.commandAnswer(
      "POST",
      `/v1/agent/sessions/${sessionId}/repair`,
      signal,
    );
  }

  async statusMarkdown(signal?: AbortSignal): Promise<string> {
    const body = await this.get<{ markdown: string }>("/v1/status", signal);
    return body.markdown;
  }

  async transcript(sessionId: string, signal?: AbortSignal): Promise<Transcript> {
    return await this.get(`/v1/agent/sessions/${sessionId}/transcript`, signal);
  }

  /** Every discovered plugin visible to the addressed session or workspace, with its
   * approval state, declarative form template, and approved gateway page URL. */
  async plugins(
    signal?: AbortSignal,
    scope?: { sessionId?: string; workspaceRoot?: string },
  ): Promise<PluginsResponse> {
    const params = new URLSearchParams();
    if (scope?.sessionId) params.set("sessionId", scope.sessionId);
    if (scope?.workspaceRoot) params.set("workspaceRoot", scope.workspaceRoot);
    const query = params.toString();
    return await this.get(query ? `/v1/plugins?${query}` : "/v1/plugins", signal);
  }

  async presenterComponent(
    pluginId: string,
    presenterName: string,
    signal?: AbortSignal,
  ): Promise<
    { readonly version: 1; readonly code: string; readonly css: string; readonly scopeId: string }
  > {
    return await this.get(
      `/v1/plugins/${encodeURIComponent(pluginId)}/presenters/${
        encodeURIComponent(presenterName)
      }/component`,
      signal,
    );
  }

  async pluginAction(
    sessionId: string,
    request: {
      readonly pluginId: string;
      readonly presenterName: string;
      readonly commId?: string;
      readonly transcriptCallId?: string;
      readonly actionName: string;
      readonly payload: unknown;
    },
    signal?: AbortSignal,
  ): Promise<
    {
      readonly ok: boolean;
      readonly value?: unknown;
      readonly code?: string;
      readonly message?: string;
    }
  > {
    return await this.post(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/plugin-actions`,
      request,
      signal,
    );
  }

  async changePluginView(
    sessionId: string,
    pluginId: string,
    body: import("../maieutics-frontend/frontendProtocol.ts").PluginViewRequest,
    signal?: AbortSignal,
  ) {
    return await this.post<import("../maieutics-frontend/frontendProtocol.ts").PluginViewResponse>(
      `/v1/agent/sessions/${sessionId}/plugins/${encodeURIComponent(pluginId)}/views`,
      body,
      signal,
    );
  }

  /** Publishes one plugin's declarative form into the live session's comm plane. */
  async publishPluginForm(
    pluginId: string,
    signal?: AbortSignal,
    scope?: { sessionId?: string; workspaceRoot?: string },
  ): Promise<void> {
    const params = new URLSearchParams();
    if (scope?.sessionId) params.set("sessionId", scope.sessionId);
    if (scope?.workspaceRoot) params.set("workspaceRoot", scope.workspaceRoot);
    const query = params.toString();
    const path = `/v1/plugins/${encodeURIComponent(pluginId)}/form`;
    const response = await this.fetchJson(
      "POST",
      query ? `${path}?${query}` : path,
      undefined,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
  }

  /** Lists the session-owned terminal sessions: persistent shells and timed-out
   * one-shots while they live. */
  async listTerminals(sessionId: string, signal?: AbortSignal): Promise<TerminalInfo[]> {
    const body = await this.get<{ terminals: TerminalInfo[] }>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals`,
      signal,
    );
    return body.terminals;
  }

  /** Writes viewer input into one terminal and answers its bounded snapshot. */
  async terminalInput(
    sessionId: string,
    terminalId: string,
    text: string,
    signal?: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.post(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/input`,
      { text },
      signal,
    );
  }

  /** Interrupts one terminal through the same key path the model's tools use. */
  async terminalInterrupt(
    sessionId: string,
    terminalId: string,
    signal?: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.post(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/interrupt`,
      undefined,
      signal,
    );
  }

  /** Resizes one terminal's pseudo-terminal and emulator to the requested
   * character-cell dimensions; the response is the resulting full redraw. */
  async terminalScrollback(
    sessionId: string,
    terminalId: string,
    signal?: AbortSignal,
  ): Promise<{ lines: readonly string[] }> {
    return await this.get(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/scrollback`,
      signal,
    );
  }

  async terminalClose(sessionId: string, terminalId: string, signal?: AbortSignal): Promise<void> {
    return await this.delete(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }`,
      signal,
    );
  }

  async terminalResize(
    sessionId: string,
    terminalId: string,
    columns: number,
    rows: number,
    signal?: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.post(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/resize`,
      { columns, rows },
      signal,
    );
  }

  /** Opens the half-duplex terminal screen socket. Frames are bounded full
   * redraws; input and interrupt never ride this socket. */
  async *terminalFrames(
    sessionId: string,
    terminalId: string,
    signal: AbortSignal,
  ): AsyncGenerator<TerminalFrame> {
    signal.throwIfAborted();
    const url = new URL(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/stream`,
      this.baseUrl,
    );
    url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
    url.searchParams.set("token", this.token);
    const socket = new WebSocket(url);
    const queue: TerminalFrame[] = [];
    let wake: (() => void) | undefined;
    let failure: unknown;
    let closed = false;
    const stop = (error?: unknown) => {
      closed = true;
      failure ??= error;
      wake?.();
    };
    const abort = () => {
      stop(signal.reason);
      socket.close();
    };
    signal.addEventListener("abort", abort, { once: true });
    const timeout = setTimeout(() => {
      stop(new FrontendError("unreachable", 0, "Terminal connection timed out"));
      socket.close();
    }, 15_000);
    socket.onmessage = (event) => {
      clearTimeout(timeout);
      try {
        if (
          typeof event.data !== "string" || event.data.length > 256_000 || queue.length >= 64
        ) throw new Error("Terminal stream capacity exceeded");
        const frame = JSON.parse(event.data) as TerminalFrame;
        if (
          frame.type !== "terminal.snapshot" && frame.type !== "terminal.frame" &&
          frame.type !== "terminal.closed"
        ) return;
        queue.push(frame);
        wake?.();
      } catch {
        stop(new FrontendError("protocol_error", 0, "Invalid terminal stream frame"));
        socket.close();
      }
    };
    socket.onerror = () => stop(new FrontendError("unreachable", 0, "Terminal connection failed"));
    socket.onclose = () => stop(new FrontendError("disconnected", 0, "Terminal view disconnected"));
    try {
      while (true) {
        if (signal.aborted) throw signal.reason;
        const next = queue.shift();
        if (next) {
          yield next;
          if (next.type === "terminal.closed") return;
          continue;
        }
        if (closed) throw failure;
        await new Promise<void>((resolve) => wake = resolve);
        wake = undefined;
      }
    } finally {
      clearTimeout(timeout);
      signal.removeEventListener("abort", abort);
      socket.close();
    }
  }

  async listTasks(sessionId: string, signal?: AbortSignal): Promise<TaskListEntry[]> {
    return await this.get(`/v1/agent/sessions/${sessionId}/tasks`, signal);
  }

  /** Reads one task snapshot by authority and path id. A task that already
   * left the plane (a settled child its parent joined, a closed one-shot) is
   * `404 resource_not_found`; a malformed pair is `400`. */
  async readTask(
    sessionId: string,
    kind: string,
    id: string,
    signal?: AbortSignal,
  ): Promise<TaskSnapshot> {
    return await this.get(
      `/v1/agent/sessions/${sessionId}/tasks/${encodeURIComponent(kind)}/${encodeURIComponent(id)}`,
      signal,
    );
  }

  /** Cancels one session-owned task by URI and answers its terminal snapshot;
   * cancelling an already-terminal task answers it unchanged (idempotent).
   * Cancellation waits cooperatively for termination, so a stuck child keeps
   * the request in flight — surface a busy state instead of retrying. The
   * routed session is the ownership anchor: another session's task is
   * `403 task_forbidden`, an unknown URI `404`, a malformed body `400`, a
   * source that could not settle the task `502 task_cancel_failed`. */
  async cancelTask(sessionId: string, uri: string, signal?: AbortSignal): Promise<TaskSnapshot> {
    return await this.post(`/v1/agent/sessions/${sessionId}/tasks/cancel`, { uri }, signal);
  }

  /**
   * Submits one cell. Command cells answer inline with markdown; agent cells
   * start a run and answer with its identifier.
   */
  async submitTurn(
    sessionId: string,
    text: string | StructuredInput,
    signal?: AbortSignal,
  ): Promise<SubmitAnswer> {
    const response = await this.fetchJson(
      "POST",
      `/v1/agent/sessions/${sessionId}/turns`,
      typeof text === "string" ? { text } : { input: text },
      signal,
    );
    if (response.status === 200) {
      const body = await response.json() as { markdown?: string; sessionId?: string };
      return {
        kind: "command",
        markdown: typeof body.markdown === "string" ? body.markdown : "",
        sessionId: typeof body.sessionId === "string" ? body.sessionId : undefined,
      };
    }
    if (response.status === 202) {
      const body = await response.json() as { runId?: string };
      if (typeof body.runId !== "string") {
        throw new FrontendError("protocol_error", 202, "The turn response carries no runId.");
      }
      return { kind: "turn", runId: body.runId };
    }
    throw await this.errorOf(response);
  }

  async profiles(
    signal?: AbortSignal,
    options?: { discover?: boolean },
  ): Promise<{ id: string; provider: string; model: string; selected?: boolean }[]> {
    const query = options?.discover ? "?discover=1" : "";
    return await this.get(`/v1/model/profiles${query}`, signal);
  }
  /** The configured model sources the discovery refresh can target. */
  async modelSources(signal?: AbortSignal): Promise<string[]> {
    return await this.get("/v1/model/sources", signal);
  }
  /** Re-fetches one source's model listing, bypassing the discovery cache. */
  async discoverModels(
    sourceId: string,
    signal?: AbortSignal,
  ): Promise<
    { sourceId: string; provider: string; failure?: string; models: { id: string }[] }[]
  > {
    return await this.post(
      `/v1/model/sources/${encodeURIComponent(sourceId)}/discover`,
      undefined,
      signal,
    );
  }
  async probeModelEndpoint(
    sourceId: string,
    model?: string,
    signal?: AbortSignal,
  ): Promise<EndpointProbe> {
    const { path, body } = probeRequest(sourceId, model);
    return await this.post(path, body, signal);
  }
  async endpointProbes(signal?: AbortSignal): Promise<EndpointProbe[]> {
    return await this.get("/v1/model/probes", signal);
  }
  async clearEndpointProbes(signal?: AbortSignal): Promise<void> {
    return await this.delete("/v1/model/probes", signal);
  }
  async chatGptAccounts(signal?: AbortSignal): Promise<ChatGptAccountsResponse> {
    return await this.get("/v1/auth/chatgpt/accounts", signal);
  }
  async startChatGptLogin(
    request?: { account?: string; mode?: "pkce" | "device" },
    signal?: AbortSignal,
  ): Promise<ChatGptLoginStart> {
    return await this.post("/v1/auth/chatgpt/login", request ?? {}, signal);
  }
  async chatGptLoginStatus(flowId: string, signal?: AbortSignal): Promise<ChatGptLoginFlowStatus> {
    return await this.get(`/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`, signal);
  }
  async submitChatGptCallback(
    flowId: string,
    callbackUrl: string,
    signal?: AbortSignal,
  ): Promise<ChatGptLoginFlowStatus> {
    return await this.post(
      `/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}/callback`,
      { callbackUrl },
      signal,
    );
  }
  async cancelChatGptLogin(flowId: string, signal?: AbortSignal): Promise<void> {
    return await this.delete(`/v1/auth/chatgpt/login/${encodeURIComponent(flowId)}`, signal);
  }
  async logoutChatGpt(account = "default", signal?: AbortSignal): Promise<void> {
    return await this.delete(`/v1/auth/chatgpt/accounts/${encodeURIComponent(account)}`, signal);
  }
  async providerConfig(signal?: AbortSignal): Promise<ProviderConfigSnapshot> {
    return await this.get("/v1/providers/config", signal);
  }
  async upsertProviderSource(
    sourceId: string,
    request: ProviderSourceUpsertRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const response = await this.fetchJson(
      "PUT",
      `/v1/providers/sources/${encodeURIComponent(sourceId)}`,
      request,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async deleteProviderSource(
    sourceId: string,
    deleteProfiles = false,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const path = `/v1/providers/sources/${encodeURIComponent(sourceId)}${
      deleteProfiles ? "?deleteProfiles=true" : ""
    }`;
    const response = await this.fetchJson("DELETE", path, undefined, signal);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async upsertProviderProfile(
    profileId: string,
    request: ProviderProfileUpsertRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const response = await this.fetchJson(
      "PUT",
      `/v1/providers/profiles/${encodeURIComponent(profileId)}`,
      request,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async batchUpdateProviderProfiles(
    request: ProviderProfileBatchRequest,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const response = await this.fetchJson(
      "POST",
      "/v1/providers/profiles/batch",
      request,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async deleteProviderProfile(
    profileId: string,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const response = await this.fetchJson(
      "DELETE",
      `/v1/providers/profiles/${encodeURIComponent(profileId)}`,
      undefined,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async setDefaultProviderProfile(
    profileId: string,
    signal?: AbortSignal,
  ): Promise<ProviderConfigSnapshot> {
    const response = await this.fetchJson(
      "PUT",
      "/v1/providers/default-profile",
      { profileId },
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }

  async selectProfile(
    sessionId: string,
    profileId: string | null,
    signal?: AbortSignal,
  ): Promise<SessionProfile> {
    const response = await this.fetchJson("PUT", `/v1/agent/sessions/${sessionId}/profile`, {
      profileId,
    }, signal);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  /** Sets or clears one stored session's archive flag. */
  async archiveSession(
    sessionId: string,
    archived: boolean,
    signal?: AbortSignal,
  ): Promise<SessionInfo> {
    return await this.post(
      `/v1/agent/sessions/${sessionId}/archive`,
      { archived },
      signal,
    );
  }

  /** Sets or clears one stored session's pin flag. */
  async pinSession(
    sessionId: string,
    pinned: boolean,
    signal?: AbortSignal,
  ): Promise<SessionInfo> {
    return await this.post(`/v1/agent/sessions/${sessionId}/pin`, { pinned }, signal);
  }

  /** Deletes one stored session; a deleted foreground answers its replacement, which
   * inherits the supplied editor workspace association when provided. */
  async deleteSession(
    sessionId: string,
    signal?: AbortSignal,
    workspace?: WorkspaceAssociation,
  ): Promise<{ deletedId: string; session?: SessionInfo }> {
    return await this.delete(
      `/v1/agent/sessions/${sessionId}`,
      signal,
      workspace === undefined
        ? undefined
        : { workspaceId: workspace.id, workspaceLabel: workspace.label },
    );
  }

  /** Appends a continuation turn after the latest interrupted turn. */
  async continueTurn(
    sessionId: string,
    runId: string,
    signal?: AbortSignal,
  ): Promise<{ runId: string }> {
    return await this.post(
      `/v1/agent/sessions/${sessionId}/turns/${encodeURIComponent(runId)}/continue`,
      undefined,
      signal,
    );
  }

  async committedInput(
    sessionId: string,
    runId: string,
    signal?: AbortSignal,
  ): Promise<CommittedInput> {
    return await this.get(
      `/v1/agent/sessions/${sessionId}/turns/${encodeURIComponent(runId)}/input`,
      signal,
    );
  }
  async fork(
    sessionId: string,
    boundary: { seq: number } | { runId: string; profileId?: string },
    signal?: AbortSignal,
  ): Promise<{ id: string; title?: string }> {
    return await this.post(`/v1/agent/sessions/${sessionId}/fork`, boundary, signal);
  }

  async skills(
    signal?: AbortSignal,
    scope?: { sessionId?: string; workspaceRoot?: string },
  ): Promise<{ skills: SkillChoice[] }> {
    const params = new URLSearchParams();
    if (scope?.sessionId) params.set("sessionId", scope.sessionId);
    if (scope?.workspaceRoot) params.set("workspaceRoot", scope.workspaceRoot);
    const query = params.toString();
    return await this.get(query ? `/v1/skills?${query}` : "/v1/skills", signal);
  }
  async issueUpload(
    session: string,
    view: string,
    signal: AbortSignal,
    attempt: string,
  ): Promise<string> {
    const response = await this.fetchJson(
      "POST",
      `/v1/agent/sessions/${encodeURIComponent(session)}/uploads/${view}?attempt=${
        encodeURIComponent(attempt)
      }`,
      undefined,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    const grant = await response.text();
    if (!/^[A-F0-9]{64}$/.test(grant)) throw new Error("Invalid attachment grant");
    return grant;
  }
  async revokeUploads(
    session: string,
    view: string,
    signal: AbortSignal,
    attempt?: string,
  ): Promise<void> {
    await this.delete(
      `/v1/agent/sessions/${encodeURIComponent(session)}/uploads/${view}${
        attempt === undefined ? "" : "?attempt=" + encodeURIComponent(attempt)
      }`,
      signal,
    );
  }
  async uploadObject(
    sessionId: string,
    payload: Uint8Array | ReadableStream<Uint8Array>,
    signal?: AbortSignal,
  ): Promise<{ sha256: string; byteLength: number }> {
    const isStream = payload instanceof ReadableStream;
    const init: RequestInit & { duplex?: "half" } = {
      method: "POST",
      headers: {
        Authorization: `Bearer ${this.token}`,
        "Content-Type": "application/octet-stream",
      },
      body: isStream ? payload : new Blob([payload as Uint8Array<ArrayBuffer>]),
      signal,
    };
    if (isStream) init.duplex = "half";
    const response = await fetch(`${this.baseUrl}/v1/agent/sessions/${sessionId}/objects`, init);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json();
  }
  async prompts(
    signal?: AbortSignal,
    scope?: { sessionId?: string; workspaceRoot?: string },
  ): Promise<{
    prompts: PromptChoice[];
    templates?: readonly import("../maieutics-frontend/frontendProtocol.ts").PromptTemplateInfo[];
  }> {
    const params = new URLSearchParams();
    if (scope?.sessionId) params.set("sessionId", scope.sessionId);
    if (scope?.workspaceRoot) params.set("workspaceRoot", scope.workspaceRoot);
    const query = params.toString();
    return await this.get(query ? `/v1/prompts?${query}` : "/v1/prompts", signal);
  }
  async complete(
    text: string,
    cursor: number,
    signal?: AbortSignal,
    sessionId?: string,
  ): Promise<CommandCompletion> {
    return await this.post("/v1/agent/complete", { text, cursor, sessionId }, signal);
  }
  async queue(sessionId: string, signal?: AbortSignal): Promise<QueueState> {
    return await this.get(`/v1/agent/sessions/${sessionId}/queue`, signal);
  }
  async enqueue(
    sessionId: string,
    input: StructuredInput | string,
    signal?: AbortSignal,
  ): Promise<QueueAnswer> {
    const answer = await this.post<{ items: { id: string }[] }>(
      `/v1/agent/sessions/${sessionId}/queue`,
      { items: [typeof input === "string" ? { text: input } : { input }] },
      signal,
    );
    const itemId = answer.items?.[0]?.id;
    if (!itemId) throw new FrontendError("protocol_error", 0, "Missing queue item identity");
    return { kind: "queue", itemId };
  }
  async removeQueued(sessionId: string, itemId?: string, signal?: AbortSignal): Promise<void> {
    const response = await this.fetchJson(
      "DELETE",
      `/v1/agent/sessions/${sessionId}/queue${itemId ? `/${encodeURIComponent(itemId)}` : ""}`,
      undefined,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
  }

  /** Answers a pending input request announced by an `input.request` frame.
   * A REPL prompt posts a string; an MCP elicitation posts its field values
   * as an object, or refuses with action `decline`/`cancel` (ADR 0029). A tool
   * approval posts `accept` to allow once, `always` to allow for the session,
   * or `decline`/`cancel` to deny (ADR 0044).
   *
   * `always` and `cancel` are not expressible by omission, so they are always
   * sent. `accept` is sent only when `alwaysSendAction` is set: the elicitation
   * and REPL consumers treat an absent action as accept, but the approval
   * vocabulary deliberately has no such default (an absent action denies), so
   * omitting it there would silently turn "allow once" into a denial. */
  async submitInput(
    requestId: string,
    value: string | Record<string, unknown>,
    options: {
      action?: "accept" | "always" | "decline" | "cancel";
      alwaysSendAction?: boolean;
      sessionId?: string;
      signal?: AbortSignal;
    } = {},
  ): Promise<void> {
    const body: Record<string, unknown> = {
      value: options.sessionId !== undefined && typeof value !== "string"
        ? JSON.stringify(value)
        : value,
    };
    if (
      options.action !== undefined &&
      (options.action !== "accept" || options.alwaysSendAction === true ||
        options.sessionId !== undefined)
    ) {
      body.action = options.action;
    }

    const response = await this.fetchJson(
      "POST",
      options.sessionId === undefined
        ? `/v1/agent/inputs/${encodeURIComponent(requestId)}`
        : `/v1/agent/sessions/${encodeURIComponent(options.sessionId)}/inputs/${
          encodeURIComponent(requestId)
        }`,
      body,
      options.signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    await response.body?.cancel();
  }

  /** Answers an `ide.request` payload (ADR 0042 decision 1). Returns false when
   * the kernel no longer holds the request pending — answered, timed out,
   * cancelled, or replayed by this very reconnect — which callers absorb
   * silently; replay must never become an error surface. */
  async submitIdeAnswer(
    requestId: string,
    answer: { value?: unknown; error?: { code: string; message: string } },
    signal?: AbortSignal,
  ): Promise<boolean> {
    const response = await this.fetchJson("POST", `/v1/agent/ide/${requestId}`, answer, signal);
    if (response.status === 404) {
      await response.body?.cancel();
      return false;
    }
    if (!response.ok) throw await this.errorOf(response);
    await response.body?.cancel();
    return true;
  }

  async cancelRun(runId: string, signal?: AbortSignal): Promise<void> {
    const response = await this.fetchJson(
      "POST",
      `/v1/agent/runs/${runId}/cancel`,
      undefined,
      signal,
    );
    if (!response.ok) throw await this.errorOf(response);
    await response.body?.cancel();
  }

  async executeCommand(text: string, signal?: AbortSignal): Promise<string> {
    const response = await this.fetchJson("POST", "/v1/agent/commands", { text }, signal);
    if (!response.ok) throw await this.errorOf(response);
    const body = await response.json() as { markdown?: string };
    return typeof body.markdown === "string" ? body.markdown : "";
  }

  /**
   * Opens the session events socket and yields frames until aborted or closed
   * by the server. Reconnects with exponential backoff while the signal lives;
   * the reconnect offset is the last sequence observed for the run that is
   * still live (sequences are strictly run-local), and sequenced frames are
   * deduplicated against each run's high-water mark, so replay overlap is
   * harmless.
   */
  async *events(sessionId: string, options: EventsOptions = {}): AsyncGenerator<EventFrame> {
    const lastSeenByRun = new Map<string, number>();
    // Subagent child runs (ADR 0030) share the session events socket under
    // their own runId and run-local sequence space: their marks dedupe only
    // child replay and never claim the reconnect offset (see resumeOffset).
    const childRuns = new Set<string>();
    let backoffMs = InitialBackoffMs;
    let firstConnect = true;
    while (!options.signal?.aborted) {
      // One monotonic offset would mix run-local sequence spaces and hide
      // every frame of the next run; only a still-live run's mark is a
      // meaningful resume point (see resumeOffset).
      const cursor = firstConnect ? undefined : resumeCursor(lastSeenByRun, childRuns);
      const sinceSequence = firstConnect ? options.sinceSequence ?? 0 : cursor?.sequence ?? 0;
      const resumeRunId = !firstConnect && options.runId === undefined
        ? cursor?.runId ?? options.observedRunId?.()
        : undefined;
      firstConnect = false;
      const connectedAt = Date.now();
      const handle = this.openSocket(
        sessionId,
        sinceSequence,
        options.signal,
        options.runId,
        resumeRunId,
        options.inputRequests === true && options.runId === undefined,
        options.media,
      );

      // Open failures are consumed here: reconnect is driven by the message
      // loop ending (onclose/onerror), not by the open promise.
      handle.opened.catch(() => {});

      let delivered = 0;
      try {
        for await (const frame of handle.messages) {
          if (markDelivered(frame, lastSeenByRun, childRuns)) continue;
          delivered++;
          yield frame;
        }
      } finally {
        try {
          handle.socket.close();
        } catch {
          // Already closed.
        }
      }

      // A connection that delivered frames and stayed up for a while was
      // healthy: the outage that ended it retries from the shortest backoff
      // again instead of inheriting a peak reached by earlier flaps.
      if (delivered > 0 && Date.now() - connectedAt >= HealthyConnectionMs) {
        backoffMs = InitialBackoffMs;
      }
      if (options.signal?.aborted) return;
      await sleep(backoffMs, options.signal);
      backoffMs = Math.min(backoffMs * 2, MaxBackoffMs);
    }
  }

  /**
   * Opens the session comms socket (ADR 0024): a full-duplex channel carrying
   * widget comm frames both ways after a JSON hello. Binary frames decode
   * through the shared codec with the envelope sequence; the uplink sends
   * sequence 0 because the server assigns ordering. There is no automatic
   * reconnect — the caller resumes with `sinceSeq` after a close, mirroring
   * the events discipline.
   */
  async commSocket(
    sessionId: string,
    options: { sinceSeq?: number; signal?: AbortSignal } = {},
  ): Promise<CommSocket> {
    const url = new URL(`/v1/agent/sessions/${encodeURIComponent(sessionId)}/comms`, this.baseUrl);
    url.protocol = "ws:";
    url.searchParams.set("sinceSeq", String(options.sinceSeq ?? 0));
    url.searchParams.set("token", this.token);
    return await openCommSocket(
      url.href,
      options.signal,
      (code, message) => new FrontendError(code, 0, message),
    );
  }

  /** Opens a Kestrel-relayed binary Actor WebSocket channel to an approved plugin worker export. */
  async pluginActorSocket<T extends Record<string, (...args: never[]) => unknown>>(
    pluginId: string,
    endpointName: string,
    actorName: string,
    options: PluginActorRelayOptions & {
      readonly sessionId?: string;
      readonly workspaceRoot?: string;
    } = {},
  ): Promise<RelayedPluginActorClient<T>> {
    const url = new URL(
      `/v1/plugins/${encodeURIComponent(pluginId)}/actors/${encodeURIComponent(endpointName)}/ws`,
      this.baseUrl,
    );
    url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
    url.searchParams.set("token", this.token);
    if (options.sessionId) url.searchParams.set("sessionId", options.sessionId);
    if (options.workspaceRoot) url.searchParams.set("workspaceRoot", options.workspaceRoot);
    return await connectRelayedPluginActor<T>(new WebSocket(url), actorName, options);
  }

  private openSocket(
    sessionId: string,
    sinceSequence: number,
    signal?: AbortSignal,
    runId?: string,
    resumeRunId?: string,
    inputRequests = false,
    media?: readonly ("text" | "image")[],
  ): {
    socket: WebSocket;
    opened: Promise<void>;
    messages: AsyncGenerator<EventFrame>;
  } {
    // The standard WebSocket API cannot set headers, so the events endpoint accepts the
    // bearer token as a query parameter (loopback-only internal API). The `ide` parameter
    // is the per-socket IDE capability announcement (ADR 0042 decision 2): it makes this
    // socket a recipient of ide.request payloads and lapses with the connection.
    const url = `${this.baseUrl}/v1/agent/sessions/${sessionId}/events` +
      `?sinceSequence=${sinceSequence}&token=${encodeURIComponent(this.token)}` +
      `&ide=${IdeCapabilityVersion}` +
      (inputRequests ? "&inputRequests=1" : "") +
      (media?.length ? `&media=${encodeURIComponent(media.join(","))}` : "") +
      (runId === undefined ? "" : `&runId=${encodeURIComponent(runId)}`) +
      (resumeRunId === undefined ? "" : `&resumeRunId=${encodeURIComponent(resumeRunId)}`);
    const socket = new WebSocket(url.replace("http://", "ws://"));

    // Frames can arrive in the same network turn as the handshake response, so every
    // handler attaches synchronously at construction — an onmessage attached after
    // `await open` drops that first message (observed on Linux).
    const queue: (EventFrame | "end")[] = [];
    let wake: (() => void) | null = null;
    const enqueue = () => {
      queue.push("end");
      wake?.();
      wake = null;
    };
    socket.onmessage = (event) => {
      try {
        queue.push(JSON.parse(String(event.data)) as EventFrame);
      } catch {
        // A malformed frame is dropped; the server never sends one.
      }
      wake?.();
      wake = null;
    };
    socket.onclose = () => enqueue();
    signal?.addEventListener("abort", () => {
      try {
        socket.close();
      } catch {
        // Already closed.
      }
      enqueue();
    }, { once: true });

    const messages: AsyncGenerator<EventFrame> = (async function* () {
      while (true) {
        while (queue.length > 0) {
          const item = queue.shift()!;
          if (item === "end") return;
          yield item;
        }

        await new Promise<void>((resolve) => wake = resolve);
      }
    })();

    const opened = new Promise<void>((resolve, reject) => {
      socket.onopen = () => resolve();
      // The single error handler both ends the message loop (reconnect) and
      // settles the open promise; after open, reject() is a no-op.
      socket.onerror = () => {
        enqueue();
        reject(new FrontendError("unreachable", 0, "The events socket failed to open."));
      };
    });
    return { socket, opened, messages };
  }

  async get<T>(path: string, signal?: AbortSignal): Promise<T> {
    const response = await this.fetchJson("GET", path, undefined, signal);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json() as T;
  }

  memory(sessionId: string, signal: AbortSignal) {
    return memoryClient(
      <T>(path: string, owner: AbortSignal, method?: "POST" | "PUT" | "DELETE", body?: unknown) =>
        method === "POST"
          ? this.post<T>(path, body, owner)
          : method === "DELETE"
          ? this.delete<T>(path, owner)
          : this.get<T>(path, owner),
      sessionId,
      signal,
    );
  }

  management(sessionId: string, signal: AbortSignal) {
    return managementClient(
      <T>(path: string, owner: AbortSignal, method?: "POST" | "PUT" | "DELETE", body?: unknown) =>
        method === "POST"
          ? this.post<T>(path, body, owner)
          : method === "PUT"
          ? this.put<T>(path, body, owner)
          : method === "DELETE"
          ? this.delete<T>(path, owner)
          : this.get<T>(path, owner),
      sessionId,
      signal,
    );
  }

  /** POSTs without a body and unwraps the `{markdown}` answer the gc/repair
   * endpoints reuse. */
  private async commandAnswer(
    method: "POST",
    path: string,
    signal?: AbortSignal,
  ): Promise<string> {
    const response = await this.fetchJson(method, path, undefined, signal);
    if (!response.ok) throw await this.errorOf(response);
    const body = await response.json() as { markdown?: string };
    return typeof body.markdown === "string" ? body.markdown : "";
  }

  private async post<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
    const response = await this.fetchJson("POST", path, body, signal);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json() as T;
  }

  private async put<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
    const response = await this.fetchJson("PUT", path, body, signal);
    if (!response.ok) throw await this.errorOf(response);
    return await response.json() as T;
  }

  private async delete<T>(
    path: string,
    signal?: AbortSignal,
    body?: unknown,
  ): Promise<T> {
    const response = await this.fetchJson("DELETE", path, body, signal);
    if (!response.ok) throw await this.errorOf(response);
    if (response.status === 204) return undefined as T;
    return await response.json() as T;
  }

  private fetchJson(
    method: "GET" | "POST" | "PUT" | "DELETE",
    path: string,
    body: unknown,
    signal?: AbortSignal,
  ): Promise<Response> {
    return fetch(`${this.baseUrl}${path}`, {
      method,
      headers: {
        "Authorization": `Bearer ${this.token}`,
        ...(body === undefined ? {} : { "Content-Type": "application/json" }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal,
    });
  }

  private async errorOf(response: Response): Promise<FrontendError> {
    let diagnostics;
    let code = "protocol_error";
    let message = `The server answered ${response.status}.`;
    try {
      const body = await response.json() as {
        code?: string;
        message?: string;
        diagnostics?: unknown;
      };
      diagnostics = readRenderDiagnostics(body.diagnostics);
      if (typeof body.code === "string") code = body.code;
      if (typeof body.message === "string") message = body.message;
    } catch {
      // A non-JSON error body keeps the generic message.
    }
    return new FrontendError(code, response.status, message, diagnostics);
  }
}
/** Reconnect backoff bounds, in milliseconds. */
const InitialBackoffMs = 250;
const MaxBackoffMs = 8000;
/** A connection that delivered frames and stayed up at least this long counts
 * as healthy: the next outage retries from the shortest backoff again. */
const HealthyConnectionMs = 10_000;
/** The reconnect cursor: the identity and last sequence of a top-level run that is still
 * live — a run that produced no terminal frame. Settled runs drop out of the
 * map, so their numbers cannot leak into the next run's replay request
 * (sequences are strictly run-local); child runs are skipped — their marks
 * dedupe only child replay, and letting a child-local number claim the offset
 * would make the server filter away the live parent's frames; 0 means "no run
 * is live". Run-less sequenced frames (keyed "") never claim the offset. */
function resumeCursor(
  lastSeenByRun: Map<string, number>,
  childRuns: ReadonlySet<string>,
): { runId: string; sequence: number } | undefined {
  let cursor: { runId: string; sequence: number } | undefined;
  for (const [runId, sequence] of lastSeenByRun) {
    if (runId !== "" && !childRuns.has(runId) && (!cursor || sequence > cursor.sequence)) {
      cursor = { runId, sequence };
    }
  }
  return cursor;
}

/** Records one frame against its run's high-water mark; returns whether the
 * frame was already delivered on this connection (replay overlap) and must be
 * skipped — sequences are strictly increasing run-local, so a frame at or
 * below the mark is a repeat. Terminal frames settle their run (the entry
 * goes); a run.started replaces the previous top-level run's marks unless it
 * announces a subagent child of the live run, keeping the map bounded. */
function markDelivered(
  frame: EventFrame,
  lastSeenByRun: Map<string, number>,
  childRuns: Set<string>,
): boolean {
  const runId = typeof frame.runId === "string" ? frame.runId : "";
  const knownRun = lastSeenByRun.has(runId);
  if (typeof frame.sequence === "number") {
    const mark = lastSeenByRun.get(runId);
    if (mark !== undefined && frame.sequence <= mark) return true;
    lastSeenByRun.set(runId, frame.sequence);
  }

  if (frame.type === "run.started") {
    // A zero-offset reconnect can replay the same root start followed by child frames.
    // Keep the child's existing marks for that root.
    if (knownRun && !childRuns.has(runId)) return false;
    // The session's single-run gate keeps one TOP-LEVEL run in flight: a
    // run.started arriving while another run's marks are live is a subagent
    // child run (ADR 0030) — it runs on its own run-local sequence space and
    // must not wipe the live run's mark, or every reconnect would replay the
    // parent's frames from zero (dedupe broken, duplicated answer text).
    // With no live run it is the next top-level run: earlier runs' marks are
    // stale and go. Run-less frames ("") stay — their numbers are not a
    // run's and still dedupe.
    if (
      frame.runActive !== undefined ||
      liveTopLevelRun(lastSeenByRun, childRuns, runId) === undefined
    ) {
      childRuns.clear();
      for (const key of [...lastSeenByRun.keys()]) {
        if (key !== runId && key !== "") lastSeenByRun.delete(key);
      }
      if (runId && !lastSeenByRun.has(runId)) lastSeenByRun.set(runId, 0);
    } else {
      childRuns.add(runId);
    }
  } else if (
    frame.type === "run.completed" || frame.type === "run.failed" ||
    frame.type === "run.missing"
  ) {
    // A child terminal frame retires the child entry too (its replay dedupe
    // ends with it); run.missing only ever targets the top-level run.
    lastSeenByRun.delete(runId);
    childRuns.delete(runId);
  }
  return false;
}

/** The one live top-level run's key, if any: a non-empty key other than
 * `exclude` that is not a registered child. Child keys survive a lost child
 * terminal frame (child replay is best-effort), so they must not count as
 * the live run or the next top-level run.started would read as a child. */
function liveTopLevelRun(
  lastSeenByRun: Map<string, number>,
  childRuns: ReadonlySet<string>,
  exclude: string,
): string | undefined {
  for (const key of lastSeenByRun.keys()) {
    if (key !== "" && key !== exclude && !childRuns.has(key)) return key;
  }
  return undefined;
}

function sleep(ms: number, signal?: AbortSignal): Promise<void> {
  if (signal?.aborted) return Promise.resolve();
  return new Promise((resolve) => {
    const finish = () => {
      clearTimeout(timer);
      signal?.removeEventListener("abort", finish);
      resolve();
    };
    const timer = setTimeout(finish, ms);
    signal?.addEventListener("abort", finish, { once: true });
  });
}
