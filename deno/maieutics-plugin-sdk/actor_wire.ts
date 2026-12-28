/** Binary framing for Actor calls: one JSON metadata header followed by binary value bytes. */

export const ACTOR_WIRE_VERSION = 1;
export const ACTOR_CALL_CONTENT_TYPE = "application/vnd.maieutics.actor-call-v1";
export const ACTOR_RESULT_CONTENT_TYPE = "application/vnd.maieutics.actor-result-v1";
export const ACTOR_CALL_WIRE_TYPE = "actor.call";
export const ACTOR_RESULT_WIRE_TYPE = "actor.result";
export const ACTOR_INVOKE_WIRE_TYPE = "host.actorInvoke";
export const ACTOR_INVOKE_RESULT_WIRE_TYPE = "host.actorResult";
export const ACTOR_RELAY_OPEN_WIRE_TYPE = "host.actorRelayOpen";
export const ACTOR_RELAY_FRAME_WIRE_TYPE = "host.actorRelayFrame";
export const ACTOR_RELAY_CLOSE_WIRE_TYPE = "host.actorRelayClose";
export const ACTOR_WIRE_MAX_FRAME_BYTES = 2 * 1024 * 1024;
export const ACTOR_WIRE_MAX_HEADER_BYTES = 64 * 1024;
export const ACTOR_RELAY_MAX_FRAME_BYTES = 512 * 1024;

const encoder = new TextEncoder();
const decoder = new TextDecoder("utf-8", { fatal: true });

export class ActorWireFrameError extends Error {
  readonly code = "invalid_actor_frame";

  constructor(message: string) {
    super(message);
    this.name = "ActorWireFrameError";
  }
}

export interface ActorWireFrame {
  readonly header: Record<string, unknown>;
  readonly payload: Uint8Array;
}

export function encodeActorWireFrame(
  header: Record<string, unknown>,
  payload: Uint8Array = new Uint8Array(0),
): Uint8Array<ArrayBuffer> {
  let headerBytes: Uint8Array;
  try {
    headerBytes = encoder.encode(JSON.stringify(header));
  } catch {
    throw new ActorWireFrameError("The Actor wire header is not serializable.");
  }
  if (headerBytes.length === 0 || headerBytes.length > ACTOR_WIRE_MAX_HEADER_BYTES) {
    throw new ActorWireFrameError("The Actor wire header has an invalid size.");
  }
  const total = 4 + headerBytes.length + payload.length;
  if (total > ACTOR_WIRE_MAX_FRAME_BYTES) {
    throw new ActorWireFrameError("The Actor wire frame is too large.");
  }
  const frame = new Uint8Array(total);
  new DataView(frame.buffer).setUint32(0, headerBytes.length, false);
  frame.set(headerBytes, 4);
  frame.set(payload, 4 + headerBytes.length);
  return frame;
}

export function decodeActorWireFrame(bytes: Uint8Array): ActorWireFrame {
  if (bytes.length < 4 || bytes.length > ACTOR_WIRE_MAX_FRAME_BYTES) {
    throw new ActorWireFrameError("The Actor wire frame has an invalid size.");
  }
  const headerLength = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength)
    .getUint32(0, false);
  if (
    headerLength === 0 || headerLength > ACTOR_WIRE_MAX_HEADER_BYTES ||
    headerLength > bytes.length - 4
  ) {
    throw new ActorWireFrameError("The Actor wire header has an invalid size.");
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(decoder.decode(bytes.subarray(4, 4 + headerLength)));
  } catch {
    throw new ActorWireFrameError("The Actor wire header is not valid UTF-8 JSON.");
  }
  if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
    throw new ActorWireFrameError("The Actor wire header must be an object.");
  }
  return {
    header: parsed as Record<string, unknown>,
    payload: bytes.subarray(4 + headerLength),
  };
}
