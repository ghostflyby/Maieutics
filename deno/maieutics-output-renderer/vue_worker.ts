/// <reference lib="deno.worker" />
import * as Vue from "vue";
import { renderToString } from "vue/server-renderer";
import {
  type ActorConnection,
  createActorConnection,
  fromMessagePort,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { ACTOR_WIRE_MAX_FRAME_BYTES } from "../maieutics-plugin-sdk/actor_wire.ts";
import {
  ACTOR_PROXY_BRAND,
  actorErrorFromPayload,
  decodeActorResultGraph,
  encodeActorArguments,
} from "../maieutics-plugin-sdk/actor_values.ts";
import type { ActorCallReply, ActorCallRequest } from "../maieutics-plugin-sdk/actor_result.ts";

// The reply port stays in this module's lexical scope; component code receives only Vue and Maieutics helpers.
const request = await new Promise<{
  code: string;
  port: MessagePort;
  reply?: { id: string; completed: string[] };
  actorPort?: MessagePort;
}>((resolve) => {
  self.onmessage = (event) => {
    self.onmessage = null;
    resolve(event.data);
  };
});
const send = request.port.postMessage.bind(request.port);
const replyOnceExecuted: string[] = [];
const actorConnection = request.actorPort === undefined ? undefined : createActorConnection<{
  plugin: { invoke(request: ActorCallRequest): Promise<ActorCallReply> };
}>(
  fromMessagePort(request.actorPort, {
    peerLimits: { maxFrameBytes: ACTOR_WIRE_MAX_FRAME_BYTES },
  }),
  { maxPendingCalls: 8 },
);
function unavailableActor(): Record<string, (...args: unknown[]) => Promise<never>> {
  return new Proxy({} as Record<string, (...args: unknown[]) => Promise<never>>, {
    get(_target, property) {
      if (property === ACTOR_PROXY_BRAND) return true;
      if (property === "then") return undefined;
      if (typeof property !== "string") return undefined;
      return () => Promise.reject(new Error("actor_access_unavailable"));
    },
  });
}
function createImportActor(
  connection:
    | ActorConnection<
      { plugin: { invoke(request: ActorCallRequest): Promise<ActorCallReply> } }
    >
    | undefined,
) {
  if (connection === undefined) return () => unavailableActor();
  let pendingCalls = 0;
  return (actorSpecifier: unknown) => {
    if (typeof actorSpecifier !== "string") throw new Error("invalid_actor_specifier");
    const separator = actorSpecifier.lastIndexOf("#");
    if (separator <= 0 || separator === actorSpecifier.length - 1) {
      throw new Error("invalid_actor_specifier");
    }
    const specifier = actorSpecifier.slice(0, separator);
    const actor = actorSpecifier.slice(separator + 1);
    return new Proxy({} as Record<string, (...args: unknown[]) => Promise<unknown>>, {
      get(_target, property) {
        if (property === ACTOR_PROXY_BRAND) return true;
        if (property === "then") return undefined;
        if (typeof property !== "string") return undefined;
        return (...args: unknown[]) => {
          if (pendingCalls >= 8) {
            return Promise.reject(
              actorErrorFromPayload({ code: "actor_call_limit" }, "actor_call_limit"),
            );
          }
          pendingCalls++;
          let argumentsGraph: Uint8Array<ArrayBuffer>;
          try {
            argumentsGraph = encodeActorArguments(args);
          } catch (error) {
            pendingCalls--;
            return Promise.reject(error);
          }
          return (async () => {
            try {
              await connection.ready;
              let reply: ActorCallReply;
              try {
                reply = await connection.actor("plugin").invoke({
                  specifier,
                  actor,
                  method: property,
                  argumentsGraph,
                  argumentCount: args.length,
                });
              } catch (error) {
                if (
                  error instanceof Error &&
                  error.message.includes("pending call budget exceeded")
                ) {
                  throw actorErrorFromPayload({ code: "actor_call_limit" }, "actor_call_limit");
                }
                throw error;
              }
              if (!reply.ok) throw actorErrorFromPayload(reply.error);
              return decodeActorResultGraph(reply.result);
            } finally {
              pendingCalls--;
            }
          })();
        };
      },
    });
  };
}
// Authored component diagnostics never enter the privileged child's retained logs.
const noop = () => {};
globalThis.console = new Proxy(console, { get: () => noop });
try {
  const completed = new Set(request.reply?.completed ?? []);
  const pending = new Set<string>();
  const maieutics = Object.freeze({
    onReplyServerOnce(key: unknown, callback: unknown) {
      if (
        typeof key !== "string" || !/^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$/.test(key) ||
        typeof callback !== "function"
      ) throw new Error("invalid_reply_once_hook");
      if (!request.reply) throw new Error("reply_once_unavailable");
      if (!Vue.getCurrentInstance()) throw new Error("reply_once_requires_setup");
      if (completed.has(key) || pending.has(key)) return;
      if (pending.size + replyOnceExecuted.length >= 64) throw new Error("reply_once_limit");
      if (completed.size + pending.size >= 512) throw new Error("reply_once_limit");
      pending.add(key);
      Vue.onServerPrefetch(async () => {
        await callback();
        pending.delete(key);
        replyOnceExecuted.push(key);
        completed.add(key);
        send({ type: "reply-once", replyOnce: [key] });
      });
    },
    // The SSR worker never receives a plugin transport.
    useFetch: () => () => Promise.reject(new Error("plugin_fetch_unavailable")),
    importActor: createImportActor(actorConnection),
  });
  const component = new Function("Vue", "Maieutics", request.code)(Vue, maieutics);
  const app = Vue.createSSRApp(component);
  let failed = false;
  app.config.warnHandler = noop;
  app.config.errorHandler = () => {
    failed = true;
  };
  const html = await renderToString(app);
  if (!failed && html.length <= 4_000_000) send({ html, replyOnce: replyOnceExecuted });
  else send({ error: true, replyOnce: replyOnceExecuted });
} catch {
  send({ error: true, replyOnce: replyOnceExecuted });
} finally {
  actorConnection?.close();
  await actorConnection?.completion.catch(() => {});
  request.port.close();
  self.close();
}
