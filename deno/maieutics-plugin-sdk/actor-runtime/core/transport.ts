import { type ActorPeerLimits, PeerGuard } from "./peer_limits.ts";
import { aggregateFailures } from "./failures.ts";
/** Web-standard Actor transports. V8 byte framing lives in transport_v8.ts. */
import { type Channel, type ChannelOptions, wrapPort } from "./channel.ts";
import { protocolFailure } from "./validation.ts";
import {
  ActorTransportError,
  createLifetime,
  type Lifetime,
  positiveLimit,
  waitWithSignal,
} from "./lifetime.ts";

export type TransportKind = "messageport" | "framed" | "message";
export interface TransportMessage {
  data: unknown;
  ports: readonly MessagePort[];
}
export interface Transport extends Lifetime {
  /** Local inbound limits shared by control, actor and codec traffic, if restricted. */
  readonly peerLimits?: ActorPeerLimits;
  /** Claims a transferred actor or codec endpoint during synchronous frame dispatch. */
  acceptPort?(port: MessagePort, options?: ChannelOptions): Channel;
  readonly completion?: Promise<void>;
  readonly kind: TransportKind;
  send(frame: unknown, transfer?: Transferable[]): void;
  onMessage(handler: (ev: TransportMessage) => void): void;
  openChannel(options?: ChannelOptions): { channel: Channel; token: unknown };
  onChannel(handler: (channel: Channel) => void): void;
  claimOrphan?(ch: number): Channel | undefined;
}
export interface TransportOptions {
  /** Enforce connection-wide admission before dispatching untrusted Actor frames. */
  peerLimits?: Partial<ActorPeerLimits>;
  onClosed?: (reason: unknown) => void;
  maxChannels?: number;
  maxBufferedMessages?: number;
}
export type MuxFrame =
  | { __mux: "open" | "close"; ch: number }
  | { __mux: "data"; ch: number; value: unknown };

/** The structured-clone surface shared by MessagePort, Worker and worker globals. */
export interface MessageEndpoint {
  onmessage: ((ev: MessageEvent<unknown>) => void) | null;
  onmessageerror: ((ev: MessageEvent<unknown>) => void) | null;
  postMessage(message: unknown, options?: { transfer?: Transferable[] }): void;
  close?(): void;
  start?(): void;
}

const defaultPendingBytes = 4 * 1024 * 1024;

/** Native structured-clone transport; the owning host supplies peer-death detection. */
export function fromMessagePort(port: MessageEndpoint, options: TransportOptions = {}): Transport {
  const life = createLifetime();
  const channels = new Set<Channel>();
  const buffered: Array<{ message: TransportMessage; offered?: Set<MessagePort>; bytes: number }> =
    [];
  let reserved = 0;
  let bufferedBytes = 0;
  const guard = options.peerLimits && new PeerGuard(options.peerLimits);
  const maxChannels = Math.min(
    positiveLimit(options.maxChannels, 1024),
    guard?.limits.maxChannels ?? Infinity,
  );
  const maxBuffered = positiveLimit(options.maxBufferedMessages, 128);
  let handler: ((ev: TransportMessage) => void) | undefined;
  let channelHandler: ((channel: Channel) => void) | undefined;
  const track = (channel: Channel): Channel => {
    if (channels.size + reserved >= maxChannels) {
      channel.close();
      const error = new ActorTransportError("capacity", "Actor channel budget exceeded");
      life.close(error);
      throw error;
    }
    channels.add(channel);
    life.own(channel.completion);
    channel.onClose(() => channels.delete(channel));
    return channel;
  };
  life.onClose((reason) => {
    port.onmessage = null;
    port.onmessageerror = null;
    const errors: unknown[] = [];
    for (
      const close of [
        () => port.close?.(),
        ...[...channels].map((channel) => () => channel.close(reason)),
        ...buffered.flatMap((frame) =>
          [...frame.offered ?? frame.message.ports].map((peer) => () => peer.close())
        ),
      ]
    ) {
      try {
        close();
      } catch (error) {
        errors.push(error);
      }
    }
    channels.clear();
    buffered.length = 0;
    if (errors.length) throw aggregateFailures(errors, "Actor MessagePort cleanup failed");
  });
  if (options.onClosed) life.onClose(options.onClosed);
  let available: Set<MessagePort> | undefined;
  const dispatchOffered = (offered: Set<MessagePort> | undefined, dispatch: () => void) => {
    const previous = available;
    available = offered;
    try {
      dispatch();
      if (offered?.size) throw new ActorTransportError("protocol", "Unclaimed Actor port");
    } finally {
      available = previous;
      if (offered) { for (const peer of offered) peer.close(); }
    }
  };
  const receive = (ev: MessageEvent<unknown>, dispatch?: () => void) => {
    if (life.closed) return;
    try {
      guard?.admit();
      const checked = guard?.validate(ev.data, true);
      const offered = checked?.ports;
      if (offered) {
        if (channels.size + reserved + offered.size > maxChannels) {
          throw new ActorTransportError("capacity", "Actor channel budget exceeded");
        }
        if (ev.ports.some((port) => !offered.has(port))) {
          throw new ActorTransportError("protocol", "Unexpected Actor port transfer");
        }
      }
      if (dispatch) return dispatchOffered(offered, dispatch);
      if (!guard && ev.data == null && ev.ports.length === 1) {
        channelHandler?.(track(wrapPort(ev.ports[0])));
        return;
      }
      const message = { data: ev.data, ports: ev.ports };
      const current = handler;
      if (current) return dispatchOffered(offered, () => current(message));
      const bytes = checked?.bytes ?? 0;
      if (
        buffered.length >= maxBuffered ||
        bufferedBytes + bytes > Math.max(defaultPendingBytes, guard?.limits.maxFrameBytes ?? 0)
      ) {
        throw new ActorTransportError("capacity", "Actor inbound mailbox exceeded");
      }
      reserved += offered?.size ?? 0;
      bufferedBytes += bytes;
      buffered.push({ message, offered, bytes });
    } catch (error) {
      if (guard) { for (const peer of ev.ports) peer.close(); }
      life.close(protocolFailure(error));
    }
  };
  const acceptPort = (peer: MessagePort, options?: ChannelOptions) => {
    if (!available?.delete(peer)) {
      const error = new ActorTransportError("protocol", "Actor port was not offered");
      life.close(error);
      throw error;
    }
    return track(wrapPort(peer, options, receive));
  };
  port.onmessage = (ev) => receive(ev);
  port.onmessageerror = () =>
    life.close(new ActorTransportError("decode", "Actor MessagePort decoding failed"));
  port.start?.();
  return {
    kind: "messageport",
    peerLimits: guard?.limits,
    acceptPort: guard ? acceptPort : undefined,
    get completion() {
      return life.completion;
    },
    get closed() {
      return life.closed;
    },
    get reason() {
      return life.reason;
    },
    onClose: life.onClose,
    close: life.close,
    send(frame, transfer) {
      if (life.closed) throw life.reason;
      try {
        port.postMessage(frame, transfer ? { transfer } : undefined);
      } catch (cause) {
        const error = new ActorTransportError("send", "Actor MessagePort send failed", { cause });
        life.close(error);
        throw error;
      }
    },
    onMessage(h) {
      handler = h;
      while (buffered.length && !life.closed) {
        const next = buffered.shift();
        if (next) {
          try {
            reserved -= next.offered?.size ?? 0;
            bufferedBytes -= next.bytes;
            dispatchOffered(next.offered, () => h(next.message));
          } catch (error) {
            life.close(protocolFailure(error));
          }
        }
      }
    },
    onChannel(h) {
      channelHandler = h;
    },
    openChannel(channelOptions) {
      if (life.closed) throw life.reason;
      if (channels.size + reserved >= maxChannels) {
        const error = new ActorTransportError("capacity", "Actor channel budget exceeded");
        life.close(error);
        throw error;
      }
      const { port1, port2 } = new MessageChannel();
      return {
        channel: track(wrapPort(port1, channelOptions, guard ? receive : undefined)),
        token: port2,
      };
    },
  };
}

interface MuxChannel extends Channel {
  readonly _ch: number;
  deliver(value: unknown, bytes: number): void;
}
export interface Mux extends Lifetime {
  /** Local inbound limits shared by control, actor and codec traffic, if restricted. */
  readonly peerLimits?: ActorPeerLimits;
  readonly kind: "framed";
  onMessage(handler: (ev: TransportMessage) => void): void;
  onChannel(handler: (channel: Channel) => void): void;
  openChannel(options?: ChannelOptions): { channel: Channel; token: unknown };
  send(frame: unknown): void;
  deliver(frame: unknown): void;
  claimOrphan(ch: number): Channel | undefined;
}

/** Bounded logical channels shared by message-oriented and byte-framed transports. */
export function createMux(write: (frame: unknown) => void, options: TransportOptions = {}): Mux {
  return buildMux(write, options, options.peerLimits && new PeerGuard(options.peerLimits));
}

function buildMux(
  write: (frame: unknown) => void,
  options: TransportOptions,
  guard?: PeerGuard,
  queued = false,
): Mux {
  const life = createLifetime();
  const channels = new Map<number, MuxChannel>();
  const pending = new Set<number>();
  const orphaned = new Set<number>();
  const buffered: Array<{ message: TransportMessage; bytes: number }> = [];
  let bufferedCount = 0;
  let bufferedBytes = 0;
  const byteLimit = Math.max(defaultPendingBytes, guard?.limits.maxFrameBytes ?? 0);
  const reserve = (bytes: number) => {
    if (bufferedCount >= maxBuffered || bufferedBytes + bytes > byteLimit) {
      throw new ActorTransportError("capacity", "Actor inbound mailbox exceeded");
    }
    bufferedCount++;
    bufferedBytes += bytes;
  };

  const maxChannels = Math.min(
    positiveLimit(options.maxChannels, 1024),
    guard?.limits.maxChannels ?? Infinity,
  );
  const maxBuffered = positiveLimit(options.maxBufferedMessages, 128);
  let nextCh = Math.floor(Math.random() * 1_000_000_000) * 1000;
  let handler: ((ev: TransportMessage) => void) | undefined;
  let channelHandler: ((channel: Channel) => void) | undefined;
  const send = (frame: unknown): void => {
    if (life.closed) return;
    try {
      write(frame);
    } catch (cause) {
      const error = cause instanceof ActorTransportError
        ? cause
        : new ActorTransportError("send", "Actor transport send failed", { cause });
      life.close(error);
      throw error;
    }
  };
  const makeChannel = (ch: number, channelOptions?: ChannelOptions): MuxChannel => {
    if (channels.size >= maxChannels) {
      throw new ActorTransportError("capacity", "Actor channel budget exceeded");
    }
    const channelLife = createLifetime();
    const messages: Array<{ value: unknown; bytes: number }> = [];
    let inbound: ((value: unknown) => void) | undefined;
    channelLife.onClose(() => {
      channels.delete(ch);
      pending.delete(ch);
      orphaned.delete(ch);
      bufferedCount -= messages.length;
      for (const message of messages) bufferedBytes -= message.bytes;
      messages.length = 0;
      if (!life.closed) send({ __mux: "close", ch } satisfies MuxFrame);
    });
    if (channelOptions?.onClosed) channelLife.onClose(channelOptions.onClosed);
    const channel: MuxChannel = {
      _ch: ch,
      kind: "framed",
      get completion() {
        return channelLife.completion;
      },
      get closed() {
        return channelLife.closed;
      },
      get reason() {
        return channelLife.reason;
      },
      get port(): MessagePort {
        throw new Error("Mux channels have no MessagePort");
      },
      onClose: channelLife.onClose,
      close: channelLife.close,
      send(value) {
        if (!channelLife.closed) send({ __mux: "data", ch, value } satisfies MuxFrame);
      },
      onMessage(h) {
        inbound = h;
        while (messages.length && !channelLife.closed) {
          const next = messages.shift();
          if (!next) break;
          bufferedCount--;
          bufferedBytes -= next.bytes;
          try {
            h(next.value);
          } catch (error) {
            life.close(protocolFailure(error));
          }
        }
      },
      deliver(value, bytes) {
        if (channelLife.closed) return;
        if (inbound) inbound(value);
        else {
          reserve(bytes);
          messages.push({ value, bytes });
        }
      },
    };
    channels.set(ch, channel);
    life.own(channelLife.completion);
    return channel;
  };
  life.onClose((reason) => {
    const errors: unknown[] = [];
    for (const channel of [...channels.values()]) {
      try {
        channel.close(reason);
      } catch (error) {
        errors.push(error);
      }
    }
    channels.clear();
    pending.clear();
    orphaned.clear();
    buffered.length = 0;
    bufferedCount = bufferedBytes = 0;
    if (errors.length) throw aggregateFailures(errors, "Actor Mux cleanup failed");
  });
  if (options.onClosed) life.onClose(options.onClosed);
  const deliver = (frame: unknown): void => {
    if (life.closed) return;
    try {
      if (!queued) guard?.admit();
      const bytes = guard?.validate(frame).bytes ?? 0;
      if (typeof frame === "object" && frame !== null && "__mux" in frame) {
        const f = frame as MuxFrame;
        if (!Number.isSafeInteger(f.ch) || f.ch < 0) {
          throw new ActorTransportError("protocol", "Invalid Actor channel identity");
        }
        if (f.__mux === "open") {
          if (pending.delete(f.ch)) return;
          if (channels.has(f.ch)) {
            throw new ActorTransportError("protocol", "Duplicate Actor channel identity");
          }
          const channel = makeChannel(f.ch);
          orphaned.add(f.ch);
          send({ __mux: "open", ch: f.ch } satisfies MuxFrame);
          channelHandler?.(channel);
          return;
        }
        if (f.__mux === "close") {
          channels.get(f.ch)?.close();
          return;
        }
        if (f.__mux === "data") {
          // The peer may reply before its open acknowledgement is delivered.
          channels.get(f.ch)?.deliver(f.value, bytes);
          return;
        }
        throw new ActorTransportError("protocol", "Unknown Actor channel control");
      }
      if (handler) handler({ data: frame, ports: [] });
      else {
        reserve(bytes);
        buffered.push({ message: { data: frame, ports: [] }, bytes });
      }
    } catch (error) {
      life.close(protocolFailure(error));
    }
  };
  return {
    kind: "framed",
    peerLimits: guard?.limits,
    get completion() {
      return life.completion;
    },
    get closed() {
      return life.closed;
    },
    get reason() {
      return life.reason;
    },
    onClose: life.onClose,
    close: life.close,
    send,
    deliver,
    onMessage(h) {
      handler = h;
      while (buffered.length && !life.closed) {
        const next = buffered.shift();
        if (next) {
          bufferedCount--;
          try {
            bufferedBytes -= next.bytes;
            h(next.message);
          } catch (error) {
            life.close(protocolFailure(error));
          }
        }
      }
    },
    onChannel(h) {
      channelHandler = h;
    },
    openChannel(channelOptions) {
      if (life.closed) throw life.reason;
      try {
        const ch = nextCh++;
        const channel = makeChannel(ch, channelOptions);
        pending.add(ch);
        return { channel, token: { __mux: "open", ch } satisfies MuxFrame };
      } catch (error) {
        life.close(error);
        throw error;
      }
    },
    claimOrphan(ch) {
      if (!orphaned.delete(ch)) return undefined;
      return channels.get(ch);
    },
  };
}

export interface MessageTransport extends Transport {
  readonly completion: Promise<void>;
  deliver(message: unknown): void;
}
export interface MessageTransportOptions extends TransportOptions {
  send: (message: unknown) => void;
  decode?: (message: unknown, signal: AbortSignal) => unknown | Promise<unknown>;
  maxPendingMessages?: number;
  maxPendingBytes?: number;
  messageSize?: (message: unknown) => number;
}

/** Ordered asynchronous decoding with a bounded admission queue and fatal decode errors. */
export function messageTransport(options: MessageTransportOptions): MessageTransport {
  const guard = options.peerLimits && new PeerGuard(options.peerLimits);
  const mux = buildMux(options.send, options, guard, true);
  const maxPending = positiveLimit(options.maxPendingMessages, 128);
  const maxBytes = positiveLimit(options.maxPendingBytes, defaultPendingBytes);
  const queue: Array<{ value: unknown; size: number }> = [];
  let pendingBytes = 0;
  let processing = false;
  let task = Promise.resolve();
  const controller = new AbortController();
  const terminal = Promise.withResolvers<void>();
  mux.onClose((reason) => {
    queue.length = 0;
    pendingBytes = 0;
    controller.abort(reason);
    terminal.resolve();
  });
  const drain = async (): Promise<void> => {
    try {
      while (queue.length && !mux.closed) {
        const message = queue.shift();
        if (!message) continue;
        try {
          const decoded = options.decode
            ? await waitWithSignal(
              options.decode(message.value, controller.signal),
              controller.signal,
            )
            : message.value;
          if (!mux.closed) mux.deliver(decoded);
        } finally {
          pendingBytes = Math.max(0, pendingBytes - message.size);
        }
      }
    } catch (error) {
      mux.close(
        new ActorTransportError("decode", "Actor message decoding failed", { cause: error }),
      );
    } finally {
      processing = false;
    }
  };
  const completion = () => {
    const snapshot = terminal.promise.then(async () => {
      const results = await Promise.allSettled([task, mux.completion]);
      const errors = results.flatMap((r) => r.status === "rejected" ? [r.reason] : []);
      if (errors.length) throw aggregateFailures(errors, "Actor message transport cleanup failed");
    });
    void snapshot.catch(() => {});
    return snapshot;
  };
  return {
    kind: "message",
    peerLimits: mux.peerLimits,
    get completion() {
      return completion();
    },
    get closed() {
      return mux.closed;
    },
    get reason() {
      return mux.reason;
    },
    onClose: mux.onClose,
    close: mux.close,
    send: mux.send,
    onMessage: mux.onMessage,
    openChannel: mux.openChannel,
    onChannel: mux.onChannel,
    claimOrphan: mux.claimOrphan,
    deliver(message) {
      if (mux.closed) return;
      let size: number;
      try {
        guard?.admit();
        size = options.messageSize?.(message) ?? guard?.encodedSize(message) ?? 0;
      } catch (error) {
        mux.close(protocolFailure(error));
        return;
      }
      if (
        !Number.isSafeInteger(size) || size < 0 || pendingBytes + size > maxBytes ||
        (mux.peerLimits && size > mux.peerLimits.maxFrameBytes) ||
        queue.length + Number(processing) >= maxPending
      ) {
        mux.close(new ActorTransportError("capacity", "Actor decoding queue exceeded"));
        return;
      }
      pendingBytes += size;
      queue.push({ value: message, size });
      if (!processing) {
        processing = true;
        task = drain();
        void task.catch((error) => {
          if (!mux.closed) mux.close(error);
        });
      }
    },
  };
}

/** Node fork IPC preserves values natively; event and process ownership remain with the caller. */
export function fromNodeIpc(
  send: (message: unknown, handle?: unknown) => boolean,
  options: TransportOptions = {},
): MessageTransport {
  return messageTransport({
    ...options,
    send(message) {
      if (!send(message)) {
        throw new ActorTransportError("send", "Actor IPC send failed or exceeded its queue budget");
      }
    },
  });
}
