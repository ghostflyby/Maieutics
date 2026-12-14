/**
 * Webview side of the form lifecycle: binds the shared Vue form renderer to the
 * panel's Actor connection. Calls wait for the handshake, then use the host's
 * `forms` surface in order; state returns through the advertised `view` actor.
 */
import type { ActorConnection } from "@maieutics/plugin-sdk/actor/browser";
import {
  type ActorFormRenderer,
  createFormRenderer,
  type FormMessage,
  type OutputLocalizer,
} from "../../maieutics-output-client/mod.ts";
import type { ConversationActors } from "../actorProtocol.ts";

const MAX_VIEWS = 128;
const MAX_IDENTITY = 1024;

export interface FormActorActions {
  send(message: FormMessage): void;
  activeView(viewId: string): boolean;
  dispose(): Promise<void>;
}

export function createFormActorActions(options: {
  connection: ActorConnection<ConversationActors>;
  signal: AbortSignal;
  log(message: string): void;
}): FormActorActions {
  const mounted = new Map<string, string>();
  const tasks = new Set<Promise<void>>();
  let closed = false;
  let closing: Promise<void> | undefined;

  const fail = (error: unknown): void => {
    if (options.signal.aborted) return;
    try {
      options.log(
        `Form Actor call failed: ${error instanceof Error ? error.message : String(error)}`,
      );
    } catch { /* Diagnostics must not break form disposal. */ }
  };
  const run = (call: () => Promise<void>): void => {
    const task = options.connection.ready.then(() => {
      if (options.signal.aborted) return;
      return call();
    }).catch(fail).finally(() => {
      tasks.delete(task);
    });
    tasks.add(task);
  };
  const send = (message: FormMessage): void => {
    if (closed) return;
    const { modelId, viewId } = message;
    if (!identity(modelId) || !identity(viewId)) {
      fail(new Error("Invalid form attachment identity"));
      return;
    }
    if (message.type === "mount") {
      if (!mounted.has(viewId) && mounted.size >= MAX_VIEWS) {
        fail(new Error("Form Actor attachment budget exceeded"));
        return;
      }
      mounted.set(viewId, modelId);
      run(() => options.connection.actor("forms").mount(modelId, viewId));
      return;
    }
    if (mounted.get(viewId) !== modelId) return;
    if (message.type === "unmount") {
      mounted.delete(viewId);
      run(() => options.connection.actor("forms").unmount(modelId, viewId));
      return;
    }
    run(() =>
      options.connection.actor("forms").event(
        modelId,
        viewId,
        message.name as "submit" | "cancel",
        message.payload,
      )
    );
  };

  return {
    send,
    activeView: (viewId) => mounted.has(viewId),
    dispose() {
      closing ??= (async () => {
        closed = true;
        mounted.clear();
        // Calls queued before disposal (including renderer unmounts) still run.
        while (tasks.size) await Promise.allSettled([...tasks]);
      })();
      return closing;
    },
  };
}

/** Shared Vue forms bound to one trusted Webview Actor connection. */
export function createConnectionFormRenderer(options: {
  connection: ActorConnection<ConversationActors>;
  signal: AbortSignal;
  localize?: OutputLocalizer;
  log(message: string): void;
}): ActorFormRenderer {
  const actions = createFormActorActions(options);
  const forms = createFormRenderer({
    sendMessage: (message) => actions.send(message),
    activeView: (viewId) => actions.activeView(viewId),
    localize: options.localize,
  });
  let closing: Promise<void> | undefined;
  return {
    render: forms.render,
    receive(message) {
      void forms.receive(message).catch((error) => {
        options.log(
          `Form state delivery failed: ${error instanceof Error ? error.message : error}`,
        );
      });
    },
    disposeOutput: forms.disposeOutput,
    dispose() {
      forms.dispose();
      closing ??= actions.dispose();
      return closing;
    },
  };
}

/** Snapshot and other detached renderers keep saved forms inert without host I/O. */
export function createDetachedFormRenderer(localize?: OutputLocalizer): ActorFormRenderer {
  const forms = createFormRenderer({ sendMessage: () => {}, localize });
  return {
    render: forms.render,
    receive(message) {
      void forms.receive(message);
    },
    disposeOutput: forms.disposeOutput,
    dispose() {
      forms.dispose();
      return Promise.resolve();
    },
  };
}

function identity(value: unknown): value is string {
  return typeof value === "string" && value.length > 0 && value.length <= MAX_IDENTITY;
}
