/// <reference lib="dom" />
import {
  decodeCommEnvelope,
  encodeCommEnvelope,
  MAX_COMM_MESSAGE_BYTES,
} from "../shared/comm_codec.ts";
import type { CommMessage } from "../shared/comm_codec.ts";
import { PresentationError } from "./renderProtocol.ts";

/** One live comm announced in the comms hello. */
export interface CommDescriptor {
  commId: string;
  targetName?: string;
}

/** The comms WebSocket hello: live identities plus replay status. */
export interface CommHello {
  live: CommDescriptor[];
  replayed: boolean;
  truncated: boolean;
}

/** One decoded comms-socket frame: a sequenced comm message or a typed error. */
export type CommFrame =
  | { kind: "comm"; sequence: number; message: CommMessage }
  | { kind: "error"; code: string; commId: string };

/** One owned, bounded, binary duplex connection used by editor and browser form hosts. */
export async function openCommSocket(
  url: string,
  signal?: AbortSignal,
  error: (code: string, message: string) => Error = (code, message) =>
    new PresentationError(code, 0, message),
): Promise<{
  hello: CommHello;
  send(message: CommMessage): void;
  messages: AsyncGenerator<CommFrame>;
  close(): void;
}> {
  signal?.throwIfAborted();
  const socket = new WebSocket(url);
  socket.binaryType = "arraybuffer";
  const ready = Promise.withResolvers<CommHello>();
  const queue: { frame: CommFrame; bytes: number }[] = [];
  let retained = 0, closed = false, hello: CommHello | undefined, failure: unknown;
  let wake: (() => void) | undefined;
  const notify = () => {
    wake?.();
    wake = undefined;
  };
  const cleanup = () => {
    clearTimeout(timer);
    signal?.removeEventListener("abort", abort);
  };
  const stop = (cause?: unknown, discard = false) => {
    if (closed) return;
    closed = true;
    failure = cause;
    cleanup();
    if (discard) {
      queue.length = 0;
      retained = 0;
    }
    ready.reject(cause ?? error("disconnected", "The comm connection closed before readiness."));
    notify();
    socket.close();
  };
  const abort = () => stop(signal?.reason, true);
  const timer = setTimeout(
    () => stop(error("timeout", "The comm connection did not become ready.")),
    5000,
  );
  signal?.addEventListener("abort", abort, { once: true });
  const enqueue = (frame: CommFrame, bytes: number) => {
    if (queue.length >= 256 || retained + bytes > MAX_COMM_MESSAGE_BYTES) {
      stop(error("backpressure", "The comm receiver exceeded its retained byte or frame budget."));
      return;
    }
    retained += bytes;
    queue.push({ frame, bytes });
    notify();
  };
  socket.onmessage = (event) => {
    if (closed) return;
    if (typeof event.data === "string") {
      if (event.data.length > 1_000_000) {
        stop(error("protocol_error", "The comm text frame exceeded its limit."));
        return;
      }
      let value: Partial<CommHello> & { code?: string; commId?: string };
      try {
        value = JSON.parse(event.data);
      } catch {
        stop(error("protocol_error", "The comm text frame is invalid."));
        return;
      }
      if (!value || typeof value !== "object") return;
      if (!hello && Array.isArray(value.live)) {
        if (
          value.live.length > 1024 ||
          value.live.some((item) => typeof item?.commId !== "string" || item.commId.length > 512)
        ) {
          stop(error("protocol_error", "The comm snapshot is invalid or exceeds its limit."));
          return;
        }
        // A fresh attachment can recover any form whose own open is retained.
        if (value.replayed === true && value.truncated === true) {
          stop(
            error(
              "replay_gap",
              "The comm replay is incomplete; live form interaction is unavailable.",
            ),
          );
          return;
        }
        hello = {
          live: value.live,
          replayed: value.replayed === true,
          truncated: value.truncated === true,
        };
        clearTimeout(timer);
        ready.resolve(hello);
      } else if (typeof value.code === "string") {
        enqueue(
          { kind: "error", code: value.code, commId: value.commId ?? "" },
          event.data.length * 2,
        );
      }
      return;
    }
    if (
      !(event.data instanceof ArrayBuffer) || event.data.byteLength > MAX_COMM_MESSAGE_BYTES + 8
    ) {
      stop(error("protocol_error", "The comm binary frame is invalid or exceeds its limit."));
      return;
    }
    try {
      const { sequence, message } = decodeCommEnvelope(new Uint8Array(event.data));
      enqueue({ kind: "comm", sequence, message }, event.data.byteLength);
    } catch {
      stop(error("protocol_error", "The comm binary envelope is invalid."));
    }
  };
  socket.onerror = () => stop(error("unreachable", "The comm connection failed."));
  socket.onclose = () => {
    if (closed) return;
    closed = true;
    cleanup();
    ready.reject(error("disconnected", "The comm connection closed before readiness."));
    notify();
  };
  try {
    await ready.promise;
  } catch (cause) {
    stop(cause, true);
    throw cause;
  }
  if (!hello) throw error("protocol_error", "The comm snapshot is missing.");
  return {
    hello,
    send(message) {
      if (closed || socket.readyState !== WebSocket.OPEN) {
        throw error("disconnected", "The comm connection is closed.");
      }
      if (socket.bufferedAmount > MAX_COMM_MESSAGE_BYTES) {
        const cause = error("backpressure", "The comm sender exceeded its byte budget.");
        stop(cause);
        throw cause;
      }
      socket.send(encodeCommEnvelope(0, message).slice());
    },
    messages: (async function* () {
      while (true) {
        const next = queue.shift();
        if (next) {
          retained -= next.bytes;
          yield next.frame;
          continue;
        }
        if (closed) {
          if (failure) throw failure;
          return;
        }
        await new Promise<void>((resolve) => {
          wake = resolve;
        });
      }
    })(),
    close: () => stop(undefined, true),
  };
}
