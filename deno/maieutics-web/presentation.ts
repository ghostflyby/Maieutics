import { type BrowserMessage, defaultLocalizer, type Localizer } from "./localize.ts";
import { createConversationSurfaces } from "../maieutics-output-client/conversation.ts";
import { OutputRenderingBridge } from "../maieutics-output-client/bridge.ts";
import { createFormRenderer } from "../maieutics-output-client/mod.ts";
import { UiBridge } from "../maieutics-output-client/formBridge.ts";
import type { Capabilities } from "../maieutics-frontend/frontendProtocol.ts";
import {
  type ConversationHost,
  type ConversationLocalizer,
  formatConversationMessage,
} from "../maieutics-ui/mod.ts";
import { BrowserConnection } from "./transport.ts";
import { ProtectedComponents } from "../maieutics-output-client/protectedComponent.ts";
import { syncOutputStylesheet } from "../maieutics-output-client/renderDom.ts";
import { createHostStateStream } from "../maieutics-output-client/componentProtocol.ts";
import { PresentationResources } from "../maieutics-output-client/resources.ts";

function readBrowserTheme(): "light" | "dark" | "high-contrast" {
  const root = document.querySelector<HTMLElement>(".mweb-application");
  const mode = root?.dataset.theme ?? document.documentElement.dataset.theme;
  if (mode === "high-contrast") return "high-contrast";
  if (mode === "dark") return "dark";
  if (mode === "light") return "light";
  return globalThis.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}

function observeBrowserTheme(notify: () => void): () => void {
  const observer = new MutationObserver(() => notify());
  observer.observe(document.documentElement, {
    attributes: true,
    attributeFilter: ["data-theme"],
  });
  const appRoot = document.querySelector<HTMLElement>(".mweb-application");
  if (appRoot && appRoot !== document.documentElement) {
    observer.observe(appRoot, { attributes: true, attributeFilter: ["data-theme"] });
  }
  const media = globalThis.matchMedia?.("(prefers-color-scheme: dark)");
  const onMediaChange = () => notify();
  media?.addEventListener?.("change", onMediaChange);
  return () => {
    observer.disconnect();
    media?.removeEventListener?.("change", onMediaChange);
  };
}

/** The browser owns transport and execution capabilities, while presentation semantics are shared. */
export class BrowserPresentation {
  readonly host: ConversationHost;
  private readonly connection: BrowserConnection;
  private readonly sessionId: string;
  private readonly lifetime = new AbortController();
  private readonly bridge: OutputRenderingBridge;
  private readonly forms: UiBridge;
  private readonly surfaces: ReturnType<typeof createConversationSurfaces>;
  private readonly tasks = new Set<Promise<void>>();
  private readonly components: ProtectedComponents;
  private readonly resources: PresentationResources;
  private capabilities: Promise<Capabilities> | undefined;
  private closing: Promise<void> | undefined;
  constructor(
    connection: BrowserConnection,
    sessionId: string,
    report: (message: BrowserMessage) => void,
    localize: Localizer = defaultLocalizer,
    localizeShared: ConversationLocalizer = formatConversationMessage,
    onCommit?: () => void,
  ) {
    this.connection = connection;
    this.sessionId = sessionId;
    this.components = new ProtectedComponents(localize);
    this.resources = new PresentationResources(async (hash, signal) => {
      const response = await connection.fetch(`/v1/objects/${hash}`, signal);
      if (!response.body) throw new Error("object_unavailable");
      return response.body;
    }, localizeShared);
    const track = (operation: Promise<unknown>) => {
      const task = operation.then(() => {}, () => {
        if (!this.lifetime.signal.aborted) report({ key: "outputInteractionIncomplete" });
      }).finally(() => this.tasks.delete(task));
      this.tasks.add(task);
    };
    this.bridge = new OutputRenderingBridge({
      writeClipboard: (text) => navigator.clipboard.writeText(text),
      render: async (id, source, cancellation, template, vue, assistant, progressive, replyId) => {
        const signal = AbortSignal.any([cancellation, this.lifetime.signal]);
        this.capabilities ??= connection.request<Capabilities>(
          "/v1/agent/capabilities",
          this.lifetime.signal,
        ).catch((error) => {
          this.capabilities = undefined;
          throw error;
        });
        const capabilities = await this.capabilities;
        signal.throwIfAborted();
        if (
          capabilities.rendering?.version !== 1 ||
          template && capabilities.rendering.templateVersion !== 1 ||
          vue && capabilities.rendering.vueVersion !== 1
        ) return undefined;
        return await connection.renderMarkdown(
          id,
          source,
          signal,
          template,
          vue,
          assistant && capabilities.rendering.assistantVersion === 1 &&
            (!progressive?.streaming || capabilities.rendering.progressiveVersion === 1),
          capabilities.rendering.progressiveVersion === 1 ? progressive : undefined,
          replyId,
          {
            sessionId,
            ...(replyId ? { interactionId: replyId } : {}),
            theme: document.documentElement.dataset.theme === "dark" ||
                globalThis.matchMedia?.("(prefers-color-scheme: dark)").matches
              ? "dark"
              : "light",
          },
        );
      },
      post: (message) => this.surfaces.receive(message),
      log: () => {
        if (!this.lifetime.signal.aborted) report({ key: "outputRenderingUnavailable" });
      },
    });
    this.forms = new UiBridge({
      connect: (signal) => connection.commSocket(sessionId, signal),
      post: (message) => {
        track(formRenderer.receive(message));
      },
      log: () => {
        if (!this.lifetime.signal.aborted) report({ key: "formConnectionEnded" });
      },
    });
    const formRenderer = createFormRenderer({
      localize: localizeShared,
      sendMessage: (message) => track(this.forms.handleRendererMessage(message)),
    });
    this.surfaces = createConversationSurfaces(
      (message) => track(this.bridge.handle(message, { waitForIdle: false })),
      "/ui/output.css",
      localizeShared,
      false,
      (text) => navigator.clipboard.writeText(text),
      {
        mountVueIsland: (element, code, progressive, signal) =>
          this.components.mount(element, code, progressive, signal, {
            sessionId: this.sessionId,
            theme: readBrowserTheme(),
            subscribeState: (subSignal) =>
              createHostStateStream(
                () => ({ sessionId: this.sessionId, theme: readBrowserTheme() }),
                observeBrowserTheme,
                subSignal,
              ),
          }),
        forms: {
          ...formRenderer,
          dispose: () => {
            formRenderer.dispose();
            return Promise.resolve();
          },
        },
        resources: this.resources,
        mountComponent: (mountRoot, component, signal) =>
          this.mountPresenterComponent(mountRoot, component, signal),
        onCommit,
      },
    );
    this.host = {
      writeText: (text) => navigator.clipboard.writeText(text),
      mountBlock: (element) => {
        element.style.setProperty("contain", "layout style paint", "important");
        const surface = this.surfaces.mountBlock(element);
        const lifetime = new AbortController();
        externalLinks(element, lifetime.signal, this.resources);
        return {
          render: surface.render,
          dispose() {
            lifetime.abort();
            surface.dispose();
          },
        };
      },
      mountPresenterComponent: (element, component, signal) =>
        this.mountPresenterComponent(element, component, signal),
    };
  }
  async mountPresenterComponent(
    mountRoot: HTMLElement,
    component: {
      readonly presenter: string;
      readonly pluginId?: string;
      readonly commId?: string;
      readonly props: Readonly<Record<string, unknown>>;
    },
    signal: AbortSignal,
  ): Promise<() => void> {
    if (!this.connection || !component.pluginId) throw new Error("component_unavailable");
    const compiled = await this.connection.request<{
      version: number;
      code: string;
      css: string;
      scopeId: string;
    }>(
      `/v1/plugins/${encodeURIComponent(component.pluginId)}/presenters/${
        encodeURIComponent(component.presenter)
      }/component`,
      signal,
    );
    if (
      compiled?.version !== 1 || typeof compiled.code !== "string" ||
      compiled.code.length === 0 || compiled.code.length > 400_000 ||
      typeof compiled.css !== "string" || compiled.css.length > 48_000
    ) throw new Error("component_invalid");
    const root = mountRoot.getRootNode();
    if (root instanceof ShadowRoot) {
      const sheet = syncOutputStylesheet(root, "/ui/output.css");
      if (sheet && sheet.parentNode !== root) root.insertBefore(sheet, root.firstChild);
    }
    if (compiled.css.length > 0) {
      const style = document.createElement("style");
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
    const dispose = await this.components.mount(mountRoot, compiled.code, undefined, signal, {
      sessionId: this.sessionId,
      theme: readBrowserTheme(),
      subscribeState: (subSignal) =>
        createHostStateStream(
          () => ({ sessionId: this.sessionId, theme: readBrowserTheme() }),
          observeBrowserTheme,
          subSignal,
        ),
      context,
      emitAction: async (actionName, payload) => {
        const result = await this.connection.request<{
          ok: boolean;
          value?: unknown;
          code?: string;
          message?: string;
        }>(
          `/v1/agent/sessions/${encodeURIComponent(this.sessionId)}/plugin-actions`,
          signal,
          "POST",
          {
            pluginId: component.pluginId,
            presenterName: component.presenter,
            commId: component.commId,
            transcriptCallId: typeof component.props.transcriptCallId === "string"
              ? component.props.transcriptCallId
              : undefined,
            actionName,
            payload: payload ?? null,
          },
        );
        if (!result.ok) {
          throw Object.assign(
            new Error(result.message ?? result.code ?? "plugin_action_failed"),
            { code: result.code ?? "plugin_action_failed" },
          );
        }
        return result.value;
      },
    });
    return () => dispose();
  }

  dispose(): Promise<void> {
    return this.closing ??= this.close();
  }
  private async close() {
    this.lifetime.abort();
    this.components.dispose();
    await Promise.all([this.surfaces.dispose(), this.forms.dispose()]);
    await this.resources.dispose();
    await this.bridge.dispose();
    await Promise.all([...this.tasks]);
  }
}

/** Offline snapshots use the exact same MIME mapping without opening any live capability. */
export function passiveHost(localize: ConversationLocalizer = formatConversationMessage) {
  const surfaces = createConversationSurfaces(
    () => {},
    "/ui/output.css",
    localize,
    true,
    (text) => navigator.clipboard.writeText(text),
  );
  return {
    host: {
      writeText: (text: string) => navigator.clipboard.writeText(text),
      mountBlock: (element: HTMLElement) => {
        const surface = surfaces.mountBlock(element);
        const owner = new AbortController();
        externalLinks(element, owner.signal);
        return {
          render: surface.render,
          dispose() {
            owner.abort();
            surface.dispose();
          },
        };
      },
    },
    dispose: () => surfaces.dispose(),
  };
}
function externalLinks(
  element: HTMLElement,
  signal: AbortSignal,
  resources?: PresentationResources,
) {
  element.addEventListener("click", (event) => {
    const link = event.composedPath().find((node) => node instanceof HTMLAnchorElement);
    if (
      !(link instanceof HTMLAnchorElement) || link.getAttribute("href")?.startsWith("#") ||
      resources?.ownsDownload(link)
    ) return;
    event.preventDefault();
    const url = new URL(link.href, location.href);
    if (url.protocol === "http:" || url.protocol === "https:") {
      globalThis.open(url.href, "_blank", "noopener,noreferrer");
    }
  }, { signal });
}
