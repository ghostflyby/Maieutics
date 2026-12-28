/**
 * Frontend client connector for Kestrel-relayed binary Plugin Worker Actor
 * channels (`/v1/plugins/{pluginId}/actors/{endpointName}/ws`).
 *
 * Uses `webSocketTransport(..., { codec: BINARY_GRAPH_CODEC, peerLimits })`
 * so binary values (`Uint8Array`, `ArrayBuffer`), `AsyncIterable<T>` streams,
 * and `AbortSignal` travel natively on binary WebSocket frames with zero Base64
 * encoding and zero C# Actor runtime involvement.
 */

import {
  type ActorConnection,
  type ActorPeerLimits,
  createActorConnection,
  DEFAULT_PEER_LIMITS,
  type Remote,
  webSocketTransport,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { createBinaryGraphCodec } from "../maieutics-plugin-sdk/actor-runtime/binary_graph.ts";

/** Options for opening a relayed binary Actor channel to a plugin worker. */
export interface PluginActorRelayOptions {
  /** Cancels connection open/handshake and tears down the live connection on abort. */
  readonly signal?: AbortSignal;
  /** Optional stricter untrusted-peer limits merged onto `DEFAULT_PEER_LIMITS`. */
  readonly peerLimits?: Partial<ActorPeerLimits>;
  /** Maximum milliseconds to wait for WebSocket open and Actor handshake. */
  readonly handshakeTimeoutMs?: number;
  /** Maximum concurrent outbound calls allowed on this connection. */
  readonly maxPendingCalls?: number;
}

/** Live handle to one relayed plugin worker actor over a Kestrel binary WebSocket. */
export interface RelayedPluginActorClient<
  T extends Record<string, (...args: never[]) => unknown>,
> extends Disposable {
  /** Typed remote actor proxy for the exposed worker export. */
  readonly actor: Remote<T>;
  /** Underlying peer-limited Actor connection. */
  readonly connection: ActorConnection<Record<string, T>>;
  /** Resolves once the relay or peer closes, revokes, or aborts. */
  readonly closed: Promise<unknown>;
  /** Aborts when the relayed connection closes. */
  readonly signal: AbortSignal;
  /** Closes the Actor connection and underlying WebSocket deterministically. */
  close(): void;
}

const RELAY_MAX_FRAME_BYTES = 512 * 1024;

function waitForSocketOpen(
  socket: WebSocket,
  timeoutMs: number,
  signal?: AbortSignal,
): Promise<void> {
  if (socket.readyState === WebSocket.OPEN) return Promise.resolve();
  if (socket.readyState !== WebSocket.CONNECTING) {
    return Promise.reject(new Error("Plugin actor relay WebSocket is already closed."));
  }
  signal?.throwIfAborted();
  return new Promise<void>((resolve, reject) => {
    let settled = false;
    const cleanup = () => {
      socket.removeEventListener("open", onOpen);
      socket.removeEventListener("error", onError);
      socket.removeEventListener("close", onClose);
      signal?.removeEventListener("abort", onAbort);
      clearTimeout(timer);
    };
    const fail = (error: unknown) => {
      if (settled) return;
      settled = true;
      cleanup();
      if (socket.readyState < WebSocket.CLOSING) socket.close();
      reject(error);
    };
    const onOpen = () => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve();
    };
    const onError = () => fail(new Error("Plugin actor relay WebSocket failed to connect."));
    const onClose = (event: CloseEvent) =>
      fail(new Error(event.reason || `Plugin actor relay closed (${event.code}).`));
    const onAbort = () => fail(signal?.reason ?? new Error("Plugin actor relay aborted."));
    const timer = setTimeout(
      () => fail(new Error("Plugin actor relay WebSocket open timed out.")),
      timeoutMs,
    );
    socket.addEventListener("open", onOpen, { once: true });
    socket.addEventListener("error", onError, { once: true });
    socket.addEventListener("close", onClose, { once: true });
    signal?.addEventListener("abort", onAbort, { once: true });
  });
}

/**
 * Adopts an authenticated Kestrel plugin actor relay WebSocket using
 * `webSocketTransport` with `BINARY_GRAPH_CODEC` and `peerLimits`, returning a
 * typed remote proxy for the plugin worker's declared actor export.
 */
export async function connectRelayedPluginActor<
  T extends Record<string, (...args: never[]) => unknown>,
>(
  socket: WebSocket,
  actorName: string,
  options: PluginActorRelayOptions = {},
): Promise<RelayedPluginActorClient<T>> {
  const timeoutMs = options.handshakeTimeoutMs ?? 15_000;
  socket.binaryType = "arraybuffer";
  await waitForSocketOpen(socket, timeoutMs, options.signal);

  const peerLimits: ActorPeerLimits = {
    ...DEFAULT_PEER_LIMITS,
    ...options.peerLimits,
    maxFrameBytes: Math.min(
      options.peerLimits?.maxFrameBytes ?? DEFAULT_PEER_LIMITS.maxFrameBytes,
      RELAY_MAX_FRAME_BYTES,
    ),
  };
  const transport = webSocketTransport(socket, {
    codec: createBinaryGraphCodec({ maxBytes: peerLimits.maxFrameBytes }),
    peerLimits,
    maxMessageBytes: peerLimits.maxFrameBytes,
  });
  const connection = createActorConnection<Record<string, T>>(transport, {
    signal: options.signal,
    handshakeTimeoutMs: timeoutMs,
    maxPendingCalls: options.maxPendingCalls ?? peerLimits.maxConcurrentCalls,
  });
  try {
    await connection.ready;
    const actor = connection.actor(actorName);
    const close = () => connection.close();
    return {
      actor,
      connection,
      closed: connection.closed,
      signal: connection.signal,
      close,
      [Symbol.dispose]: close,
    };
  } catch (error) {
    connection.close(error);
    throw error;
  }
}
