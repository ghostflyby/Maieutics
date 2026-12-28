/// <reference lib="dom" />
import type {
  ActorPeerLimits,
  MessageEndpoint,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { ACTOR_WIRE_MAX_FRAME_BYTES } from "../maieutics-plugin-sdk/actor_wire.ts";
import type { ActorCallReply, ActorCallRequest } from "../maieutics-plugin-sdk/actor_result.ts";

/** Batched virtual DOM mutation tuple emitted by the sandboxed Vue worker. */
export type ComponentDomCommand = readonly unknown[];

/** Typed plugin fetch request carried over the untrusted worker Actor boundary. */
export interface ComponentFetchRequest {
  readonly path: string;
  readonly method: string;
  readonly body?: AsyncIterable<Uint8Array> | null;
  readonly accept: string | null;
  readonly contentType: string | null;
}

/** Typed plugin fetch response using a native binary AsyncIterable body stream. */
export interface ComponentFetchResponse {
  readonly status: number;
  readonly headers: Readonly<Record<string, string>>;
  readonly body: AsyncIterable<Uint8Array> | null;
}

/** Live host state snapshot pushed to a mounted component worker. */
export interface ComponentStateSnapshot {
  readonly sessionId?: string;
  readonly theme?: "light" | "dark" | "high-contrast";
}

/** Typed action result returned from host-gated presenter actions. */
export type ComponentActionReply =
  | { readonly ok: true; readonly value: unknown }
  | { readonly ok: false; readonly error: { readonly code: string; readonly message: string } };

/** Minimal raw channel accepted by ProtectedComponents (Web Worker or sandboxed iframe port). */
export interface ComponentChannel {
  postMessage(message: unknown, transfer?: Transferable[]): void;
  terminate(): void;
  onmessage: ((event: MessageEvent) => void) | null;
  onmessageerror: ((event: MessageEvent) => void) | null;
  onerror: ((event: ErrorEvent) => void) | null;
}

/** Worker-owned RPC surface invoked by the host page. */
export interface ComponentWorkerRpc {
  worker: {
    mount(
      code: string,
      setupKey: string | undefined,
      context: Readonly<Record<string, unknown>> | undefined,
    ): Promise<void>;
    update(setupKey: string, code: string): Promise<void>;
    event(node: number, key: string, event: Readonly<Record<string, unknown>>): Promise<void>;
    ping(): Promise<true>;
  };
}

/** Host-owned RPC surface invoked by the sandboxed Vue component worker. */
export interface ComponentHostRpc {
  host: {
    dom(commands: readonly ComponentDomCommand[]): Promise<void>;
    fetch(request: ComponentFetchRequest, signal?: AbortSignal): Promise<ComponentFetchResponse>;
    action(actionName: string, payload: unknown): Promise<ComponentActionReply>;
    actorInvoke(request: ActorCallRequest): Promise<ActorCallReply>;
    subscribeState(signal?: AbortSignal): Promise<AsyncIterable<ComponentStateSnapshot>>;
    failed(): Promise<void>;
  };
}

/** Untrusted-peer limits enforced on both sides of the protected component worker channel. */
export const COMPONENT_PEER_LIMITS: Readonly<ActorPeerLimits> = Object.freeze({
  maxChannels: 32,
  maxFrameBytes: Math.max(512 * 1024, ACTOR_WIRE_MAX_FRAME_BYTES),
  maxMessagesPerSecond: 128,
  maxConcurrentCalls: 16,
});

/** Creates a bounded, deduplicated AsyncIterable of host state snapshots driven by a DOM observer. */
export function createHostStateStream(
  readState: () => ComponentStateSnapshot,
  observe: (notify: () => void) => () => void,
  signal?: AbortSignal,
): AsyncIterable<ComponentStateSnapshot> {
  return {
    async *[Symbol.asyncIterator]() {
      if (signal?.aborted) return;
      const queue: ComponentStateSnapshot[] = [];
      let wake: (() => void) | undefined;
      let closed = false;
      const wakeUp = () => {
        const resolve = wake;
        wake = undefined;
        resolve?.();
      };
      let last: ComponentStateSnapshot | undefined;
      const push = () => {
        if (closed || signal?.aborted) return;
        const next = readState();
        if (last !== undefined && next.sessionId === last.sessionId && next.theme === last.theme) {
          return;
        }
        last = next;
        if (queue.length >= 16) queue.shift();
        queue.push(next);
        wakeUp();
      };
      // Register the observer before reading and yielding the first snapshot so changes
      // occurring while the generator is paused on the first yield are never dropped.
      const stopObserving = observe(push);
      const onAbort = () => {
        closed = true;
        wakeUp();
      };
      signal?.addEventListener("abort", onAbort, { once: true });
      try {
        if (closed || signal?.aborted) return;
        const initial = readState();
        if (last === undefined) {
          last = initial;
          yield initial;
        }
        while (!closed && !signal?.aborted) {
          while (queue.length > 0) {
            const item = queue.shift();
            if (item !== undefined) yield item;
          }
          if (closed || signal?.aborted) return;
          await new Promise<void>((resolve) => {
            wake = resolve;
          });
        }
      } finally {
        closed = true;
        signal?.removeEventListener("abort", onAbort);
        stopObserving();
      }
    },
  };
}

/** Adapts a ComponentChannel (Worker or iframe-bridged MessagePort) to actor-runtime's MessageEndpoint. */
export function channelToMessageEndpoint(channel: ComponentChannel): MessageEndpoint {
  return {
    get onmessage() {
      return channel.onmessage;
    },
    set onmessage(handler: ((ev: MessageEvent<unknown>) => void) | null) {
      channel.onmessage = handler;
    },
    get onmessageerror() {
      return channel.onmessageerror;
    },
    set onmessageerror(handler: ((ev: MessageEvent<unknown>) => void) | null) {
      channel.onmessageerror = handler;
    },
    postMessage(message: unknown, options?: { transfer?: Transferable[] }) {
      if (options?.transfer === undefined) channel.postMessage(message);
      else channel.postMessage(message, options.transfer);
    },
  };
}
