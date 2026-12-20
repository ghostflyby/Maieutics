import { createBinaryGraphCodec } from "./actor-runtime/binary_graph.ts";
import {
  type ActorResult,
  ActorResultDecodingError,
  ActorResultEncodingError,
  type ActorResultGraph,
  isActorResultGraph,
} from "./actor_result.ts";

export {
  actorErrorFromPayload,
  ActorResultDecodingError,
  ActorResultEncodingError,
  decodeActorResult,
  serializeActorError,
} from "./actor_result.ts";
export type { ActorErrorPayload, ActorResult, ActorResultGraph } from "./actor_result.ts";

/** Brand shared by component Actor surfaces; Actor references are not data values. */
export const ACTOR_PROXY_BRAND = Symbol.for("maieutics/actor/v1/ref-proxy");
const ACTOR_SURFACE_BRAND = Symbol.for("maieutics/actor/v1/surface");

const valueCodec = createBinaryGraphCodec();

export class ActorArgumentError extends Error {
  readonly code = "actor_invalid_argument";

  constructor(message = "Actor arguments are not supported Actor values.") {
    super(message);
    this.name = "ActorArgumentError";
  }
}

function isActorReference(value: object): boolean {
  try {
    return (value as Record<symbol, unknown>)[ACTOR_PROXY_BRAND] === true ||
      (value as Record<symbol, unknown>)[ACTOR_SURFACE_BRAND] === true;
  } catch {
    return false;
  }
}

function hasActorReference(value: unknown, seen: Set<object>): boolean {
  if (value === null || typeof value !== "object") return false;
  if (isActorReference(value)) return true;
  if (seen.has(value)) return false;
  seen.add(value);
  if (value instanceof Map) {
    for (const [key, item] of value) {
      if (hasActorReference(key, seen) || hasActorReference(item, seen)) return true;
    }
    return false;
  } else if (value instanceof Set) {
    for (const item of value) {
      if (hasActorReference(item, seen)) return true;
    }
    return false;
  }
  if (
    value instanceof ArrayBuffer || ArrayBuffer.isView(value) || value instanceof Date ||
    value instanceof RegExp
  ) return false;
  const keys = value instanceof Error ? Object.getOwnPropertyNames(value) : Object.keys(value);
  for (const key of keys) {
    const property = Object.getOwnPropertyDescriptor(value, key);
    if (property && "value" in property && hasActorReference(property.value, seen)) return true;
  }
  return false;
}

function valueError(error: unknown): string {
  return error instanceof Error && error.message.length > 0 && error.message.length <= 512
    ? error.message
    : "The value is outside the Actor value contract.";
}

export function encodeActorArguments(args: unknown): Uint8Array<ArrayBuffer> {
  if (!Array.isArray(args) || args.length > 64) {
    throw new ActorArgumentError("Actor arguments must be an array of at most 64 values.");
  }
  if (hasActorReference(args, new Set<object>())) {
    throw new ActorArgumentError("Actor references are not Actor argument values.");
  }
  try {
    return valueCodec.encode(args);
  } catch (error) {
    throw new ActorArgumentError(
      `Actor arguments are not supported Actor values: ${valueError(error)}`,
    );
  }
}

export function assertActorArguments(args: unknown): asserts args is unknown[] {
  encodeActorArguments(args);
}

export function decodeActorArguments(bytes: Uint8Array): unknown[] {
  let value: unknown;
  try {
    value = valueCodec.decode(bytes);
  } catch (error) {
    throw new ActorArgumentError(`Invalid encoded Actor arguments: ${valueError(error)}`);
  }
  if (!Array.isArray(value) || value.length > 64) {
    throw new ActorArgumentError("Actor arguments must be an array of at most 64 values.");
  }
  return value;
}

export function encodeActorResult(value: unknown): ActorResult {
  if (value === undefined) return { kind: "void" };
  assertActorResultValue(value);
  return { kind: "value", value };
}

export function assertActorResultValue(value: unknown): void {
  if (value === undefined) return;
  if (hasActorReference(value, new Set<object>())) {
    throw new ActorResultEncodingError("Actor references are not Actor result values.");
  }
  try {
    valueCodec.encode(value);
  } catch (error) {
    throw new ActorResultEncodingError(
      `Actor result is not a supported Actor value: ${valueError(error)}`,
    );
  }
}

export function encodeActorResultValue(value: unknown): Uint8Array<ArrayBuffer> {
  assertActorResultValue(value);
  return valueCodec.encode(value);
}

export function encodeActorResultGraph(value: unknown): ActorResultGraph {
  if (value === undefined) return { kind: "void" };
  return { kind: "value", valueGraph: encodeActorResultValue(value) };
}

export function decodeActorResultGraph(graph: unknown): unknown {
  if (!isActorResultGraph(graph)) {
    throw new ActorResultDecodingError("Malformed encoded Actor result.");
  }
  return graph.kind === "void" ? undefined : decodeActorResultValue(graph.valueGraph);
}

export function decodeActorResultValue(bytes: Uint8Array): unknown {
  try {
    return valueCodec.decode(bytes);
  } catch (error) {
    throw new ActorResultDecodingError(`Invalid encoded Actor result: ${valueError(error)}`);
  }
}
