/// <reference lib="dom" />
import type {
  ConversationBlockSurface,
  ConversationEntry,
  ConversationLocalizer,
  TextContent,
} from "../maieutics-ui/mod.ts";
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
    onCommit: options.onCommit,
  });
  const forms = options.forms ?? detachedForms(localize);
  return {
    mountBlock(element: HTMLElement): ConversationBlockSurface {
      let id: string | undefined;
      let family: SurfaceFamily | undefined;
      let closed = false;
      let generation = 0;
      let formRoot: HTMLElement | undefined;
      const componentDisposers = new Map<Element, () => void>();
      const clearComponents = () => {
        for (const [node, dispose] of componentDisposers) {
          try {
            dispose();
          } catch { /* A stopped sandbox needs no further cleanup. */ }
          node.querySelector(":scope > .presentation-component-host")?.remove();
          delete (node as HTMLElement).dataset.mounted;
        }
        componentDisposers.clear();
      };
      const clear = () => {
        clearComponents();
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
            try {
              const parsed = new DOMParser().parseFromString(String(value), "image/svg+xml");
              const svg = parsed.documentElement;
              if (svg.localName !== "svg" || parsed.querySelector("parsererror")) {
                throw new Error("svg");
              }
              host.append(document.importNode(svg, true));
            } catch {
              host.textContent = String(value);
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
            if (!readonly && options.mountComponent !== undefined) {
              for (
                const placeholder of element.querySelectorAll<HTMLElement>(
                  ".presentation-component[data-presenter]",
                )
              ) {
                if (
                  placeholder.dataset.readonly === "true" ||
                  componentDisposers.has(placeholder)
                ) continue;
                const presenter = placeholder.dataset.presenter;
                const pluginId = placeholder.dataset.pluginId || componentPluginId;
                if (!presenter || !pluginId) {
                  placeholder.dataset.readonly = "true";
                  continue;
                }
                let props: Record<string, unknown> = {};
                try {
                  props = record(JSON.parse(placeholder.dataset.props ?? "{}"));
                } catch {
                  props = record(componentPresentation?.props);
                }
                if (
                  componentPresentation !== undefined && placeholder.dataset.props === undefined
                ) {
                  props = record(componentPresentation.props);
                }
                const commId = placeholder.dataset.commId ||
                  (typeof componentPresentation?.commId === "string"
                    ? componentPresentation.commId
                    : undefined);
                const maxHeight = componentMaxHeightPx ??
                  Number(placeholder.dataset.maxHeight);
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
                try {
                  const dispose = await options.mountComponent(
                    mountRoot,
                    { presenter, pluginId, commId, props },
                    signal,
                  );
                  if (typeof dispose === "function") componentDisposers.set(placeholder, dispose);
                } catch {
                  placeholder.dataset.readonly = "true";
                  delete placeholder.dataset.mounted;
                  shadowHost.remove();
                }
              }
            }
          }
        },
        dispose() {
          if (closed) return;
          closed = true;
          clearComponents();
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
