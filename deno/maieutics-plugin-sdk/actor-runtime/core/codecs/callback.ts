/**
 * Callback codec: raw functions travel by reference (byref).
 *
 * A bare function cannot be structured-cloned, so any function value in a
 * payload is automatically turned into a remote callback: the caller gets a
 * directly callable reference, and invoking it executes the function in the
 * context where it was registered (its closure) and marshals the result back.
 *
 * Mechanism-wise a callback is a single-function Actor:
 *   - owner side: makeRpcHandler({ [CALL]: fn }, registry) — exactly the RPC
 *     machinery the main channel and worker links use, over a per-callback
 *     MessageChannel;
 *   - calling side: createRpcProxy + a function-targeted Proxy whose apply
 *     trap marshals the call.
 *
 * Callbacks are behavior, not identity: there is no refId, no hand-off, no
 * restore (unlike remote-ref object references). A callback reference cannot
 * be re-encoded (a proxy holder must not re-route the connection to a third
 * party) — encoding one fails loudly.
 *
 * Lifecycle: explicit dispose(), GC-based release (FinalizationRegistry), and
 * failAll (the registry closes the channel via registerChannel).
 *
 * Wire protocol (one channel per callback):
 *   caller → owner { type: "request"; id; method: "call"; args }
 *   owner → caller { type: "response"; id; ok; value | error }
 *   caller → owner { type: "dispose" }
 */

import {
  type Codec,
  CODEC_PLACEHOLDER_KEY,
  type DecodeContext,
  type EncodeContext,
  getCodecState,
} from "../codec.ts";
import {
  type Channel,
  connectChannel,
  connectToken,
  openChannel,
  registerRelease,
} from "../channel.ts";
import { createRpcProxy, makeRpcHandler, requestFrame, sendRpcResult } from "../rpc.ts";
import type { RequestFrame, ResponseFrame } from "../protocol.ts";
import { ActorTransportError } from "../lifetime.ts";
import { frameRecord, isRequest, isResponse, protocolFailure } from "../validation.ts";

/** The single method name on the owner-side API surface. */
const CALL = "call";

/** Marks a callback reference (so re-encoding it can be refused loudly). */
const CALLBACK_BRAND = Symbol.for("worker-actor.callback");

/** Any callable (shape-only; avoids the ban-types Function lint). */
type AnyFunction = (...args: never[]) => unknown;

/**
 * A remote callback: directly callable (apply executes the function at its
 * registration point and resolves with the result), plus dispose().
 */
export type RemoteCallback<A extends unknown[] = unknown[], R = unknown> =
  & ((...args: A) => Promise<Awaited<R>>)
  & { dispose(): Promise<void> };

interface CallbackHandle {
  [CODEC_PLACEHOLDER_KEY]: "callback";
  /** Messageport transports: the transferred peer port. */
  port?: MessagePort;
  /** Mux transports: the channel-establishment token. */
  token?: unknown;
}

/** Frames carried on a callback channel: the shared request/response RPC
 *  envelopes plus the callback-specific dispose/released. */
type CallbackFrame =
  | RequestFrame
  | ResponseFrame
  | { type: "dispose" }
  /** Owner → caller: the callback was released; the reference dies immediately. */
  | { type: "released" };

interface CallbackCodecState {
  /**
   * Live callback proxies, disposed on failAll (channels close via
   * registerChannel). WeakRef values so a dropped proxy is still collectable
   * (the dedupe must not pin the GC-release path).
   */
  proxies: Set<WeakRef<RemoteCallback>>;
}

function matches(v: unknown): v is AnyFunction {
  return typeof v === "function";
}

function getState(
  ctx: { codecState: Map<Codec, unknown> },
): CallbackCodecState {
  return getCodecState<CallbackCodecState>(ctx, callbackCodec, () => ({
    proxies: new Set(),
  }));
}

function dropProxy(state: CallbackCodecState, cb: RemoteCallback): void {
  for (const ref of state.proxies) {
    if (ref.deref() === cb) {
      state.proxies.delete(ref);
      return;
    }
  }
}

function encode(fn: AnyFunction, ctx: EncodeContext): unknown {
  if (
    (fn as unknown as { [CALLBACK_BRAND]?: unknown })[CALLBACK_BRAND] === true
  ) {
    // A callback reference must not be re-encoded: the connection belongs to
    // its owner, and a proxy holder cannot re-route it to a third party.
    throw new Error(
      "A callback reference cannot be re-encoded; only fresh functions are " +
        "transmittable (functions travel by reference)",
    );
  }
  const { channel, peerPort, token } = openChannel(ctx, {
    onClosed: () => {
      // The channel is done: drop the strong hold and the registry pin, so a
      // released callback (and its closure) is collectable.
      fnByChannel.delete(channel);
      const owned = fnChannels.get(fn);
      owned?.delete(channel);
      if (owned?.size === 0) fnChannels.delete(fn);
      ctx.registry.unregisterChannel(channel);
    },
  });
  ctx.registry.registerChannel(channel, ctx.transport);
  // The owner side is exactly a single-function Actor: one method, the same
  // makeRpcHandler machinery the main channel and links use. Strong hold while
  // the channel is open (conditional-strong, aligned with refs): the function
  // stays alive during caller use and becomes collectable once released.
  fnByChannel.set(channel, fn);
  const owned = fnChannels.get(fn) ?? new Set<Channel>();
  owned.add(channel);
  fnChannels.set(fn, owned);
  const handler = makeRpcHandler(
    { [CALL]: fn as (...args: never[]) => unknown },
    ctx.registry,
    ctx.transport,
  );
  channel.onMessage((message) => {
    const frame = frameRecord(message);
    if (frame.type === "request") {
      if (!isRequest(frame) || frame.method !== CALL) {
        throw new ActorTransportError("protocol", "Invalid Actor callback request frame");
      }
      ctx.registry.trackTask(
        handler(frame).then((res) => {
          if (!channel.closed) {
            sendRpcResult(res, (result, transfer) => channel.send(result, transfer));
          }
        }).catch((error) => {
          ctx.transport.close(protocolFailure(error));
        }),
      );
    } else if (frame.type === "dispose") {
      // No [Symbol.dispose] hook for plain functions; close the channel.
      channel.close();
    } else if (frame.type === "response" || frame.type === "released") {
      throw new ActorTransportError("protocol", "Invalid Actor callback owner frame");
    }
  });
  const handle: CallbackHandle = {
    [CODEC_PLACEHOLDER_KEY]: "callback",
    ...(peerPort !== undefined ? { port: peerPort } : { token }),
  };
  return handle;
}

// Owner-side strong hold: while a callback channel is open, the owner holds
// the function strongly (alive during caller use); closing the channel drops
// it. Release (releaseCallback) closes the channel, so the function and its
// closure become collectable — aligned with the ref conditional-strong model.
const fnByChannel = new Map<Channel, AnyFunction>();
const fnChannels = new WeakMap<AnyFunction, Set<Channel>>();

/** Owner-side explicit release: the actor decides its callback dies. */
export function releaseCallback(fn: (...args: never[]) => unknown): void {
  const channels = fnChannels.get(fn);
  for (const channel of channels ? [...channels] : []) {
    channel.send({ type: "released" } satisfies CallbackFrame);
    channel.close(); // onClosed drops the strong hold
  }
}

function decode(
  placeholder: CallbackHandle,
  ctx: DecodeContext,
): RemoteCallback {
  const channel = placeholder.port !== undefined
    ? connectChannel(placeholder.port, {
      onClosed: () => ctx.registry.unregisterChannel(channel),
    })
    : connectToken(
      ctx.transport,
      placeholder.token as { __mux: "open"; ch: number },
    );
  ctx.registry.registerChannel(channel, ctx.transport);
  const state = getState(ctx);
  const proxy = createRpcProxy(ctx.registry, {
    transport: ctx.transport,
    send: (request, transfer) => channel.send(requestFrame(request), transfer),
    isDead: () => channel.closed,
    deadReason: () => new Error("Callback disposed"),
  });
  // Route inbound result frames to the pending calls (createRpcProxy owns the
  // pending map but not the transport — the channel handler must feed it).
  channel.onMessage((message) => {
    const frame = frameRecord(message);
    if (frame.type === "response") {
      if (!isResponse(frame)) {
        throw new ActorTransportError("protocol", "Invalid Actor callback response frame");
      }
      try {
        proxy.deliver(frame);
      } catch (error) {
        throw protocolFailure(error);
      }
    } else if (frame.type === "released") {
      // The owner released the callback: die immediately (no round trip).
      proxy.rejectAll(new Error("Callback released by its owner"));
      channel.close();
      dropProxy(state, cb);
    } else if (frame.type === "request" || frame.type === "dispose") {
      throw new ActorTransportError("protocol", "Invalid Actor callback caller frame");
    }
  });
  let unregisterRelease: () => void = () => {};
  channel.onClose((reason) => {
    proxy.rejectAll(reason);
    ctx.registry.unregisterChannel(channel);
  });

  const dispose = (): void => {
    channel.send({ type: "dispose" } satisfies CallbackFrame);
    proxy.rejectAll(new Error("Callback disposed"));
    channel.close();
    dropProxy(state, cb);
    unregisterRelease();
  };

  // Function-targeted proxy: `await cb(x)` hits the apply trap and marshals
  // the call to the registration point.
  const cb = new Proxy((() => {}) as RemoteCallback, {
    apply(_target, _thisArg, args) {
      return proxy.call(CALL, args);
    },
    get(_target, prop) {
      if (prop === CALLBACK_BRAND) return true;
      if (prop === "dispose") return dispose;
      if (prop === Symbol.dispose) return () => void dispose();
      // The proxy must not be detected as a thenable, or await behavior breaks.
      if (prop === "then") return undefined;
      return undefined;
    },
  });

  // Best-effort release on GC: the finalizer captures only the closures, never
  // the proxy itself, so registration cannot keep it alive.
  unregisterRelease = registerRelease(cb, () => {
    channel.send({ type: "dispose" } satisfies CallbackFrame);
    proxy.rejectAll(new Error("Callback garbage-collected"));
    channel.close();
    dropProxy(state, cb);
  });

  state.proxies.add(new WeakRef(cb));
  return cb;
}

function onRegistryFail(state: CallbackCodecState | undefined): void {
  if (!state) return;
  for (const ref of state.proxies) ref.deref()?.dispose();
  state.proxies.clear();
  // open channels are closed by the registry's failAll() via registerChannel.
}

export const callbackCodec: Codec<(...args: never[]) => unknown> = {
  tag: "callback",
  matches,
  encode,
  decode,
  onRegistryFail,
};
