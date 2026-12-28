/// <reference lib="dom" />
import type { ComponentFetchRequest, ComponentFetchResponse } from "./componentProtocol.ts";
import {
  coalesceReadableStream,
  type ComponentTrafficBudget,
  createComponentTrafficBudget,
  streamChunkedBytes,
} from "./componentTraffic.ts";
import type { PluginFetch, PluginHttpClient } from "./types.d.ts";

const limit = 8 * 1024 * 1024;

async function readStreamedBody(
  body: AsyncIterable<Uint8Array>,
  signal: AbortSignal,
  traffic: ComponentTrafficBudget,
): Promise<Uint8Array<ArrayBuffer>> {
  const chunks: Uint8Array[] = [];
  let total = 0;
  const iterator = body[Symbol.asyncIterator]();
  try {
    while (true) {
      signal.throwIfAborted();
      await traffic.consume(1, signal);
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
  traffic: ComponentTrafficBudget = createComponentTrafficBudget(),
): PluginFetch {
  return async (path, init = {}) => {
    const request = new Request("https://component.invalid/", init);
    const signal = AbortSignal.any([lifetime, request.signal]);
    signal.throwIfAborted();
    const body = request.body ? new Uint8Array(await request.arrayBuffer()) : undefined;
    if (body && body.byteLength > limit) throw new RangeError("plugin_body_limit");
    signal.throwIfAborted();
    let response: ComponentFetchResponse;
    try {
      await traffic.consume(3, signal);
      response = await invoke({
        path,
        method: request.method,
        ...(body === undefined ? {} : { body: streamChunkedBytes(body, signal, traffic) }),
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
          await traffic.consume(1, signal);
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

export function serveComponentFetch(
  http: PluginHttpClient | undefined,
  lifetime: AbortSignal,
  traffic: ComponentTrafficBudget = createComponentTrafficBudget(),
) {
  let active = 0;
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
        : await readStreamedBody(body, signal, traffic);
      const response = await http.fetch(path, { method, headers, body: requestBody, signal });
      const type = response.headers.get("content-type");
      const responseHeaders: Record<string, string> = type ? { "content-type": type } : {};
      await traffic.consume(2, signal);
      if (!response.body) {
        return { status: response.status, headers: responseHeaders, body: null };
      }
      const reader = response.body.getReader();
      streaming = true;
      const bodyStream = coalesceReadableStream(reader, {
        maxBytes: limit,
        signal,
        traffic,
        onFinally: () => {
          active--;
        },
      });
      return { status: response.status, headers: responseHeaders, body: bodyStream };
    } finally {
      if (!streaming) active--;
    }
  };
}
