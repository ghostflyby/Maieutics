/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { serveComponentFetch } from "./componentFetch.ts";
import {
  type ActorConnection,
  createActorConnection,
  fromMessagePort,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import { ACTOR_WIRE_MAX_FRAME_BYTES } from "../maieutics-plugin-sdk/actor_wire.ts";
import {
  type ActorCallReply,
  type ActorCallRequest,
  ActorResultDecodingError,
  type ActorResultGraph,
  isActorCallRequest,
  isActorResultGraph,
  serializeActorError,
} from "../maieutics-plugin-sdk/actor_result.ts";
import type { PluginHttpClient, VueIslandDisposer } from "./types.d.ts";

/** Only the host selects a plugin mount and the context shared with it. */
export interface ComponentGrant {
  readonly http?: PluginHttpClient;
  readonly sessionId?: string;
  readonly theme?: "light" | "dark" | "high-contrast";
  readonly actor?: ComponentActorAccess;
  readonly context?: Readonly<Record<string, unknown>>;
  readonly emitAction?: (actionName: string, payload: unknown) => Promise<unknown>;
}

/** Host-issued actor lookup scope for one plugin component mount. Arguments and results
 * cross this API as binary-graph bytes without a JSON or structured-clone value conversion. */
export interface ComponentActorAccess {
  call(request: ActorCallRequest, signal?: AbortSignal): Promise<ActorResultGraph>;
}

interface ComponentActorRpc {
  plugin: {
    invoke(request: ActorCallRequest): Promise<ActorCallReply>;
  };
}

export interface ComponentChannel {
  postMessage(message: unknown, transfer?: Transferable[]): void;
  terminate(): void;
  onmessage: ((event: MessageEvent) => void) | null;
  onmessageerror: ((event: MessageEvent) => void) | null;
  onerror: ((event: ErrorEvent) => void) | null;
}

const htmlTags = new Set(
  "a abbr article aside b blockquote br button caption code col colgroup dd del details div dl dt em fieldset figcaption figure footer h1 h2 h3 h4 h5 h6 header hr i img input kbd label legend li main mark nav ol option optgroup p pre progress s section select small span strong sub summary sup table tbody td textarea th thead time tr u ul"
    .split(" "),
);
const svgTags = new Set(
  "svg g path circle ellipse line polygon polyline rect text tspan defs symbol use title desc clipPath linearGradient radialGradient stop"
    .toLowerCase().split(" "),
);
const attributes = new Set(
  "id class title role tabindex disabled checked selected multiple value type name placeholder readonly required min max step rows cols width height alt open colspan rowspan scope for autocomplete viewbox d x y x1 x2 y1 y2 cx cy r rx ry fill stroke stroke-width stroke-linecap stroke-linejoin transform points opacity offset stop-color clip-path preserveaspectratio xmlns focusable xmlns:xlink hidden"
    .split(" "),
);
const events = new Set(
  "click input change keydown keyup focus blur compositionstart compositionend submit pointerdown pointerup mouseenter mouseleave"
    .split(" "),
);
function record(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value);
}
function captureStyle(element: HTMLElement, keys: readonly string[]) {
  return new Map(keys.map((key) => [key, {
    value: element.style.getPropertyValue(key),
    priority: element.style.getPropertyPriority(key),
  }]));
}
function restoreStyle(element: HTMLElement, styles: ReturnType<typeof captureStyle>): void {
  for (const [key, style] of styles) {
    if (style.value) element.style.setProperty(key, style.value, style.priority);
    else element.style.removeProperty(key);
  }
}
function safeUrl(value: string, image = false) {
  return image
    ? /^(blob:|data:image\/(?:png|jpeg|webp|gif)[;,])/.test(value)
    : value.startsWith("#") || /^(https?:)\/\//i.test(value);
}
function setProp(node: Element, key: string, value: unknown) {
  key = key.replace(/^[.^]/, "");
  if (key === "selectedValues" && node instanceof HTMLSelectElement && Array.isArray(value)) {
    const selected = new Set(value.map(String));
    for (const option of node.options) option.selected = selected.has(option.value);
    return;
  }
  if (key === "textContent") {
    node.textContent = String(value ?? "");
    return;
  }
  if (key === "innerHTML") {
    if (typeof value !== "string" || value.length > 256_000) {
      throw new Error("component_html_limit");
    }
    node.replaceChildren(safeHtml(value, node.namespaceURI === "http://www.w3.org/2000/svg"));
    return;
  }
  if (key === "style") {
    const style = typeof value === "string"
      ? value
      : record(value)
      ? Object.entries(value).map(([name, item]) =>
        `${name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`)}:${
          Array.isArray(item) ? item.at(-1) : item
        }`
      ).join(";")
      : "";
    if (style.length > 16_000 || /url\s*\(|@import|expression\s*\(/i.test(style)) {
      throw new Error("component_style_policy");
    }
    node.setAttribute("style", style);
    return;
  }
  if (key === "href" || key === "src" || key === "xlink:href") {
    if (value == null || value === false) {
      node.removeAttribute(key);
      return;
    }
    if (typeof value !== "string" || value.length > 256_000 || !safeUrl(value, key === "src")) {
      throw new Error("component_url_policy");
    }
    if (node.namespaceURI === "http://www.w3.org/2000/svg") {
      if (!value.startsWith("#")) throw new Error("component_url_policy");
      if (key === "xlink:href") node.setAttributeNS("http://www.w3.org/1999/xlink", key, value);
      else node.setAttribute(key, value);
    } else node.setAttribute(key, value);
    return;
  }
  const lower = key.toLowerCase();
  if (
    ["fill", "stroke", "clip-path"].includes(lower) && typeof value === "string" &&
    /url\s*\(/i.test(value) && !/^url\(#[a-zA-Z0-9_-]+\)$/.test(value)
  ) throw new Error("component_url_policy");
  if (!attributes.has(lower) && !/^(aria|data)-[a-z\d_-]+$/i.test(key)) {
    throw new Error("component_attribute_policy");
  }
  if (
    typeof value === "function" || value && typeof value === "object" ||
    String(value ?? "").length > 64_000
  ) throw new Error("component_attribute_limit");
  if (
    node instanceof HTMLInputElement && lower === "type" &&
    ["file", "image"].includes(String(value))
  ) throw new Error("component_input_policy");
  if (
    lower === "value" &&
    (node instanceof HTMLInputElement || node instanceof HTMLTextAreaElement ||
      node instanceof HTMLSelectElement)
  ) {
    const next = String(value ?? "");
    if (node.value !== next) node.value = next;
    return;
  }
  if (lower === "checked" && node instanceof HTMLInputElement) node.checked = value === true;
  if (lower === "disabled" && "disabled" in node) {
    (node as HTMLButtonElement).disabled = value === true;
  }
  if (value == null || value === false) node.removeAttribute(key);
  else node.setAttribute(key, value === true ? "" : String(value));
}
function safeHtml(html: string, svg = false): DocumentFragment {
  const parsed = new DOMParser().parseFromString(svg ? `<svg>${html}</svg>` : html, "text/html");
  let count = 0;
  const copy = (node: Node): Node => {
    if (++count > 4096) throw new Error("component_node_limit");
    if (node.nodeType === Node.TEXT_NODE) return document.createTextNode(node.textContent ?? "");
    if (node.nodeType === Node.COMMENT_NODE) return document.createComment("");
    if (!(node instanceof Element)) throw new Error("component_node_policy");
    const isSvg = node.namespaceURI === "http://www.w3.org/2000/svg";
    if (!(isSvg ? svgTags : htmlTags).has(node.localName.toLowerCase())) {
      throw new Error("component_element_policy");
    }
    const next = isSvg
      ? document.createElementNS(node.namespaceURI, node.localName)
      : document.createElement(node.localName);
    for (const attribute of node.attributes) setProp(next, attribute.name, attribute.value);
    for (const child of node.childNodes) next.appendChild(copy(child));
    return next;
  };
  const fragment = document.createDocumentFragment();
  for (
    const child of (svg ? parsed.body.firstElementChild?.childNodes ?? [] : parsed.body.childNodes)
  ) fragment.appendChild(copy(child));
  return fragment;
}

/** Compiled authored logic never enters the page realm, DOM, credential store or network. */
export class ProtectedComponents {
  constructor(
    private readonly localize: (key: "componentStopped" | "retryInteraction") => string,
    private readonly open: () => ComponentChannel = () =>
      new Worker("/ui/component-worker.js", { type: "module", name: "maieutics-component" }),
  ) {}
  private readonly instances = new Set<VueIslandDisposer>();
  private closed = false;
  async mount(
    container: HTMLElement,
    code: string,
    progressive: { setupKey: string; renderCode: string } | undefined,
    signal: AbortSignal,
    grant?: ComponentGrant,
  ): Promise<VueIslandDisposer> {
    signal.throwIfAborted();
    if (this.closed || this.instances.size >= 8 || code.length > 400_000) {
      throw new Error("component_capacity");
    }
    const lifetime = new AbortController();
    const joined = AbortSignal.any([signal, lifetime.signal]);
    const original = [...container.childNodes].map((node) => node.cloneNode(true));
    const boundary = container.getRootNode() instanceof ShadowRoot
      ? (container.getRootNode() as ShadowRoot).host as HTMLElement
      : container;
    const containerStyles = captureStyle(container, [
      "contain",
      "isolation",
      "overflow",
      "max-height",
    ]);
    const boundaryStyles = captureStyle(boundary, [
      "position",
      "inset",
      "margin",
      "transform",
      "z-index",
      "max-width",
      "overflow",
      "contain",
      "max-height",
    ]);
    let worker: ComponentChannel | undefined,
      generation = 0,
      serial = 0,
      failed = false,
      mounted = false;
    let nodes = new Map<number, Node>(), messageCount = 0;
    const listeners = new Set<string>();
    let eventLifetime = new AbortController();
    let deadline: ReturnType<typeof setTimeout> | undefined,
      heartbeat: ReturnType<typeof setInterval> | undefined;
    let actorConnection: ActorConnection<ComponentActorRpc> | undefined;
    const pending = new Map<number, { resolve(): void; reject(error: Error): void }>();
    const stopWorker = () => {
      generation++;
      worker?.terminate();
      worker = undefined;
      clearTimeout(deadline);
      clearInterval(heartbeat);
      eventLifetime.abort();
      actorConnection?.close();
      if (actorConnection !== undefined) void actorConnection.completion.catch(() => {});
      actorConnection = undefined;
      for (const entry of pending.values()) entry.reject(new Error("component_stopped"));
      pending.clear();
      nodes.clear();
      listeners.clear();
    };
    const constrain = () => {
      const configured = parseFloat(
        getComputedStyle(container).getPropertyValue("--mui-output-max-height"),
      );
      container.style.setProperty("contain", "layout style paint", "important");
      container.style.setProperty("isolation", "isolate", "important");
      container.style.setProperty("overflow", "auto", "important");
      container.style.setProperty(
        "max-height",
        `${
          Math.min(innerHeight * .7, Number.isFinite(configured) ? Math.max(160, configured) : 960)
        }px`,
        "important",
      );
    };
    constrain();
    for (
      const [key, value] of Object.entries({
        position: "relative",
        inset: "auto",
        margin: "0",
        transform: "none",
        "z-index": "0",
        "max-width": "100%",
        overflow: "auto",
        contain: "layout style paint",
      })
    ) {
      boundary.style.setProperty(key, value, "important");
    }
    boundary.style.setProperty("max-height", `${Math.min(innerHeight * .7, 960)}px`, "important");
    addEventListener("resize", constrain, { signal: joined });
    const fail = () => {
      if (joined.aborted || failed) return;
      failed = true;
      stopWorker();
      container.dataset.vueState = "failed";
      container.replaceChildren(...original.map((node) => node.cloneNode(true)));
      const notice = document.createElement("p");
      notice.setAttribute("role", "status");
      notice.textContent = this.localize("componentStopped");
      const retry = document.createElement("button");
      retry.type = "button";
      retry.textContent = this.localize("retryInteraction");
      retry.addEventListener("click", () => {
        retry.disabled = true;
        void start().catch(fail);
      }, { signal: joined });
      container.append(notice, retry);
    };
    const request = (value: Record<string, unknown>, transfer?: Transferable[]) => {
      if (!worker || joined.aborted) return Promise.reject(new Error("component_closed"));
      if (pending.size >= 64) {
        fail();
        return Promise.reject(new Error("component_backpressure"));
      }
      const id = ++serial;
      const result = Promise.withResolvers<void>();
      pending.set(id, result);
      if (pending.size === 1) deadline = setTimeout(fail, 1500);
      worker.postMessage({ ...value, id, version: 1 }, transfer);
      return result.promise;
    };
    const start = async () => {
      stopWorker();
      joined.throwIfAborted();
      failed = false;
      mounted = false;
      messageCount = 0;
      const current = generation;
      const staging = document.createElement("div");
      nodes = new Map([[0, staging]]);
      eventLifetime = new AbortController();
      worker = this.open();
      const actorLifetime = eventLifetime;
      const serve = serveComponentFetch(grant?.http, eventLifetime.signal);
      const actorGrant = grant?.actor;
      const channel = actorGrant === undefined ? undefined : new MessageChannel();
      if (channel !== undefined && actorGrant !== undefined) {
        const connection = createActorConnection<ComponentActorRpc>(
          fromMessagePort(channel.port1, {
            peerLimits: { maxFrameBytes: ACTOR_WIRE_MAX_FRAME_BYTES },
          }),
          {
            actors: {
              plugin: {
                invoke: async (request) => {
                  if (!isActorCallRequest(request)) {
                    return {
                      ok: false,
                      error: { code: "invalid_actor_call", message: "invalid_actor_call" },
                    };
                  }
                  try {
                    const result = await actorGrant.call(request, actorCallSignal);
                    if (!isActorResultGraph(result)) throw new ActorResultDecodingError();
                    return { ok: true, result };
                  } catch (error) {
                    return { ok: false, error: serializeActorError(error) };
                  }
                },
              },
            },
            maxPendingCalls: 8,
          },
        );
        const actorCallSignal = AbortSignal.any([actorLifetime.signal, connection.signal]);
        actorConnection = connection;
        void connection.ready.catch(() => {
          if (!actorLifetime.signal.aborted) fail();
        });
        void connection.closed.then(() => {
          if (actorLifetime.signal.aborted) return;
          fail();
        });
        void connection.completion.catch(() => {});
      }
      worker.onerror = (event) => {
        event.preventDefault();
        fail();
      };
      worker.onmessageerror = fail;
      let allocatedNodes = 0;
      const nodeText = new Map<number, number>();
      let allocatedText = 0;
      const accountText = (id: number, text: string) => {
        allocatedText += text.length - (nodeText.get(id) ?? 0);
        if (allocatedText > 1_000_000) throw new Error("component_text_limit");
        nodeText.set(id, text.length);
      };
      const get = (id: unknown, root = false): Node => {
        if (!Number.isSafeInteger(id) || (!root && id === 0)) {
          throw new Error("component_node_policy");
        }
        const node = nodes.get(id as number);
        if (!node) throw new Error("component_unknown_node");
        return node;
      };
      worker.onmessage = (event: MessageEvent) => {
        if (joined.aborted || current !== generation) return;
        try {
          const value = event.data;
          if (!record(value) || value.version !== 1 || ++messageCount > 128) {
            throw new Error("component_message_limit");
          }
          if (value.type === "fetch" && event.ports.length === 1) {
            void serve(value, event.ports[0]).catch(fail);
            return;
          }
          if (value.type === "failed") {
            fail();
            return;
          }
          if (value.type === "action") {
            const actionId = value.actionId;
            if (
              typeof actionId !== "number" || !Number.isSafeInteger(actionId) || actionId <= 0 ||
              typeof value.actionName !== "string" || value.actionName.length === 0 ||
              value.actionName.length > 64
            ) throw new Error("component_action_policy");
            const reply = (message: Record<string, unknown>) => {
              if (!worker || joined.aborted || current !== generation) return;
              try {
                worker.postMessage({ ...message, version: 1, type: "action-result" });
              } catch {
                fail();
              }
            };
            const emitAction = grant?.emitAction;
            if (emitAction === undefined) {
              reply({
                actionId,
                ok: false,
                error: { code: "action_unavailable", message: "action_unavailable" },
              });
              return;
            }
            const action = Promise.resolve().then(() =>
              emitAction(value.actionName as string, value.payload)
            );
            void action.then(
              (result) => reply({ actionId, ok: true, value: result ?? null }),
              (error) =>
                reply({
                  actionId,
                  ok: false,
                  error: {
                    code: typeof (error as { code?: unknown })?.code === "string"
                      ? ((error as { code: string }).code.slice(0, 64))
                      : "action_failed",
                    message: error instanceof Error ? error.message.slice(0, 256) : "action_failed",
                  },
                }),
            );
            return;
          }
          if (value.type === "dom") {
            if (
              !Array.isArray(value.commands) || value.commands.length > 1024 ||
              JSON.stringify(value).length > 512_000
            ) throw new Error("component_message_limit");
            for (const raw of value.commands) {
              if (!Array.isArray(raw) || raw.length > 5) {
                throw new Error("component_command_policy");
              }
              const [kind, id, a, b, c] = raw;
              if (kind === "create") {
                if (
                  !Number.isSafeInteger(id) || id <= 0 || id > 1_000_000 || nodes.has(id) ||
                  nodes.size >= 4096 || typeof a !== "string" || typeof c !== "string"
                ) throw new Error("component_node_limit");
                let node: Node;
                if (a === "#text") node = document.createTextNode(c);
                else if (a === "#comment") node = document.createComment("");
                else if (a === "#static") {
                  node = b === "svg"
                    ? document.createElementNS("http://www.w3.org/2000/svg", "g")
                    : document.createElement("span");
                  if (node instanceof HTMLElement) node.style.display = "contents";
                  node.appendChild(safeHtml(c, b === "svg"));
                } else {
                  if (
                    !(b === "svg" ? svgTags : htmlTags).has(a.toLowerCase()) ||
                    !["", "svg"].includes(b)
                  ) throw new Error("component_element_policy");
                  node = b === "svg"
                    ? document.createElementNS("http://www.w3.org/2000/svg", a)
                    : document.createElement(a);
                }
                const walker = document.createTreeWalker(node, NodeFilter.SHOW_ALL);
                let cost = 1;
                while (walker.nextNode()) cost++;
                allocatedNodes += cost;
                if (allocatedNodes > 4096) throw new Error("component_node_limit");
                accountText(id, c);
                nodes.set(id, node);
              } else if (kind === "insert") {
                const node = get(id), parent = get(a, true), anchor = b === 0 ? null : get(b);
                if (anchor && anchor.parentNode !== parent) {
                  throw new Error("component_anchor_policy");
                }
                parent.insertBefore(node, anchor);
              } else if (kind === "remove") get(id).parentNode?.removeChild(get(id));
              else if (kind === "text" && typeof a === "string" && a.length <= 256_000) {
                accountText(id, a);
                get(id).textContent = a;
              } else if (kind === "prop" && typeof a === "string") {
                const node = get(id);
                if (!(node instanceof Element)) throw new Error("component_property_policy");
                setProp(node, a, b);
              } else if (
                kind === "listen" && typeof a === "string" && typeof b === "string" && events.has(b)
              ) {
                const node = get(id), key = `${id}:${a}`;
                if (listeners.has(key)) continue;
                if (!(node instanceof Element) || listeners.size >= 1024) {
                  throw new Error("component_listener_limit");
                }
                listeners.add(key);
                node.addEventListener(b, (event) => {
                  if (event.type === "submit") event.preventDefault();
                  const target = event.target as HTMLInputElement | HTMLSelectElement;
                  const keyboard = event as KeyboardEvent;
                  const selected = target instanceof HTMLSelectElement
                    ? [...target.selectedOptions].slice(0, 128).map((option) => option.value)
                    : [];
                  messageCount = 0;
                  void request({
                    type: "event",
                    node: id,
                    key: a,
                    event: {
                      type: event.type,
                      isComposing: event instanceof InputEvent && event.isComposing,
                      value: String(target.value ?? "").slice(0, 64_000),
                      checked: target instanceof HTMLInputElement && target.checked,
                      multiple: target instanceof HTMLSelectElement && target.multiple,
                      values: selected,
                      key: keyboard.key,
                      ctrlKey: keyboard.ctrlKey,
                      metaKey: keyboard.metaKey,
                      shiftKey: keyboard.shiftKey,
                      altKey: keyboard.altKey,
                    },
                  }).catch(fail);
                }, { signal: eventLifetime.signal });
              } else throw new Error("component_command_policy");
            }
          } else if (
            (value.type === "ready" || value.type === "pong") && Number.isSafeInteger(value.id)
          ) {
            const operation = pending.get(value.id as number);
            if (!operation) throw new Error("component_unknown_operation");
            pending.delete(value.id as number);
            if (!pending.size) clearTimeout(deadline);
            if (!mounted && value.type === "ready") {
              container.replaceChildren(...staging.childNodes);
              nodes.set(0, container);
              mounted = true;
              container.dataset.vueState = "mounted";
            }
            operation.resolve();
          } else throw new Error("component_message_policy");
        } catch {
          fail();
        }
      };
      await request(
        {
          type: "mount",
          code,
          setupKey: progressive?.setupKey,
          context: grant && {
            ...(grant.context ?? {}),
            ...(grant.sessionId === undefined ? {} : { sessionId: grant.sessionId }),
            ...(grant.theme === undefined ? {} : { theme: grant.theme }),
          },
          ...(channel === undefined ? {} : { actorPort: channel.port2 }),
        },
        channel === undefined ? undefined : [channel.port2],
      );
      if (current !== generation || joined.aborted) return;
      heartbeat = setInterval(() => {
        messageCount = 0;
        void request({ type: "ping" }).catch(fail);
      }, 1000);
    };
    const dispose: VueIslandDisposer = () => {
      if (lifetime.signal.aborted) return;
      lifetime.abort();
      stopWorker();
      this.instances.delete(dispose);
      container.dataset.vueState = "disposed";
      restoreStyle(container, containerStyles);
      restoreStyle(boundary, boundaryStyles);
    };
    dispose.state = () => failed ? "failed" : "mounted";
    if (progressive) {
      dispose.update = async (key, next) => {
        if (key !== progressive.setupKey || next.length > 400_000 || failed) return false;
        messageCount = 0;
        await request({ type: "update", setupKey: key, code: next });
        return !failed && !joined.aborted;
      };
    }
    joined.addEventListener("abort", dispose, { once: true });
    this.instances.add(dispose);
    try {
      await start();
    } catch {
      if (!joined.aborted) fail();
    }
    if (joined.aborted) {
      dispose();
      throw joined.reason;
    }
    return dispose;
  }
  dispose() {
    this.closed = true;
    for (const instance of [...this.instances]) instance();
  }
}
