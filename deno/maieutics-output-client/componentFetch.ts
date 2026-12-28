/// <reference lib="dom" />
import type { ComponentFetchRequest, ComponentFetchResponse } from "./componentProtocol.ts";
import type { PluginFetch, PluginHttpClient } from "./types.d.ts";

const limit = 8 * 1024 * 1024;
// 256 KiB chunks stay well below PeerGuard's frame ceiling while streaming 8 MiB in 32 chunks.
const chunkLimit = 256 * 1024;
// Coalesce bursty small HTTP chunks up to chunkLimit without stalling live or small streams.
const coalesceWindowMs = 8;
// Keep paced chunk throughput safely below COMPONENT_PEER_LIMITS.maxMessagesPerSecond (128)
// across up to 4 concurrent fetches, accounting for tumbling-window boundaries and control frames.
const paceWindowMs = 1050;
const maxPacedChunksPerWindow = 72;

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

function createFramePacer() {
  const timestamps: number[] = [];
  let tail = Promise.resolve();
  return (signal: AbortSignal): Promise<void> => {
    const run = async () => {
      while (true) {
        signal.throwIfAborted();
        const now = performance.now();
        while (timestamps.length > 0 && now - timestamps[0] >= paceWindowMs) {
          timestamps.shift();
        }
        if (timestamps.length < maxPacedChunksPerWindow) {
          timestamps.push(now);
          return;
        }
        const delay = Math.max(1, Math.ceil(paceWindowMs - (now - timestamps[0])));
        await waitForDelay(delay, signal);
      }
    };
    const next = tail.then(run, run);
    tail = next.catch(() => {});
    return next;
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

function streamByteChunks(
  bytes: Uint8Array,
  signal: AbortSignal,
  pace: (signal: AbortSignal) => Promise<void>,
): AsyncIterable<Uint8Array> {
  return {
    async *[Symbol.asyncIterator]() {
      for (let offset = 0; offset < bytes.byteLength; offset += chunkLimit) {
        signal.throwIfAborted();
        await pace(signal);
        // Copy each slice into a standalone ArrayBuffer so PeerGuard charges only
        // the chunk size rather than the full 8 MiB backing buffer.
        yield bytes.slice(offset, Math.min(offset + chunkLimit, bytes.byteLength));
      }
    },
  };
}

async function readStreamedBody(
  body: AsyncIterable<Uint8Array>,
  signal: AbortSignal,
): Promise<Uint8Array<ArrayBuffer>> {
  const chunks: Uint8Array[] = [];
  let total = 0;
  const iterator = body[Symbol.asyncIterator]();
  try {
    while (true) {
      signal.throwIfAborted();
      const next = await iterator.next();
      if (next.done) break;
      if (!(next.value instanceof Uint8Array)) {
        throw new Error("invalid_component_request");
      }
      total += next.value.byteLength;
      if (total > limit) throw new RangeError("plugin_body_limit");
      if (next.value.byteLength > 0) chunks.push(next.value);
    }
  } finally {
    await iterator.return?.().catch(() => {});
  }
  const merged = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return merged;
}

export function componentFetch(
  invoke: (request: ComponentFetchRequest, signal?: AbortSignal) => Promise<ComponentFetchResponse>,
  lifetime: AbortSignal,
): PluginFetch {
  const paceRequest = createFramePacer();
  return async (path, init = {}) => {
    const request = new Request("https://component.invalid/", init);
    const signal = AbortSignal.any([lifetime, request.signal]);
    signal.throwIfAborted();
    const body = request.body ? new Uint8Array(await request.arrayBuffer()) : undefined;
    if (body && body.byteLength > limit) throw new RangeError("plugin_body_limit");
    signal.throwIfAborted();
    let response: ComponentFetchResponse;
    try {
      response = await invoke({
        path,
        method: request.method,
        ...(body === undefined ? {} : { body: streamByteChunks(body, signal, paceRequest) }),
        accept: request.headers.get("accept"),
        contentType: request.headers.get("content-type"),
      }, signal);
    } catch {
      if (signal.aborted) throw signal.reason;
      throw new TypeError("plugin_fetch_unavailable");
    }
    if (response.body === null) {
      return new Response(null, { status: response.status, headers: response.headers });
    }
    const remoteBody = response.body;
    const iterator = remoteBody[Symbol.asyncIterator]();
    let received = 0;
    const stream = new ReadableStream<Uint8Array>({
      async pull(controller) {
        // Keep remoteBody reachable while the iterator is active so actor-runtime's
        // FinalizationRegistry does not release the stream channel mid-transfer.
        void remoteBody;
        if (signal.aborted) {
          await iterator.return?.().catch(() => {});
          controller.error(signal.reason);
          return;
        }
        try {
          const next = await iterator.next();
          if (next.done) {
            controller.close();
            return;
          }
          if (!(next.value instanceof Uint8Array)) {
            throw new TypeError("plugin_fetch_unavailable");
          }
          received += next.value.byteLength;
          if (received > limit) throw new RangeError("plugin_body_limit");
          controller.enqueue(next.value);
        } catch (error) {
          controller.error(error);
        }
      },
      async cancel() {
        await iterator.return?.().catch(() => {});
      },
    });
    return new Response(stream, { status: response.status, headers: response.headers });
  };
}

export function serveComponentFetch(http: PluginHttpClient | undefined, lifetime: AbortSignal) {
  let active = 0;
  const paceResponse = createFramePacer();
  return async (
    message: ComponentFetchRequest,
    callerSignal?: AbortSignal,
  ): Promise<ComponentFetchResponse> => {
    const signal = callerSignal ? AbortSignal.any([lifetime, callerSignal]) : lifetime;
    signal.throwIfAborted();
    active++;
    let streaming = false;
    try {
      if (!message || typeof message !== "object") throw new Error("invalid_component_request");
      const { path, method, body, accept, contentType } = message;
      if (
        !http || active > 4 || typeof path !== "string" || path.length > 8192 ||
        typeof method !== "string" || !/^(GET|HEAD|POST|PUT|PATCH|DELETE)$/.test(method) ||
        (body !== undefined && body !== null &&
          (typeof body !== "object" || typeof body[Symbol.asyncIterator] !== "function"))
      ) {
        throw new Error("invalid_component_request");
      }
      const headers = new Headers();
      for (const [name, value] of [["Accept", accept], ["Content-Type", contentType]] as const) {
        if (value === null || value === undefined) continue;
        if (typeof value !== "string" || value.length > 1024) throw new TypeError();
        headers.set(name, value);
      }
      const requestBody = body === undefined || body === null
        ? undefined
        : await readStreamedBody(body, signal);
      const response = await http.fetch(path, { method, headers, body: requestBody, signal });
      const type = response.headers.get("content-type");
      const responseHeaders: Record<string, string> = type ? { "content-type": type } : {};
      if (!response.body) {
        return { status: response.status, headers: responseHeaders, body: null };
      }
      const reader = response.body.getReader();
      streaming = true;
      const bodyStream: AsyncIterable<Uint8Array> = {
        async *[Symbol.asyncIterator]() {
          let total = 0;
          let carry: Uint8Array<ArrayBuffer> | undefined;
          let pendingRead: Promise<ReadableStreamReadResult<Uint8Array>> | undefined;
          let eof = false;
          try {
            while (true) {
              signal.throwIfAborted();
              const batch: Uint8Array[] = [];
              let batchBytes = 0;

              if (carry !== undefined) {
                if (carry.byteLength >= chunkLimit) {
                  const out = carry.slice(0, chunkLimit);
                  carry = carry.byteLength === chunkLimit ? undefined : carry.slice(chunkLimit);
                  await paceResponse(signal);
                  yield out;
                  continue;
                }
                batch.push(carry);
                batchBytes = carry.byteLength;
                carry = undefined;
              }

              if (eof) {
                if (batchBytes > 0) {
                  await paceResponse(signal);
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
                if (total > limit) throw new RangeError("plugin_body_limit");
                if (value.byteLength >= chunkLimit) {
                  const out = value.slice(0, chunkLimit);
                  if (value.byteLength > chunkLimit) carry = value.slice(chunkLimit);
                  await paceResponse(signal);
                  yield out;
                  continue;
                }
                batch.push(value);
                batchBytes = value.byteLength;
              }

              const deadline = performance.now() + coalesceWindowMs;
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
                if (total > limit) throw new RangeError("plugin_body_limit");
                const space = chunkLimit - batchBytes;
                if (value.byteLength <= space) {
                  batch.push(value);
                  batchBytes += value.byteLength;
                } else {
                  batch.push(value.subarray(0, space));
                  batchBytes = chunkLimit;
                  carry = value.slice(space);
                  break;
                }
              }

              await paceResponse(signal);
              yield mergeChunks(batch, batchBytes);
            }
          } finally {
            active--;
            pendingRead?.catch(() => {});
            await reader.cancel().catch(() => {});
          }
        },
      };
      return { status: response.status, headers: responseHeaders, body: bodyStream };
    } finally {
      if (!streaming) active--;
    }
  };
}
