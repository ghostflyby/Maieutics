/// <reference lib="dom" />
import { assert, assertEquals, assertRejects } from "@std/assert";
import { watch } from "../maieutics-plugin-sdk/vue_reactivity.ts";
import {
  attachPluginPageBridge,
  PLUGIN_PAGE_HANDSHAKE_TYPE,
  PLUGIN_PAGE_HANDSHAKE_VERSION,
} from "./pluginPageBridge.ts";
import { connectPluginPageHost } from "../maieutics-plugin-sdk/page_bridge.ts";

function createFakeSandboxIframe(sandboxTokens: readonly string[]) {
  const listeners = new Map<string, Set<EventListener>>();
  const tokenSet = new Set(sandboxTokens);
  const posted: Array<{ data: unknown; targetOrigin: string; ports: MessagePort[] }> = [];
  let onPostMessage:
    | ((data: unknown, targetOrigin: string, transfer: Transferable[]) => void)
    | undefined;

  const contentWindow = {
    postMessage(data: unknown, targetOrigin: string, transfer: Transferable[] = []) {
      const ports = transfer.filter((item): item is MessagePort => item instanceof MessagePort);
      posted.push({ data, targetOrigin, ports });
      onPostMessage?.(data, targetOrigin, transfer);
    },
  };

  const iframe = {
    src: "/plugin-ui/demo/grant/index.html",
    contentWindow,
    sandbox: {
      contains(token: string) {
        return tokenSet.has(token);
      },
    },
    addEventListener(type: string, listener: EventListener) {
      let set = listeners.get(type);
      if (!set) {
        set = new Set();
        listeners.set(type, set);
      }
      set.add(listener);
    },
    removeEventListener(type: string, listener: EventListener) {
      listeners.get(type)?.delete(listener);
    },
    dispatchLoad() {
      const event = new Event("load");
      for (const listener of [...(listeners.get("load") ?? [])]) {
        listener(event);
      }
    },
  };

  return {
    iframe: iframe as unknown as HTMLIFrameElement,
    raw: iframe,
    posted,
    setOnPostMessage(
      fn: ((data: unknown, targetOrigin: string, transfer: Transferable[]) => void) | undefined,
    ) {
      onPostMessage = fn;
    },
  };
}

function connectInSimulatedPage(
  dispatchPort: (deliver: (event: MessageEvent) => void) => void,
) {
  const scope = globalThis as unknown as {
    parent?: unknown;
    addEventListener(type: string, listener: (ev: MessageEvent) => void): void;
    removeEventListener(type: string, listener: (ev: MessageEvent) => void): void;
  };
  const previousParent = scope.parent;
  const fakeParent = {};
  scope.parent = fakeParent;
  const originalAdd = scope.addEventListener.bind(globalThis);
  const originalRemove = scope.removeEventListener.bind(globalThis);
  const localListeners = new Set<(ev: MessageEvent) => void>();
  scope.addEventListener = (type: string, listener: (ev: MessageEvent) => void) => {
    if (type === "message") localListeners.add(listener);
    else originalAdd(type, listener);
  };
  scope.removeEventListener = (type: string, listener: (ev: MessageEvent) => void) => {
    if (type === "message") localListeners.delete(listener);
    else originalRemove(type, listener);
  };

  const promise = connectPluginPageHost({ timeoutMs: 2_000 });
  dispatchPort((event) => {
    for (const listener of [...localListeners]) listener(event);
  });

  return promise.finally(() => {
    scope.addEventListener = originalAdd;
    scope.removeEventListener = originalRemove;
    scope.parent = previousParent;
  });
}

Deno.test("attachPluginPageBridge enforces sandbox=allow-scripts without allow-same-origin", () => {
  const noScripts = createFakeSandboxIframe([]);
  let threw = false;
  try {
    attachPluginPageBridge(noScripts.iframe, {
      pluginId: "demo",
      theme: "light",
    });
  } catch {
    threw = true;
  }
  assertEquals(threw, true);

  const sameOrigin = createFakeSandboxIframe(["allow-scripts", "allow-same-origin"]);
  threw = false;
  try {
    attachPluginPageBridge(sameOrigin.iframe, {
      pluginId: "demo",
      theme: "light",
    });
  } catch {
    threw = true;
  }
  assertEquals(threw, true);
});

Deno.test("plugin page iframe bridge streams live state, enforces action allowlist, rotates on reload, and tears down on revoke", async () => {
  const fake = createFakeSandboxIframe(["allow-scripts"]);
  const actionLog: Array<{ name: string; payload: unknown }> = [];
  const bridge = attachPluginPageBridge(fake.iframe, {
    pluginId: "demo",
    sessionId: "s1",
    theme: "light",
    permittedActions: ["ping"],
    invokeAction(actionName, payload) {
      actionLog.push({ name: actionName, payload });
      return Promise.resolve({ echo: payload });
    },
  });

  try {
    // 1. First load handshake
    const client1 = await connectInSimulatedPage((deliver) => {
      fake.setOnPostMessage((data, targetOrigin, transfer) => {
        assertEquals(targetOrigin, "*");
        const port = transfer[0] as MessagePort;
        const msg = data as Record<string, unknown>;
        assertEquals(msg.type, PLUGIN_PAGE_HANDSHAKE_TYPE);
        assertEquals(msg.version, PLUGIN_PAGE_HANDSHAKE_VERSION);
        assertEquals(msg.pluginId, "demo");
        const scope = globalThis as unknown as { parent: unknown };
        deliver({ data, ports: [port], source: scope.parent } as unknown as MessageEvent);
      });
      fake.raw.dispatchLoad();
    });

    assertEquals(client1.pluginId, "demo");
    assertEquals(client1.state.value, { pluginId: "demo", sessionId: "s1", theme: "light" });

    // Live reactive state updates (await Vue watch signal, no polling)
    const darkObserved = Promise.withResolvers<void>();
    const stopWatch = watch(client1.state, (next) => {
      if (next.theme === "dark") darkObserved.resolve();
    });
    bridge.updateState({ sessionId: "s2", theme: "dark" });
    await darkObserved.promise;
    stopWatch();
    assertEquals(client1.state.value, { pluginId: "demo", sessionId: "s2", theme: "dark" });

    // Permitted action succeeds
    const reply = await client1.invokeAction("ping", { n: 42 });
    assertEquals(reply, { echo: { n: 42 } });
    assertEquals(actionLog, [{ name: "ping", payload: { n: 42 } }]);

    // Unlisted action is denied by default
    const denied = await assertRejects(() => client1.invokeAction("deleteEverything", {}));
    assertEquals((denied as Error & { code?: string }).code, "action_denied");

    // 2. Reload rotates to a fresh MessagePort and closes client1
    const client2 = await connectInSimulatedPage((deliver) => {
      fake.setOnPostMessage((data, _targetOrigin, transfer) => {
        const port = transfer[0] as MessagePort;
        const scope = globalThis as unknown as { parent: unknown };
        deliver({ data, ports: [port], source: scope.parent } as unknown as MessageEvent);
      });
      fake.raw.dispatchLoad();
    });
    await client1.closed;
    assertEquals(client1.signal.aborted, true);
    assertEquals(client2.state.value, { pluginId: "demo", sessionId: "s2", theme: "dark" });

    // 3. Approval revocation tears down connection and blanks iframe
    bridge.revoke();
    await client2.closed;
    assertEquals(client2.signal.aborted, true);
    assertEquals(fake.raw.src, "about:blank");
    assert(bridge.disposed);
    assertEquals(bridge.generation, 2);
  } finally {
    bridge.dispose();
  }
});
