import type { FrontendClient, SubmitAnswer } from "./client.ts";
import * as vscode from "vscode";
import messages from "./locales/en.json" with { type: "json" };
import { executeIdeMethod } from "./ideExecution.ts";
import { extractIdeRequest } from "./ide.ts";
import { type PendingInputProgress, presentFrontendInput } from "./inputPresentation.ts";
import { type EventFrame, FrontendError } from "./protocol.ts";
import { waitForStartup } from "./startupWait.ts";
import { QuickInputCoordinator } from "./quickInput.ts";
import {
  approvalAnswer,
  approvalTitle,
  formatProcessApprovalContext,
  isApprovalRequest,
  planApproval,
} from "./approval.ts";
import { applyPendingInputDraft, coerceField, planElicitation } from "./elicitation.ts";
import type { PendingInputAnswer, PendingInputDraft, PendingInputItem } from "./actorProtocol.ts";
import {
  isCommandInput,
  pluginCommandInput,
  type StructuredInput,
} from "../maieutics-frontend/frontendInput.ts";
import { QueueDraftRecovery } from "../maieutics-ui/core/draft.ts";

interface SessionView {
  visible(): boolean;
  title(value: string): void;
  contextChanged?(usage: import("../maieutics-frontend/frontendProtocol.ts").ContextUsage): void;
  usageChanged?(usage?: import("../maieutics-frontend/frontendProtocol.ts").UsageSummary): void;
  profilesChanged?(client: FrontendClient): void;
  planChanged?(
    plan: import("../maieutics-frontend/frontendProtocol.ts").PlanState | undefined,
  ): void;
}

/** Owns the native stream across webview generations and a detached active run. */
export class ConversationInteractions {
  private view: SessionView | undefined;
  private stream: { owner: AbortController; ready: Promise<void>; task: Promise<void> } | undefined;
  private runId: string | undefined;
  private readonly completed = new Set<string>();
  private readonly pending = new Set<Promise<void>>();
  private readonly requestControllers = new Map<
    string,
    {
      controller: AbortController;
      scoped: boolean;
      frame: EventFrame;
      progress: PendingInputProgress;
      task?: Promise<void>;
    }
  >();
  private inputLifetime = new AbortController();
  private inputs = 0;
  private admission: Promise<SubmitAnswer> | undefined;

  constructor(
    private readonly sessionId: string,
    private readonly log: (message: string) => void,
    private readonly activity: (running: boolean) => void,
    private readonly report: (outcome: "completed" | "failed" | "unavailable") => void,
    private readonly release: () => void,
    readonly quickInputs = new QuickInputCoordinator(),
    readonly recovery = new QueueDraftRecovery(),
  ) {}

  attach(view: SessionView): void {
    this.view = view;
  }

  detach(): void {
    this.view = undefined;
    this.releaseWhenIdle();
  }

  ready(client: FrontendClient, signal: AbortSignal): Promise<void> {
    signal.throwIfAborted();
    if (!this.stream) {
      const owner = new AbortController();
      const started = Promise.withResolvers<void>();
      const task = this.pump(client, owner, started.resolve).finally(() => {
        started.reject(new Error("Native interaction channel closed"));
        if (this.stream?.owner !== owner) return;
        this.stream = undefined;
        if (this.runId && !this.view?.visible()) this.report("unavailable");
        this.runId = undefined;
        this.activity(false);
        this.releaseWhenIdle();
      });
      this.stream = { owner, ready: started.promise, task };
    }
    return waitForStartup(this.stream.ready, signal);
  }

  submit(
    client: FrontendClient,
    input: StructuredInput,
    structured: boolean,
  ): Promise<SubmitAnswer> {
    const stream = this.stream;
    if (!stream) throw new Error(vscode.l10n.t(messages.interrupted));
    if (this.admission) {
      throw new FrontendError("admission_pending", 409, vscode.l10n.t(messages.pending));
    }
    const command = isCommandInput(input.text);
    if (command && input.context?.length) {
      throw new FrontendError(
        "command_context",
        400,
        "Remove selected context before executing a command.",
      );
    }
    if (!structured && input.context?.length) {
      throw new FrontendError(
        "structured_input_unavailable",
        400,
        "Update the executable to select context.",
      );
    }
    const payload = structured && !command ? input : input.text;
    const operation = (async () => {
      if (this.runId && !command) {
        const plugin = await pluginCommandInput(
          input.text,
          (leader) => client.complete(leader, leader.length, stream.owner.signal, this.sessionId),
        );
        if (!plugin) return await client.enqueue(this.sessionId, payload, stream.owner.signal);
      }
      return await client.submitTurn(this.sessionId, payload, stream.owner.signal);
    })();
    const admission = operation.then(
      (answer) => {
        if (answer.kind === "queue") this.recovery.remember(this.sessionId, answer.itemId, input);
        if (
          this.stream === stream && answer.kind === "turn" && !this.completed.has(answer.runId)
        ) this.observeRun(answer.runId);
        return answer;
      },
    ).finally(() => {
      this.admission = undefined;
      this.releaseWhenIdle();
    });
    this.admission = admission;
    return admission;
  }

  observeRun(runId: string): void {
    if (this.runId || this.completed.has(runId)) return;
    this.runId = runId;
    this.activity(true);
  }

  async stop(): Promise<void> {
    const stream = this.stream;
    this.stream = undefined;
    this.runId = undefined;
    this.completed.clear();
    this.retireInput();
    this.activity(false);
    stream?.owner.abort();
    await Promise.allSettled([stream?.task, this.admission]);
  }

  private releaseWhenIdle(): void {
    if (!this.view && !this.runId && !this.admission && !this.inputs) this.release();
  }

  private async pump(
    client: FrontendClient,
    owner: AbortController,
    ready: () => void,
  ): Promise<void> {
    const { signal } = owner;
    try {
      for await (
        const frame of client.events(this.sessionId, {
          signal,
          inputRequests: true,
          observedRunId: () => this.runId,
        })
      ) {
        if (signal.aborted) break;
        if (frame.type === "hello") {
          ready();
          if (frame.session?.context) this.view?.contextChanged?.(frame.session.context);
          this.view?.usageChanged?.(frame.session?.usage);
          this.view?.profilesChanged?.(client);
        }
        if (frame.type === "history.compacted" || frame.type === "history.trimmed") {
          const usage = frame.history?.context;
          if (usage) this.view?.contextChanged?.(usage);
        }
        if (frame.type === "session.profile_changed") this.view?.profilesChanged?.(client);
        if (frame.type === "queue.updated" && frame.queue) {
          for (const outcome of frame.queue.outcomes ?? []) {
            if (outcome.runId || outcome.state === "cancelled") {
              this.recovery.release(outcome.itemId);
            }
          }
        }
        if (frame.type === "session.updated" && frame.session?.id === this.sessionId) {
          this.view?.title(frame.session.title || "Maieutics");
          if (frame.session.context) this.view?.contextChanged?.(frame.session.context);
          this.view?.usageChanged?.(frame.session.usage);
          this.view?.planChanged?.(frame.session.plan);
        }
        this.handleRun(frame);
        if (frame.type === "run.completed" && typeof client.sessionInfo === "function") {
          // The terminal frame carries this run's usage; the session description is the
          // authoritative session total after the turn committed. Older/embedded clients may
          // expose only the stream surface, so the refresh is best-effort.
          void client.sessionInfo(this.sessionId, signal).then(
            (info) => this.view?.usageChanged?.(info.usage),
            (error) => {
              if (!signal.aborted) this.log(`Session usage refresh failed: ${String(error)}`);
            },
          );
        }
        // Older peers can replay input from an already settled run without marking its start active.
        if (frame.type === "run.status" && frame.state === "idle" && !this.runId && this.inputs) {
          this.retireInput();
        }
        if (signal.aborted) break;
        if (frame.type === "input.pending") {
          const requests = frame.requests ?? [];
          const ids = new Set(requests.map((request) => request.requestId));
          for (const [id, entry] of this.requestControllers) {
            if (entry.scoped && !ids.has(id)) entry.controller.abort();
          }
          for (const request of requests) {
            this.presentRequest({ ...request, type: "input.request" }, client, signal, true);
          }
          continue;
        }
        if (frame.type === "input.resolved") {
          if (frame.requestId) this.requestControllers.get(frame.requestId)?.controller.abort();
          continue;
        }
        if (frame.type === "input.request") {
          this.presentRequest(
            frame,
            client,
            signal,
            frame.scoped === true || frame.kind === "request",
          );
          continue;
        }
        const ide = extractIdeRequest(frame);
        if (ide && this.pending.size >= 64) {
          throw new FrontendError("input_capacity", 503, "Too many pending native operations.");
        }
        const operation = ide
          ? client.ideRequests.respond(ide, {
            execute: executeIdeMethod,
            submit: (id, answer, cancellation) => client.submitIdeAnswer(id, answer, cancellation),
            log: this.log,
          }, signal)
          : undefined;
        if (operation) {
          const task = operation.catch((error) => {
            if (!signal.aborted && !(error instanceof FrontendError && error.status === 404)) {
              this.log(`Conversation input failed: ${String(error)}`);
            }
          }).finally(() => {
            this.pending.delete(task);
            this.releaseWhenIdle();
          });
          this.pending.add(task);
        }
      }
    } catch (error) {
      if (!signal.aborted) this.log(`Conversation interactions failed: ${String(error)}`);
    } finally {
      owner.abort();
      await Promise.all(this.pending);
    }
  }

  pendingRequests(): PendingInputItem[] {
    const items: PendingInputItem[] = [];
    for (const [requestId, { frame, progress }] of this.requestControllers) {
      if (isApprovalRequest(frame.kind)) {
        const plan = planApproval(
          frame.prompt ?? "Allow this tool to run?",
          frame.tool,
          frame.reason,
          frame.schema,
          frame.allowAlways === false,
        );
        if (plan.process) {
          const command = formatProcessApprovalContext(plan.argumentContext);
          const unusable = !plan.usable || command === undefined;
          items.push({
            requestId,
            kind: "process-approval",
            title: unusable
              ? vscode.l10n.t(messages.processApprovalDetailsUnavailable)
              : vscode.l10n.t(messages.processApprovalPrompt),
            prompt: plan.prompt,
            detail: unusable ? undefined : [plan.reason, command].filter(Boolean).join("\n"),
            allowAlways: !plan.singleUse,
            unusable,
          });
        } else {
          items.push({
            requestId,
            kind: "approval",
            title: plan.usable ? approvalTitle(plan) : vscode.l10n.t(messages.approvalUnavailable),
            prompt: plan.prompt,
            detail: [plan.reason, plan.argumentContext].filter(Boolean).join("\n") || undefined,
            allowAlways: !plan.singleUse,
            unusable: !plan.usable,
          });
        }
        continue;
      }
      const generic = frame.kind === "request";
      const plan = planElicitation(
        frame.prompt ?? "Input requested",
        frame.schema,
        frame.serverId,
        generic,
      );
      if (!plan) {
        if (generic) {
          items.push({
            requestId,
            kind: "elicitation",
            title: frame.prompt ?? "Input requested",
            prompt: vscode.l10n.t(messages.requestSchemaUnavailable),
            unusable: true,
          });
        } else {
          items.push({
            requestId,
            kind: "text",
            title: frame.prompt ?? "REPL input",
            prompt: frame.prompt ?? "REPL input",
            password: frame.password === true,
            ...(progress.text !== undefined ? { initialValue: progress.text } : {}),
          });
        }
        continue;
      }
      items.push({
        requestId,
        kind: "elicitation",
        title: `${plan.prompt}${plan.serverId === undefined ? "" : ` (${plan.serverId})`}`,
        prompt: plan.prompt,
        fields: plan.fields.map((field) => ({
          ...field,
          ...(Object.hasOwn(progress.fields, field.name)
            ? { initialValue: progress.fields[field.name] }
            : {}),
        })),
      });
    }
    return items;
  }

  updateRequestDraft(
    requestId: string,
    draft: PendingInputDraft,
  ): void {
    const entry = this.requestControllers.get(requestId);
    if (!entry || isApprovalRequest(entry.frame.kind)) return;
    applyPendingInputDraft(entry.frame, entry.progress, draft);
  }

  async answerRequest(
    client: FrontendClient,
    requestId: string,
    answer: PendingInputAnswer,
    signal: AbortSignal,
  ): Promise<void> {
    const entry = this.requestControllers.get(requestId);
    if (!entry) return;
    const { frame, scoped, controller } = entry;
    const sessionId = scoped ? this.sessionId : undefined;
    const retire = async () => {
      if (this.requestControllers.get(requestId)?.controller === controller) {
        this.requestControllers.delete(requestId);
      }
      controller.abort();
      await entry.task;
    };
    if (isApprovalRequest(frame.kind)) {
      const plan = planApproval(
        frame.prompt ?? "Allow this tool to run?",
        frame.tool,
        frame.reason,
        frame.schema,
        frame.allowAlways === false,
      );
      const command = plan.process ? formatProcessApprovalContext(plan.argumentContext) : undefined;
      const usable = plan.usable && (!plan.process || command !== undefined);
      const decision = usable
        ? approvalAnswer(
          answer.action === "always" && plan.singleUse ? "accept" : answer.action,
        ).action
        : "decline";
      await client.submitInput(requestId, "", {
        action: decision,
        alwaysSendAction: true,
        signal,
        sessionId,
      });
      await retire();
      return;
    }
    const generic = frame.kind === "request";
    const plan = planElicitation(
      frame.prompt ?? "Input requested",
      frame.schema,
      frame.serverId,
      generic,
    );
    if (!plan) {
      if (generic) {
        await client.submitInput(requestId, "", { action: "decline", signal, sessionId });
      } else {
        const value = typeof answer.value === "string" ? answer.value : "";
        await client.submitInput(requestId, value, { signal, sessionId });
      }
      await retire();
      return;
    }
    if (answer.action !== "accept") {
      await client.submitInput(requestId, "", {
        action: answer.action ?? "cancel",
        signal,
        sessionId,
      });
      await retire();
      return;
    }
    const rawValues = answer.value && typeof answer.value === "object" &&
        !Array.isArray(answer.value)
      ? answer.value as Record<string, unknown>
      : {};
    const coerced: Record<string, unknown> = Object.create(null);
    for (const field of plan.fields) {
      const raw = rawValues[field.name];
      const result = coerceField(
        field,
        typeof raw === "boolean"
          ? String(raw)
          : typeof raw === "string"
          ? raw
          : typeof raw === "number"
          ? String(raw)
          : undefined,
      );
      if (!result.ok) {
        throw new FrontendError("invalid_request", 400, result.error);
      }
      if (result.value !== undefined) coerced[field.name] = result.value;
    }
    await client.submitInput(requestId, coerced, { action: "accept", signal, sessionId });
    await retire();
  }

  private presentRequest(
    frame: EventFrame,
    client: FrontendClient,
    stream: AbortSignal,
    scoped: boolean,
  ): void {
    const id = frame.requestId;
    if (!id) return;
    const existing = this.requestControllers.get(id);
    if (existing) {
      if (scoped) existing.scoped = true;
      return;
    }
    if (this.pending.size >= 64) {
      throw new FrontendError("input_capacity", 503, "Too many pending native requests.");
    }
    const controller = new AbortController();
    const progress: PendingInputProgress = { fields: Object.create(null) };
    const entry: {
      controller: AbortController;
      scoped: boolean;
      frame: EventFrame;
      progress: PendingInputProgress;
      task?: Promise<void>;
    } = { controller, scoped, frame, progress };
    this.requestControllers.set(id, entry);
    this.inputs++;
    const signal = scoped
      ? AbortSignal.any([stream, controller.signal])
      : AbortSignal.any([stream, this.inputLifetime.signal, controller.signal]);
    const task = presentFrontendInput(
      frame,
      client,
      signal,
      scoped ? this.sessionId : undefined,
      this.quickInputs,
      this.sessionId,
      progress,
    )
      .catch((error) => {
        if (!signal.aborted && !(error instanceof FrontendError && error.status === 404)) {
          this.log(`Conversation input failed: ${String(error)}`);
        }
      }).finally(() => {
        if (this.requestControllers.get(id)?.controller === controller) {
          this.requestControllers.delete(id);
        }
        this.pending.delete(task);
        this.inputs--;
        this.releaseWhenIdle();
      });
    entry.task = task;
    this.pending.add(task);
  }

  private retireInput(): void {
    this.inputLifetime.abort();
    this.inputLifetime = new AbortController();
  }

  private handleRun(frame: EventFrame): void {
    const id = frame.runId;
    if (!id) return;
    if (frame.type === "run.started" && frame.runActive === true) this.observeRun(id);
    if (
      frame.type !== "run.completed" && frame.type !== "run.failed" && frame.type !== "run.missing"
    ) return;
    this.completed.add(id);
    if (this.completed.size > 64) {
      const oldest = this.completed.values().next().value;
      if (oldest !== undefined) this.completed.delete(oldest);
    }
    if (id !== this.runId) return;
    this.runId = undefined;
    this.retireInput();
    this.activity(false);
    if (!this.view?.visible()) {
      this.report(
        frame.type === "run.completed"
          ? "completed"
          : frame.type === "run.failed"
          ? "failed"
          : "unavailable",
      );
    }
    this.releaseWhenIdle();
  }
}
