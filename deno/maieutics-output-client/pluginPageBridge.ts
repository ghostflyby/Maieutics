/// <reference lib="dom" />
import {
  type ActorConnection,
  createActorConnection,
  fromMessagePort,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import {
  PLUGIN_PAGE_HANDSHAKE_TYPE,
  PLUGIN_PAGE_HANDSHAKE_VERSION,
  PLUGIN_PAGE_PEER_LIMITS,
  type PluginPageActionReply,
  type PluginPageHostRpc,
  type PluginPageHostState,
  type PluginPageTheme,
} from "../maieutics-plugin-sdk/page_bridge.ts";

export {
  PLUGIN_PAGE_HANDSHAKE_TYPE,
  PLUGIN_PAGE_HANDSHAKE_VERSION,
  PLUGIN_PAGE_PEER_LIMITS,
  type PluginPageActionReply,
  type PluginPageHostRpc,
  type PluginPageHostState,
  type PluginPageTheme,
};

/** Options for attaching a capability-scoped Actor bridge to a sandboxed plugin page iframe. */
export interface PluginPageBridgeOptions {
  /** Approved plugin identifier owning this iframe surface. */
  readonly pluginId: string;
  /** Optional session identifier exposed to the page. */
  readonly sessionId?: string;
  /** Initial host color theme. */
  readonly theme: PluginPageTheme;
  /** Explicit allowlist of action names the iframe may invoke (empty by default). */
  readonly permittedActions?: readonly string[];
  /** Host callback invoked only for explicitly permitted actions. */
  readonly invokeAction?: (
    actionName: string,
    payload: unknown,
    signal: AbortSignal,
  ) => Promise<unknown>;
  /** Cancelling this signal (unmount, reload, or approval revocation) tears down the bridge. */
  readonly signal?: AbortSignal;
  /** Called whenever a live bridge connection terminates (quota violation, reload, or revoke). */
  readonly onConnectionClosed?: (reason: unknown) => void;
  /** Whether to reset `iframe.src` to `about:blank` when revoked or disposed (default true). */
  readonly blankOnTeardown?: boolean;
}

/** Explicit lifecycle handle owning the MessagePort and ActorConnection for one plugin iframe. */
export interface PluginPageBridgeHandle extends Disposable {
  /** Updates live theme/session state and pushes the snapshot to active subscribers. */
  updateState(patch: Partial<Pick<PluginPageHostState, "sessionId" | "theme">>): void;
  /** Immediately revokes the bridge, closes active ports/connections, and unloads the iframe. */
  revoke(reason?: string): void;
  /** Tears down the bridge deterministically (idempotent). */
  dispose(): void;
  /** True after revoke() or dispose(). */
  readonly disposed: boolean;
  /** Number of post-load port handshakes injected for this iframe. */
  readonly generation: number;
}

const ACTION_NAME_PATTERN = /^[A-Za-z][A-Za-z0-9_-]{0,63}$/;

interface StateSubscriber {
  push(snapshot: PluginPageHostState): void;
  close(): void;
}

/**
 * Attaches the post-load `MessagePort` Actor bridge to an opaque-origin plugin
 * page `iframe` (`sandbox="allow-scripts"`, never `allow-same-origin`).
 *
 * Every `load` event rotates to a fresh `MessageChannel` and closes any prior
 * connection; unmount, reload, or approval revocation deterministically tears
 * down the `MessagePort`, `ActorConnection`, and `iframe`.
 */
export function attachPluginPageBridge(
  iframe: HTMLIFrameElement,
  options: PluginPageBridgeOptions,
): PluginPageBridgeHandle {
  if (!options.pluginId || options.pluginId.length > 128) {
    throw new TypeError("plugin_page_invalid_plugin");
  }
  if (!iframe.sandbox.contains("allow-scripts") || iframe.sandbox.contains("allow-same-origin")) {
    throw new Error("plugin_page_sandbox_policy");
  }

  const permitted = new Set(
    (options.permittedActions ?? []).filter((name) => ACTION_NAME_PATTERN.test(name)),
  );
  const lifetime = new AbortController();
  let state: PluginPageHostState = Object.freeze({
    pluginId: options.pluginId,
    ...(options.sessionId === undefined ? {} : { sessionId: options.sessionId }),
    theme: options.theme,
  });

  let disposed = false;
  let generation = 0;
  let activeConnection: ActorConnection<Record<string, never>> | undefined;
  let activeTransport: ReturnType<typeof fromMessagePort> | undefined;
  let activeController: AbortController | undefined;
  const subscribers = new Set<StateSubscriber>();

  const teardownActive = (reason?: unknown) => {
    const controller = activeController;
    const connection = activeConnection;
    const transport = activeTransport;
    activeController = undefined;
    activeConnection = undefined;
    activeTransport = undefined;
    for (const subscriber of [...subscribers]) subscriber.close();
    subscribers.clear();
    try {
      if (transport && !transport.closed) transport.send({ type: "dispose" });
    } catch {
      /* Transport already closed. */
    }
    controller?.abort(reason);
    if (connection !== undefined) {
      connection.close(reason);
      void connection.completion.catch(() => {});
    }
  };

  const createStateStream = (streamSignal: AbortSignal): AsyncIterable<PluginPageHostState> => {
    const queue: PluginPageHostState[] = [state];
    let closed = false;
    let wake: (() => void) | undefined;
    const subscriber: StateSubscriber = {
      push(snapshot) {
        if (closed) return;
        // Keep latest snapshot bounded to prevent slow-consumer backlog.
        if (queue.length >= 16) queue.shift();
        queue.push(snapshot);
        const resolve = wake;
        wake = undefined;
        resolve?.();
      },
      close() {
        if (closed) return;
        closed = true;
        const resolve = wake;
        wake = undefined;
        resolve?.();
      },
    };
    subscribers.add(subscriber);
    const onAbort = () => subscriber.close();
    if (streamSignal.aborted) subscriber.close();
    else streamSignal.addEventListener("abort", onAbort, { once: true });
    return {
      async *[Symbol.asyncIterator]() {
        try {
          while (true) {
            while (queue.length > 0) {
              yield queue.shift()!;
            }
            if (closed || streamSignal.aborted) return;
            await new Promise<void>((resolve) => {
              wake = resolve;
            });
          }
        } finally {
          closed = true;
          subscribers.delete(subscriber);
          streamSignal.removeEventListener("abort", onAbort);
        }
      },
    };
  };

  const injectPort = () => {
    if (disposed || lifetime.signal.aborted) return;
    if (!iframe.sandbox.contains("allow-scripts") || iframe.sandbox.contains("allow-same-origin")) {
      teardown("plugin_page_sandbox_policy");
      return;
    }
    const targetWindow = iframe.contentWindow;
    if (!targetWindow) return;

    teardownActive(new Error("plugin_page_reloaded"));
    const currentGeneration = ++generation;
    const connectionController = new AbortController();
    activeController = connectionController;
    const connectionSignal = AbortSignal.any([lifetime.signal, connectionController.signal]);
    const channel = new MessageChannel();

    const hostApi: PluginPageHostRpc["host"] = {
      getState() {
        return Promise.resolve(state);
      },
      subscribeState(callerSignal) {
        const streamSignal = callerSignal
          ? AbortSignal.any([connectionSignal, callerSignal])
          : connectionSignal;
        return Promise.resolve(createStateStream(streamSignal));
      },
      async invokeAction(actionName, payload): Promise<PluginPageActionReply> {
        if (
          typeof actionName !== "string" || !ACTION_NAME_PATTERN.test(actionName) ||
          !permitted.has(actionName) || options.invokeAction === undefined
        ) {
          return {
            ok: false,
            error: {
              code: "action_denied",
              message: "The requested plugin page action is not permitted.",
            },
          };
        }
        try {
          const result = await options.invokeAction(actionName, payload, connectionSignal);
          return { ok: true, value: result ?? null };
        } catch (error) {
          return {
            ok: false,
            error: {
              code: typeof (error as { code?: unknown })?.code === "string"
                ? (error as { code: string }).code.slice(0, 64)
                : "action_failed",
              message: error instanceof Error ? error.message.slice(0, 256) : "action_failed",
            },
          };
        }
      },
    };

    const transport = fromMessagePort(channel.port1, {
      peerLimits: PLUGIN_PAGE_PEER_LIMITS,
    });
    activeTransport = transport;
    const connection = createActorConnection<Record<string, never>>(transport, {
      actors: { host: hostApi },
      maxPendingCalls: PLUGIN_PAGE_PEER_LIMITS.maxConcurrentCalls,
      signal: connectionSignal,
    });
    activeConnection = connection;
    void connection.closed.then((reason) => {
      if (currentGeneration !== generation) return;
      if (activeConnection === connection) {
        activeConnection = undefined;
        activeTransport = undefined;
        activeController = undefined;
        for (const subscriber of [...subscribers]) subscriber.close();
        subscribers.clear();
      }
      options.onConnectionClosed?.(reason);
    });
    void connection.completion.catch(() => {});

    try {
      // Opaque-origin sandboxed iframes (`Origin: null`) require targetOrigin "*";
      // delivery is bound to `iframe.contentWindow` and an unforgeable private MessagePort.
      targetWindow.postMessage(
        {
          type: PLUGIN_PAGE_HANDSHAKE_TYPE,
          version: PLUGIN_PAGE_HANDSHAKE_VERSION,
          pluginId: options.pluginId,
        },
        "*",
        [channel.port2],
      );
    } catch (error) {
      channel.port2.close();
      teardownActive(error);
    }
  };

  const teardown = (reason?: unknown) => {
    if (disposed) return;
    disposed = true;
    iframe.removeEventListener("load", injectPort);
    options.signal?.removeEventListener("abort", onSignalAbort);
    teardownActive(reason);
    lifetime.abort(reason);
    if (options.blankOnTeardown !== false) {
      try {
        iframe.src = "about:blank";
      } catch {
        /* A detached iframe may already be unloaded. */
      }
    }
  };

  const onSignalAbort = () => teardown(options.signal?.reason ?? "plugin_page_revoked");
  if (options.signal?.aborted) {
    teardown(options.signal.reason);
  } else {
    options.signal?.addEventListener("abort", onSignalAbort, { once: true });
    iframe.addEventListener("load", injectPort);
  }

  return {
    updateState(patch) {
      if (disposed) return;
      const nextSession = "sessionId" in patch ? patch.sessionId : state.sessionId;
      const nextTheme = patch.theme ?? state.theme;
      if (nextSession === state.sessionId && nextTheme === state.theme) return;
      state = Object.freeze({
        pluginId: options.pluginId,
        ...(nextSession === undefined ? {} : { sessionId: nextSession }),
        theme: nextTheme,
      });
      for (const subscriber of subscribers) subscriber.push(state);
    },
    revoke(reason = "plugin_page_revoked") {
      teardown(reason);
    },
    dispose() {
      teardown("plugin_page_disposed");
    },
    get disposed() {
      return disposed;
    },
    get generation() {
      return generation;
    },
    [Symbol.dispose]() {
      teardown("plugin_page_disposed");
    },
  };
}
