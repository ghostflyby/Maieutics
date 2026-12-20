import { vueWorkerSource } from "./dist/build/vue_worker_source.js";
import { type CompiledVueComponent, VueComponentError } from "./vueComponent.ts";
import {
  decodeActorArguments,
  encodeActorResultGraph,
  serializeActorError,
} from "../maieutics-plugin-sdk/actor_values.ts";

const workerUrl = new URL("data:application/javascript," + encodeURIComponent(vueWorkerSource));

/** Host-owned reply identity and hooks already applied for that reply. */
export interface ReplyOnceContext {
  readonly id: string;
  readonly completed: readonly string[];
}

export interface VueSSRResult {
  readonly html: string;
  readonly replyOnceExecuted: readonly string[];
}

/** One host-issued actor lookup scope for an SSR document. */
export interface SsrActorAccess {
  call(request: {
    readonly specifier: string;
    readonly actor: string;
    readonly method: string;
    readonly args: readonly unknown[];
  }, signal?: AbortSignal): Promise<unknown>;
}

function spawn(): Worker {
  return new Worker(workerUrl, { type: "module", deno: { permissions: "none" } });
}

/** Keeps fresh isolates ready. A realm that evaluated authored code must never serve another document. */
export class VueWorkerPool implements Disposable {
  readonly #idle: Worker[] = [];
  readonly #waiting = new Set<() => void>();
  readonly #lifetime = new AbortController();
  #active = 0;

  async render(component: CompiledVueComponent, signal?: AbortSignal): Promise<string> {
    return (await this.renderDetailed(component, undefined, signal)).html;
  }

  async renderDetailed(
    component: CompiledVueComponent,
    reply?: ReplyOnceContext,
    signal?: AbortSignal,
    actor?: SsrActorAccess,
  ): Promise<VueSSRResult> {
    const lifetime = this.#lifetime.signal;
    const active = signal ? AbortSignal.any([lifetime, signal]) : lifetime;
    active.throwIfAborted();
    while (this.#active >= 2) {
      const { promise, resolve, reject } = Promise.withResolvers<void>();
      const abort = () => reject(active.reason);
      this.#waiting.add(resolve);
      active.addEventListener("abort", abort, { once: true });
      try {
        await promise;
      } finally {
        this.#waiting.delete(resolve);
        active.removeEventListener("abort", abort);
      }
      active.throwIfAborted();
    }
    this.#active++;
    try {
      const worker = this.#idle.pop() ?? spawn();
      return await evaluate(worker, component, reply, active, actor);
    } finally {
      this.#active--;
      for (const wake of this.#waiting) wake();
      this.#waiting.clear();
      if (!lifetime.aborted && this.#active + this.#idle.length < 2) {
        const replacement = spawn();
        replacement.onerror = (event) => {
          event.preventDefault();
          const index = this.#idle.indexOf(replacement);
          if (index >= 0) this.#idle.splice(index, 1);
          replacement.terminate();
        };
        this.#idle.push(replacement);
      }
    }
  }

  [Symbol.dispose]() {
    this.#lifetime.abort();
    for (const worker of this.#idle.splice(0)) worker.terminate();
  }
}

/** Renders a standalone component in a new permissionless isolate. */
export function renderVueComponent(
  component: CompiledVueComponent,
  signal?: AbortSignal,
  actor?: SsrActorAccess,
): Promise<string> {
  if (signal?.aborted) return Promise.reject(signal.reason);
  return evaluate(spawn(), component, undefined, signal, actor).then((result) => result.html);
}

function validReplyOnceKeys(value: unknown): readonly string[] | undefined {
  if (
    !Array.isArray(value) || value.length > 64 ||
    !value.every((key) => typeof key === "string" && /^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$/.test(key))
  ) return undefined;
  return value;
}

async function evaluate(
  worker: Worker,
  component: CompiledVueComponent,
  reply?: ReplyOnceContext,
  signal?: AbortSignal,
  actor?: SsrActorAccess,
): Promise<VueSSRResult> {
  const channel = new MessageChannel();
  const actorChannel = actor === undefined ? undefined : new MessageChannel();
  const evaluation = new AbortController();
  const actorSignal = signal ? AbortSignal.any([evaluation.signal, signal]) : evaluation.signal;
  const actorCalls = new Set<Promise<void>>();
  let timer: ReturnType<typeof setTimeout> | undefined;
  let abort: (() => void) | undefined;
  try {
    return await new Promise<VueSSRResult>((resolve, reject) => {
      const executed = new Set<string>();
      let settled = false;
      const finish = (action: () => void) => {
        if (settled) return;
        settled = true;
        if (timer !== undefined) clearTimeout(timer);
        evaluation.abort();
        worker.terminate();
        action();
      };
      abort = () =>
        finish(() => reject(signal?.reason ?? new DOMException("Cancelled", "AbortError")));
      if (signal?.aborted) {
        abort();
        return;
      }
      signal?.addEventListener("abort", abort, { once: true });
      let unexpected = 0;
      worker.onmessage = () => {
        if (++unexpected > 4) {
          finish(() => reject(new VueComponentError("component_failed", undefined, [...executed])));
        }
      };
      worker.onerror = (event) => {
        event.preventDefault();
        finish(() => reject(new VueComponentError("component_failed", undefined, [...executed])));
      };
      channel.port1.onmessage = ({ data }) => {
        if (settled) return;
        const keys = data?.replyOnce === undefined ? [] : validReplyOnceKeys(data.replyOnce);
        if (keys === undefined) {
          finish(() => reject(new VueComponentError("component_failed", undefined, [...executed])));
          return;
        }
        for (const key of keys) executed.add(key);
        if (executed.size > 64) {
          finish(() => reject(new VueComponentError("component_failed", undefined, [...executed])));
          return;
        }
        if (data?.type === "reply-once") return;
        if (typeof data?.html === "string" && data.html.length <= 4_000_000) {
          finish(() => resolve({ html: data.html, replyOnceExecuted: [...executed] }));
        } else {
          finish(() => reject(new VueComponentError("component_failed", undefined, [...executed])));
        }
      };
      if (actorChannel !== undefined && actor !== undefined) {
        const actorPending = new Set<number>();
        actorChannel.port1.onmessage = ({ data }) => {
          if (settled) return;
          if (
            data === null || typeof data !== "object" || typeof data.id !== "number" ||
            !Number.isSafeInteger(data.id)
          ) return;
          const requestId = data.id as number;
          const reject = (error: unknown, fallback = "actor_call_failed") =>
            actorChannel.port1.postMessage({
              id: requestId,
              error: serializeActorError(error, fallback),
            });
          if (
            typeof data.specifier !== "string" || typeof data.actor !== "string" ||
            typeof data.method !== "string" || !(data.argumentsGraph instanceof Uint8Array) ||
            typeof data.argumentCount !== "number" || !Number.isSafeInteger(data.argumentCount) ||
            data.argumentCount < 0 || data.argumentCount > 64
          ) {
            reject({ code: "invalid_actor_call" }, "invalid_actor_call");
            return;
          }
          if (actorPending.has(requestId) || actorPending.size >= 8) {
            reject({ code: "actor_call_limit" }, "actor_call_limit");
            return;
          }
          let args: unknown[];
          try {
            args = decodeActorArguments(data.argumentsGraph);
          } catch (error) {
            reject(error, "actor_invalid_argument");
            return;
          }
          if (args.length !== data.argumentCount) {
            reject({ code: "invalid_actor_call" }, "invalid_actor_call");
            return;
          }
          actorPending.add(requestId);
          const operation = Promise.resolve()
            .then(() =>
              actor.call(
                {
                  specifier: data.specifier,
                  actor: data.actor,
                  method: data.method,
                  args,
                },
                actorSignal,
              )
            )
            .then(
              (value) => {
                if (evaluation.signal.aborted) return;
                try {
                  actorChannel.port1.postMessage({
                    id: requestId,
                    result: encodeActorResultGraph(value),
                  });
                } catch (error) {
                  actorChannel.port1.postMessage({
                    id: requestId,
                    error: serializeActorError(error),
                  });
                }
              },
              (error: unknown) => {
                if (!evaluation.signal.aborted) {
                  actorChannel.port1.postMessage({
                    id: requestId,
                    error: serializeActorError(error),
                  });
                }
              },
            )
            .finally(() => actorPending.delete(requestId));
          actorCalls.add(operation);
          void operation.catch(() => {});
        };
      }
      timer = setTimeout(
        () =>
          finish(() =>
            reject(new VueComponentError("component_timeout", undefined, [...executed]))
          ),
        5000,
      );
      worker.postMessage(
        {
          code: component.ssrCode ?? component.code,
          port: channel.port2,
          ...(reply ? { reply: { id: reply.id, completed: [...reply.completed] } } : {}),
          ...(actorChannel === undefined ? {} : { actorPort: actorChannel.port2 }),
        },
        actorChannel === undefined ? [channel.port2] : [channel.port2, actorChannel.port2],
      );
    });
  } finally {
    if (timer !== undefined) clearTimeout(timer);
    if (abort) signal?.removeEventListener("abort", abort);
    evaluation.abort();
    if (actorCalls.size > 0) {
      await Promise.race([
        Promise.allSettled([...actorCalls]),
        new Promise<void>((resolve) => setTimeout(resolve, 100)),
      ]);
    }
    channel.port1.close();
    channel.port2.close();
    actorChannel?.port1.close();
    actorChannel?.port2.close();
    worker.onmessage = null;
    worker.onerror = null;
    worker.terminate();
  }
}
