/**
 * Sandboxed plugin page (`iframe`) ↔ host page Actor bridge contract and
 * page-side connector.
 *
 * Plugin UI pages render inside an opaque-origin `iframe` (`sandbox="allow-scripts"`,
 * `Origin: null`) served from read-only `/plugin-ui/{pluginId}/...` routes.
 * After the `iframe` loads, the host injects a private `MessagePort` via
 * `postMessage`; both ends run `createActorConnection(fromMessagePort(port, { peerLimits }))`
 * with custom codecs and callbacks disabled so the host exposes only a minimal,
 * capability-scoped actor (live theme/session state and explicitly permitted actions)
 * without exposing bearer tokens, ambient cookies, or `Origin: null` write permissions.
 */

import {
  type ActorConnection,
  type ActorPeerLimits,
  createActorConnection,
  fromMessagePort,
} from "./actor-runtime/browser.ts";
import { readonly, type Ref, shallowRef } from "./vue_reactivity.ts";

/** Handshake message type sent by the host page to inject the private MessagePort. */
export const PLUGIN_PAGE_HANDSHAKE_TYPE = "maieutics:plugin-page-init";

/** Handshake protocol version. */
export const PLUGIN_PAGE_HANDSHAKE_VERSION = 1;

/** Untrusted-peer limits enforced on both ends of the plugin page iframe Actor channel. */
export const PLUGIN_PAGE_PEER_LIMITS: Readonly<ActorPeerLimits> = Object.freeze({
  maxChannels: 16,
  maxFrameBytes: 512 * 1024,
  maxMessagesPerSecond: 128,
  maxConcurrentCalls: 4,
});

/** Host color theme vocabulary shared with sandboxed plugin pages. */
export type PluginPageTheme = "light" | "dark" | "high-contrast";

/** Minimal, credential-free host state shared with a sandboxed plugin page. */
export interface PluginPageHostState {
  /** Plugin identifier owning the mounted page. */
  readonly pluginId: string;
  /** Current session identifier, when bound to a session. */
  readonly sessionId?: string;
  /** Active host color theme. */
  readonly theme: PluginPageTheme;
}

/** Typed action outcome returned from an explicitly permitted host action. */
export type PluginPageActionReply =
  | { readonly ok: true; readonly value: unknown }
  | { readonly ok: false; readonly error: { readonly code: string; readonly message: string } };

/** Capability-scoped host actor surface exposed to a sandboxed plugin page iframe. */
export interface PluginPageHostRpc {
  /** Host actor methods exposed over the injected MessagePort. */
  host: {
    /** Returns the current credential-free host state snapshot. */
    getState(): Promise<PluginPageHostState>;
    /** Subscribes to live host state updates until aborted or closed. */
    subscribeState(signal?: AbortSignal): Promise<AsyncIterable<PluginPageHostState>>;
    /** Invokes an explicitly permitted host action. */
    invokeAction(actionName: string, payload?: unknown): Promise<PluginPageActionReply>;
  };
}

/** Options for connecting a sandboxed plugin page to its host-injected MessagePort. */
export interface ConnectPluginPageOptions {
  /** Cancels waiting for the handshake and tears down the live connection on abort. */
  readonly signal?: AbortSignal;
  /** Maximum milliseconds to wait for the host's post-load MessagePort injection. */
  readonly timeoutMs?: number;
}

/** Live page-side handle to the host's capability-scoped Actor bridge. */
export interface PluginPageHostClient extends Disposable {
  /** Plugin identifier confirmed by the host handshake. */
  readonly pluginId: string;
  /** Readonly reactive Vue ref kept up to date by the host's state stream. */
  readonly state: Readonly<Ref<PluginPageHostState>>;
  /** Resolves once the host closes, reloads, revokes, or aborts the bridge. */
  readonly closed: Promise<unknown>;
  /** Aborts when the bridge closes. */
  readonly signal: AbortSignal;
  /** Invokes one explicitly permitted host action. Rejects with `{ code }` when denied. */
  invokeAction(actionName: string, payload?: unknown): Promise<unknown>;
  /** Closes the Actor connection and underlying MessagePort deterministically. */
  close(): void;
}

interface PageMessageScope {
  readonly parent?: unknown;
  addEventListener(type: "message", listener: (event: MessageEvent) => void): void;
  removeEventListener(type: "message", listener: (event: MessageEvent) => void): void;
}

/**
 * Awaits the host page's post-load `MessagePort` injection inside a sandboxed
 * `/plugin-ui/{pluginId}/...` `iframe` and opens a `peerLimits`-guarded Actor
 * connection to the host's capability-scoped actor.
 */
export async function connectPluginPageHost(
  options: ConnectPluginPageOptions = {},
): Promise<PluginPageHostClient> {
  const timeoutMs = options.timeoutMs ?? 10_000;
  options.signal?.throwIfAborted();
  const scope = globalThis as unknown as PageMessageScope;

  const handshake = await new Promise<{ pluginId: string; port: MessagePort }>(
    (resolve, reject) => {
      let settled = false;
      const cleanup = () => {
        scope.removeEventListener("message", onMessage);
        options.signal?.removeEventListener("abort", onAbort);
        clearTimeout(timer);
      };
      const fail = (error: unknown) => {
        if (settled) return;
        settled = true;
        cleanup();
        reject(error);
      };
      const onAbort = () => fail(options.signal?.reason ?? new Error("plugin_page_aborted"));
      const timer = setTimeout(
        () => fail(new Error("plugin_page_handshake_timeout")),
        timeoutMs,
      );
      const onMessage = (event: MessageEvent) => {
        if (settled) return;
        if (
          typeof scope.parent !== "undefined" &&
          scope.parent !== null &&
          event.source !== scope.parent
        ) {
          return;
        }
        const data = event.data as Record<string, unknown> | null | undefined;
        if (
          !data || typeof data !== "object" ||
          data.type !== PLUGIN_PAGE_HANDSHAKE_TYPE ||
          data.version !== PLUGIN_PAGE_HANDSHAKE_VERSION ||
          typeof data.pluginId !== "string" || data.pluginId.length === 0 ||
          data.pluginId.length > 128 ||
          event.ports.length !== 1 || !(event.ports[0] instanceof MessagePort)
        ) {
          return;
        }
        settled = true;
        cleanup();
        resolve({ pluginId: data.pluginId, port: event.ports[0] });
      };
      options.signal?.addEventListener("abort", onAbort, { once: true });
      scope.addEventListener("message", onMessage);
    },
  );

  const lifetime = new AbortController();
  const signal = options.signal
    ? AbortSignal.any([lifetime.signal, options.signal])
    : lifetime.signal;
  const transport = fromMessagePort(handshake.port, {
    peerLimits: PLUGIN_PAGE_PEER_LIMITS,
  });
  const connection: ActorConnection<PluginPageHostRpc> = createActorConnection<PluginPageHostRpc>(
    transport,
    {
      signal,
      maxPendingCalls: PLUGIN_PAGE_PEER_LIMITS.maxConcurrentCalls,
    },
  );
  try {
    await connection.ready;
    const host = connection.actor("host");
    const initial = await host.getState();
    const stateRef = shallowRef<PluginPageHostState>(Object.freeze({ ...initial }));
    const updates = await host.subscribeState(connection.signal);
    void (async () => {
      try {
        for await (const next of updates) {
          if (connection.signal.aborted) break;
          stateRef.value = Object.freeze({ ...next });
        }
      } catch {
        /* Stream ends cleanly when the host closes or revokes the bridge. */
      }
    })();

    const close = () => {
      if (!lifetime.signal.aborted) lifetime.abort();
      connection.close();
    };
    return {
      pluginId: handshake.pluginId,
      state: readonly(stateRef),
      closed: connection.closed,
      signal: connection.signal,
      async invokeAction(actionName: string, payload?: unknown): Promise<unknown> {
        const reply = await host.invokeAction(actionName, payload);
        if (reply.ok) return reply.value;
        throw Object.assign(
          new Error(reply.error?.message || "plugin_action_failed"),
          { code: reply.error?.code || "plugin_action_failed" },
        );
      },
      close,
      [Symbol.dispose]: close,
    };
  } catch (error) {
    connection.close(error);
    throw error;
  }
}
