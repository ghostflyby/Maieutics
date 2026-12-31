/// <reference lib="dom" />
import { createHostStateStream } from "./componentProtocol.ts";
import type { ProtectedComponents } from "./protectedComponent.ts";
import { syncOutputStylesheet } from "./renderDom.ts";

export interface PresenterComponent {
  readonly presenter: string;
  readonly pluginId?: string;
  readonly commId?: string;
  readonly props: Readonly<Record<string, unknown>>;
}

interface PresenterTransport {
  components: Pick<ProtectedComponents, "mount">;
  sessionId: string;
  stylesheet: string;
  readTheme(): "light" | "dark" | "high-contrast";
  observeTheme(notify: () => void): () => void;
  load(pluginId: string, name: string, signal: AbortSignal): Promise<{
    version: number;
    code: string;
    css: string;
  }>;
  action(
    request: {
      pluginId: string;
      presenterName: string;
      commId?: string;
      transcriptCallId?: string;
      actionName: string;
      payload: unknown;
    },
    signal: AbortSignal,
  ): Promise<{ ok: boolean; value?: unknown; code?: string; message?: string }>;
}

export async function mountPresenterComponent(
  mountRoot: HTMLElement,
  component: PresenterComponent,
  signal: AbortSignal,
  transport: PresenterTransport,
): Promise<() => void> {
  const pluginId = component.pluginId;
  if (!pluginId) throw new Error("component_unavailable");
  signal.throwIfAborted();
  const compiled = await transport.load(pluginId, component.presenter, signal);
  signal.throwIfAborted();
  if (
    compiled?.version !== 1 || typeof compiled.code !== "string" ||
    compiled.code.length === 0 || compiled.code.length > 400_000 ||
    typeof compiled.css !== "string" || compiled.css.length > 48_000
  ) throw new Error("component_invalid");
  const root = mountRoot.getRootNode();
  if (root instanceof ShadowRoot) {
    const sheet = syncOutputStylesheet(root, transport.stylesheet);
    if (sheet && sheet.parentNode !== root) root.insertBefore(sheet, root.firstChild);
  }
  let style: HTMLStyleElement | undefined;
  if (compiled.css.length > 0) {
    style = document.createElement("style");
    style.textContent = compiled.css;
    if (root instanceof ShadowRoot) root.append(style);
    else mountRoot.append(style);
  }
  const context = Object.freeze({
    presenter: component.presenter,
    pluginId: component.pluginId,
    commId: component.commId,
    props: component.props,
  });
  try {
    const dispose = await transport.components.mount(mountRoot, compiled.code, undefined, signal, {
      sessionId: transport.sessionId,
      theme: transport.readTheme(),
      subscribeState: (subSignal) =>
        createHostStateStream(
          () => ({ sessionId: transport.sessionId, theme: transport.readTheme() }),
          transport.observeTheme,
          subSignal,
        ),
      context,
      emitAction: async (actionName, payload) => {
        const result = await transport.action({
          pluginId,
          presenterName: component.presenter,
          ...(component.commId === undefined ? {} : { commId: component.commId }),
          ...(typeof component.props.transcriptCallId === "string"
            ? { transcriptCallId: component.props.transcriptCallId }
            : {}),
          actionName,
          payload: payload ?? null,
        }, signal);
        if (!result.ok) {
          throw Object.assign(
            new Error(result.message ?? result.code ?? "plugin_action_failed"),
            { code: result.code ?? "plugin_action_failed" },
          );
        }
        return result.value;
      },
    });
    return () => {
      try {
        dispose();
      } finally {
        style?.remove();
      }
    };
  } catch (error) {
    style?.remove();
    throw error;
  }
}
