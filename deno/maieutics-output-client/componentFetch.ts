/// <reference lib="dom" />
import type { ComponentFetchRequest, ComponentFetchResponse } from "./componentProtocol.ts";
import type { PluginFetch, PluginHttpClient } from "./types.d.ts";

const limit = 8 * 1024 * 1024;
const chunkLimit = 64 * 1024;

export function componentFetch(
  invoke: (request: ComponentFetchRequest, signal?: AbortSignal) => Promise<ComponentFetchResponse>,
  lifetime: AbortSignal,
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
      response = await invoke({
        path,
        method: request.method,
        ...(body === undefined ? {} : { body }),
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
    const iterator = response.body[Symbol.asyncIterator]();
    let received = 0;
    const stream = new ReadableStream<Uint8Array>({
      async pull(controller) {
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
        (body !== undefined && (!(body instanceof Uint8Array) || body.byteLength > limit))
      ) {
        throw new Error("invalid_component_request");
      }
      const headers = new Headers();
      for (const [name, value] of [["Accept", accept], ["Content-Type", contentType]] as const) {
        if (value === null || value === undefined) continue;
        if (typeof value !== "string" || value.length > 1024) throw new TypeError();
        headers.set(name, value);
      }
      const requestBody = body === undefined ? undefined : new Uint8Array(body);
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
          let size = 0;
          try {
            while (true) {
              signal.throwIfAborted();
              const { done, value } = await reader.read();
              if (done) break;
              if (!(value instanceof Uint8Array)) continue;
              size += value.byteLength;
              if (size > limit) throw new RangeError("plugin_body_limit");
              for (let offset = 0; offset < value.byteLength; offset += chunkLimit) {
                yield value.subarray(offset, Math.min(offset + chunkLimit, value.byteLength));
              }
            }
          } finally {
            active--;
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
