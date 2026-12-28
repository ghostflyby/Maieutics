import type { ViewFrame } from "../maieutics-frontend/frontendConversation.ts";
import type {
  EventFrame,
  TerminalFrame,
  TerminalInfo,
} from "../maieutics-frontend/frontendProtocol.ts";
import {
  PresentationError,
  readRenderDiagnostics,
  type RenderDiagnostic,
} from "../maieutics-output-client/renderProtocol.ts";
import { readRenderedMarkdown, RenderStyles } from "../maieutics-output-client/renderProtocol.ts";
import type {
  RenderedMarkdown,
  TemplateContext,
  VueRequest,
} from "../maieutics-output-client/bridge.ts";
import { openCommSocket } from "../maieutics-output-client/commTransport.ts";
import {
  connectRelayedPluginActor,
  type PluginActorRelayOptions,
  type RelayedPluginActorClient,
} from "../maieutics-output-client/pluginActorRelay.ts";
import { type BrowserMessage, defaultLocalizer, formatMessage } from "./localize.ts";

/** Typed boundary errors never contain credentials or complete request URLs. */
export class BrowserError extends PresentationError {
  constructor(
    code: string,
    readonly displayMessage: BrowserMessage,
    status = 0,
    diagnostics?: RenderDiagnostic[],
  ) {
    super(code, status, formatMessage(defaultLocalizer, displayMessage), diagnostics);
    this.name = "BrowserError";
  }
}

/** One authorized local process; its credential is private to this transport. */
export class BrowserConnection {
  readonly #styles = new RenderStyles();
  constructor(readonly origin: string, private readonly token: string) {
    if (!/^http:\/\/127\.0\.0\.1:\d+$/.test(origin) || !/^[a-f0-9]{64}$/.test(token)) {
      throw new BrowserError("authorization", { key: "invalidLocalCredential" });
    }
  }
  static async authorize(
    origin: string,
    grant: string,
    signal: AbortSignal,
  ): Promise<BrowserConnection> {
    const response = await fetch(new URL("/ui/bootstrap", origin), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ version: 1, grant }),
      signal: AbortSignal.any([signal, AbortSignal.timeout(15_000)]),
      credentials: "omit",
      redirect: "error",
      cache: "no-store",
    });
    if (!response.ok) {
      await response.body?.cancel();
      throw new BrowserError(
        "authorization",
        { key: "authorizationExpired" },
        response.status,
      );
    }
    return BrowserConnection.fromDiscovery(await boundedJson(response, 64_000, signal), origin);
  }
  static fromDiscovery(value: unknown, origin: string): BrowserConnection {
    const file = value as { version?: number; url?: string; token?: string } | null;
    if (file?.version !== 1 || file.url !== origin || typeof file.token !== "string") {
      throw new BrowserError("authorization", { key: "discoveryWrongKernel" });
    }
    return new BrowserConnection(origin, file.token);
  }
  async request<T>(path: string, signal: AbortSignal, method = "GET", value?: unknown): Promise<T> {
    const response = await this.fetch(
      path,
      signal,
      method,
      value === undefined ? undefined : JSON.stringify(value),
      "application/json",
    );
    if (response.status === 204) return undefined as T;
    return await boundedJson<T>(response, 8 * 1024 * 1024, signal);
  }
  /** The browser uses the same versioned compiler contract and validator as the editor. */
  async renderMarkdown(
    documentId: string,
    source: string,
    signal: AbortSignal,
    template?: TemplateContext,
    vue?: VueRequest,
    assistant = false,
    progressive?: { compileOnly: boolean },
    replyId?: string,
    attribution?: {
      readonly sessionId?: string;
      readonly interactionId?: string;
      readonly messageId?: string;
      readonly theme?: string;
    },
  ): Promise<RenderedMarkdown> {
    const endpoint = assistant ? "assistant" : vue ? "vue" : template ? "template" : "markdown";
    const body = await this.request(`/v1/render/${endpoint}`, signal, "POST", {
      version: 1,
      externalStyles: true,
      documentId,
      source,
      ...(template ? { template } : {}),
      ...(vue ? { vue } : {}),
      ...(progressive ? { progressive: true, compileOnly: progressive.compileOnly } : {}),
      ...(replyId ? { replyId } : {}),
      ...(attribution?.sessionId ? { sessionId: attribution.sessionId } : {}),
      ...(attribution?.interactionId ? { interactionId: attribution.interactionId } : {}),
      ...(attribution?.messageId ? { messageId: attribution.messageId } : {}),
      ...(attribution?.theme ? { theme: attribution.theme } : {}),
    });
    return readRenderedMarkdown(
      await this.#styles.expand(body, (path, token) => this.request(path, token), signal),
      documentId,
      source,
      {
        vue: vue !== undefined,
        assistant,
        progressive: progressive !== undefined,
      },
      () => new BrowserError("protocol_error", { key: "invalidCompilerResponse" }),
    );
  }
  async fetch(
    path: string,
    signal: AbortSignal,
    method = "GET",
    body?: BodyInit,
    contentType?: string,
  ): Promise<Response> {
    if (!path.startsWith("/v1/") || path.startsWith("//")) {
      throw new BrowserError("protocol_error", { key: "invalidApiPath" });
    }
    const url = new URL(path, this.origin);
    if (!url.pathname.startsWith("/v1/") || url.origin !== this.origin) {
      throw new BrowserError("protocol_error", { key: "apiPathOutOfBounds" });
    }
    const headers = new Headers({ Authorization: `Bearer ${this.token}` });
    if (contentType) headers.set("Content-Type", contentType);
    const response = await fetch(url, {
      method,
      headers,
      body,
      signal: AbortSignal.any([signal, AbortSignal.timeout(30_000)]),
      redirect: "error",
      credentials: "omit",
      cache: "no-store",
    });
    if (!response.ok) {
      const text = new TextDecoder().decode(await boundedBytes(response, 64_000, signal));
      let detail: { code?: string; message?: string; diagnostics?: unknown } = {};
      try {
        detail = JSON.parse(text);
      } catch { /* The typed status is still useful. */ }
      let diagnostics: RenderDiagnostic[] | undefined;
      try {
        diagnostics = readRenderDiagnostics(detail?.diagnostics);
      } catch {
        throw new BrowserError(
          "protocol_error",
          { key: "invalidDiagnosticResponse" },
          response.status,
        );
      }
      throw new BrowserError(
        detail?.code ?? "request_failed",
        typeof detail?.message === "string"
          ? detail.message
          : { key: "requestFailedWithStatus", args: [response.status] },
        response.status,
        diagnostics,
      );
    }
    return response;
  }
  /** Opens a long-lived authenticated `/v1/` stream (such as SSE page leases) without a 30s request cap. */
  async stream(path: string, signal: AbortSignal): Promise<Response> {
    if (!path.startsWith("/v1/") || path.startsWith("//")) {
      throw new BrowserError("protocol_error", { key: "invalidApiPath" });
    }
    const url = new URL(path, this.origin);
    if (!url.pathname.startsWith("/v1/") || url.origin !== this.origin) {
      throw new BrowserError("protocol_error", { key: "apiPathOutOfBounds" });
    }
    return await fetch(url, {
      method: "GET",
      headers: new Headers({
        Authorization: `Bearer ${this.token}`,
        Accept: "text/event-stream",
      }),
      signal,
      redirect: "error",
      credentials: "omit",
      cache: "no-store",
    });
  }
  /** A bounded binary duplex comm channel; no IDE capability announcement. */
  commSocket(sessionId: string, signal: AbortSignal) {
    const url = new URL(`/v1/agent/sessions/${encodeURIComponent(sessionId)}/comms`, this.origin);
    url.protocol = "ws:";
    url.searchParams.set("sinceSeq", "0");
    url.searchParams.set("token", this.token);
    return openCommSocket(url.href, signal, (code, message) => new BrowserError(code, message));
  }
  /** Opens a Kestrel-relayed binary Actor WebSocket channel to an approved plugin worker export. */
  pluginActorSocket<T extends Record<string, (...args: never[]) => unknown>>(
    pluginId: string,
    endpointName: string,
    actorName: string,
    signal: AbortSignal,
    options: Omit<PluginActorRelayOptions, "signal"> & {
      readonly sessionId?: string;
      readonly workspaceRoot?: string;
    } = {},
  ): Promise<RelayedPluginActorClient<T>> {
    const url = new URL(
      `/v1/plugins/${encodeURIComponent(pluginId)}/actors/${encodeURIComponent(endpointName)}/ws`,
      this.origin,
    );
    url.protocol = "ws:";
    url.searchParams.set("token", this.token);
    if (options.sessionId) url.searchParams.set("sessionId", options.sessionId);
    if (options.workspaceRoot) url.searchParams.set("workspaceRoot", options.workspaceRoot);
    return connectRelayedPluginActor<T>(new WebSocket(url), actorName, { ...options, signal });
  }
  /** The session-owned terminal plane: a bounded list plus one half-duplex screen
   * socket. Input and interrupt stay on POST routes, so the socket never carries
   * application frames. */
  async terminals(sessionId: string, signal: AbortSignal): Promise<readonly TerminalInfo[]> {
    const body = await this.request<{ terminals: TerminalInfo[] }>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals`,
      signal,
    );
    return body.terminals;
  }
  terminalFrames(
    sessionId: string,
    terminalId: string,
    signal: AbortSignal,
  ): AsyncGenerator<TerminalFrame> {
    const url = new URL(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/stream`,
      this.origin,
    );
    url.protocol = "ws:";
    url.searchParams.set("token", this.token);
    return socketFrames<TerminalFrame>(url, signal);
  }
  async terminalInput(
    sessionId: string,
    terminalId: string,
    text: string,
    signal: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.request<TerminalFrame>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/input`,
      signal,
      "POST",
      { text },
    );
  }
  async terminalInterrupt(
    sessionId: string,
    terminalId: string,
    signal: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.request<TerminalFrame>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/interrupt`,
      signal,
      "POST",
    );
  }

  /** Resizes one terminal's pseudo-terminal and emulator, answering the new
   * bounded full redraw. The viewer never owns the terminal's lifetime. */
  async terminalResize(
    sessionId: string,
    terminalId: string,
    columns: number,
    rows: number,
    signal: AbortSignal,
  ): Promise<TerminalFrame> {
    return await this.request<TerminalFrame>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/terminals/${
        encodeURIComponent(terminalId)
      }/resize`,
      signal,
      "POST",
      { columns, rows },
    );
  }
  /** Separate bounded half-duplex channels; browsers never announce IDE capabilities. */
  frames<T extends ViewFrame | EventFrame>(
    sessionId: string,
    channel: "view/events" | "events",
    signal: AbortSignal,
    resumeRunId?: string,
  ): AsyncGenerator<T> {
    const url = new URL(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/${channel}`,
      this.origin,
    );
    url.protocol = "ws:";
    url.searchParams.set("token", this.token);
    if (channel === "events") {
      url.searchParams.set("inputRequests", "1");
      url.searchParams.set("media", "text,image");
      if (resumeRunId) url.searchParams.set("resumeRunId", resumeRunId);
    }
    return socketFrames<T>(url, signal);
  }
}

/** Parse a bounded JSON response and retain typed protocol failures at every entry point. */
export async function boundedJson<T>(
  response: Response,
  maximum: number,
  signal: AbortSignal,
): Promise<T> {
  const bytes = await boundedBytes(response, maximum, signal);
  try {
    return JSON.parse(new TextDecoder().decode(bytes)) as T;
  } catch {
    throw new BrowserError("protocol_error", { key: "invalidKernelJson" });
  }
}

/** Bounded, owned byte reads also apply to binary objects; no binary-to-JSON detour. */
export async function boundedBytes(
  response: Response,
  maximum: number,
  signal: AbortSignal,
): Promise<Uint8Array<ArrayBuffer>> {
  const reader = response.body?.getReader();
  if (!reader) return new Uint8Array();
  const chunks: Uint8Array[] = [];
  let length = 0;
  const abort = () => {
    void reader.cancel().catch(() => {});
  };
  signal.addEventListener("abort", abort, { once: true });
  try {
    while (true) {
      signal.throwIfAborted();
      const next = await reader.read();
      if (next.done) break;
      length += next.value.byteLength;
      if (length > maximum) throw new BrowserError("capacity", { key: "responseTooLarge" });
      chunks.push(next.value);
    }
    signal.throwIfAborted();
    const bytes = new Uint8Array(length);
    let offset = 0;
    for (const chunk of chunks) {
      bytes.set(chunk, offset);
      offset += chunk.length;
    }
    return bytes;
  } finally {
    signal.removeEventListener("abort", abort);
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}

async function* socketFrames<T>(url: URL, signal: AbortSignal): AsyncGenerator<T> {
  signal.throwIfAborted();
  const socket = new WebSocket(url);
  const queue: T[] = [];
  let wake: (() => void) | undefined;
  let failure: unknown;
  const stop = (error: unknown) => {
    failure ??= error;
    wake?.();
  };
  const abort = () => {
    stop(signal.reason);
    socket.close();
  };
  signal.addEventListener("abort", abort, { once: true });
  const timeout = setTimeout(() => {
    stop(new BrowserError("unreachable", { key: "connectionTimedOut" }));
    socket.close();
  }, 15_000);
  socket.onerror = () => stop(new BrowserError("disconnected", { key: "kernelDisconnected" }));
  socket.onclose = () => stop(new BrowserError("disconnected", { key: "reconnectToCheckState" }));
  socket.onmessage = (event) => {
    if (failure) return;
    // Any decoded frame proves the handshake completed; later frames are the stream.
    clearTimeout(timeout);
    try {
      if (typeof event.data !== "string" || event.data.length > 2_000_000 || queue.length >= 256) {
        throw new BrowserError("stream_capacity", { key: "eventStreamCapacity" });
      }
      const frame = JSON.parse(event.data);
      if (frame?.type === (url.pathname.endsWith("/view/events") ? "view.snapshot" : "hello")) {
        clearTimeout(timeout);
      }
      queue.push(frame);
      wake?.();
    } catch (error) {
      stop(error);
      socket.close();
    }
  };
  try {
    while (true) {
      signal.throwIfAborted();
      if (failure) throw failure;
      if (queue.length) {
        const next = queue.shift();
        if (next !== undefined) yield next;
        continue;
      }
      await new Promise<void>((resolve) => wake = resolve);
      wake = undefined;
    }
  } finally {
    clearTimeout(timeout);
    signal.removeEventListener("abort", abort);
    socket.close();
  }
}
