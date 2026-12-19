/// <reference lib="deno.worker" />
import * as Vue from "vue";
import { renderToString } from "vue/server-renderer";

// The reply port stays in this module's lexical scope; component code receives only Vue and Maieutics helpers.
const request = await new Promise<{
  code: string;
  port: MessagePort;
  reply?: { id: string; completed: string[] };
}>((resolve) => {
  self.onmessage = (event) => {
    self.onmessage = null;
    resolve(event.data);
  };
});
const send = request.port.postMessage.bind(request.port);
const replyOnceExecuted: string[] = [];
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
      if (pending.size >= 64) throw new Error("reply_once_limit");
      pending.add(key);
      Vue.onServerPrefetch(async () => {
        await callback();
        replyOnceExecuted.push(key);
        completed.add(key);
      });
    },
    // The SSR worker never receives a plugin transport.
    useFetch: () => () => Promise.reject(new Error("plugin_fetch_unavailable")),
  });
  const component = new Function("Vue", "Maieutics", request.code)(Vue, maieutics);
  const app = Vue.createSSRApp(component);
  let failed = false;
  app.config.warnHandler = noop;
  app.config.errorHandler = () => {
    failed = true;
  };
  const html = await renderToString(app);
  send(
    !failed && html.length <= 4_000_000 ? { html, replyOnce: replyOnceExecuted } : { error: true },
  );
} catch {
  send({ error: true });
} finally {
  request.port.close();
  self.close();
}
