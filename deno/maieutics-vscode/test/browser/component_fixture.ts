/// <reference lib="dom" />
import { createPluginHttpClient } from "../../../maieutics-output-client/pluginFetch.ts";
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
    } finally {
      owner.abort();
      host.dispose();
      http.dispose();
      container.remove();
    }
  }
  return passed;
}
