import { NATIVE_ERROR_CONSTRUCTORS } from "./protocol.ts";
import { isSerializedError } from "./validation.ts";
import { ActorTransportError, positiveLimit } from "./lifetime.ts";
import { CODEC_PLACEHOLDER_KEY } from "./codec.ts";

/** Opt-in limits for a peer that may send arbitrary frames. Both ends must use the restricted codec set. */
export interface ActorPeerLimits {
  /** Maximum live subchannels in both directions, including unclaimed mux opens. */
  readonly maxChannels: number;
  /** Maximum encoded bytes and decoded structural bytes per inbound message. */
  readonly maxFrameBytes: number;
  /** Total inbound frames allowed per one-second window across all channels. */
  readonly maxMessagesPerSecond: number;
  /** Maximum simultaneous inbound RPC dispatches across all advertised actors. */
  readonly maxConcurrentCalls: number;
}

/** Frozen defaults applied to omitted fields when peerLimits is enabled. */
export const DEFAULT_PEER_LIMITS: ActorPeerLimits = Object.freeze({
  maxChannels: 64,
  maxFrameBytes: 512 * 1024,
  maxMessagesPerSecond: 128,
  maxConcurrentCalls: 8,
});

const errorKeys = new Set<PropertyKey>(["name", "message", "stack", "cause"]);

/** Counts decoded protocol values without reserializing binary data or invoking toJSON. */
export class PeerGuard {
  readonly limits: ActorPeerLimits;
  #start = performance.now();
  #messages = 0;

  constructor(limits: Partial<ActorPeerLimits>) {
    this.limits = Object.freeze({
      maxChannels: positiveLimit(limits.maxChannels, DEFAULT_PEER_LIMITS.maxChannels),
      maxFrameBytes: positiveLimit(limits.maxFrameBytes, DEFAULT_PEER_LIMITS.maxFrameBytes),
      maxMessagesPerSecond: positiveLimit(
        limits.maxMessagesPerSecond,
        DEFAULT_PEER_LIMITS.maxMessagesPerSecond,
      ),
      maxConcurrentCalls: positiveLimit(
        limits.maxConcurrentCalls,
        DEFAULT_PEER_LIMITS.maxConcurrentCalls,
      ),
    });
  }

  admit(): void {
    const now = performance.now();
    if (now - this.#start >= 1000) {
      this.#start = now;
      this.#messages = 0;
    }
    if (++this.#messages > this.limits.maxMessagesPerSecond) {
      throw new ActorTransportError("capacity", "Actor inbound message rate exceeded");
    }
  }

  encodedSize(message: unknown): number {
    if (typeof message === "string") {
      return message.length > this.limits.maxFrameBytes
        ? message.length
        : encoder.encode(message).length;
    }
    if (message instanceof Blob) return message.size;
    if (message instanceof ArrayBuffer || ArrayBuffer.isView(message)) return message.byteLength;
    return this.validate(message).bytes;
  }

  validate(frame: unknown, native = false): { ports: Set<MessagePort>; bytes: number } {
    const ports = new Set<MessagePort>();
    let remaining = this.limits.maxFrameBytes;
    const charge = (bytes: number) => {
      remaining -= bytes;
      if (remaining < 0) throw new ActorTransportError("capacity", "Actor frame budget exceeded");
    };
    const text = (s: string) => {
      if (s.length > remaining) {
        throw new ActorTransportError("capacity", "Actor frame budget exceeded");
      }
      charge(encoder.encode(s).length + 2);
    };
    const visit = (value: unknown, depth: number, allowPort = false): void => {
      if (depth > 64) throw new ActorTransportError("capacity", "Actor frame nesting exceeded");
      charge(1);
      if (value == null || typeof value === "boolean") return;
      if (typeof value === "number") return charge(8);
      if (typeof value === "string") return text(value);
      if (value instanceof ArrayBuffer) return charge(value.byteLength);
      if (ArrayBuffer.isView(value) && value.buffer instanceof ArrayBuffer) {
        return charge(value.buffer.byteLength);
      }
      if (value instanceof DOMException) {
        text(value.name);
        text(value.message);
        return;
      }
      if (value instanceof Error) {
        if (
          !NATIVE_ERROR_CONSTRUCTORS.has(value.constructor as ErrorConstructor) ||
          !isSerializedError(value)
        ) {
          throw new ActorTransportError("protocol", "Invalid restricted Actor error");
        }
        text(value.name);
        text(value.message);
        if (value.stack !== undefined) text(value.stack);
        for (const key of Reflect.ownKeys(value)) {
          if (errorKeys.has(key)) continue;
          const location: unknown = Object.getOwnPropertyDescriptor(value, key)?.value;
          const valid = key === "sourceURL" || key === "fileName"
            ? typeof location === "string"
            : (key === "line" || key === "column" || key === "lineNumber" ||
              key === "columnNumber") &&
              Number.isSafeInteger(location);
          if (!valid) {
            throw new ActorTransportError("protocol", "Invalid restricted Actor error property");
          }
          text(String(key));
          visit(location, depth + 1);
        }
        if (Object.hasOwn(value, "cause")) visit(value.cause, depth + 1);
        return;
      }
      if (Array.isArray(value)) {
        if (value.length > remaining) {
          throw new ActorTransportError("capacity", "Actor array budget exceeded");
        }
        const keys = Object.keys(value);
        if (keys.length !== value.length || keys.some((key, i) => key !== String(i))) {
          throw new ActorTransportError("protocol", "Restricted Actor arrays must be dense");
        }
        for (const item of value) visit(item, depth + 1);
        return;
      }
      if (allowPort && value instanceof MessagePort && !ports.has(value)) {
        ports.add(value);
        return;
      }
      if (
        typeof value !== "object" ||
        (Object.getPrototypeOf(value) !== Object.prototype && Object.getPrototypeOf(value) !== null)
      ) {
        throw new ActorTransportError("protocol", "Unsupported restricted Actor value");
      }
      const object = value as Record<string, unknown>;
      const tag = object[CODEC_PLACEHOLDER_KEY];
      const codecPort = tag === "iterable" || tag === "abort-signal";
      if (tag !== undefined && !codecPort && tag !== "error") {
        throw new ActorTransportError("protocol", "Forbidden Actor codec");
      }
      if (codecPort && (native ? !(object.port instanceof MessagePort) : !("token" in object))) {
        throw new ActorTransportError("protocol", "Invalid Actor codec channel");
      }
      if (tag === "error" && (!isSerializedError(object) || "props" in object)) {
        throw new ActorTransportError("protocol", "Invalid restricted Actor error placeholder");
      }
      const permitsPort = native && (codecPort || (depth === 0 && object.type === "__open-actor"));
      for (const key of Object.keys(object)) {
        text(key);
        visit(object[key], depth + 1, permitsPort && key === "port");
      }
    };
    visit(frame, 0);
    return { ports, bytes: this.limits.maxFrameBytes - remaining };
  }
}

const encoder = new TextEncoder();
