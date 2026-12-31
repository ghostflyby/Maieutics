/// <reference lib="dom" />
import type {
  ConversationBlockSurface,
  ConversationEntry,
  ConversationLocalizer,
  TextContent,
} from "../maieutics-frontend/conversationTypes.ts";
import { createFormRenderer, createOutputRenderer } from "./mod.ts";

import type { ActorFormRenderer, OutputRendererOptions } from "./types.d.ts";
import { outputObjects, type PresentationResources } from "./resources.ts";

/** Host-specific execution and form transports; message interpretation is shared. */
export interface ConversationSurfaceOptions {
  readonly mountVueIsland?: OutputRendererOptions["mountVueIsland"];
  readonly mountComponent?: (
    element: HTMLElement,
    component: {
      readonly presenter: string;
      readonly pluginId?: string;
      readonly commId?: string;
      readonly props: Readonly<Record<string, unknown>>;
    },
    signal: AbortSignal,
  ) => Promise<(() => void) | void> | (() => void) | void;
  readonly forms?: ActorFormRenderer;
  readonly resources?: PresentationResources;
  readonly onCommit?: OutputRendererOptions["onCommit"];
}

const templateMime = "application/vnd.maieutics.template+json";
const vueMime = "application/vnd.maieutics.vue+json";
const formMime = "application/vnd.maieutics.form+json";
type SurfaceFamily = "output" | "form" | "text" | "svg" | "objects";

/** A shared output surface per virtual conversation row. */
export function createConversationSurfaces(
  post: (message: unknown) => void,
  stylesheetUrl: string,
  localize: ConversationLocalizer,
  readonly = false,
  copy?: (text: string) => Promise<unknown>,
  options: ConversationSurfaceOptions = {},
) {
  const commitListeners = new Map<string, Set<() => void>>();
  const notifyCommit = (outputId: string) => {
    options.onCommit?.(outputId);
    for (const listener of commitListeners.get(outputId) ?? []) {
      try {
        listener();
      } catch {
        /* A commit listener is scoped to one mounted conversation surface. */
      }
    }
  };
  const renderer = createOutputRenderer({
    sendMessage(message) {
      if (!readonly) post(message);
      else if (message.type === "copy" && copy) {
        const reply = (ok: boolean) =>
          renderer.receive({
            source: message.source,
            requestId: message.requestId,
            type: "copy-result",
            ok,
          });
        void copy(message.text).then(() => reply(true), () => reply(false));
      }
    },
    mountVueIsland: options.mountVueIsland,
    stylesheetUrl,
    localize,
    offline: readonly,
    onCommit: notifyCommit,
  });
  const forms = options.forms ?? detachedForms(localize);
  return {
    mountBlock(element: HTMLElement): ConversationBlockSurface {
      let id: string | undefined;
      let family: SurfaceFamily | undefined;
      let closed = false;
      let generation = 0;
      let formRoot: HTMLElement | undefined;
      let committedOutputId: string | undefined;
      let componentsLifetime = new AbortController();
      let activeContext:
        | {
          readonly generation: number;
          readonly signal: AbortSignal;
          readonly componentPresentation: Record<string, unknown> | undefined;
          readonly componentPluginId: string | undefined;
          readonly componentMaxHeightPx: number | undefined;
        }
        | undefined;
      const componentDisposers = new Map<Element, () => void>();
      const mountingComponents = new Set<Element>();
      const collectionPlaceholders = (): HTMLElement[] => {
        const placeholders: HTMLElement[] = [];
        const visit = (scope: ParentNode) => {
          for (
            const placeholder of scope.querySelectorAll<HTMLElement>(
              ".presentation-component[data-presenter]",
            )
          ) placeholders.push(placeholder);
          for (const descendant of scope.querySelectorAll<HTMLElement>("*")) {
            if (descendant.shadowRoot !== null) visit(descendant.shadowRoot);
          }
        };
        if (element.shadowRoot !== null) visit(element.shadowRoot);
        visit(element);
        return placeholders;
      };
      const mountComponents = () => {
        const context = activeContext;
        if (
          readonly || closed || !context || context.generation !== generation ||
          context.signal.aborted || options.mountComponent === undefined
        ) return;
        const mountComponent = options.mountComponent;
        const lifetimeSignal = componentsLifetime.signal;
        for (const [node, dispose] of [...componentDisposers]) {
          if (node.isConnected) continue;
          try {
            dispose();
          } catch { /* A detached component host still releases its sandbox. */ }
          componentDisposers.delete(node);
        }
        for (const placeholder of collectionPlaceholders()) {
          if (
            placeholder.dataset.readonly === "true" || componentDisposers.has(placeholder) ||
            mountingComponents.has(placeholder)
          ) continue;
          const presenter = placeholder.dataset.presenter;
          const pluginId = placeholder.dataset.pluginId || context.componentPluginId;
          if (!presenter || !pluginId) {
            placeholder.dataset.readonly = "true";
            continue;
          }
          let props: Record<string, unknown> = {};
          try {
            props = record(JSON.parse(placeholder.dataset.props ?? "{}"));
          } catch {
            props = record(context.componentPresentation?.props);
          }
          if (
            context.componentPresentation !== undefined && placeholder.dataset.props === undefined
          ) {
            props = record(context.componentPresentation.props);
          }
          const commId = placeholder.dataset.commId ||
            (typeof context.componentPresentation?.commId === "string"
              ? context.componentPresentation.commId
              : undefined);
          const maxHeight = context.componentMaxHeightPx ?? Number(placeholder.dataset.maxHeight);
          if (Number.isFinite(maxHeight)) {
            placeholder.style.setProperty(
              "--mui-output-max-height",
              `${Math.max(80, Math.min(2400, maxHeight))}px`,
            );
          }
          const shadowHost = document.createElement("div");
          shadowHost.className = "presentation-component-host";
          const shadow = shadowHost.attachShadow({ mode: "open" });
          const mountRoot = document.createElement("div");
          shadow.append(mountRoot);
          placeholder.append(shadowHost);
          placeholder.dataset.mounted = "true";
          mountingComponents.add(placeholder);
          const mountSignal = AbortSignal.any([context.signal, lifetimeSignal]);
          void Promise.resolve(mountComponent(
            mountRoot,
            { presenter, pluginId, commId, props },
            mountSignal,
          )).then((dispose) => {
            mountingComponents.delete(placeholder);
            if (mountSignal.aborted || !placeholder.isConnected) {
              if (typeof dispose === "function") dispose();
              return;
            }
            componentDisposers.set(
              placeholder,
              typeof dispose === "function" ? dispose : () => {},
            );
          }, () => {
            mountingComponents.delete(placeholder);
            if (mountSignal.aborted) return;
            placeholder.dataset.readonly = "true";
            delete placeholder.dataset.mounted;
            shadowHost.remove();
          });
        }
      };
      const onCommitForSurface = () => mountComponents();
      const clearComponents = () => {
        componentsLifetime.abort();
        componentsLifetime = new AbortController();
        for (const [node, dispose] of componentDisposers) {
          try {
            dispose();
          } catch { /* A stopped sandbox needs no further cleanup. */ }
          node.querySelector(":scope > .presentation-component-host")?.remove();
          delete (node as HTMLElement).dataset.mounted;
        }
        componentDisposers.clear();
        mountingComponents.clear();
      };
      const unsubscribeCommit = () => {
        if (committedOutputId === undefined) return;
        const listeners = commitListeners.get(committedOutputId);
        listeners?.delete(onCommitForSurface);
        if (listeners !== undefined && listeners.size === 0) {
          commitListeners.delete(committedOutputId);
        }
        committedOutputId = undefined;
      };
      const subscribeCommit = (outputId: string) => {
        if (committedOutputId === outputId) return;
        unsubscribeCommit();
        committedOutputId = outputId;
        let listeners = commitListeners.get(outputId);
        if (listeners === undefined) {
          listeners = new Set();
          commitListeners.set(outputId, listeners);
        }
        listeners.add(onCommitForSurface);
      };
      const clear = () => {
        unsubscribeCommit();
        clearComponents();
        activeContext = undefined;
        if (id) {
          renderer.disposeOutput(id);
          forms.disposeOutput(id);
          options.resources?.release(id);
        }
        element.replaceChildren();
        formRoot = undefined;
      };
      return {
        async render(entry: ConversationEntry, content: TextContent, signal: AbortSignal) {
          if (closed) return;
          const current = ++generation;
          signal.throwIfAborted();
          const presentation = content.presentation;
          const objects = options.resources && presentation?.version === 1
            ? outputObjects(presentation.kind, presentation.value)
            : [];
          let kind: "turn" | "assistant" | "vue" | "template" =
            presentation?.version === 1 && presentation.kind === "assistant" ? "assistant" : "turn";
          let value: unknown = { text: content.text, streaming: entry.state === "open" };
          let nextFamily: SurfaceFamily = "output";
          let componentPresentation: Record<string, unknown> | undefined;
          let componentPluginId: string | undefined;
          let componentMaxHeightPx: number | undefined;
          if (readonly && presentation?.version === 1 && presentation.kind === "snapshot-turn") {
            value = presentation.value;
          } else if (presentation?.version === 1 && presentation.kind === "tool") {
            const tool = record(presentation.value);
            const toolPresentation = record(tool.presentation ?? entry.presentation);
            componentPresentation = record(toolPresentation.component);
            componentPluginId = typeof toolPresentation.pluginId === "string"
              ? toolPresentation.pluginId
              : undefined;
            componentMaxHeightPx = typeof toolPresentation.maxHeightPx === "number"
              ? toolPresentation.maxHeightPx
              : undefined;
            value = {
              nodeId: entry.id,
              tools: [{
                ...tool,
                ...(entry.presentation || tool.presentation
                  ? { presentation: entry.presentation ?? tool.presentation }
                  : {}),
                readOnly: readonly,
              }],
            };
          } else if (presentation?.version === 1 && presentation.kind === "mime") {
            const bundle = record(presentation.value);
            const form = record(bundle[formMime]);
            if (form.version === 1 && (!readonly || form.snapshot === true)) {
              nextFamily = "form";
              value = bundle[formMime];
            } else if (!readonly && record(bundle[vueMime]).version === 1) {
              kind = "vue";
              value = bundle[vueMime];
            } else if (!readonly && record(bundle[templateMime]).version === 1) {
              kind = "template";
              value = bundle[templateMime];
            } else if (typeof bundle["image/svg+xml"] === "string") {
              nextFamily = "svg";
              value = bundle["image/svg+xml"];
            } else if (
              typeof bundle["text/markdown"] !== "string" &&
              typeof bundle["text/plain"] === "string"
            ) {
              nextFamily = "text";
              value = bundle["text/plain"];
            } else {
              // HTML remains inert source; only the authenticated compiler produces executable DOM.
              const text = bundle["text/markdown"];
              const binaryTypes = new Set(objects.map((object) => object.mediaType));
              const remaining = Object.entries(bundle).filter(([mime]) => !binaryTypes.has(mime));
              if (typeof text !== "string" && objects.length > 0 && remaining.length === 0) {
                nextFamily = "objects";
              } else {
                value = {
                  text: typeof text === "string"
                    ? text
                    : remaining.length === 0
                    ? ""
                    : "```json\n" +
                      JSON.stringify(
                        bundle["application/json"] ?? Object.fromEntries(remaining),
                        null,
                        2,
                      ) + "\n```",
                };
              }
            }
          }
          if (id !== entry.id || family !== nextFamily) clear();
          id = entry.id;
          family = nextFamily;
          activeContext = {
            generation: current,
            signal,
            componentPresentation,
            componentPluginId,
            componentMaxHeightPx,
          };
          if (family === "output") subscribeCommit(entry.id);
          if (family === "form") {
            if (!formRoot) {
              formRoot = document.createElement("div");
              element.append(formRoot);
            }
            forms.render(id, value, formRoot);
          } else if (family === "text") {
            const plain = document.createElement("pre");
            plain.className = "maieutics-plain-output";
            plain.textContent = String(value);
            element.replaceChildren(plain);
          } else if (family === "svg") {
            const host = document.createElement("div");
            host.className = "maieutics-svg-output";
            const svg = sanitizeSvg(String(value));
            if (svg !== undefined) {
              host.append(svg);
            } else {
              const fallback = document.createElement("pre");
              fallback.className = "maieutics-svg-fallback";
              fallback.textContent = String(value);
              host.append(fallback);
            }
            element.replaceChildren(host);
          } else if (family === "output") {
            await renderer.render(
              {
                id,
                kind,
                value,
                ...(kind === "assistant" ? { replyId: entry.interactionId } : {}),
              },
              element,
              signal,
            );
          }
          if (!closed && current === generation && !signal.aborted) {
            await options.resources?.render(
              id,
              objects,
              element,
              signal,
            );
            mountComponents();
          }
        },
        dispose() {
          if (closed) return;
          closed = true;
          clear();
        },
      };
    },
    async receive(message: unknown): Promise<void> {
      forms.receive(message);
      await renderer.receive(message);
    },
    async dispose(): Promise<void> {
      renderer.dispose();
      await forms.dispose();
    },
  };
}
/** Standalone surfaces render saved forms without a host attachment. */
function detachedForms(localize: ConversationLocalizer): ActorFormRenderer {
  const renderer = createFormRenderer({ sendMessage: () => {}, localize });
  return {
    render: renderer.render,
    receive: (message) => {
      void renderer.receive(message);
    },
    disposeOutput: renderer.disposeOutput,
    dispose: () => {
      renderer.dispose();
      return Promise.resolve();
    },
  };
}
function record(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" && !Array.isArray(value)
    ? value as Record<string, unknown>
    : {};
}

const svgNamespace = "http://www.w3.org/2000/svg";
const xlinkNamespace = "http://www.w3.org/1999/xlink";
const allowedSvgTags = new Map<string, string>([
  ["svg", "svg"],
  ["g", "g"],
  ["path", "path"],
  ["circle", "circle"],
  ["ellipse", "ellipse"],
  ["line", "line"],
  ["polygon", "polygon"],
  ["polyline", "polyline"],
  ["rect", "rect"],
  ["text", "text"],
  ["tspan", "tspan"],
  ["defs", "defs"],
  ["symbol", "symbol"],
  ["use", "use"],
  ["title", "title"],
  ["desc", "desc"],
  ["clippath", "clipPath"],
  ["lineargradient", "linearGradient"],
  ["radialgradient", "radialGradient"],
  ["stop", "stop"],
]);
const allowedSvgAttributes = new Map<string, string>([
  ["id", "id"],
  ["class", "class"],
  ["title", "title"],
  ["role", "role"],
  ["tabindex", "tabindex"],
  ["aria-label", "aria-label"],
  ["aria-hidden", "aria-hidden"],
  ["width", "width"],
  ["height", "height"],
  ["viewbox", "viewBox"],
  ["d", "d"],
  ["x", "x"],
  ["y", "y"],
  ["x1", "x1"],
  ["x2", "x2"],
  ["y1", "y1"],
  ["y2", "y2"],
  ["cx", "cx"],
  ["cy", "cy"],
  ["r", "r"],
  ["rx", "rx"],
  ["ry", "ry"],
  ["fill", "fill"],
  ["fill-opacity", "fill-opacity"],
  ["fill-rule", "fill-rule"],
  ["stroke", "stroke"],
  ["stroke-width", "stroke-width"],
  ["stroke-linecap", "stroke-linecap"],
  ["stroke-linejoin", "stroke-linejoin"],
  ["stroke-dasharray", "stroke-dasharray"],
  ["stroke-dashoffset", "stroke-dashoffset"],
  ["stroke-opacity", "stroke-opacity"],
  ["transform", "transform"],
  ["points", "points"],
  ["opacity", "opacity"],
  ["offset", "offset"],
  ["stop-color", "stop-color"],
  ["clip-path", "clip-path"],
  ["preserveaspectratio", "preserveAspectRatio"],
  ["text-anchor", "text-anchor"],
  ["dominant-baseline", "dominant-baseline"],
  ["font-size", "font-size"],
  ["font-family", "font-family"],
  ["font-weight", "font-weight"],
  ["dx", "dx"],
  ["dy", "dy"],
  ["rotate", "rotate"],
  ["href", "href"],
  ["xlink:href", "xlink:href"],
]);
const blockedSvgTags = new Set([
  "script",
  "style",
  "foreignobject",
  "iframe",
  "object",
  "embed",
  "image",
  "a",
  "animate",
  "animatemotion",
  "animatetransform",
  "set",
]);

function sanitizeSvg(value: string): SVGSVGElement | undefined {
  if (value.length === 0 || value.length > 256_000) return undefined;
  let parsed: Document;
  try {
    parsed = new DOMParser().parseFromString(value, "image/svg+xml");
  } catch {
    return undefined;
  }
  if (parsed.querySelector("parsererror")) return undefined;
  const root = parsed.documentElement;
  if (!root || root.localName.toLowerCase() !== "svg") return undefined;
  let count = 0;
  const copy = (node: Node, depth: number): Node | undefined => {
    if (++count > 4096 || depth > 64) throw new Error("svg_limit");
    if (node.nodeType === Node.TEXT_NODE) return document.createTextNode(node.textContent ?? "");
    if (node.nodeType !== Node.ELEMENT_NODE) return undefined;
    const element = node as Element;
    const tag = element.localName.toLowerCase();
    const canonicalTag = allowedSvgTags.get(tag);
    if (blockedSvgTags.has(tag) || canonicalTag === undefined) return undefined;
    const clean = document.createElementNS(svgNamespace, canonicalTag);
    for (const attribute of element.attributes) {
      const key = attribute.name.toLowerCase();
      const canonicalAttribute = allowedSvgAttributes.get(key);
      if (canonicalAttribute === undefined) continue;
      const raw = attribute.value.trim();
      if (key === "href" || key === "xlink:href") {
        if (!/^#[A-Za-z0-9_.:-]+$/.test(raw)) continue;
        if (key === "xlink:href") clean.setAttributeNS(xlinkNamespace, canonicalAttribute, raw);
        else clean.setAttribute(canonicalAttribute, raw);
        continue;
      }
      const compact = [...raw].filter((character) => {
        const code = character.codePointAt(0) ?? 0;
        return code > 0x20 && code !== 0x7f;
      }).join("").toLowerCase();
      if (
        compact.includes("javascript:") || compact.includes("vbscript:") ||
        compact.includes("data:") || compact.includes("expression(")
      ) continue;
      if (
        compact.includes("url(") &&
        !/^url\(\s*['"]?#[a-z0-9_.:-]+['"]?\s*\)$/.test(raw.toLowerCase())
      ) continue;
      clean.setAttribute(canonicalAttribute, raw);
    }
    for (const child of element.childNodes) {
      const copied = copy(child, depth + 1);
      if (copied !== undefined) clean.appendChild(copied);
    }
    return clean;
  };
  try {
    return copy(root, 0) as SVGSVGElement | undefined;
  } catch {
    return undefined;
  }
}
