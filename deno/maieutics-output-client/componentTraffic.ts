/// <reference lib="dom" />

/**
 * Default binary chunk ceiling for component fetch streams.
 * 480 KiB stays under both DEFAULT_PEER_LIMITS (512 KiB) and COMPONENT_PEER_LIMITS (2 MiB)
 * while streaming 8 MiB bodies in 18 chunks.
 */
export const COMPONENT_STREAM_CHUNK_BYTES = 480 * 1024;

const defaultCoalesceWindowMs = 8;
// Stay well below COMPONENT_PEER_LIMITS.maxMessagesPerSecond (128) across uploads,
// downloads, pull credits, and RPC control frames while leaving headroom for DOM/pings.
const defaultPaceWindowMs = 1050;
const defaultMaxCreditsPerWindow = 80;

/** Connection-scoped outbound message rate budget shared across all fetch streams on one peer. */
export interface ComponentTrafficBudget {
  consume(credits: number, signal: AbortSignal): Promise<void>;
}

function waitForDelay(delayMs: number, signal: AbortSignal): Promise<void> {
  if (signal.aborted) return Promise.reject(signal.reason);
  return new Promise<void>((resolve, reject) => {
    const onAbort = () => {
      clearTimeout(timer);
      reject(signal.reason);
    };
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", onAbort);
      resolve();
    }, delayMs);
    signal.addEventListener("abort", onAbort, { once: true });
  });
}

/** Creates a serialized sliding-window outbound message budget bound to one Actor connection peer. */
export function createComponentTrafficBudget(options?: {
  readonly maxCredits?: number;
  readonly windowMs?: number;
}): ComponentTrafficBudget {
  const maxCredits = Math.max(1, options?.maxCredits ?? defaultMaxCreditsPerWindow);
  const windowMs = Math.max(1, options?.windowMs ?? defaultPaceWindowMs);
  const timestamps: number[] = [];
  let tail = Promise.resolve();

  return {
    consume(credits: number, signal: AbortSignal): Promise<void> {
      const requested = Math.max(1, Math.min(Math.trunc(credits), maxCredits));
      const run = async () => {
        while (true) {
          signal.throwIfAborted();
          const now = performance.now();
          while (timestamps.length > 0 && now - timestamps[0] >= windowMs) {
            timestamps.shift();
          }
          if (timestamps.length + requested <= maxCredits) {
            for (let i = 0; i < requested; i++) timestamps.push(now);
            return;
          }
          const needed = timestamps.length + requested - maxCredits;
          const releaseIndex = Math.min(needed - 1, timestamps.length - 1);
          const delay = Math.max(1, Math.ceil(windowMs - (now - timestamps[releaseIndex])));
          await waitForDelay(delay, signal);
        }
      };
      const next = tail.then(run, run);
      tail = next.catch(() => {});
      return next;
    },
  };
}

function mergeChunks(parts: readonly Uint8Array[], byteLength: number): Uint8Array<ArrayBuffer> {
  // Always return a standalone ArrayBuffer sized to byteLength so PeerGuard never
  // charges a larger backing buffer shared with an upstream slice.
  if (parts.length === 1) return parts[0].slice();
  const merged = new Uint8Array(byteLength);
  let offset = 0;
  for (const part of parts) {
    merged.set(part, offset);
    offset += part.byteLength;
  }
  return merged;
}

function readWithAbort<T>(work: Promise<T>, signal: AbortSignal): Promise<T> {
  if (signal.aborted) return Promise.reject(signal.reason);
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => reject(signal.reason);
    signal.addEventListener("abort", onAbort, { once: true });
    work.then(
      (value) => {
        signal.removeEventListener("abort", onAbort);
        resolve(value);
      },
      (error) => {
        signal.removeEventListener("abort", onAbort);
        reject(error);
      },
    );
  });
}

type TimedReadResult<T> = { readonly timedOut: true } | {
  readonly timedOut: false;
  readonly result: T;
};

function readWithinWindow<T>(
  work: Promise<T>,
  windowMs: number,
  signal: AbortSignal,
): Promise<TimedReadResult<T>> {
  if (signal.aborted) return Promise.reject(signal.reason);
  return new Promise<TimedReadResult<T>>((resolve, reject) => {
    let settled = false;
    const cleanup = () => {
      clearTimeout(timer);
      signal.removeEventListener("abort", onAbort);
    };
    const onAbort = () => {
      if (settled) return;
      settled = true;
      cleanup();
      reject(signal.reason);
    };
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve({ timedOut: true });
    }, windowMs);
    signal.addEventListener("abort", onAbort, { once: true });
    work.then(
      (result) => {
        if (settled) return;
        settled = true;
        cleanup();
        resolve({ timedOut: false, result });
      },
      (error) => {
        if (settled) return;
        settled = true;
        cleanup();
        reject(error);
      },
    );
  });
}

/** Streams a binary buffer as bounded standalone chunks paced against the connection budget. */
export function streamChunkedBytes(
  bytes: Uint8Array,
  signal: AbortSignal,
  traffic: ComponentTrafficBudget,
  chunkBytes = COMPONENT_STREAM_CHUNK_BYTES,
): AsyncIterable<Uint8Array> {
  return {
    async *[Symbol.asyncIterator]() {
      for (let offset = 0; offset < bytes.byteLength; offset += chunkBytes) {
        signal.throwIfAborted();
        await traffic.consume(1, signal);
        yield bytes.slice(offset, Math.min(offset + chunkBytes, bytes.byteLength));
      }
      signal.throwIfAborted();
      await traffic.consume(1, signal);
    },
  };
}

/**
 * Reads an HTTP body stream, coalescing bursty small chunks up to `chunkBytes` within a short
 * flush window and splitting large chunks via offset tracking (O(N) copies) while pacing against
 * the connection-level traffic budget.
 */
export function coalesceReadableStream(
  reader: ReadableStreamDefaultReader<Uint8Array>,
  options: {
    readonly maxBytes: number;
    readonly signal: AbortSignal;
    readonly traffic: ComponentTrafficBudget;
    readonly chunkBytes?: number;
    readonly coalesceWindowMs?: number;
    readonly onFinally?: () => void;
  },
): AsyncIterable<Uint8Array> {
  const chunkLimit = options.chunkBytes ?? COMPONENT_STREAM_CHUNK_BYTES;
  const coalesceMs = options.coalesceWindowMs ?? defaultCoalesceWindowMs;
  const { maxBytes, signal, traffic, onFinally } = options;

  return {
    async *[Symbol.asyncIterator]() {
      let total = 0;
      let carry: { readonly bytes: Uint8Array; offset: number } | undefined;
      let pendingRead: Promise<ReadableStreamReadResult<Uint8Array>> | undefined;
      let eof = false;
      try {
        while (true) {
          signal.throwIfAborted();
          const batch: Uint8Array[] = [];
          let batchBytes = 0;

          if (carry !== undefined) {
            const remaining = carry.bytes.byteLength - carry.offset;
            if (remaining >= chunkLimit) {
              const out = carry.bytes.slice(carry.offset, carry.offset + chunkLimit);
              carry.offset += chunkLimit;
              if (carry.offset >= carry.bytes.byteLength) carry = undefined;
              await traffic.consume(1, signal);
              yield out;
              continue;
            }
            batch.push(carry.bytes.subarray(carry.offset));
            batchBytes = remaining;
            carry = undefined;
          }

          if (eof) {
            if (batchBytes > 0) {
              await traffic.consume(1, signal);
              yield mergeChunks(batch, batchBytes);
            }
            break;
          }

          if (batchBytes === 0) {
            const nextRead = pendingRead ?? reader.read();
            pendingRead = undefined;
            const { done, value } = await readWithAbort(nextRead, signal);
            if (done) {
              eof = true;
              break;
            }
            if (!(value instanceof Uint8Array) || value.byteLength === 0) continue;
            total += value.byteLength;
            if (total > maxBytes) throw new RangeError("plugin_body_limit");
            if (value.byteLength >= chunkLimit) {
              const out = value.slice(0, chunkLimit);
              if (value.byteLength > chunkLimit) carry = { bytes: value, offset: chunkLimit };
              await traffic.consume(1, signal);
              yield out;
              continue;
            }
            batch.push(value);
            batchBytes = value.byteLength;
          }

          const deadline = performance.now() + coalesceMs;
          while (batchBytes < chunkLimit && !eof) {
            const remainingMs = deadline - performance.now();
            if (remainingMs <= 0) break;
            if (pendingRead === undefined) pendingRead = reader.read();
            const step = await readWithinWindow(pendingRead, remainingMs, signal);
            if (step.timedOut) break;
            pendingRead = undefined;
            const { done, value } = step.result;
            if (done) {
              eof = true;
              break;
            }
            if (!(value instanceof Uint8Array) || value.byteLength === 0) continue;
            total += value.byteLength;
            if (total > maxBytes) throw new RangeError("plugin_body_limit");
            const space = chunkLimit - batchBytes;
            if (value.byteLength <= space) {
              batch.push(value);
              batchBytes += value.byteLength;
            } else {
              batch.push(value.subarray(0, space));
              batchBytes = chunkLimit;
              carry = { bytes: value, offset: space };
              break;
            }
          }

          await traffic.consume(1, signal);
          yield mergeChunks(batch, batchBytes);
        }
        signal.throwIfAborted();
        await traffic.consume(1, signal);
      } finally {
        onFinally?.();
        pendingRead?.catch(() => {});
        await reader.cancel().catch(() => {});
      }
    },
  };
}
