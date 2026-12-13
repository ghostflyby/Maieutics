/// <reference lib="dom" />
import type { PluginFetch, PluginHttpClient } from "./types.d.ts";

const limit = 8 * 1024 * 1024;

export function componentFetch(
  send: (message: unknown, port: MessagePort) => void,
  lifetime: AbortSignal,
): PluginFetch {
  return async (path, init = {}) => {
    const request = new Request("https://component.invalid/", init);
    const signal = AbortSignal.any([lifetime, request.signal]);
    signal.throwIfAborted();
    const body = request.body ? await request.arrayBuffer() : undefined;
    if (body && body.byteLength > limit) throw new RangeError("plugin_body_limit");
    signal.throwIfAborted();
    return await new Promise<Response>((resolve, reject) => {
      const { port1, port2 } = new MessageChannel();
      const abort = () => {
        port1.postMessage("abort");
        port1.close();
        reject(signal.reason);
      };
      signal.addEventListener("abort", abort, { once: true });
      port1.onmessage = ({ data }) => {
        if (data.done) {
          signal.removeEventListener("abort", abort);
          port1.close();
        } else if (data.status) {
          resolve(new Response(data.body, { status: data.status, headers: data.headers }));
        } else {
          reject(new TypeError("plugin_fetch_unavailable"));
        }
      };
      send({
        version: 1,
        type: "fetch",
        path,
        method: request.method,
        body,
        accept: request.headers.get("accept"),
        contentType: request.headers.get("content-type"),
      }, port2);
    });
  };
}

export function serveComponentFetch(http: PluginHttpClient | undefined, lifetime: AbortSignal) {
  let active = 0;
  return async (message: Record<string, unknown>, port: MessagePort) => {
    const controller = new AbortController();
    const signal = AbortSignal.any([lifetime, controller.signal]);
    port.onmessage = () => controller.abort();
    active++;
    try {
      const { path, method, body, accept, contentType } = message;
      if (
        !http || active > 4 || typeof path !== "string" || path.length > 8192 ||
        typeof method !== "string" || !/^(GET|HEAD|POST|PUT|PATCH|DELETE)$/.test(method) ||
        (body !== undefined && (!(body instanceof ArrayBuffer) || body.byteLength > limit))
      ) {
        throw new Error("invalid_component_request");
      }
      const headers = new Headers();
      for (const [name, value] of [["Accept", accept], ["Content-Type", contentType]] as const) {
        if (value === null) continue;
        if (typeof value !== "string" || value.length > 1024) throw new TypeError();
        headers.set(name, value);
      }
      const response = await http.fetch(path, { method, headers, body, signal });
      const type = response.headers.get("content-type");
      const metadata = { status: response.status, headers: type ? { "content-type": type } : {} };
      if (!response.body) {
        port.postMessage({ ...metadata, body: null });
        return;
      }
      let size = 0;
      const stream = new TransformStream<Uint8Array, Uint8Array>({
        transform(chunk, output) {
          size += chunk.length;
          if (size > limit) throw new RangeError("plugin_body_limit");
          output.enqueue(chunk);
        },
      });
      port.postMessage({ ...metadata, body: stream.readable }, [stream.readable]);
      await response.body.pipeTo(stream.writable, { signal });
    } catch {
      port.postMessage({ error: true });
    } finally {
      active--;
      port.postMessage({ done: true });
      port.close();
    }
  };
}
