/**
 * Host form surface of one trusted Webview Actor connection.
 *
 * Attachment identity and the per-connection mount budget are enforced before
 * any session comm state is touched; a rejected mount releases its slot.
 */
import { ActorTransportError } from "@maieutics/plugin-sdk/actor/browser";
import { FORM_RENDERER_SOURCE } from "../maieutics-output-client/formBridge.ts";
import type { FormSurfaceActions } from "./actorProtocol.ts";

const MAX_ATTACHMENTS = 128;
const MAX_IDENTITY = 1024;

export function createFormSurface(
  handle: (message: unknown) => Promise<void>,
): FormSurfaceActions {
  const attachments = new Map<string, string>();
  return {
    mount: async (modelId, viewId) => {
      attachment(modelId, viewId);
      const previous = attachments.get(viewId);
      if (previous === undefined && attachments.size >= MAX_ATTACHMENTS) {
        throw new ActorTransportError("capacity", "Form attachment budget exceeded");
      }
      attachments.set(viewId, modelId);
      try {
        await handle({ source: FORM_RENDERER_SOURCE, type: "mount", modelId, viewId });
      } catch (error) {
        if (previous === undefined) attachments.delete(viewId);
        else attachments.set(viewId, previous);
        throw error;
      }
    },
    unmount: async (modelId, viewId) => {
      attachment(modelId, viewId);
      if (attachments.get(viewId) !== modelId) return;
      attachments.delete(viewId);
      await handle({ source: FORM_RENDERER_SOURCE, type: "unmount", modelId, viewId });
    },
    event: async (modelId, viewId, name, payload) => {
      attachment(modelId, viewId);
      if (attachments.get(viewId) !== modelId) {
        throw new ActorTransportError("protocol", "Form action has no mounted attachment");
      }
      if (name !== "submit" && name !== "cancel") {
        throw new ActorTransportError("protocol", "Invalid form event");
      }
      await handle({
        source: FORM_RENDERER_SOURCE,
        type: "event",
        modelId,
        viewId,
        name,
        ...(payload === undefined ? {} : { payload }),
      });
    },
  };
}

function identity(value: unknown): value is string {
  return typeof value === "string" && value.length > 0 && value.length <= MAX_IDENTITY;
}

function attachment(modelId: unknown, viewId: unknown): asserts modelId is string {
  if (!identity(modelId) || !identity(viewId)) {
    throw new ActorTransportError("protocol", "Invalid form attachment identity");
  }
}
