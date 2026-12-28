/// <reference lib="dom" />
import { createPluginHttpClient } from "../../../maieutics-output-client/pluginFetch.ts";
import { attachPluginPageBridge } from "../../../maieutics-output-client/pluginPageBridge.ts";
import { ProtectedComponents } from "../../../maieutics-output-client/protectedComponent.ts";
import { encodeActorResultGraph } from "../../../maieutics-plugin-sdk/actor_values.ts";
import { componentChannel } from "../../webview/componentChannel.ts";

export async function runBrowserConformance() {
  const source = await (await fetch("/ui/component-worker.js")).text();
  const passed: string[] = [];
  const frame = document.createElement("iframe");
  frame.sandbox.add("allow-scripts");
  frame.src = "/plugin-ui/test/grant/";
  const verdict = Promise.withResolvers<string>();
  const receive = (event: MessageEvent) => {
    if (event.source === frame.contentWindow && event.origin === "null") {
      verdict.resolve(event.data);
    }
  };
  globalThis.addEventListener("message", receive);
  document.body.append(frame);
  try {
    if (await verdict.promise !== "scoped,blocked,blocked") throw new Error("opaque plugin access");
    passed.push("opaque plugin reads");
  } finally {
    globalThis.removeEventListener("message", receive);
    frame.remove();
  }
  {
    const bridgeFrame = document.createElement("iframe");
    bridgeFrame.sandbox.add("allow-scripts");
    const bridgeActions: string[] = [];
    const bridge = attachPluginPageBridge(bridgeFrame, {
      pluginId: "demo-page",
      sessionId: "s1",
      theme: "light",
      permittedActions: ["ping"],
      invokeAction(actionName, payload) {
        bridgeActions.push(`${actionName}:${JSON.stringify(payload)}`);
        return Promise.resolve("pong");
      },
    });
    const report = Promise.withResolvers<string>();
    const onReport = (event: MessageEvent) => {
      if (
        event.source === bridgeFrame.contentWindow &&
        event.origin === "null" &&
        typeof event.data === "string" &&
        event.data.startsWith("bridge:")
      ) {
        report.resolve(event.data);
      }
    };
    globalThis.addEventListener("message", onReport);
    bridgeFrame.srcdoc = `<!doctype html><script>
      window.addEventListener("message", (ev) => {
        if (!ev.data || ev.data.type !== "maieutics:plugin-page-init" || ev.ports.length !== 1) return;
        const port = ev.ports[0];
        let step = 0;
        port.onmessage = (m) => {
          const d = m.data;
          if (!d) return;
          if (d.type === "actor:hello") {
            port.postMessage({ type: "actor:hello", version: d.version, kind: d.kind, codecs: d.codecs, actors: [] });
            const ch = new MessageChannel();
            port.postMessage({ type: "__open-actor", name: "host", port: ch.port2 }, [ch.port2]);
            ch.port1.onmessage = (r) => {
              if (r.data && r.data.type === "response") {
                if (step === 0) {
                  step = 1;
                  const state = r.data.value;
                  ch.port1.postMessage({ type: "request", id: 2, method: "invokeAction", args: ["ping", { n: 1 }] });
                  ch.port1.postMessage({ type: "request", id: 3, method: "invokeAction", args: ["blocked", {}] });
                  window.__initialTheme = state.theme;
                } else if (r.data.id === 2) {
                  window.__allowed = r.data.value && r.data.value.ok ? r.data.value.value : "fail";
                } else if (r.data.id === 3) {
                  const deniedCode = r.data.value && !r.data.value.ok ? r.data.value.error.code : "allowed";
                  parent.postMessage("bridge:" + window.origin + ":" + window.__initialTheme + ":" + window.__allowed + ":" + deniedCode, "*");
                }
              }
            };
            ch.port1.start();
            ch.port1.postMessage({ type: "request", id: 1, method: "getState", args: [] });
          }
        };
        port.start();
      });
    </script>`;
    document.body.append(bridgeFrame);
    try {
      const outcome = await report.promise;
      if (outcome !== "bridge:null:light:pong:action_denied") {
        throw new Error("sandboxed iframe page bridge failed: " + outcome);
      }
      if (bridgeActions.length !== 1 || bridgeActions[0] !== 'ping:{"n":1}') {
        throw new Error("unexpected bridge actions: " + bridgeActions.join(","));
      }
      bridge.revoke();
      if (!bridge.disposed || bridgeFrame.src !== "about:blank") {
        throw new Error("plugin page bridge revoke did not blank iframe");
      }
      passed.push(
        "sandboxed plugin page iframe Actor bridge enforces opaque origin, allowlist, and revoke teardown",
      );
    } finally {
      globalThis.removeEventListener("message", onReport);
      bridge.dispose();
      bridgeFrame.remove();
    }
  }
  for (const mode of ["web", "webview"]) {
    const host = new ProtectedComponents(
      (key) => key,
      mode === "web" ? undefined : () => componentChannel(source, "0123456789abcdef"),
    );
    const container = document.createElement("div");
    document.body.append(container);
    const owner = new AbortController();
    const cancelled = Promise.withResolvers<void>();
    let calls = 0;
    const http = createPluginHttpClient(location.origin + "/plugin-ui/test/grant/", {
      fetch(input, init) {
        calls++;
        if (String(input).endsWith("/wait")) {
          return new Promise<Response>((_, reject) => {
            init?.signal?.addEventListener("abort", () => {
              cancelled.resolve();
              reject(new Error());
            });
          });
        }
        if (
          String(input) !== location.origin + "/plugin-ui/test/grant/items" ||
          init?.credentials !== "omit" || init.redirect !== "error" ||
          new Headers(init.headers).has("Authorization")
        ) {
          throw new Error("request boundary");
        }
        return Promise.resolve(new Response("scoped"));
      },
    });
    try {
      const code = `return {
        setup() {
          const state = Vue.ref("pending");
          const scoped = Maieutics.useFetch();
          Promise.all([
            Object.values(Maieutics.context).join("-") || "anonymous",
            fetch("${location.origin}/canary").then(() => "open", () => typeof acquireVsCodeApi + ":" + typeof document),
            scoped("../other").then(() => "open", () => "denied"),
            scoped("/items",{headers:{Authorization:"blocked"}}).then(r=>r.text(),()=>"absent")
          ]).then(results => state.value = results.join(":"));
          scoped("/wait").catch(()=>{});
          return { state };
        },
        render() { return Vue.h("p", this.state); }
      };`;
      for (const grant of [undefined, { http, sessionId: "test", theme: "dark" as const }]) {
        const dispose = await host.mount(container, code, undefined, owner.signal, grant);
        if (dispose.state?.() !== "mounted") throw new Error(mode + " mount failed");
        if (container.textContent === "pending") {
          await new Promise<void>((resolve) => {
            const observer = new MutationObserver(() => {
              if (container.textContent !== "pending") {
                observer.disconnect();
                resolve();
              }
            });
            observer.observe(container, { subtree: true, childList: true, characterData: true });
          });
        }
        if (
          container.textContent !==
            (grant ? "test-dark" : "anonymous") + ":undefined:undefined:denied:" +
              (grant ? "scoped" : "absent")
        ) throw new Error(mode + ": " + container.textContent);
        dispose();
      }
      await cancelled.promise;
      if (calls !== 2) throw new Error("unexpected request");
      passed.push(mode + " scopes fetch and cancels on disposal");
      passed.push(mode + " isolates network, document and extension API");
      const actorContainer = document.createElement("div");
      document.body.append(actorContainer);
      let actorCalls = 0;
      let actorAborted = false;
      const actorDispose = await host.mount(
        actorContainer,
        `return {
          setup() {
            const state = Vue.ref("pending");
            const card = Maieutics.importActor("@acme/rate#card");
            (async () => {
              const waiting = card.wait().catch(() => {});
              try {
                for (let i = 0; i < 200; i++) await card.ping(i);
                await waiting;
                state.value = "complete";
              } catch (error) {
                state.value = "error";
              }
            })();
            return { state };
          },
          render() { return Vue.h("p", this.state); }
        };`,
        undefined,
        owner.signal,
        {
          http,
          sessionId: "test",
          actor: {
            call(request, signal) {
              if (request.method === "wait") {
                return new Promise((_, reject) => {
                  signal?.addEventListener("abort", () => {
                    actorAborted = true;
                    reject(signal.reason);
                  }, { once: true });
                });
              }
              actorCalls++;
              return Promise.resolve(encodeActorResultGraph(null));
            },
          },
        },
      );
      try {
        if (actorDispose.state?.() !== "failed") {
          await new Promise<void>((resolve, reject) => {
            const timeout = setTimeout(() => {
              observer.disconnect();
              reject(new Error(mode + " Actor rate limit did not fail the mount"));
            }, 1500);
            const observer = new MutationObserver(() => {
              if (actorDispose.state?.() === "failed") {
                clearTimeout(timeout);
                observer.disconnect();
                resolve();
              }
            });
            observer.observe(actorContainer, { attributes: true, childList: true, subtree: true });
          });
        }
        if (actorCalls >= 200 || !actorAborted) {
          throw new Error(mode + " Actor rate limit did not cancel the in-flight call");
        }
        passed.push(mode + " fails promptly on Actor rate limit");
      } finally {
        actorDispose();
        actorContainer.remove();
      }
      const reactiveContainer = document.createElement("div");
      document.body.append(reactiveContainer);
      let pushState:
        | ((next: { sessionId?: string; theme?: "light" | "dark" | "high-contrast" }) => void)
        | undefined;
      const emittedActions: Array<{ name: string; payload: unknown }> = [];
      const reactiveDispose = await host.mount(
        reactiveContainer,
        `return {
          setup() {
            const presenter = Maieutics.usePresenter();
            const reply = Vue.ref("waiting");
            presenter.emitAction("refresh", { ok: true }).then((v) => reply.value = String(v));
            return { state: presenter.state, reply };
          },
          render() { return Vue.h("p", this.state.theme + ":" + this.reply); }
        };`,
        undefined,
        owner.signal,
        {
          http,
          sessionId: "test",
          theme: "light",
          emitAction(name, payload) {
            emittedActions.push({ name, payload });
            return Promise.resolve("ack");
          },
          subscribeState(signal) {
            const queue: Array<{ sessionId?: string; theme?: "light" | "dark" | "high-contrast" }> =
              [];
            let wake: (() => void) | undefined;
            pushState = (next) => {
              queue.push(next);
              wake?.();
              wake = undefined;
            };
            signal?.addEventListener("abort", () => {
              wake?.();
              wake = undefined;
            }, { once: true });
            return {
              async *[Symbol.asyncIterator]() {
                while (!signal?.aborted) {
                  if (queue.length > 0) {
                    const next = queue.shift();
                    if (next) yield next;
                    continue;
                  }
                  await new Promise<void>((resolve) => {
                    wake = resolve;
                  });
                }
              },
            };
          },
        },
      );
      try {
        await new Promise<void>((resolve, reject) => {
          if (reactiveContainer.textContent === "light:ack") return resolve();
          const timeout = setTimeout(
            () =>
              reject(
                new Error(
                  mode + " reactive initial state timed out: " + reactiveContainer.textContent,
                ),
              ),
            1500,
          );
          const observer = new MutationObserver(() => {
            if (reactiveContainer.textContent === "light:ack") {
              clearTimeout(timeout);
              observer.disconnect();
              resolve();
            }
          });
          observer.observe(reactiveContainer, {
            subtree: true,
            childList: true,
            characterData: true,
          });
        });
        pushState?.({ sessionId: "test", theme: "dark" });
        await new Promise<void>((resolve, reject) => {
          if (reactiveContainer.textContent === "dark:ack") return resolve();
          const timeout = setTimeout(
            () =>
              reject(
                new Error(mode + " live state push timed out: " + reactiveContainer.textContent),
              ),
            1500,
          );
          const observer = new MutationObserver(() => {
            if (reactiveContainer.textContent === "dark:ack") {
              clearTimeout(timeout);
              observer.disconnect();
              resolve();
            }
          });
          observer.observe(reactiveContainer, {
            subtree: true,
            childList: true,
            characterData: true,
          });
        });
        if (emittedActions.length !== 1 || emittedActions[0].name !== "refresh") {
          throw new Error(mode + " emitAction mismatch");
        }
        passed.push(mode + " streams live reactive state and typed actions over actor-runtime");
      } finally {
        reactiveDispose();
        reactiveContainer.remove();
      }
    } finally {
      owner.abort();
      host.dispose();
      http.dispose();
      container.remove();
    }
  }
  return passed;
}
