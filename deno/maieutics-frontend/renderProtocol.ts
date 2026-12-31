/** Explicit, versioned data snapshot from a template rich display. */
export interface TemplateContext {
  version: 1;
  bindings: readonly {
    name: string;
    state: "pending" | "ready" | "failed" | "cancelled";
    value?: unknown;
    undefined?: boolean;
  }[];
  sourceSealed?: boolean;
}

export interface VueRequest {
  version: 1;
  format: "markdown" | "sfc";
}

/** Stateless SSR snapshots returned by the optional kernel presentation service. */
export interface RenderedMarkdown {
  version: 1;
  documentId: string;
  html: string;
  css: string;
  renderedSource?: string;
  diagnostics?: RenderDiagnostic[];
  vue?: { version: 1; code: string; scopeId: string; setupKey?: string; renderCode?: string };
}

/** Fixed rendering codes and one-based coordinates; no source snippets. */
export interface RenderDiagnostic {
  code: "unclosed_code_fence" | "component_compile_failed" | "math_invalid" | "math_limit";
  line: number;
  column: number;
}

/** Validates the bounded optional diagnostic extension on success and error responses. */
export function readRenderDiagnostics(value: unknown): RenderDiagnostic[] | undefined {
  if (value === undefined || value === null) return undefined;
  if (
    !Array.isArray(value) || value.length > 32 || value.some((item) =>
      !item ||
      !["unclosed_code_fence", "component_compile_failed", "math_invalid", "math_limit"].includes(
        item.code,
      ) ||
      !Number.isSafeInteger(item.line) || item.line < 1 || item.line > 200001 ||
      !Number.isSafeInteger(item.column) || item.column < 1 || item.column > 200001
    )
  ) throw new Error("invalid_render_diagnostics");
  return value.map(({ code, line, column }) => ({ code, line, column }));
}

/** Typed presentation errors shared by host transports and the rendering bridge. */
export class PresentationError extends Error {
  constructor(
    readonly code: string,
    readonly status: number,
    message: string,
    readonly diagnostics?: RenderDiagnostic[],
  ) {
    super(message);
    this.name = "PresentationError";
  }
}

/** One bounded snapshot validator for browser and editor transports. */
export function readRenderedMarkdown(
  body: unknown,
  documentId: string,
  source: string,
  options: { vue?: boolean; assistant?: boolean; progressive?: boolean } = {},
  failure: (message: string) => Error = (message) =>
    new PresentationError("protocol_error", 0, message),
): RenderedMarkdown {
  if (!body || typeof body !== "object") throw failure("The renderer returned no snapshot.");
  const result = body as Partial<RenderedMarkdown>;
  if (
    result.version !== 1 || result.documentId !== documentId || typeof result.html !== "string" ||
    result.html.length > 4_000_000 || typeof result.css !== "string" || result.css.length > 96_000
  ) throw failure("The renderer returned an invalid snapshot.");
  if (
    (options.vue || options.assistant && result.vue !== undefined) &&
    (result.vue?.version !== 1 || typeof result.vue.code !== "string" ||
      result.vue.code.length > 400_000 || result.vue.scopeId !== `data-v-${documentId}`)
  ) throw failure("Invalid Vue component snapshot.");
  if (
    options.progressive && result.vue &&
    (typeof result.vue.setupKey !== "string" || !/^[a-f\d]{64}$/.test(result.vue.setupKey) ||
      typeof result.vue.renderCode !== "string" || result.vue.renderCode.length > 400_000 ||
      typeof result.renderedSource !== "string" || !source.startsWith(result.renderedSource))
  ) throw failure("Invalid progressive component snapshot.");
  let diagnostics: RenderDiagnostic[] | undefined;
  try {
    diagnostics = readRenderDiagnostics(result.diagnostics);
  } catch {
    throw failure("Invalid rendering diagnostics.");
  }
  return {
    version: 1,
    documentId,
    html: result.html,
    css: result.css,
    ...(options.progressive && result.renderedSource !== undefined
      ? { renderedSource: result.renderedSource }
      : {}),
    ...(diagnostics === undefined ? {} : { diagnostics }),
    ...((options.vue || options.assistant) && result.vue ? { vue: result.vue } : {}),
  };
}

/** Per-transport stylesheet cache. Each waiting request can cancel independently. */
export class RenderStyles {
  #current?: { version: string; css: string };
  readonly #pending = new Map<string, {
    controller: AbortController;
    result: Promise<unknown>;
    users: number;
  }>();

  async expand(
    body: unknown,
    fetchStyles: (path: string, signal: AbortSignal) => Promise<unknown>,
    signal?: AbortSignal,
  ): Promise<unknown> {
    signal?.throwIfAborted();
    if (!body || typeof body !== "object" || !("styleVersion" in body)) return body;
    const version = body.styleVersion;
    if (version == null) return body;
    if (
      typeof version !== "string" || !/^[0-9a-f]{64}$/.test(version) ||
      !("css" in body) || typeof body.css !== "string" || body.css.length > 48000
    ) return undefined;
    if (this.#current?.version === version) return { ...body, css: this.#current.css + body.css };

    let pending = this.#pending.get(version);
    if (!pending) {
      const controller = new AbortController();
      const result = fetchStyles(`/v1/render/styles/${version}`, controller.signal);
      pending = { controller, result, users: 0 };
      this.#pending.set(version, pending);
    }
    pending.users++;
    const cancelled = Promise.withResolvers<never>();
    const abort = () => cancelled.reject(signal?.reason);
    signal?.addEventListener("abort", abort, { once: true });
    try {
      const value = await Promise.race([pending.result, cancelled.promise]);
      signal?.throwIfAborted();
      if (
        !value || typeof value !== "object" || !("css" in value) || typeof value.css !== "string" ||
        value.css.length > 48000
      ) return undefined;
      this.#current = { version, css: value.css };
      return { ...body, css: value.css + body.css };
    } finally {
      signal?.removeEventListener("abort", abort);
      if (--pending.users === 0) {
        this.#pending.delete(version);
        if (signal?.aborted) pending.controller.abort();
      }
    }
  }
}

/** Shape the render request and validate the styled response identically in both hosts. */
export async function renderMarkdownWithStyles(
  styles: RenderStyles,
  post: (path: string, body: unknown) => Promise<unknown>,
  fetchStyles: (path: string, signal: AbortSignal) => Promise<unknown>,
  failure: (message: string) => Error,
  { documentId, source, signal, template, vue, assistant, progressive, replyId, attribution }: {
    documentId: string;
    source: string;
    signal?: AbortSignal;
    template?: TemplateContext;
    vue?: VueRequest;
    assistant: boolean;
    progressive?: { compileOnly: boolean };
    replyId?: string;
    attribution?: {
      sessionId?: string;
      interactionId?: string;
      messageId?: string;
      theme?: string;
    };
  },
): Promise<RenderedMarkdown> {
  const endpoint = assistant ? "assistant" : vue ? "vue" : template ? "template" : "markdown";
  const body = await post(`/v1/render/${endpoint}`, {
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
    await styles.expand(body, fetchStyles, signal),
    documentId,
    source,
    {
      vue: vue !== undefined,
      assistant,
      progressive: progressive !== undefined,
    },
    failure,
  );
}
