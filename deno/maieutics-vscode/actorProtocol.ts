/**
 * Wire contract for the trusted Extension Host ↔ Webview Actor connection.
 *
 * Both sides are Maieutics-owned runtimes, so the connection rides the
 * structured-clone `postMessage` channel directly. Every Actor frame travels
 * inside an envelope so it cannot be mistaken for the versioned view protocol.
 */

/** Form lifecycle calls served by the Extension Host over the connection. */
export type FormSurfaceActions = {
  mount(modelId: string, viewId: string): Promise<void>;
  unmount(modelId: string, viewId: string): Promise<void>;
  event(
    modelId: string,
    viewId: string,
    name: "submit" | "cancel",
    payload?: unknown,
  ): Promise<void>;
};

/** Host-to-renderer form state, delivered through the Webview's `view` actor. */
export type FormSurfaceUpdates = {
  receive(message: unknown): Promise<void>;
};

/** Surfaces each side advertises during the connection handshake. */
export type ConversationActors = {
  forms: FormSurfaceActions;
  view: FormSurfaceUpdates;
};

/** Envelope key shared by both transports; never appears in view protocol messages. */
export const ACTOR_ENVELOPE = "__maieutics_actor";

export interface ActorEnvelope {
  readonly [ACTOR_ENVELOPE]: unknown;
  /** Panel document generation that owns the frame. */
  readonly generation: string;
}

export function actorEnvelope(frame: unknown, generation: string): ActorEnvelope {
  return { [ACTOR_ENVELOPE]: frame, generation };
}

/** Unwraps any Actor envelope, including one from another generation. */
export function readActorEnvelope(value: unknown): ActorEnvelope | undefined {
  if (typeof value !== "object" || value === null || Array.isArray(value)) return undefined;
  if (!Object.hasOwn(value, ACTOR_ENVELOPE)) return undefined;
  if (typeof (value as { generation?: unknown }).generation !== "string") return undefined;
  return value as ActorEnvelope;
}
