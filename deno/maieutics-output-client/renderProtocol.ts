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
): import("./bridge.ts").RenderedMarkdown {
  if (!body || typeof body !== "object") throw failure("The renderer returned no snapshot.");
  const result = body as Partial<import("./bridge.ts").RenderedMarkdown>;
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
