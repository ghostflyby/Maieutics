import type { BrowserMessage, Localizer } from "./localize.ts";
import {
  type ConversationLocalizer,
  type ConversationPage,
  ConversationRuntime,
  type ConversationSubmission,
  type DraftSnapshot,
  QueueDraftRecovery,
  snapshotFromInput,
} from "../maieutics-ui/mod.ts";
import type { ViewFrame } from "../maieutics-frontend/frontendConversation.ts";
import type {
  EventFrame,
  SessionInfo,
  TaskListEntry,
  TaskSnapshot,
} from "../maieutics-frontend/frontendProtocol.ts";
import { BrowserConnection, BrowserError } from "./transport.ts";
import { type Artifact, type QueueState, type RequestItem, type SessionView } from "./contracts.ts";
import { BrowserPresentation } from "./presentation.ts";
import { TurnView } from "../maieutics-frontend/turnView.ts";
import {
  isCommandInput,
  pluginCommandInput,
  type StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";

/** Session observer survives route changes. It never owns the accepted Agent run. */
export class BrowserSession {
  readonly state: SessionView;
  readonly answering = new Set<string>();
  readonly answerErrors = new Map<string, BrowserMessage>();
  private readonly presentation: BrowserPresentation;
  private owner = new AbortController();
  private runtime: ConversationRuntime | undefined;
  private readonly lifetime = new AbortController();
  private pumps: Promise<void> = Promise.resolve();
  private readyView = false;
  private readyEvents = false;
  private readonly seen = new Map<string, number>();
  private readonly terminal = new Set<string>();
  private terminalOwner: AbortController | undefined;
  private tasksRead = 0;
  private terminalsRead = 0;
  private taskRefreshQueued = false;
  private connectionAttempt: Promise<void> | undefined;
  private closed = false;
  private disposal: Promise<void> | undefined;
  private children: TurnView | undefined;
  private childIds: string[] = [];
  private queueRead = 0;
  private profileRead = 0;
  initialDraft?: StructuredInput;
  readonly savedDrafts: DraftSnapshot[] = [];
  structured = false;
  typedProfile = false;
  /** Whether the connected server advertises the session terminal surface. */
  terminalEnabled = false;
  constructor(
    private readonly connection: BrowserConnection,
    info: SessionInfo,
    private readonly changed: () => void,
    localize?: Localizer,
    localizeShared?: ConversationLocalizer,
    readonly recovery = new QueueDraftRecovery(),
    private readonly onProfileChanged?: () => void,
    private readonly observingCommits: () => boolean = () => true,
  ) {
    this.presentation = new BrowserPresentation(
      connection,
      info.id,
      (message) => {
        this.state.notice = message;
        this.changed();
      },
      localize,
      localizeShared,
      () => {
        this.state.blockCommitSequence++;
        if (this.observingCommits()) this.changed();
      },
    );
    this.state = {
      info,
      host: this.presentation.host,
      blockCommitSequence: 0,
      connection: "connecting",
      run: { state: "idle", tools: [] },
      requests: [],
      artifacts: [],
      pendingAdmission: false,
      admissionUnknown: false,
      uploading: 0,
      interaction: { humanRequests: true, imageOutput: false },
      profileId: info.profileId,
      tasks: [],
      tasksBusy: false,
      terminals: [],
    };
  }
  get evictable(): boolean {
    const state = this.state;
    if (
      this.connectionAttempt || this.initialDraft || state.pendingAdmission ||
      state.admissionUnknown ||
      state.uploading || state.requests.length || state.tasksBusy || state.terminals.length ||
      !["idle", "completed", "cancelled", "failed"].includes(state.run.state)
    ) return false;
    const draft = state.view?.input.snapshot();
    return !!draft && !draft.text && !draft.items.length;
  }

  connect(): Promise<void> {
    if (this.closed) return Promise.reject(new Error("session_closed"));
    if (this.connectionAttempt) return this.connectionAttempt;
    const attempt = this.restart();
    this.connectionAttempt = attempt;
    return attempt.finally(() => {
      if (this.connectionAttempt === attempt) this.connectionAttempt = undefined;
    });
  }
  private async restart() {
    const draft = this.state.view?.input.snapshot() ??
      (this.initialDraft ? snapshotFromInput(this.initialDraft) : { text: "", items: [] });
    this.owner.abort();
    await this.pumps;
    await this.runtime?.dispose();
    this.runtime = undefined;
    this.state.view = undefined;
    this.lifetime.signal.throwIfAborted();
    this.owner = new AbortController();
    const signal = AbortSignal.any([this.owner.signal, this.lifetime.signal]);
    this.readyView = false;
    this.readyEvents = false;
    this.state.connection = "connecting";
    this.state.error = undefined;
    this.changed();
    const fail = (error: unknown) => {
      if (signal.aborted) return;
      this.state.connection = "offline";
      this.state.error = safeError(error);
      if (["running", "waiting", "stopping"].includes(this.state.run.state)) {
        this.state.run.state = "unknown";
      }
      this.owner.abort();
      this.changed();
    };
    const view = this.observeView(signal, draft).catch(fail);
    const events = this.observeEvents(signal).catch(fail);
    this.pumps = Promise.all([view, events]).then(() => {});
    // This operation starts owned pumps; readiness is published only after both actual handshakes.
    await Promise.resolve();
  }
  private ready() {
    if (this.readyView && this.readyEvents) this.state.connection = "connected";
    this.changed();
  }
  private async observeView(signal: AbortSignal, draft: DraftSnapshot) {
    const stream = this.connection.frames<ViewFrame>(this.state.info.id, "view/events", signal);
    try {
      let first = await stream.next();
      while (
        !first.done &&
        (!first.value || !["view.snapshot", "view.change"].includes(first.value.type))
      ) first = await stream.next();
      if (first.done || first.value.type !== "view.snapshot") {
        throw new BrowserError("protocol_error", { key: "missingViewSnapshot" });
      }
      const page = first.value.page;
      let initial: ConversationPage | undefined = page;
      const runtime = new ConversationRuntime(this.state.info.id, {
        readPage: async (query, caller) => {
          if (initial && query.offset === undefined) {
            const result = initial;
            initial = undefined;
            return result;
          }
          return await this.connection.request(
            `/v1/agent/sessions/${this.state.info.id}/view/entries?epoch=${
              encodeURIComponent(page.epoch)
            }&limit=${query.limit}${query.offset === undefined ? "" : `&offset=${query.offset}`}`,
            caller,
          );
        },
        readContent: async (id, revision, caller) =>
          await this.connection.request(
            `/v1/agent/sessions/${this.state.info.id}/view/blocks/${encodeURIComponent(id)}?epoch=${
              encodeURIComponent(page.epoch)
            }&revision=${encodeURIComponent(revision)}`,
            caller,
          ),
      });
      this.runtime = runtime;
      await runtime.loadPage(undefined, signal);
      signal.throwIfAborted();
      const attachment = runtime.attachView("browser");
      attachment.input.restore(draft);
      this.initialDraft = undefined;
      this.state.view = attachment;
      if (first.value.activeRunId) this.active(first.value.activeRunId);
      this.readyView = true;
      this.ready();
      for await (const frame of stream) {
        signal.throwIfAborted();
        if (!frame || typeof frame.type !== "string") continue;
        if (frame.type === "view.snapshot") {
          throw new BrowserError("protocol_error", { key: "unexpectedViewSnapshot" });
        }
        if (frame.type !== "view.change") continue;
        runtime.apply(frame.change);
        const prior = this.state.run;
        if (frame.activeRunId) this.active(frame.activeRunId);
        if (this.state.run !== prior) this.changed();
      }
    } finally {
      await stream.return(undefined);
    }
  }
  private active(id: string) {
    if (this.state.run.runId === id && this.state.run.state === "unknown") {
      this.state.run = {
        ...this.state.run,
        state: this.state.requests.length ? "waiting" : "running",
      };
    }
    if (!this.terminal.has(id) && this.state.run.runId !== id) {
      this.state.run = { state: "running", runId: id, tools: [] };
      this.children = new TurnView(id);
      this.childIds = [];
    }
  }
  private async observeEvents(signal: AbortSignal) {
    let eventRunId: string | undefined;
    for await (
      const frame of this.connection.frames<EventFrame>(
        this.state.info.id,
        "events",
        signal,
        this.state.run.runId,
      )
    ) {
      signal.throwIfAborted();
      if (!frame || typeof frame.type !== "string") continue;
      // Only top-level starts carry runActive, including false on completed replay.
      // A projection may already point at a newer active root than this replay.
      if (frame.type === "run.started" && frame.runId && frame.runActive !== undefined) {
        eventRunId = frame.runId;
        if (
          frame.runActive || !["running", "waiting", "stopping"].includes(this.state.run.state)
        ) this.active(frame.runId);
      }
      if (frame.sequence !== undefined && frame.runId) {
        if ((this.seen.get(frame.runId) ?? 0) >= frame.sequence) continue;
        this.seen.delete(frame.runId);
        this.seen.set(frame.runId, frame.sequence);
        if (this.seen.size > 32) this.seen.delete(this.seen.keys().next().value ?? "");
      }
      for (const image of frame.images ?? []) {
        if (!this.state.artifacts.some((item) => item.sha256 === image.sha256)) {
          this.state.artifacts = [...this.state.artifacts, {
            ...image,
            name: `image-${image.sha256.slice(0, 8)}`,
          }].slice(-128);
        }
      }
      if (
        frame.runId && this.state.run.runId && frame.runId !== this.state.run.runId && this.children
      ) {
        if (frame.runId === eventRunId || eventRunId !== this.state.run.runId) continue;
        const changed = this.children.applySubagent(frame);
        if (changed && !this.childIds.includes(frame.runId) && this.childIds.length < 16) {
          this.childIds.push(frame.runId);
        }
        this.state.run = {
          ...this.state.run,
          children: (this.children.renderOutput().subagents ?? []).map((child, index) => ({
            ...child,
            runId: this.childIds[index] ?? "",
          })),
        };
        this.changed();
        continue;
      }
      if (
        (frame.type === "text.delta" || frame.type === "reasoning.delta") && !frame.images?.length
      ) continue;
      if (frame.type === "hello") {
        if (frame.session) {
          this.state.info = frame.session;
          this.state.profileId = frame.session.profileId ?? this.state.profileId;
        }
        const [, interaction] = await Promise.all([
          this.refreshQueue(signal),
          this.connection.request<SessionView["interaction"]>(
            `/v1/agent/sessions/${this.state.info.id}/interaction`,
            signal,
          ),
        ]);
        signal.throwIfAborted();
        this.state.interaction = interaction;
        if (this.typedProfile) await this.refreshProfile(signal);
        this.queueTaskRefresh();
        this.readyEvents = true;
        this.ready();
      } else if (frame.type === "session.profile_changed") {
        try {
          await this.refreshProfile(signal);
          this.onProfileChanged?.();
        } catch {
          // Transient profile readback failure must not tear down the live session.
        }
      } else if (frame.type === "session.updated" && frame.session) {
        this.state.info = frame.session;
        if (!this.typedProfile) {
          this.state.profileId = frame.session.profileId ?? this.state.profileId;
        }
      } else if (
        (frame.type === "history.compacted" || frame.type === "history.trimmed") &&
        frame.history?.context
      ) {
        // Compaction can happen between runs, so the header follows the event's refreshed
        // usage instead of waiting for an unrelated title update.
        this.state.info = { ...this.state.info, context: frame.history.context };
        this.changed();
      } else if (frame.type === "input.pending") {
        const pending = frame.requests ?? [];
        if (pending.length > 64 || pending.some((r) => typeof r.requestId !== "string")) {
          throw new BrowserError("request_capacity", { key: "invalidPendingRequests" });
        }
        this.state.requests = pending as RequestItem[];
        for (const request of this.state.requests) {
          if (this.answerErrors.has(request.requestId)) {
            this.answering.delete(request.requestId);
            this.answerErrors.set(
              request.requestId,
              { key: "answerUnconfirmed" },
            );
          }
        }
      } else if (frame.type === "input.request" && frame.requestId) {
        const pending = this.state.requests.filter((r) => r.requestId !== frame.requestId);
        if (pending.length >= 64) {
          throw new BrowserError("request_capacity", { key: "pendingRequestsCapacity" });
        }
        this.state.requests = [...pending, frame as RequestItem];
      } else if (frame.type === "input.resolved") {
        this.state.requests = this.state.requests.filter((r) => r.requestId !== frame.requestId);
        if (frame.requestId) {
          this.answering.delete(frame.requestId);
          this.answerErrors.delete(frame.requestId);
        }
      } else if (frame.type === "provider.notice" && frame.message) {
        this.state.notice = { key: "providerNotice", args: [frame.message] };
      } else if (frame.type === "turn.continuation") {
        this.state.notice = {
          key: "turnContinuation",
          args: [
            frame.continuationAttempt ?? 1,
            frame.maxContinuations ?? frame.continuationAttempt ?? 1,
          ],
        };
      } else if (frame.type === "queue.updated" && frame.queue) {
        try {
          await this.refreshQueue();
        } catch {
          // Transient queue refresh failure must not tear down the live session.
        }
      } else if (
        frame.type === "run.started" && frame.runId && frame.runActive !== false &&
        !this.state.run.runId
      ) this.active(frame.runId);
      else if (
        (frame.type === "run.completed" || frame.type === "run.failed") &&
        frame.runId === this.state.run.runId
      ) {
        if (frame.runId) this.terminal.add(frame.runId);
        if (this.terminal.size > 32) {
          this.terminal.delete(this.terminal.values().next().value ?? "");
        }
        if (
          typeof this.state.notice === "object" && this.state.notice?.key === "turnContinuation"
        ) {
          this.state.notice = undefined;
        }
        this.state.run = {
          ...this.state.run,
          state: frame.type === "run.failed"
            ? frame.code === "agent_cancelled" || frame.code === "cancelled"
              ? "cancelled"
              : "failed"
            : "completed",
          model: frame.model,
          usage: frame.usage,
          message: frame.message,
        };
        this.state.requests = this.state.requests.filter((r) => r.scoped);
        if (frame.type === "run.completed") {
          try {
            await this.refreshUsage(signal);
          } catch {
            // The terminal frame already carries this run's usage; totals refresh later.
          }
        }
      } else if (frame.type === "run.missing") {
        this.state.notice = { key: "runReplayIncomplete" };
      } else if (frame.type.startsWith("tool.") && frame.callId) {
        if (frame.tool?.startsWith("terminal_") || frame.tool === "agent_spawn") {
          this.queueTaskRefresh();
        }
        const previous = this.state.run.tools.find((t) => t.id === frame.callId);
        const tools = this.state.run.tools.filter((t) => t.id !== frame.callId);
        const detail = JSON.stringify(
          frame.result ?? frame.arguments ?? frame.content ?? null,
          null,
          2,
        );
        this.state.run = {
          ...this.state.run,
          tools: [...tools, {
            id: frame.callId,
            name: frame.tool ?? previous?.name ?? frame.callId,
            status: frame.type,
            detail: detail.slice(0, 64_000),
            detailTruncated: detail.length > 64_000,
          }].slice(-64),
        };
      }
      if (this.state.requests.length && this.state.run.state === "running") {
        this.state.run.state = "waiting";
      } else if (!this.state.requests.length && this.state.run.state === "waiting") {
        this.state.run.state = "running";
      }
      this.changed();
    }
  }
  /** Re-reads the session task plane; the plane has no push, so run and tool
   * lifecycle frames are the refresh edges and the list view also refreshes on
   * demand. */
  async refreshTasks(signal = this.owner.signal) {
    const read = ++this.tasksRead;
    this.state.tasksBusy = true;
    this.changed();
    try {
      const entries = await this.connection.request<TaskListEntry[]>(
        `/v1/agent/sessions/${this.state.info.id}/tasks`,
        signal,
      );
      if (signal.aborted || read !== this.tasksRead) return;
      this.state.tasks = Array.isArray(entries) ? entries.slice(0, 256) : [];
      this.state.tasksError = undefined;
    } catch (error) {
      if (signal.aborted || read !== this.tasksRead) return;
      this.state.tasksError = safeError(error);
    } finally {
      if (read === this.tasksRead) {
        this.state.tasksBusy = false;
        this.changed();
      }
    }
  }
  async selectTask(entry: TaskListEntry) {
    this.state.taskSelectedUri = entry.uri;
    this.state.taskDetail = undefined;
    this.changed();
    const id = entry.terminal?.sessionId ?? entry.agent?.runId ?? lastPathSegment(entry.uri);
    try {
      const detail = await this.connection.request<TaskSnapshot>(
        `/v1/agent/sessions/${this.state.info.id}/tasks/${encodeURIComponent(entry.kind)}/${
          encodeURIComponent(id)
        }`,
        this.owner.signal,
      );
      if (this.state.taskSelectedUri !== entry.uri) return;
      this.state.taskDetail = detail;
    } catch (error) {
      if (this.state.taskSelectedUri !== entry.uri) return;
      this.state.tasksError = safeError(error);
    }
    this.changed();
  }
  async cancelTask(entry: TaskListEntry) {
    this.state.tasksBusy = true;
    this.changed();
    try {
      const detail = await this.connection.request<TaskSnapshot>(
        `/v1/agent/sessions/${this.state.info.id}/tasks/cancel`,
        this.owner.signal,
        "POST",
        { uri: entry.uri },
      );
      if (this.state.taskSelectedUri === entry.uri) this.state.taskDetail = detail;
      await this.refreshTasks();
    } catch (error) {
      this.state.tasksError = safeError(error);
    } finally {
      this.state.tasksBusy = false;
      this.changed();
    }
  }
  closeTaskDetail() {
    this.state.taskSelectedUri = undefined;
    this.state.taskDetail = undefined;
    this.changed();
  }

  /** Re-reads the session-owned terminal list; persistent and timed-out one-shot
   * terminals are both listed while they live. */
  async refreshTerminals(signal = this.owner.signal) {
    if (!this.terminalEnabled) return;
    const read = ++this.terminalsRead;
    try {
      const terminals = await this.connection.terminals(this.state.info.id, signal);
      if (signal.aborted || read !== this.terminalsRead) return;
      this.state.terminals = terminals;
    } catch (error) {
      if (signal.aborted || read !== this.terminalsRead) return;
      this.state.notice = safeError(error);
    }
    this.changed();
  }
  openTerminal(id: string) {
    if (!this.terminalEnabled) return;
    this.terminalOwner?.abort();
    const owner = new AbortController();
    this.terminalOwner = owner;
    this.state.terminal = { id, busy: true };
    this.changed();
    void this.pumpTerminal(id, owner);
  }
  closeTerminal() {
    this.terminalOwner?.abort();
    this.terminalOwner = undefined;
    this.state.terminal = undefined;
    this.changed();
  }
  async endTerminal(id: string) {
    await this.connection.request<void>(
      `/v1/agent/sessions/${encodeURIComponent(this.state.info.id)}/terminals/${
        encodeURIComponent(id)
      }`,
      this.owner.signal,
      "DELETE",
    );
    await this.refreshTerminals();
  }
  async loadTerminalScrollback() {
    const current = this.state.terminal;
    const viewer = this.terminalOwner;
    if (!current || !viewer) return;
    const signal = AbortSignal.any([this.owner.signal, this.lifetime.signal, viewer.signal]);
    const history = await this.connection.request<{ lines: readonly string[] }>(
      `/v1/agent/sessions/${encodeURIComponent(this.state.info.id)}/terminals/${
        encodeURIComponent(current.id)
      }/scrollback`,
      signal,
    ).catch((error) => {
      if (!signal.aborted) throw error;
    });
    if (history && !signal.aborted && this.state.terminal?.id === current.id) {
      this.state.terminal = { ...this.state.terminal, scrollback: history.lines };
      this.changed();
    }
  }
  private async pumpTerminal(id: string, owner: AbortController) {
    const signal = AbortSignal.any([this.owner.signal, this.lifetime.signal, owner.signal]);
    try {
      for await (const frame of this.connection.terminalFrames(this.state.info.id, id, signal)) {
        signal.throwIfAborted();
        if (!frame || typeof frame.type !== "string") {
          throw new BrowserError("protocol_error", { key: "invalidKernelJson" });
        }
        if (
          frame.type !== "terminal.snapshot" && frame.type !== "terminal.frame" &&
          frame.type !== "terminal.closed"
        ) continue;
        this.state.terminal = { ...this.state.terminal, id, frame, busy: false };
        this.changed();
        if (frame.type === "terminal.closed") {
          await this.refreshTerminals(signal);
          return;
        }
      }
    } catch (error) {
      if (signal.aborted) return;
      this.state.terminal = {
        id,
        frame: this.state.terminal?.frame,
        error: safeError(error),
        busy: false,
      };
      this.changed();
    } finally {
      if (this.terminalOwner === owner) this.terminalOwner = undefined;
    }
  }
  async sendTerminalInput(text: string) {
    const current = this.state.terminal;
    const viewer = this.terminalOwner;
    if (!current || !viewer || current.frame?.type === "terminal.closed") return;
    const frame = await this.connection.terminalInput(
      this.state.info.id,
      current.id,
      text,
      this.owner.signal,
    );
    const active = this.state.terminal;
    if (this.terminalOwner === viewer && active && active.frame?.type !== "terminal.closed") {
      this.state.terminal = { ...active, frame, busy: false };
      this.changed();
    }
  }
  async interruptTerminal() {
    const current = this.state.terminal;
    const viewer = this.terminalOwner;
    if (!current || !viewer || current.frame?.type === "terminal.closed") return;
    const frame = await this.connection.terminalInterrupt(
      this.state.info.id,
      current.id,
      this.owner.signal,
    );
    const active = this.state.terminal;
    if (this.terminalOwner === viewer && active && active.frame?.type !== "terminal.closed") {
      this.state.terminal = { ...active, frame, busy: false };
      this.changed();
    }
  }
  /** Coalesces lifecycle-triggered task/terminal refreshes into one read per turn. */
  private queueTaskRefresh() {
    if (this.taskRefreshQueued) return;
    this.taskRefreshQueued = true;
    queueMicrotask(() => {
      this.taskRefreshQueued = false;
      if (this.closed) return;
      void this.refreshTasks().catch(() => {});
      void this.refreshTerminals().catch(() => {});
    });
  }

  async submit(submission: ConversationSubmission) {
    this.requireConnected();
    if (this.state.pendingAdmission || this.state.admissionUnknown) return;
    this.state.pendingAdmission = true;
    this.state.error = undefined;
    this.changed();
    let command = isCommandInput(submission.text);
    const busy = ["running", "waiting", "stopping"].includes(this.state.run.state);
    if (busy && !command) {
      try {
        command = await pluginCommandInput(submission.text, (leader) =>
          this.connection.request(
            "/v1/agent/complete",
            this.owner.signal,
            "POST",
            { text: leader, cursor: leader.length, sessionId: this.state.info.id },
          ));
      } catch (error) {
        this.state.pendingAdmission = false;
        this.changed();
        throw error;
      }
    }
    if (command && submission.context?.length) {
      this.state.pendingAdmission = false;
      throw new BrowserError("command_context", { key: "removeContextBeforeCommand" }, 400);
    }
    if (!this.structured && submission.context?.length) {
      this.state.pendingAdmission = false;
      throw new BrowserError(
        "structured_input_unavailable",
        { key: "structuredInputUnavailable" },
        400,
      );
    }
    const queued = !command && busy;
    const input: StructuredInput = { text: submission.text, context: submission.context ?? [] };
    const body = this.structured && !command ? { input } : { text: submission.text };
    const runtime = this.runtime;
    let acknowledged = false;
    let destination: string | undefined;
    try {
      const answer = await this.connection.request<{
        runId?: string;
        markdown?: string;
        sessionId?: string;
        items?: { id: string; position: number }[];
      }>(
        `/v1/agent/sessions/${this.state.info.id}/${queued ? "queue" : "turns"}`,
        this.owner.signal,
        "POST",
        queued ? { items: [body] } : body,
      );
      if (queued) {
        const itemId = answer.items?.[0]?.id;
        if (!itemId) throw new BrowserError("protocol_error", { key: "queueAckMissingItemId" });
        this.recovery.remember(this.state.info.id, itemId, input);
      }
      acknowledged = true;
      if (answer.runId) this.active(answer.runId);
      if (answer.markdown) this.state.notice = answer.markdown;
      if (runtime === this.runtime) {
        runtime?.confirmSubmission(submission.viewId, submission.revision);
      }
      if (!queued && answer.sessionId && answer.sessionId !== this.state.info.id) {
        destination = answer.sessionId;
      }
    } catch (error) {
      this.state.error = safeError(error);
      if (
        !acknowledged &&
        (!(error instanceof BrowserError) || error.status === 0 || error.status >= 500)
      ) {
        this.state.admissionUnknown = true;
        this.state.notice = { key: "submissionUnconfirmed" };
      }
    } finally {
      this.state.pendingAdmission = false;
      this.changed();
    }
    if (acknowledged && queued) {
      try {
        await this.refreshQueue();
      } catch {
        // Queue admission already succeeded; live events and reopen reconcile state.
      }
    }
    return destination;
  }
  /** Appends a continuation turn after the latest interrupted (truncated) turn. The
   * interrupted turn stays canonical history; the server starts a normal new run. */
  async continueTurn(runId: string) {
    this.requireConnected();
    if (this.state.pendingAdmission || this.state.admissionUnknown) return;
    this.state.pendingAdmission = true;
    this.state.error = undefined;
    this.changed();
    try {
      const answer = await this.connection.request<{ runId?: string }>(
        `/v1/agent/sessions/${this.state.info.id}/turns/${encodeURIComponent(runId)}/continue`,
        this.owner.signal,
        "POST",
      );
      if (answer.runId) this.active(answer.runId);
    } catch (error) {
      this.state.error = safeError(error);
    } finally {
      this.state.pendingAdmission = false;
      this.changed();
    }
  }
  /** Re-reads the server's session totals so the header follows a just-committed turn. */
  async refreshUsage(signal = this.owner.signal): Promise<void> {
    const info = await this.connection.request<SessionInfo>(
      `/v1/agent/sessions/${this.state.info.id}`,
      signal,
    );
    if (signal.aborted) return;
    this.state.info = info;
    this.changed();
  }
  async refreshQueue(signal = this.owner.signal) {
    const read = ++this.queueRead;
    const queue = await this.connection.request<QueueState>(
      `/v1/agent/sessions/${this.state.info.id}/queue`,
      signal,
    );
    if (
      signal.aborted || read !== this.queueRead ||
      (queue.version ?? 0) < (this.state.queue?.version ?? 0)
    ) return;
    this.state.queue = queue;
    for (const outcome of queue.outcomes ?? []) {
      if (outcome.runId || outcome.state === "cancelled") this.recovery.release(outcome.itemId);
    }
    this.changed();
  }
  restoreQueued(id: string): void {
    const input = this.recovery.get(this.state.info.id, id), view = this.state.view;
    if (!input || !view) {
      throw new BrowserError("queue_item_expired", { key: "draftRecoveryUnavailable" });
    }
    if (!view.input.empty) {
      this.savedDrafts.push(view.input.snapshot());
      if (this.savedDrafts.length > 8) this.savedDrafts.shift();
    }
    view.input.restore({
      text: input.text,
      items: (input.context ?? []).map((context) => ({
        id: crypto.randomUUID(),
        label: context.name,
        state: "ready",
        context,
      })),
    });
    this.recovery.release(id);
    this.changed();
  }
  restoreSaved(): void {
    const view = this.state.view, saved = this.savedDrafts.pop();
    if (!view || !saved) return;
    if (!view.input.empty) this.savedDrafts.unshift(view.input.snapshot());
    view.input.restore(saved);
    this.changed();
  }
  async removeQueued(id?: string) {
    this.requireConnected();
    await this.connection.request(
      `/v1/agent/sessions/${this.state.info.id}/queue${id ? `/${encodeURIComponent(id)}` : ""}`,
      this.owner.signal,
      "DELETE",
    );
    await this.refreshQueue();
  }
  async answer(request: RequestItem, action: string, value: string) {
    this.requireConnected();
    if (this.answering.has(request.requestId)) return;
    this.answering.add(request.requestId);
    this.answerErrors.delete(request.requestId);
    this.changed();
    try {
      await this.connection.request(
        request.scoped
          ? `/v1/agent/sessions/${this.state.info.id}/inputs/${
            encodeURIComponent(request.requestId)
          }`
          : `/v1/agent/inputs/${encodeURIComponent(request.requestId)}`,
        this.owner.signal,
        "POST",
        {
          action,
          value: !request.scoped && request.kind === "elicitation" && action === "accept"
            ? JSON.parse(value)
            : value,
        },
      );
      this.state.requests = this.state.requests.filter((r) => r.requestId !== request.requestId);
      this.answering.delete(request.requestId);
    } catch (error) {
      this.answerErrors.set(request.requestId, safeError(error));
      if (error instanceof BrowserError && error.status === 400) {
        this.answering.delete(request.requestId);
      }
      if (error instanceof BrowserError && error.status === 404) {
        this.state.requests = this.state.requests.filter((r) => r.requestId !== request.requestId);
      }
    }
    this.changed();
  }
  async stop() {
    this.requireConnected();
    const id = this.state.run.runId;
    if (!id) return;
    const previousState = this.state.run.state;
    this.state.run.state = "stopping";
    this.changed();
    try {
      await this.connection.request(`/v1/agent/runs/${id}/cancel`, this.owner.signal, "POST");
    } catch (error) {
      if (this.state.run.runId !== id) return;
      const expected = error instanceof BrowserError && error.status >= 400 && error.status < 500;
      if (!expected || this.state.run.state === "stopping") this.state.error = safeError(error);
      if (this.state.run.state === "stopping") {
        this.state.run.state = expected && error.status !== 404 ? previousState : "unknown";
      }
      // Keep the run identity for a late terminal frame; an HTTP rejection does not end
      // either subscription or the session's other requests.
      if (!expected) {
        this.state.connection = "offline";
        this.owner.abort();
      }
    }
    this.changed();
  }
  async stopChild(id: string) {
    this.requireConnected();
    if (!this.childIds.includes(id)) {
      throw new BrowserError("not_recipient", { key: "subagentNotInRun" });
    }
    await this.connection.request(
      `/v1/agent/runs/${encodeURIComponent(id)}/cancel`,
      this.owner.signal,
      "POST",
    );
  }
  async settings(value: Partial<SessionView["interaction"]>) {
    this.requireConnected();
    this.state.interaction = await this.connection.request(
      `/v1/agent/sessions/${this.state.info.id}/interaction`,
      this.owner.signal,
      "POST",
      { humanRequests: this.state.interaction.humanRequests, ...value },
    );
    this.changed();
  }
  async rename(title: string) {
    this.requireConnected();
    const answer = await this.connection.request<{ title?: string }>(
      `/v1/agent/sessions/${this.state.info.id}/rename`,
      this.owner.signal,
      "POST",
      { title },
    );
    this.state.info = { ...this.state.info, title: answer.title };
    this.changed();
  }
  async profile(id: string | null) {
    this.requireConnected();
    if (this.typedProfile) {
      await this.connection.request(
        `/v1/agent/sessions/${this.state.info.id}/profile`,
        this.owner.signal,
        "PUT",
        { profileId: id },
      );
      await this.refreshProfile(this.owner.signal);
      return;
    }
    if (id !== null && !/^[\w.\-/:]+$/.test(id)) {
      throw new BrowserError("invalid_profile", { key: "invalidModelProfile" });
    }
    await this.connection.request(
      `/v1/agent/sessions/${this.state.info.id}/turns`,
      this.owner.signal,
      "POST",
      { text: id === null ? "%model reset" : `%model use ${id}` },
    );
    await this.refreshSettings();
    if (id !== null && this.state.profileId !== id) {
      throw new BrowserError("profile_not_applied", { key: "profileChangeUnconfirmed" });
    }
    this.state.notice = { key: "profileUpdated" };
    this.changed();
  }
  async refreshProfile(signal: AbortSignal) {
    const revision = ++this.profileRead;
    const info = await this.connection.request<SessionInfo>(
      `/v1/agent/sessions/${this.state.info.id}`,
      signal,
    );
    if (signal.aborted || revision !== this.profileRead) return;
    this.state.profileId = info.effectiveProfileId ?? info.profileId;
    this.state.overrideProfileId = info.overrideProfileId;
    this.changed();
  }
  async refreshSettings() {
    const signal = this.owner.signal;
    const revision = ++this.profileRead;
    const [info, interaction] = await Promise.all([
      this.connection.request<SessionInfo>(`/v1/agent/sessions/${this.state.info.id}`, signal),
      this.connection.request<SessionView["interaction"]>(
        `/v1/agent/sessions/${this.state.info.id}/interaction`,
        signal,
      ),
    ]);
    signal.throwIfAborted();
    this.state.info = info;
    if (revision === this.profileRead) {
      this.state.profileId = info.effectiveProfileId ?? info.profileId;
      this.state.overrideProfileId = info.overrideProfileId;
    }
    this.state.interaction = interaction;
    this.changed();
  }
  async object(artifact: Artifact, signal: AbortSignal): Promise<Response> {
    return await this.connection.fetch(
      `/v1/objects/${artifact.sha256}`,
      AbortSignal.any([this.owner.signal, signal]),
    );
  }
  private requireConnected() {
    if (this.state.connection !== "connected") {
      throw new BrowserError("disconnected", { key: "restoreConnectionFirst" });
    }
  }
  dispose(): Promise<void> {
    return this.disposal ??= this.close();
  }
  private async close() {
    this.closed = true;
    this.lifetime.abort();
    this.owner.abort();
    this.terminalOwner?.abort();
    await Promise.allSettled([this.connectionAttempt]);
    await this.pumps;
    await this.runtime?.dispose();
    await this.presentation.dispose();
  }
}
function lastPathSegment(uri: string): string {
  const withoutQuery = uri.split("?", 1)[0];
  return withoutQuery.split("/").at(-1) ?? withoutQuery;
}
export function safeError(error: unknown): BrowserMessage {
  return error instanceof BrowserError
    ? error.displayMessage
    : error instanceof DOMException && error.name === "TimeoutError"
    ? { key: "requestTimedOut" }
    : { key: "operationIncomplete" };
}
