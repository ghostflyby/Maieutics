/// <reference lib="dom" />
import type { ComponentChannel } from "../../maieutics-output-client/protectedComponent.ts";

/** Blob workers inherit their creator's CSP. A sandboxed creator drops the Webview's
 * connection grants before starting the component, and retains only a private port. */
export function componentChannel(source: string, nonce: string): ComponentChannel {
  if (!source || !/^[a-z0-9-]+$/i.test(nonce)) throw new Error("component_worker_unavailable");
  const frame = document.createElement("iframe");
  frame.hidden = true;
  frame.sandbox.add("allow-scripts");
  const { port1, port2 } = new MessageChannel();
  let closed = false;
  const channel: ComponentChannel = {
    postMessage(message, transfer) {
      if (transfer === undefined) port1.postMessage(message);
      else port1.postMessage(message, transfer);
    },
    onmessage: null,
    onmessageerror: null,
    onerror: null,
    terminate() {
      closed = true;
      port1.close();
      frame.remove();
    },
  };
  port1.onmessage = (event) => channel.onmessage?.(event);
  port1.onmessageerror = (event) => channel.onmessageerror?.(event);
  frame.onload = () => {
    if (!closed) frame.contentWindow?.postMessage(source, "*", [port2]);
  };
  frame.srcdoc = `<!doctype html><meta http-equiv="Content-Security-Policy"
    content="default-src 'none'; connect-src 'none'; worker-src blob:; script-src 'nonce-${nonce}' blob:">
    <script nonce="${nonce}">
    addEventListener("message", event => {
      if (event.source !== parent || !event.ports[0]) return;
      const port = event.ports[0];
      const url = URL.createObjectURL(new Blob([event.data], {type:"text/javascript"}));
      const worker = new Worker(url);
      worker.onmessage = event => port.postMessage(event.data, [...event.ports]);
      worker.onerror = worker.onmessageerror = () => port.postMessage({type:"failed",version:1});
      port.onmessage = event => worker.postMessage(event.data, [...event.ports]);
      addEventListener("pagehide", () => { worker.terminate(); URL.revokeObjectURL(url); }, {once:true});
    }, {once:true});
    </script>`;
  document.body.appendChild(frame);
  return channel;
}
