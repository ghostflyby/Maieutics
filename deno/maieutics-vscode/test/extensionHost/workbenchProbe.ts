import * as vscode from "vscode";
import { readFile } from "node:fs/promises";
import { waitForStartup } from "../../startupWait.ts";

interface Context {
  id: number;
  origin: string;
  auxData?: { isDefault?: boolean };
}

/** Inspects the isolated test workbench, including its cross-origin webviews. */
export async function openWorkbenchProbe(signal: AbortSignal) {
  const portFile = vscode.workspace.getConfiguration("maieutics")
    .get<string>("testDevToolsPortFile");
  if (!portFile) throw new Error("The isolated workbench did not supply its debugging port");
  const port = Number((await readFile(portFile, "utf8")).split("\n")[0]);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error("Invalid workbench port");
  }
  const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal })).json() as {
    url: string;
    webSocketDebuggerUrl?: string;
  }[];
  const target = targets.find((entry) => /workbench(?:\.html|\/)/.test(entry.url));
  if (!target?.webSocketDebuggerUrl) throw new Error("No workbench debug target");

  const socket = new WebSocket(target.webSocketDebuggerUrl);
  const started = Promise.withResolvers<void>();
  const pending = new Map<number, ReturnType<typeof Promise.withResolvers<unknown>>>();
  const contexts = new Map<string, { context: Context; sessionId?: string }>();
  const listeners = new Set<(context: Context, sessionId?: string) => void>();
  const targetsSeen = new Set<string>();
  let lastId = 0;
  const close = () => socket.close();
  socket.addEventListener("open", () => started.resolve(), { once: true });
  socket.addEventListener("error", () => started.reject(new Error("Workbench socket failed")), {
    once: true,
  });
  socket.addEventListener("close", () => {
    signal.removeEventListener("abort", close);
    for (const reply of pending.values()) reply.reject(new Error("Workbench socket closed"));
    pending.clear();
  }, { once: true });
  signal.addEventListener("abort", close, { once: true });

  function send(method: string, params?: object, sessionId?: string): Promise<unknown> {
    if (socket.readyState !== WebSocket.OPEN) {
      return Promise.reject(new Error("Workbench socket closed"));
    }
    const id = ++lastId;
    const reply = Promise.withResolvers<unknown>();
    pending.set(id, reply);
    socket.send(JSON.stringify({ id, method, params, sessionId }));
    return reply.promise;
  }
  const enable = (sessionId?: string) =>
    Promise.all([
      send("Runtime.enable", undefined, sessionId),
      send("Target.setAutoAttach", {
        autoAttach: true,
        flatten: true,
        waitForDebuggerOnStart: false,
      }, sessionId),
    ]);
  socket.addEventListener("message", ({ data }) => {
    const message = JSON.parse(String(data));
    const session = message.sessionId as string | undefined;
    const key = (id: number) => `${session ?? ""}:${id}`;
    if (message.id) {
      const reply = pending.get(message.id);
      pending.delete(message.id);
      if (message.error) reply?.reject(new Error(message.error.message));
      else reply?.resolve(message.result);
    } else if (message.method === "Target.attachedToTarget") {
      const { type, url } = message.params.targetInfo;
      targetsSeen.add(`${type} ${String(url).split("?")[0]}`);
      if (type !== "iframe") return;
      // A frame may disappear as the user switches tabs.
      void enable(message.params.sessionId).catch(() => {});
    } else if (message.method === "Runtime.executionContextCreated") {
      const context = message.params.context as Context;
      if (!context.auxData?.isDefault) return;
      contexts.set(key(context.id), { context, sessionId: session });
      for (const listener of listeners) listener(context, session);
    } else if (message.method === "Runtime.executionContextDestroyed") {
      contexts.delete(key(message.params.executionContextId));
    } else if (
      message.method === "Runtime.executionContextsCleared" ||
      message.method === "Target.detachedFromTarget"
    ) {
      const cleared = message.params?.sessionId ?? session;
      for (const [id, entry] of contexts) {
        if (entry.sessionId === cleared) contexts.delete(id);
      }
    }
  });
  try {
    await waitForStartup(started.promise, signal);
    await waitForStartup(enable(), signal);
  } catch (error) {
    close();
    throw error;
  }
  return {
    async inspect<T>(expression: string, select: (value: unknown) => value is T): Promise<T> {
      const answer = Promise.withResolvers<T>();
      const failures = new Set<string>();
      const states = new Set<string>();
      const evaluate = (context: Context, sessionId?: string) => {
        void send("Runtime.evaluate", {
          contextId: context.id,
          expression: `JSON.stringify({
            protocol: location.protocol, origin: globalThis.origin,
            configured: !!document.getElementById("configuration"),
            status: document.getElementById("status")?.textContent,
            frames: [...document.querySelectorAll("iframe")].map(frame => [
              frame.id, !!frame.contentDocument?.getElementById("configuration"),
              frame.contentDocument?.getElementById("status")?.textContent,
            ]),
          })`,
          returnByValue: true,
        }, sessionId).then((response) => {
          const value = (response as { result?: { value?: string } }).result?.value;
          if (value) states.add(value);
        }).catch(() => {});
        void send("Runtime.evaluate", {
          contextId: context.id,
          expression,
          awaitPromise: true,
          returnByValue: true,
        }, sessionId).then((response) => {
          const reply = response as {
            result?: { value?: unknown; description?: string };
            exceptionDetails?: unknown;
          };
          if (reply.exceptionDetails && reply.result?.description) {
            failures.add(reply.result.description);
          }
          const value = reply.result?.value;
          if (select(value)) answer.resolve(value);
        }).catch((error) => failures.add(String(error)));
      };
      listeners.add(evaluate);
      for (const entry of contexts.values()) evaluate(entry.context, entry.sessionId);
      try {
        return await waitForStartup(answer.promise, signal);
      } catch (error) {
        throw new Error(
          `Workbench observation failed. States: ${[...states].join(", ")}. Frames: ${
            [...contexts.values()].map(({ context }) => context.origin).join(", ")
          }. Targets: ${[...targetsSeen].join(", ")}. Evaluation: ${[...failures].join(", ")}`,
          { cause: error },
        );
      } finally {
        listeners.delete(evaluate);
      }
    },
    dispose: close,
  };
}

export function waitForQuickPick(
  probe: Awaited<ReturnType<typeof openWorkbenchProbe>>,
  title: string,
): Promise<true> {
  return probe.inspect(
    `new Promise(resolve => {
    if (location.protocol !== "vscode-file:") return resolve(null);
    const inspect = () => {
      const widget = document.querySelector(".quick-input-widget");
      const labels = [widget?.querySelector(".quick-input-title")?.textContent,
        widget?.querySelector("input")?.placeholder];
      if (widget?.getBoundingClientRect().height &&
          labels.some(label => label?.includes(${JSON.stringify(title)}))) {
        observer.disconnect();
        resolve(true);
      }
    };
    const observer = new MutationObserver(inspect);
    observer.observe(document, { attributes: true, subtree: true, childList: true, characterData: true });
    inspect();
  })`,
    (value): value is true => value === true,
  );
}

export function waitForQuickPickClosed(
  probe: Awaited<ReturnType<typeof openWorkbenchProbe>>,
  title: string,
): Promise<true> {
  return probe.inspect(
    `new Promise(resolve => {
    if (location.protocol !== "vscode-file:") return resolve(null);
    const inspect = () => {
      const widget = document.querySelector(".quick-input-widget");
      const labels = [widget?.querySelector(".quick-input-title")?.textContent,
        widget?.querySelector("input")?.placeholder];
      if (!widget?.getBoundingClientRect().height ||
          !labels.some(label => label?.includes(${JSON.stringify(title)}))) {
        observer.disconnect();
        resolve(true);
      }
    };
    const observer = new MutationObserver(inspect);
    observer.observe(document, { attributes: true, subtree: true, childList: true, characterData: true });
    inspect();
  })`,
    (value): value is true => value === true,
  );
}

/** Snapshot of a loaded conversation Webview for failure diagnostics. */
export async function inspectConversationWebview(signal: AbortSignal): Promise<string> {
  const probe = await openWorkbenchProbe(signal);
  try {
    return await probe.inspect(
      `location.protocol === "vscode-webview:" ? JSON.stringify({
        title: document.title,
        status: document.getElementById("status")?.textContent,
        notice: document.getElementById("notice")?.textContent,
        configuration: document.getElementById("configuration")?.textContent?.slice(0, 160),
        cancel: (() => {
          const button = document.getElementById("cancel");
          return button && { hidden: button.hidden, disabled: button.disabled };
        })(),
        textarea: (() => {
          const editor = document.querySelector("textarea");
          return editor && { disabled: editor.disabled, value: editor.value.slice(0, 80) };
        })(),
        entries: [...document.querySelectorAll("[data-entry-id]")]
          .slice(0, 8).map(node => node.getAttribute("data-entry-id")),
        texts: [...document.querySelectorAll(".mui-text")].slice(0, 4)
          .map(node => node.textContent?.slice(0, 60)),
        errors: [...document.querySelectorAll(".mui-error")].map(node => node.textContent),
        viewport: (() => {
          const viewport = document.querySelector(".mui-viewport");
          return viewport && {
            scrollTop: viewport.scrollTop,
            scrollHeight: viewport.scrollHeight,
            clientHeight: viewport.clientHeight,
          };
        })(),
      }) : null`,
      (value): value is string =>
        typeof value === "string" && value.startsWith('{"title"') && value.length > 2,
    );
  } finally {
    probe.dispose();
  }
}
