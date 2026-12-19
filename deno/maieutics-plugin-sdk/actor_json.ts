/** Brand shared by component Actor surfaces; JSON validation rejects them as arguments or results. */
export const ACTOR_PROXY_BRAND = Symbol.for("maieutics/actor/v1/ref-proxy");

export type ActorResult =
  | { readonly kind: "void" }
  | { readonly kind: "value"; readonly value: unknown };

export class ActorArgumentError extends Error {
  readonly code = "actor_invalid_argument";

  constructor(message = "Actor arguments must be JSON-compatible.") {
    super(message);
    this.name = "ActorArgumentError";
  }
}

export class ActorResultEncodingError extends Error {
  readonly code = "actor_result_encoding";

  constructor(message = "Actor results must be JSON-compatible.") {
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

function isActorReference(value: object): boolean {
  try {
    return (value as Record<symbol, unknown>)[ACTOR_PROXY_BRAND] === true ||
      (value as Record<symbol, unknown>)[Symbol.for("maieutics/actor/v1/surface")] === true;
  } catch {
    return false;
  }
}

function assertJsonValue(
  value: unknown,
  path: string,
  ancestors: Set<object>,
  depth: number,
  ErrorType: new (message?: string) => Error,
): void {
  switch (typeof value) {
    case "string":
    case "boolean":
      return;
    case "number":
      if (!Number.isFinite(value)) {
        throw new ErrorType(`${path}: non-finite numbers are not JSON values.`);
      }
      return;
    case "undefined":
      throw new ErrorType(`${path}: undefined is not a JSON value.`);
    case "bigint":
    case "function":
    case "symbol":
      throw new ErrorType(`${path}: ${typeof value} is not a JSON value.`);
    case "object": {
      if (value === null) return;
      if (depth > 64) throw new ErrorType(`${path}: JSON nesting is too deep.`);
      const object = value as object;
      if (isActorReference(object)) {
        throw new ErrorType(`${path}: Actor references are not JSON values.`);
      }
      if (ancestors.has(object)) {
        throw new ErrorType(`${path}: cyclic references are not JSON values.`);
      }
      let prototype: object | null;
      try {
        prototype = Object.getPrototypeOf(object);
      } catch {
        throw new ErrorType(`${path}: the value cannot be inspected as a JSON value.`);
      }
      if (Array.isArray(object)) {
        if (Object.getOwnPropertySymbols(object).length > 0) {
          throw new ErrorType(`${path}: symbol-keyed values are not JSON values.`);
        }
        ancestors.add(object);
        try {
          for (let index = 0; index < object.length; index++) {
            if (!Object.prototype.hasOwnProperty.call(object, index)) {
              throw new ErrorType(`${path}: sparse arrays are not JSON values.`);
            }
            assertJsonValue(object[index], `${path}[${index}]`, ancestors, depth + 1, ErrorType);
          }
        } finally {
          ancestors.delete(object);
        }
        return;
      }
      if (prototype !== Object.prototype && prototype !== null) {
        throw new ErrorType(
          `${path}: streams, promises, Actor references and class instances are not JSON values.`,
        );
      }
      if (typeof (object as { toJSON?: unknown }).toJSON === "function") {
        throw new ErrorType(`${path}: toJSON methods are not JSON values.`);
      }
      if (Object.getOwnPropertySymbols(object).length > 0) {
        throw new ErrorType(`${path}: symbol-keyed values are not JSON values.`);
      }
      ancestors.add(object);
      try {
        for (const key of Object.keys(object)) {
          assertJsonValue(
            (object as Record<string, unknown>)[key],
            `${path}.${key}`,
            ancestors,
            depth + 1,
            ErrorType,
          );
        }
      } finally {
        ancestors.delete(object);
      }
      return;
    }
  }
}

export function assertActorArguments(args: unknown): asserts args is unknown[] {
  if (!Array.isArray(args) || args.length > 64) {
    throw new ActorArgumentError("Actor arguments must be an array of at most 64 JSON values.");
  }
  const ancestors = new Set<object>();
  for (let index = 0; index < args.length; index++) {
    if (!Object.prototype.hasOwnProperty.call(args, index)) {
      throw new ActorArgumentError("Sparse Actor argument arrays are not JSON values.");
    }
    assertJsonValue(args[index], `args[${index}]`, ancestors, 0, ActorArgumentError);
  }
}

export function encodeActorResult(value: unknown): ActorResult {
  if (value === undefined) return { kind: "void" };
  const ancestors = new Set<object>();
  assertJsonValue(value, "result", ancestors, 0, ActorResultEncodingError);
  return { kind: "value", value };
}

export function assertActorResultValue(value: unknown): void {
  if (value === undefined) return;
  assertJsonValue(value, "result", new Set<object>(), 0, ActorResultEncodingError);
}

export function decodeActorResult(value: unknown): unknown {
  if (value === null || typeof value !== "object" || Array.isArray(value)) {
    throw new ActorResultDecodingError();
  }
  const envelope = value as { kind?: unknown; value?: unknown };
  if (envelope.kind === "void") {
    if (Object.prototype.hasOwnProperty.call(envelope, "value")) {
      throw new ActorResultDecodingError("A void actor result cannot carry a value.");
    }
    return undefined;
  }
  if (envelope.kind !== "value" || !Object.prototype.hasOwnProperty.call(envelope, "value")) {
    throw new ActorResultDecodingError();
  }
  return envelope.value;
}
