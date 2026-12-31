import type { RenderDiagnostic } from "./diagnostics.ts";

/** Fixed diagnostics never include source text, values or compiler exception details. */
export class VueComponentError extends Error {
  constructor(
    readonly code:
      | "invalid_component"
      | "unsupported_import"
      | "component_failed"
      | "component_timeout",
    readonly diagnostics?: readonly RenderDiagnostic[],
    readonly replyOnceExecuted?: readonly string[],
  ) {
    super(code);
    this.name = "VueComponentError";
  }
}
