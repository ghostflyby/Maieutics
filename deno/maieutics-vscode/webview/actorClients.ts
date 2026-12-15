/**
 * Typed Webview projection of the session and rendering Actor surfaces.
 *
 * Session calls return an explicit result envelope so frontend error codes and
 * HTTP statuses survive the Actor boundary; this facade unwraps them back into
 * rejected errors for the existing UI code.
 */
import { type ActorConnection, releaseAbortSignal } from "@maieutics/plugin-sdk/actor/browser";
import type {
  ConversationActors,
  ManagementClient,
  SessionClient,
  SessionResult,
} from "../actorProtocol.ts";
import type { OutputMessage } from "../../maieutics-output-client/mod.ts";

type ResultActor = "session" | "management";

function createResultClient<T>(
  connection: ActorConnection<ConversationActors>,
  name: ResultActor,
): T {
  return new Proxy({}, {
    get(_target, method) {
      if (typeof method !== "string" || method === "then") return undefined;
      return async (...args: unknown[]) => {
        const callers = args.filter((arg): arg is AbortSignal => arg instanceof AbortSignal);
        for (const caller of callers) caller.throwIfAborted();
        // Each call owns its exported cancellation capability so long-lived view signals do not
        // pin one Actor channel per request until the document closes.
        const releases: AbortSignal[] = [];
        const mapped = args.map((arg) => {
          if (!(arg instanceof AbortSignal)) return arg;
          const derived = AbortSignal.any([arg]);
          releases.push(derived);
          return derived;
        });
        try {
          await connection.ready;
          for (const caller of callers) caller.throwIfAborted();
          const actor = connection.actor(name) as unknown as Record<
            string,
            (...values: unknown[]) => Promise<SessionResult<unknown>>
          >;
          const call = actor[method] as (
            ...values: unknown[]
          ) => Promise<SessionResult<unknown>>;
          let result: SessionResult<unknown>;
          try {
            result = await call(...mapped);
          } catch (error) {
            const aborted = callers.find((caller) => caller.aborted);
            if (aborted) throw aborted.reason;
            throw error;
          }
          if (result.ok) return result.value;
          const aborted = callers.find((caller) => caller.aborted);
          if (aborted) throw aborted.reason;
          throw Object.assign(new Error(result.error.message), result.error);
        } finally {
          for (const signal of releases) {
            try {
              releaseAbortSignal(signal);
            } catch { /* The connection may already be terminal. */ }
          }
        }
      };
    },
  }) as T;
}

export function createSessionClient(
  connection: ActorConnection<ConversationActors>,
): SessionClient {
  return createResultClient<SessionClient>(connection, "session");
}

export function createManagementClient(
  connection: ActorConnection<ConversationActors>,
): ManagementClient {
  return createResultClient<ManagementClient>(connection, "management");
}

export type RenderingClient = {
  deliver(message: OutputMessage): Promise<void>;
};

export function createRenderingClient(
  connection: ActorConnection<ConversationActors>,
): RenderingClient {
  return {
    async deliver(message) {
      await connection.ready;
      await connection.actor("rendering").deliver(message);
    },
  };
}
