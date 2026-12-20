/// <reference lib="deno.worker" />
import * as Vue from "vue";
import { renderToString } from "vue/server-renderer";
import {
  ACTOR_PROXY_BRAND,
  actorErrorFromPayload,
  decodeActorResultGraph,
  encodeActorArguments,
} from "../maieutics-plugin-sdk/actor_values.ts";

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
function createImportActor(port: MessagePort | undefined) {
  if (port === undefined) return () => unavailableActor();
  let nextId = 0;
  const pending = new Map<
    number,
    { resolve(value: unknown): void; reject(reason: Error): void }
  >();
  port.onmessage = (event) => {
    const message = event.data as
      | { id?: unknown; result?: unknown; error?: unknown }
      | null;
    if (
      message === null || typeof message !== "object" || typeof message.id !== "number" ||
      !pending.has(message.id)
    ) return;
    const entry = pending.get(message.id);
    pending.delete(message.id);
    if (entry === undefined) return;
    if (message.error !== undefined) entry.reject(actorErrorFromPayload(message.error));
    else {
      try {
        entry.resolve(decodeActorResultGraph(message.result));
      } catch (error) {
        entry.reject(error instanceof Error ? error : new Error("actor_call_failed"));
      }
    }
  };
  port.start();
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
          let argumentsGraph: Uint8Array<ArrayBuffer>;
          try {
            argumentsGraph = encodeActorArguments(args);
          } catch (error) {
            return Promise.reject(error);
          }
          if (pending.size >= 8) {
            return Promise.reject(
              actorErrorFromPayload({ code: "actor_call_limit" }, "actor_call_limit"),
            );
          }
          return new Promise((resolve, reject) => {
            const id = ++nextId;
            pending.set(id, { resolve, reject });
            try {
              port.postMessage({
                type: "call",
                id,
                specifier,
                actor,
                method: property,
                argumentsGraph,
                argumentCount: args.length,
              });
            } catch (error) {
              pending.delete(id);
              reject(error instanceof Error ? error : new Error("actor_call_failed"));
            }
          });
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
    importActor: createImportActor(request.actorPort),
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
  request.port.close();
  self.close();
}
