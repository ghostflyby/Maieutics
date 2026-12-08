/** The extension owns this loopback-only, one-use capability endpoint; renderer messaging is bootstrap only. */
import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http";
import type { Socket } from "node:net";
import { randomBytes, randomUUID, timingSafeEqual } from "node:crypto";
// @deno-types="@types/ws"
import { type WebSocket as ServerWebSocket, WebSocketServer } from "ws";
import { waitForStartup } from "./startupWait.ts";

interface Lease {
  readonly token: Uint8Array;
  readonly signal: AbortSignal;
  readonly accept: (socket: WebSocket) => void;
  readonly abort: () => void;
  socket?: ServerWebSocket;
  used: boolean;
}
interface UploadLease {
  readonly token: Uint8Array;
  readonly signal: AbortSignal;
  readonly maxBytes: number;
  readonly handle: (stream: ReadableStream<Uint8Array>, signal: AbortSignal) => Promise<unknown>;
  readonly abort: () => void;
  timer: ReturnType<typeof setTimeout> | undefined;
  cancel: (() => void) | undefined;
  used: boolean;
}
export interface FormActorGatewayOptions {
  /** Resolve the listening loopback base through VS Code's remote port forwarding API. */
  externalUri?(url: string): Promise<string>;
  /** Maximum number of concurrent in-flight binary HTTP uploads. */
  maxConcurrentUploads?: number;
  log(message: string): void;
}

const defaultMaxConcurrentUploads = 8;

/** Starts lazily, grants no ambient authority, and joins every listener/socket on disposal. */
export class FormActorGateway {
  readonly #leases = new Map<string, Lease>();
  readonly #uploads = new Map<string, UploadLease>();
  readonly #inFlightUploads = new Set<Promise<void>>();
  readonly #sockets = new Set<Socket>();
  readonly #lifetime = new AbortController();
  readonly #failures: unknown[] = [];
  readonly #maxConcurrentUploads: number;
  #server: Server | undefined;
  #websockets: WebSocketServer | undefined;
  #starting: Promise<string> | undefined;
  #closing: Promise<void> | undefined;
  #stopping: Promise<void> | undefined;
  #closed = false;

  constructor(private readonly options: FormActorGatewayOptions) {
    this.#maxConcurrentUploads = options.maxConcurrentUploads ?? defaultMaxConcurrentUploads;
  }

  /** Resolve the host-owned connection origins before the embedding document fixes its CSP. */
  async connectionSource(signal: AbortSignal): Promise<string> {
    const endpoint = new URL(await this.base(signal));
    const httpOrigin = endpoint.origin;
    endpoint.protocol = endpoint.protocol === "https:" ? "wss:" : "ws:";
    return `${endpoint.origin} ${httpOrigin}`;
  }

  /** Offer one authenticated streaming HTTP POST upload endpoint; abort revokes the URL and cancels in-flight transfer. */
  async offerUpload(
    signal: AbortSignal,
    maxBytes: number,
    handle: (stream: ReadableStream<Uint8Array>, signal: AbortSignal) => Promise<unknown>,
    leaseTimeoutMs = 30_000,
  ): Promise<string> {
    signal.throwIfAborted();
    this.#lifetime.signal.throwIfAborted();
    const joined = AbortSignal.any([signal, this.#lifetime.signal]);
    const base = await this.base(joined);
    joined.throwIfAborted();
    if (this.#leases.size + this.#uploads.size >= 128) {
      throw new Error("Form Actor endpoint admission exceeded");
    }
    const id = randomUUID(), token = randomBytes(32);
    const lease: UploadLease = {
      token,
      signal: joined,
      maxBytes,
      handle,
      used: false,
      timer: undefined,
      cancel: undefined,
      abort: () => {
        if (this.#uploads.get(id) !== lease) return;
        this.#uploads.delete(id);
        if (lease.timer !== undefined) {
          clearTimeout(lease.timer);
          lease.timer = undefined;
        }
        joined.removeEventListener("abort", lease.abort);
        lease.cancel?.();
      },
    };
    this.#uploads.set(id, lease);
    joined.addEventListener("abort", lease.abort, { once: true });
    if (leaseTimeoutMs > 0) {
      lease.timer = setTimeout(() => {
        lease.timer = undefined;
        if (!lease.used) lease.abort();
      }, leaseTimeoutMs);
    }
    const endpoint = new URL(base);
    endpoint.pathname = `${endpoint.pathname.replace(/\/$/, "")}/upload/${id}`;
    endpoint.searchParams.set("uploadToken", token.toString("hex"));
    return endpoint.href;
  }

  /** Offer one authenticated connection; abort revokes the URL and terminates its accepted socket. */
  async listen(signal: AbortSignal, accept: (socket: WebSocket) => void): Promise<string> {
    signal.throwIfAborted();
    this.#lifetime.signal.throwIfAborted();
    const joined = AbortSignal.any([signal, this.#lifetime.signal]);
    const base = await this.base(joined);
    joined.throwIfAborted();
    if (this.#leases.size + this.#uploads.size >= 128) {
      throw new Error("Form Actor endpoint admission exceeded");
    }
    const id = randomUUID(), token = randomBytes(32);
    const lease: Lease = {
      token,
      signal: joined,
      accept,
      used: false,
      abort: () => {
        if (this.#leases.get(id) !== lease) return;
        this.#leases.delete(id);
        joined.removeEventListener("abort", lease.abort);
        lease.socket?.terminate();
      },
    };
    this.#leases.set(id, lease);
    joined.addEventListener("abort", lease.abort, { once: true });
    const endpoint = new URL(base);
    endpoint.protocol = endpoint.protocol === "https:" ? "wss:" : "ws:";
    endpoint.pathname = `${endpoint.pathname.replace(/\/$/, "")}/actor/${id}`;
    endpoint.searchParams.set("actorToken", token.toString("hex"));
    return endpoint.href;
  }

  private async base(signal: AbortSignal): Promise<string> {
    signal.throwIfAborted();
    this.#lifetime.signal.throwIfAborted();
    this.#starting ??= this.#start().catch(async (error) => {
      this.#closed = true;
      try {
        await this.#stopResources();
      } catch (cleanup) {
        throw new AggregateError([error, cleanup], "Actor gateway startup cleanup failed", {
          cause: error,
        });
      }
      throw error;
    });
    return await waitForStartup(this.#starting, AbortSignal.any([signal, this.#lifetime.signal]));
  }

  dispose(): Promise<void> {
    this.#closing ??= this.#dispose();
    return this.#closing;
  }

  async #start(): Promise<string> {
    const server = createServer(
      { maxHeaderSize: 8192, requestTimeout: 0, headersTimeout: 5000 },
      (request, response) => {
        this.#routeHttpRequest(request, response);
      },
    );
    const websocket = new WebSocketServer({
      noServer: true,
      clientTracking: false,
      perMessageDeflate: false,
      maxPayload: 1024 * 1024,
    });
    this.#server = server;
    this.#websockets = websocket;
    server.maxConnections = 256;
    server.on("connection", (socket) => {
      this.#sockets.add(socket);
      // Includes connections that never finish their HTTP upgrade.
      socket.setTimeout(5000, () => socket.destroy());
      socket.on("error", () => socket.destroy());
      socket.once("close", () => this.#sockets.delete(socket));
    });
    server.on("clientError", (_error, socket) => socket.destroy());
    server.on("upgrade", (request, socket, head) => {
      let path = "", credential = "";
      try {
        const url = new URL(request.url ?? "", "http://127.0.0.1");
        path = url.pathname;
        credential = url.searchParams.get("actorToken") ?? "";
      } catch { /* Invalid requests receive the same denial as unknown capabilities. */ }
      // Port-forwarding adapters may preserve a routing prefix before the capability suffix.
      const match = /\/actor\/([a-f\d-]{36})$/.exec(path);
      const lease = match ? this.#leases.get(match[1]) : undefined;
      const provided = /^[a-f\d]{64}$/.test(credential)
        ? Buffer.from(credential, "hex")
        : undefined;
      if (
        this.#closed || !lease || lease.used || lease.signal.aborted || !provided ||
        provided.length !== lease.token.length || !timingSafeEqual(provided, lease.token)
      ) {
        socket.end("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
        return;
      }
      // Consume before entering ws callbacks so a simultaneous second upgrade cannot reuse it.
      lease.used = true;
      try {
        websocket.handleUpgrade(request, socket, head, (peer) => {
          if (lease.signal.aborted || this.#closed) {
            peer.terminate();
            return;
          }
          lease.socket = peer;
          peer.binaryType = "arraybuffer";
          if ("setTimeout" in socket && typeof socket.setTimeout === "function") {
            socket.setTimeout(0);
          }
          peer.on("error", () => peer.terminate());
          peer.once("close", () => {
            if (match && this.#leases.get(match[1]) === lease) this.#leases.delete(match[1]);
            lease.signal.removeEventListener("abort", lease.abort);
          });
          try {
            lease.accept(peer as unknown as WebSocket);
          } catch (error) {
            this.#record(error, "Form Actor binary peer admission failed.");
            peer.terminate();
          }
        });
      } catch {
        lease.abort();
        socket.destroy();
      }
    });
    let binding = true;
    server.on("error", (error) => {
      // The startup listener owns bind failures; keep this listener installed
      // across the listening callback and its asynchronous continuation.
      if (binding) return;
      this.#record(error, "Form Actor binary listener failed.");
      this.#closed = true;
      this.#lifetime.abort(new Error("Actor gateway listener failed"));
      // Keep cleanup failure observable through the retained stopping task and dispose().
      void this.#stopResources().catch(() => {});
    });
    const address = await new Promise<string>((resolve, reject) => {
      const failed = (error: Error) => {
        binding = false;
        reject(error);
      };
      server.once("error", failed);
      server.listen(0, "127.0.0.1", () => {
        binding = false;
        server.removeListener("error", failed);
        const address = server.address();
        if (!address || typeof address === "string") {
          reject(new Error("Missing Actor gateway address"));
        } else resolve(`http://127.0.0.1:${address.port}/`);
      });
    });
    this.#lifetime.signal.throwIfAborted();
    const external = this.options.externalUri
      ? this.options.externalUri(address)
      : Promise.resolve(address);
    const resolved = new URL(await waitForStartup(external, this.#lifetime.signal));
    if (
      !["http:", "https:"].includes(resolved.protocol) || resolved.username || resolved.password ||
      resolved.hash
    ) {
      throw new Error("Invalid external Actor gateway address");
    }
    return resolved.href;
  }

  async #dispose(): Promise<void> {
    this.#closed = true;
    this.#lifetime.abort(new Error("Actor gateway disposed"));
    for (const lease of this.#leases.values()) lease.abort();
    for (const upload of this.#uploads.values()) upload.abort();
    await this.#starting?.catch(() => {});
    await this.#stopResources();
  }

  #routeHttpRequest(request: IncomingMessage, response: ServerResponse): void {
    let path = "", credential = "";
    try {
      const url = new URL(request.url ?? "", "http://127.0.0.1");
      path = url.pathname;
      credential = url.searchParams.get("uploadToken") ?? "";
    } catch { /* Invalid requests receive the same denial as unknown capabilities. */ }
    const match = /\/upload\/([a-f\d-]{36})$/.exec(path);
    if (!match) {
      response.writeHead(404, { "Cache-Control": "no-store", "Connection": "close" });
      response.end();
      return;
    }
    const id = match[1];
    const lease = this.#uploads.get(id);
    const provided = /^[a-f\d]{64}$/.test(credential) ? Buffer.from(credential, "hex") : undefined;
    if (
      this.#closed || !lease || lease.used || lease.signal.aborted || !provided ||
      provided.length !== lease.token.length || !timingSafeEqual(provided, lease.token)
    ) {
      response.writeHead(403, { "Cache-Control": "no-store", "Connection": "close" });
      response.end();
      return;
    }
    if (request.method === "OPTIONS") {
      const headers: Record<string, string> = {
        "Access-Control-Allow-Origin": "*",
        "Access-Control-Allow-Methods": "POST, OPTIONS",
        "Access-Control-Allow-Headers": "Content-Type",
        "Access-Control-Max-Age": "0",
        "Cache-Control": "no-store",
        "Connection": "close",
      };
      if (request.headers["access-control-request-private-network"] === "true") {
        headers["Access-Control-Allow-Private-Network"] = "true";
      }
      response.writeHead(204, headers);
      response.end();
      return;
    }
    if (request.method !== "POST") {
      response.writeHead(405, {
        "Allow": "POST, OPTIONS",
        "Cache-Control": "no-store",
        "Connection": "close",
      });
      response.end();
      return;
    }
    // Consume before streaming the body so a simultaneous second POST cannot reuse it.
    if (this.#inFlightUploads.size >= this.#maxConcurrentUploads) {
      request.pause();
      this.#writeUploadJson(
        response,
        503,
        {
          code: "upload_capacity_exceeded",
          message: "Too many concurrent uploads in progress. Try again shortly.",
        },
        () => request.socket.destroy(),
      );
      return;
    }
    lease.used = true;
    if (lease.timer !== undefined) {
      clearTimeout(lease.timer);
      lease.timer = undefined;
    }
    const task = this.#handleUpload(id, lease, request, response)
      .catch((error) => {
        this.#record(error, "Attachment binary upload failed.");
        response.destroy();
      })
      .finally(() => this.#inFlightUploads.delete(task));
    this.#inFlightUploads.add(task);
  }

  async #handleUpload(
    id: string,
    lease: UploadLease,
    request: IncomingMessage,
    response: ServerResponse,
  ): Promise<void> {
    const requestAbort = new AbortController();
    const uploadSignal = AbortSignal.any([lease.signal, requestAbort.signal]);
    const onDisconnect = () => {
      if (!response.writableEnded) requestAbort.abort(new Error("Upload disconnected"));
    };
    const onError = (error: Error) => {
      requestAbort.abort(error);
    };
    lease.cancel = () => {
      requestAbort.abort(lease.signal.reason ?? new Error("Upload cancelled"));
      request.destroy();
      response.destroy();
    };
    request.on("error", onError);
    request.on("aborted", onDisconnect);
    response.on("error", onError);
    response.on("close", onDisconnect);
    request.socket.setTimeout(30_000);
    let body: BoundedBodyStream | undefined;
    try {
      const limitMessage = lease.maxBytes % (1024 * 1024) === 0
        ? `File exceeds ${lease.maxBytes / (1024 * 1024)} MiB.`
        : `File exceeds ${lease.maxBytes} bytes.`;
      const declaredLength = Number(request.headers["content-length"]);
      if (Number.isFinite(declaredLength) && declaredLength > lease.maxBytes) {
        request.pause();
        this.#writeUploadJson(
          response,
          413,
          { code: "payload_too_large", message: limitMessage },
          () => request.socket.destroy(),
        );
        return;
      }
      body = createBoundedBodyStream(request, lease.maxBytes, limitMessage, uploadSignal);
      let result: unknown;
      try {
        result = await lease.handle(body.stream, uploadSignal);
      } catch (error) {
        if (body.tooLarge()) {
          this.#writeUploadJson(
            response,
            413,
            { code: "payload_too_large", message: limitMessage },
            () => request.socket.destroy(),
          );
          return;
        }
        if (uploadSignal.aborted || this.#closed || response.destroyed) return;
        const status = typeof (error as { status?: unknown })?.status === "number" &&
            (error as { status: number }).status >= 400 &&
            (error as { status: number }).status < 600
          ? (error as { status: number }).status
          : 500;
        const code = typeof (error as { code?: unknown })?.code === "string"
          ? (error as { code: string }).code
          : "upload_failed";
        const message = error instanceof Error ? error.message : "Attachment upload failed.";
        this.#writeUploadJson(
          response,
          status,
          { code, message },
          request.readableEnded ? undefined : () => request.socket.destroy(),
        );
        return;
      }
      if (body.tooLarge()) {
        this.#writeUploadJson(
          response,
          413,
          { code: "payload_too_large", message: limitMessage },
          () => request.socket.destroy(),
        );
        return;
      }
      if (uploadSignal.aborted || this.#closed || response.destroyed) return;
      this.#writeUploadJson(
        response,
        200,
        result,
        request.readableEnded ? undefined : () => request.socket.destroy(),
      );
    } finally {
      if (body && !request.readableEnded) {
        // The kernel can answer while fetch is still reading the request body.
        requestAbort.abort(new Error("Upload forwarding ended before the request body"));
      }
      request.off("error", onError);
      request.off("aborted", onDisconnect);
      response.off("error", onError);
      response.off("close", onDisconnect);
      lease.cancel = undefined;
      if (this.#uploads.get(id) === lease) this.#uploads.delete(id);
      lease.signal.removeEventListener("abort", lease.abort);
    }
  }

  #writeUploadJson(
    response: ServerResponse,
    status: number,
    payload: unknown,
    done?: () => void,
  ): void {
    if (response.destroyed || response.writableEnded) return;
    const body = Buffer.from(JSON.stringify(payload), "utf8");
    response.writeHead(status, {
      "Access-Control-Allow-Origin": "*",
      "Content-Type": "application/json; charset=utf-8",
      "Content-Length": String(body.byteLength),
      "Cache-Control": "no-store",
      "Connection": "close",
    });
    response.end(body, done);
  }

  #stopResources(): Promise<void> {
    this.#stopping ??= this.#stopResourcesAsync();
    return this.#stopping;
  }

  async #stopResourcesAsync(): Promise<void> {
    for (const socket of this.#sockets) socket.destroy();
    if (this.#inFlightUploads.size) {
      await Promise.allSettled(this.#inFlightUploads);
    }
    const errors = this.#failures;
    if (this.#websockets) {
      const websocket = this.#websockets;
      await new Promise<void>((resolve) =>
        websocket.close((error) => {
          if (error) errors.push(error);
          resolve();
        })
      );
    }
    if (this.#server?.listening) {
      const server = this.#server;
      await new Promise<void>((resolve) =>
        server.close((error) => {
          if (error) errors.push(error);
          resolve();
        })
      );
    }
    this.#sockets.clear();
    if (errors.length) throw new AggregateError(errors, "Actor gateway cleanup failed");
  }

  #record(error: unknown, message: string): void {
    if (this.#failures.length < 128) this.#failures.push(error);
    try {
      this.options.log(message);
    } catch (error) {
      if (this.#failures.length < 128) this.#failures.push(error);
    }
  }
}

interface BoundedBodyStream {
  readonly stream: ReadableStream<Uint8Array>;
  readonly tooLarge: () => boolean;
}

function createBoundedBodyStream(
  request: IncomingMessage,
  maxBytes: number,
  limitMessage: string,
  signal: AbortSignal,
): BoundedBodyStream {
  let total = 0;
  let oversized = false;
  let settled = false;
  let controller: ReadableStreamDefaultController<Uint8Array> | undefined;

  const cleanup = () => {
    request.off("data", onData);
    request.off("end", onEnd);
    request.off("error", onStop);
    request.off("aborted", onStop);
    request.off("close", onClose);
    signal.removeEventListener("abort", onAbort);
  };

  const fail = (error: unknown) => {
    if (settled) return;
    settled = true;
    cleanup();
    request.pause();
    controller?.error(error);
  };

  const onData = (chunk: Buffer | string) => {
    if (settled || !controller) return;
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    if (total + buffer.byteLength > maxBytes) {
      oversized = true;
      fail(
        Object.assign(new Error(limitMessage), {
          status: 413,
          code: "payload_too_large",
        }),
      );
      return;
    }
    total += buffer.byteLength;
    controller.enqueue(new Uint8Array(buffer.buffer, buffer.byteOffset, buffer.byteLength));
    if ((controller.desiredSize ?? 0) <= 0) request.pause();
  };

  const onEnd = () => {
    if (settled) return;
    settled = true;
    cleanup();
    controller?.close();
  };

  const onStop = () => fail(new Error("Upload stream interrupted"));
  const onClose = () => {
    if (!request.complete) fail(new Error("Upload stream closed early"));
  };
  const onAbort = () => fail(signal.reason ?? new Error("Upload cancelled"));

  // Pause until the downstream consumer pulls so TCP backpressure avoids full-body buffering.
  request.pause();
  request.on("data", onData);
  request.on("end", onEnd);
  request.on("error", onStop);
  request.on("aborted", onStop);
  request.on("close", onClose);
  signal.addEventListener("abort", onAbort, { once: true });

  const stream = new ReadableStream<Uint8Array>(
    {
      start(c) {
        controller = c;
        if (signal.aborted) {
          onAbort();
        } else if (request.readableEnded) {
          onEnd();
        }
      },
      pull() {
        if (!settled) request.resume();
      },
      cancel() {
        if (settled) return;
        settled = true;
        cleanup();
        request.pause();
      },
    },
    { highWaterMark: 1 },
  );

  return { stream, tooLarge: () => oversized };
}
