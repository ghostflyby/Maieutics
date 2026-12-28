/// <reference lib="dom" />
// @deno-types="npm:@types/markdown-it@14.1.2"
import MarkdownIt from "markdown-it";
import {
  createRenderer,
  renderSubagents as renderSubagentsMarkup,
  renderTurn as renderTurnMarkup,
} from "./renderer.js";
import { reconcileChildren, syncOutputStylesheet } from "./renderDom.ts";

export const renderSubagents: typeof import("./types.d.ts").renderSubagents = renderSubagentsMarkup;
export const renderTurn: typeof import("./types.d.ts").renderTurn = renderTurnMarkup;

/** Virtual component import linked by the output compiler: SSR-only reply hook. */
export declare function onReplyServerOnce(
  key: string,
  callback: () => void | Promise<void>,
): void;

type ComponentActor<T extends object> = {
  [K in keyof T]: T[K] extends (...args: infer A) => infer R
    ? R extends AsyncIterable<unknown> ? never
    : (...args: A) => Promise<Awaited<R>>
    : never;
};

/** Virtual component import linked by the output compiler: host-issued actor lookup. */
export declare function importActor<T extends object>(
  actorSpecifier: string,
): ComponentActor<T>;

export {
  type ComponentActorAccess,
  type ComponentGrant,
  ProtectedComponents,
} from "./protectedComponent.ts";
export {
  attachPluginPageBridge,
  PLUGIN_PAGE_HANDSHAKE_TYPE,
  PLUGIN_PAGE_HANDSHAKE_VERSION,
  PLUGIN_PAGE_PEER_LIMITS,
  type PluginPageActionReply,
  type PluginPageBridgeHandle,
  type PluginPageBridgeOptions,
  type PluginPageHostRpc,
  type PluginPageHostState,
  type PluginPageTheme,
} from "./pluginPageBridge.ts";
export { mountVueIsland, vueUpdatesComplete } from "./vueIslands.ts";
export { createFormRenderer } from "./forms.ts";
export { formatOutputMessage } from "./localization.ts";
export type { FormMessage, FormRenderer } from "./forms.ts";
export { createPluginHttpClient, useFetch } from "./pluginFetch.ts";
export type { PluginFetch, PluginHttpClient, PluginHttpOptions } from "./types.d.ts";

import type { MarkdownContext, OutputRenderer, OutputRendererOptions } from "./types.d.ts";
export type {
  ActorFormRenderer,
  MarkdownContext,
  Output,
  OutputLocalizer,
  OutputMessage,
  OutputRenderer,
  OutputRendererOptions,
  OutputResponse,
  VueIslandDisposer,
} from "./types.d.ts";

const markdown = new MarkdownIt({ html: false });
const validateLink = markdown.validateLink;
markdown.validateLink = (href) => !/^command:/i.test(href) && validateLink(href);

function renderMarkdown(
  text: string,
  element: HTMLElement,
  context: MarkdownContext,
  stylesheetUrl?: string,
): void {
  context.signal.throwIfAborted();
  const root = element.shadowRoot ?? element.attachShadow({ mode: "open" });
  const template = document.createElement("template");
  template.innerHTML = markdown.render(text);
  const stylesheet = syncOutputStylesheet(root, stylesheetUrl);
  reconcileChildren(
    root,
    template.content.childNodes,
    stylesheet ? new Set([stylesheet]) : undefined,
  );
  if (stylesheet && stylesheet.parentNode !== root) root.append(stylesheet);
}

/** Render sanitized static Markdown into an isolated shadow root for composer preview. */
export function renderMarkdownPreview(
  text: string,
  element: HTMLElement,
  signal: AbortSignal,
  stylesheetUrl?: string,
): void {
  renderMarkdown(text, element, { outputId: "composer-preview", index: 0, signal }, stylesheetUrl);
}

/** Create a standalone browser renderer; importing this module does not mount DOM or open I/O. */
export function createOutputRenderer(options: OutputRendererOptions): OutputRenderer {
  const lifetime = new AbortController();
  const renderer = createRenderer({
    sendMessage: options.sendMessage,
    renderMarkdown: options.renderMarkdown ??
      ((text: string, element: HTMLElement, context: MarkdownContext) =>
        renderMarkdown(text, element, context, options.stylesheetUrl)),
    stylesheetUrl: options.stylesheetUrl,
    localize: options.localize,
    offline: options.offline,
    mountVue: options.mountVueIsland,
    onCommit: options.onCommit,
  });
  return {
    async render(output, element, signal) {
      lifetime.signal.throwIfAborted();
      if (!["turn", "assistant", "vue", "template"].includes(output.kind)) {
        throw new Error("invalid_output_kind");
      }
      await renderer.renderOutput(
        output,
        element,
        signal ? AbortSignal.any([signal, lifetime.signal]) : lifetime.signal,
      );
    },
    async receive(message) {
      if (!lifetime.signal.aborted) await renderer.receive(message);
    },
    disposeOutput(id) {
      renderer.disposeOutput(id);
    },
    dispose() {
      if (lifetime.signal.aborted) return;
      lifetime.abort();
      renderer.disposeOutput();
    },
  };
}
