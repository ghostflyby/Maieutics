/// <reference lib="dom" />
import { releaseAbortSignal } from "../maieutics-plugin-sdk/actor-runtime/codecs.ts";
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
      signal.throwIfAborted();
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
    const parentSignal = AbortSignal.any([lifetime, request.signal]);
    parentSignal.throwIfAborted();
    const body = request.body ? new Uint8Array(await request.arrayBuffer()) : undefined;
    if (body && body.byteLength > limit) throw new RangeError("plugin_body_limit");
    parentSignal.throwIfAborted();

    const requestScope = new AbortController();
    const onParentAbort = () => requestScope.abort(parentSignal.reason);
    if (parentSignal.aborted) requestScope.abort(parentSignal.reason);
    else parentSignal.addEventListener("abort", onParentAbort, { once: true });

    let response: ComponentFetchResponse;
    try {
      await traffic.consume(3, requestScope.signal);
      response = await invoke({
        path,
        method: request.method,
        ...(body === undefined
          ? {}
          : { body: streamChunkedBytes(body, requestScope.signal, traffic) }),
        accept: request.headers.get("accept"),
        contentType: request.headers.get("content-type"),
      }, requestScope.signal);
    } catch {
      parentSignal.removeEventListener("abort", onParentAbort);
      releaseAbortSignal(requestScope.signal);
      if (parentSignal.aborted) throw parentSignal.reason;
      throw new TypeError("plugin_fetch_unavailable");
    }
    if (response.body === null) {
      parentSignal.removeEventListener("abort", onParentAbort);
      releaseAbortSignal(requestScope.signal);
      return new Response(null, { status: response.status, headers: response.headers });
    }
    const remoteBody = response.body;
    const iterator = remoteBody[Symbol.asyncIterator]();
    let received = 0;
    let streamClosed = false;
    const closeStream = async (abortRemote: boolean): Promise<void> => {
      if (streamClosed) return;
      streamClosed = true;
      parentSignal.removeEventListener("abort", onParentAbort);
      requestScope.signal.removeEventListener("abort", onRequestAbort);
      if (abortRemote && !requestScope.signal.aborted) {
        requestScope.abort("component_fetch_cancelled");
      }
      try {
        await iterator.return?.().catch(() => {});
      } finally {
        releaseAbortSignal(requestScope.signal);
      }
    };
    const onRequestAbort = () => {
      void closeStream(true);
    };
    if (requestScope.signal.aborted) {
      void closeStream(true);
    } else {
      requestScope.signal.addEventListener("abort", onRequestAbort, { once: true });
    }
    const stream = new ReadableStream<Uint8Array>({
      async pull(controller) {
        // Keep remoteBody reachable while the iterator is active so actor-runtime's
        // FinalizationRegistry does not release the stream channel mid-transfer.
        void remoteBody;
        if (requestScope.signal.aborted) {
          await closeStream(true);
          controller.error(requestScope.signal.reason);
          return;
        }
        try {
          await traffic.consume(1, requestScope.signal);
          const next = await iterator.next();
          requestScope.signal.throwIfAborted();
          if (next.done) {
            await closeStream(false);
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
          await closeStream(true);
          controller.error(error);
        }
      },
      async cancel() {
        await closeStream(true);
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
      try {
        await traffic.consume(2, signal);
      } catch (error) {
        await response.body?.cancel().catch(() => {});
        throw error;
      }
      if (!response.body) {
        return { status: response.status, headers: responseHeaders, body: null };
      }
      const reader = response.body.getReader();
      let released = false;
      const releaseResponse = () => {
        if (released) return;
        released = true;
        signal.removeEventListener("abort", onAbort);
        active--;
        void reader.cancel().catch(() => {});
        if (callerSignal) releaseAbortSignal(callerSignal);
      };
      const onAbort = () => releaseResponse();
      signal.addEventListener("abort", onAbort, { once: true });
      streaming = true;
      if (signal.aborted) {
        releaseResponse();
        throw signal.reason;
      }
      const bodyStream = coalesceReadableStream(reader, {
        maxBytes: limit,
        signal,
        traffic,
        onFinally: releaseResponse,
      });
      return { status: response.status, headers: responseHeaders, body: bodyStream };
    } finally {
      if (!streaming) {
        active--;
        if (callerSignal) releaseAbortSignal(callerSignal);
      }
    }
  };
}
