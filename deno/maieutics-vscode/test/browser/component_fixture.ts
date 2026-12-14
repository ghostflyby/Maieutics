/// <reference lib="dom" />
import { createPluginHttpClient } from "../../../maieutics-output-client/pluginFetch.ts";
import { ProtectedComponents } from "../../../maieutics-output-client/protectedComponent.ts";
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
    } finally {
      owner.abort();
      host.dispose();
      http.dispose();
      container.remove();
    }
  }
  return passed;
}
