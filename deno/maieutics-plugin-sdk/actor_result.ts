/** Tagged Actor argument/result envelopes and structured error payloads. */

export type ActorResultGraph =
  | { readonly kind: "void" }
  | { readonly kind: "value"; readonly valueGraph: Uint8Array };

export interface ActorArgumentsGraph {
  readonly argumentsGraph: Uint8Array;
  readonly argumentCount: number;
}

export function isActorArgumentsGraph(value: unknown): value is ActorArgumentsGraph {
  if (value === null || typeof value !== "object" || Array.isArray(value)) return false;
  const record = value as { argumentsGraph?: unknown; argumentCount?: unknown };
  return record.argumentsGraph instanceof Uint8Array &&
    typeof record.argumentCount === "number" && Number.isSafeInteger(record.argumentCount) &&
    record.argumentCount >= 0 && record.argumentCount <= 64;
}

export interface ActorCallRequest extends ActorArgumentsGraph {
  readonly specifier: string;
  readonly actor: string;
  readonly method: string;
}

export function isActorCallRequest(value: unknown): value is ActorCallRequest {
  if (!isActorArgumentsGraph(value)) return false;
  const record = value as unknown as Record<string, unknown>;
  return typeof record.specifier === "string" && typeof record.actor === "string" &&
    typeof record.method === "string";
}

export type ActorCallReply =
  | { readonly ok: true; readonly result: ActorResultGraph }
  | { readonly ok: false; readonly error: ActorErrorPayload };

export function isActorResultGraph(value: unknown): value is ActorResultGraph {
  if (value === null || typeof value !== "object" || Array.isArray(value)) return false;
  const record = value as { kind?: unknown; valueGraph?: unknown };
  const keys = Object.keys(value);
  if (record.kind === "void") return keys.length === 1;
  return record.kind === "value" && keys.length === 2 &&
    Object.prototype.hasOwnProperty.call(value, "valueGraph") &&
    record.valueGraph instanceof Uint8Array && record.valueGraph.length > 0;
}

export class ActorResultEncodingError extends Error {
  readonly code = "actor_result_encoding";

  constructor(message = "Actor results are not supported Actor values.") {
    super(message);
    this.name = "ActorResultEncodingError";
  }
}

export class ActorResultDecodingError extends Error {
  readonly code = "actor_result_encoding";

  constructor(message = "Malformed actor result.") {
    super(message);
    this.name = "ActorResultDecodingError";
  }
}

export interface ActorErrorPayload {
  readonly code: string;
  readonly message: string;
}

export function serializeActorError(
  error: unknown,
  fallbackCode = "actor_call_failed",
): ActorErrorPayload {
  const code = (error as { code?: unknown } | null)?.code;
  const message = error instanceof Error
    ? error.message
    : typeof error === "string"
    ? error
    : fallbackCode;
  return {
    code: typeof code === "string" && code.length > 0 && code.length <= 128 ? code : fallbackCode,
    message: message.length > 0 && message.length <= 1024 ? message : fallbackCode,
  };
}

export function actorErrorFromPayload(
  payload: unknown,
  fallbackCode = "actor_call_failed",
): Error {
  const record = payload !== null && typeof payload === "object"
    ? payload as { code?: unknown; message?: unknown }
    : undefined;
  const message = typeof payload === "string"
    ? payload
    : record && typeof record.message === "string"
    ? record.message
    : fallbackCode;
  const error = new Error(message.length > 0 && message.length <= 1024 ? message : fallbackCode);
  const code = record && typeof record.code === "string" && record.code.length > 0 &&
      record.code.length <= 128
    ? record.code
    : fallbackCode;
  Object.assign(error, { code });
  return error;
}
