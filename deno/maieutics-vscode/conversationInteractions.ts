import type { FrontendClient, SubmitAnswer } from "./client.ts";
import * as vscode from "vscode";
import messages from "./locales/en.json" with { type: "json" };
import { executeIdeMethod } from "./ideExecution.ts";
import { extractIdeRequest } from "./ide.ts";
import { presentFrontendInput } from "./inputPresentation.ts";
import { type EventFrame, FrontendError } from "./protocol.ts";
import { waitForStartup } from "./startupWait.ts";
import { QuickInputCoordinator } from "./quickInput.ts";
import { isCommandInput, type StructuredInput } from "../maieutics-frontend/frontendInput.ts";
import { QueueDraftRecovery } from "../maieutics-ui/core/draft.ts";

interface SessionView {
  visible(): boolean;
  title(value: string): void;
  profilesChanged?(client: FrontendClient): void;
}

/** Owns the native stream across webview generations and a detached active run. */
export class ConversationInteractions {
  private view: SessionView | undefined;
  private stream: { owner: AbortController; ready: Promise<void>; task: Promise<void> } | undefined;
  private runId: string | undefined;
  private readonly completed = new Set<string>();
  private readonly pending = new Set<Promise<void>>();
  private readonly scopedInputs = new Map<string, AbortController>();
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
    const operation = this.runId && !command
      ? client.enqueue(this.sessionId, payload, stream.owner.signal)
      : client.submitTurn(this.sessionId, payload, stream.owner.signal);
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
          this.view?.profilesChanged?.(client);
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
        }
        this.handleRun(frame);
        // Older peers can replay input from an already settled run without marking its start active.
        if (frame.type === "run.status" && frame.state === "idle" && !this.runId && this.inputs) {
          this.retireInput();
        }
        if (signal.aborted) break;
        if (frame.type === "input.pending") {
          const requests = frame.requests ?? [];
          const ids = new Set(requests.map((request) => request.requestId));
          for (const [id, controller] of this.scopedInputs) {
            if (!ids.has(id)) controller.abort();
          }
          for (const request of requests) {
            this.presentScoped({ ...request, type: "input.request" }, client, signal);
          }
          continue;
        }
        if (frame.type === "input.resolved") {
          if (frame.requestId) this.scopedInputs.get(frame.requestId)?.abort();
          continue;
        }
        if (frame.type === "input.request" && (frame.scoped === true || frame.kind === "request")) {
          this.presentScoped(frame, client, signal);
          continue;
        }
        const input = frame.type === "input.request";
        const ide = extractIdeRequest(frame);
        if ((input || ide) && this.pending.size >= 64) {
          throw new FrontendError("input_capacity", 503, "Too many pending native operations.");
        }
        const requestSignal = input ? AbortSignal.any([signal, this.inputLifetime.signal]) : signal;
        const operation = input
          ? presentFrontendInput(frame, client, requestSignal, undefined, this.quickInputs)
          : ide
          ? client.ideRequests.respond(ide, {
            execute: executeIdeMethod,
            submit: (id, answer, cancellation) => client.submitIdeAnswer(id, answer, cancellation),
            log: this.log,
          }, signal)
          : undefined;
        if (operation) {
          if (input) this.inputs++;
          const task = operation.catch((error) => {
            if (
              !requestSignal.aborted && !(error instanceof FrontendError && error.status === 404)
            ) {
              this.log(`Conversation input failed: ${String(error)}`);
            }
          }).finally(() => {
            this.pending.delete(task);
            if (input) this.inputs--;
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

  private presentScoped(frame: EventFrame, client: FrontendClient, stream: AbortSignal): void {
    const id = frame.requestId;
    if (!id || this.scopedInputs.has(id)) return;
    if (this.pending.size >= 64) {
      throw new FrontendError("input_capacity", 503, "Too many pending native requests.");
    }
    const controller = new AbortController();
    this.scopedInputs.set(id, controller);
    this.inputs++;
    const signal = AbortSignal.any([stream, controller.signal]);
    const task = presentFrontendInput(frame, client, signal, this.sessionId, this.quickInputs)
      .catch((error) => {
        if (!signal.aborted) this.log(`Conversation input failed: ${String(error)}`);
      }).finally(() => {
        this.scopedInputs.delete(id);
        this.pending.delete(task);
        this.inputs--;
        this.releaseWhenIdle();
      });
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
