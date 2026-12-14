/** Decodes Webview Actor requests observed by Extension Host conformance tests. */
import { ACTOR_ENVELOPE, readActorEnvelope } from "../../actorProtocol.ts";

export interface ObservedActorRequest {
  readonly id: number;
  readonly method: string;
  readonly args: readonly unknown[];
}

export function actorRequest(value: unknown): ObservedActorRequest | undefined {
  const envelope = readActorEnvelope(value);
  if (envelope === undefined) return undefined;
  let frame = envelope[ACTOR_ENVELOPE];
  if (
    typeof frame === "object" && frame !== null &&
    (frame as { __mux?: unknown }).__mux === "data"
  ) frame = (frame as { value?: unknown }).value;
  if (typeof frame !== "object" || frame === null) return undefined;
  const request = frame as { type?: unknown; id?: unknown; method?: unknown; args?: unknown };
  if (
    request.type !== "request" || !Number.isSafeInteger(request.id) ||
    typeof request.method !== "string" || !Array.isArray(request.args)
  ) return undefined;
  return { id: request.id as number, method: request.method, args: request.args };
}

/** The draft text carried by a typed `session.draft` call, if this frame is one. */
export function observedDraft(value: unknown): string | undefined {
  const request = actorRequest(value);
  if (request?.method !== "draft") return undefined;
  const update = request.args[0] as
    | { snapshot?: { text?: unknown }; text?: unknown }
    | undefined;
  const text = update?.snapshot?.text ?? update?.text;
  return typeof text === "string" ? text : undefined;
}
