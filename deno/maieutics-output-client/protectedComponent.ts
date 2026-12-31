/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { serveComponentFetch } from "./componentFetch.ts";
import { createComponentTrafficBudget } from "./componentTraffic.ts";
import {
  channelToMessageEndpoint,
  COMPONENT_PEER_LIMITS,
  type ComponentChannel,
  type ComponentDomCommand,
  type ComponentHostRpc,
  type ComponentStateSnapshot,
  type ComponentWorkerRpc,
} from "./componentProtocol.ts";
import {
  type ActorConnection,
  createActorConnection,
  fromMessagePort,
  type Remote,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import {
  type ActorCallRequest,
  ActorResultDecodingError,
  type ActorResultGraph,
  isActorCallRequest,
  isActorResultGraph,
  serializeActorError,
} from "../maieutics-plugin-sdk/actor_result.ts";
import type { PluginHttpClient, VueIslandDisposer } from "./types.d.ts";

export type { ComponentChannel, ComponentStateSnapshot } from "./componentProtocol.ts";

/** Only the host selects a plugin mount and the context shared with it. */
export interface ComponentGrant {
  readonly http?: PluginHttpClient;
  readonly sessionId?: string;
  readonly theme?: "light" | "dark" | "high-contrast";
  readonly actor?: ComponentActorAccess;
  readonly context?: Readonly<Record<string, unknown>>;
  readonly emitAction?: (actionName: string, payload: unknown) => Promise<unknown>;
  readonly subscribeState?: (signal: AbortSignal) => AsyncIterable<ComponentStateSnapshot>;
}

/** Host-issued actor lookup scope for one plugin component mount. Arguments and results
 * cross this API as binary-graph bytes without a JSON or structured-clone value conversion. */
export interface ComponentActorAccess {
  call(request: ActorCallRequest, signal?: AbortSignal): Promise<ActorResultGraph>;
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
/** Check the batch before applying mutations, without allocating a second copy of its text. */
function withinCommandLimit(commands: readonly ComponentDomCommand[]): boolean {
  let remaining = 512_000;
  function count(value: unknown, depth: number): boolean {
    if (depth > 32 || remaining < 0) return false;
    if (typeof value === "string") {
      remaining -= 2 + value.length;
      if (remaining < 0) return false;
      for (const char of value) {
        const code = char.charCodeAt(0);
        if (code === 34 || code === 92) remaining--;
        else if (code < 32) remaining -= "\b\f\n\r\t".includes(char) ? 1 : 5;
        else if (char.length === 1 && code >= 0xd800 && code <= 0xdfff) remaining -= 5;
        if (remaining < 0) return false;
      }
    } else if (Array.isArray(value)) {
      remaining -= 2 + Math.max(0, value.length - 1);
      for (const item of value) if (!count(item, depth + 1)) return false;
    } else if (value && typeof value === "object") {
      if (
        Object.getPrototypeOf(value) !== Object.prototype && Object.getPrototypeOf(value) !== null
      ) return false;
      remaining -= 2;
      let first = true;
      for (const [key, entry] of Object.entries(value)) {
        remaining -= first ? 1 : 2;
        first = false;
        if (!count(key, depth + 1) || !count(entry, depth + 1)) return false;
      }
    } else if (typeof value === "number" && Number.isFinite(value)) {
      remaining -= String(value).length;
    } else if (typeof value === "boolean") remaining -= value ? 4 : 5;
    else if (value == null) remaining -= 4;
    else return false;
    return remaining >= 0;
  }
  return count(commands, 0);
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
      "overflow-x",
    ]);
    const boundaryStyles = captureStyle(boundary, [
      "position",
      "inset",
      "margin",
      "transform",
      "z-index",
      "max-width",
      "overflow-x",
      "contain",
    ]);
    let worker: ComponentChannel | undefined,
      generation = 0,
      failed = false,
      mounted = false;
    let nodes = new Map<number, Node>(), messageCount = 0;
    const listeners = new Set<string>();
    let eventLifetime = new AbortController();
    let deadline: ReturnType<typeof setTimeout> | undefined,
      heartbeat: ReturnType<typeof setInterval> | undefined;
    let workerConnection: ActorConnection<ComponentWorkerRpc> | undefined;
    let workerActor: (Remote<ComponentWorkerRpc["worker"]> & Disposable) | undefined;
    let pendingOps = 0;
    const stopWorker = () => {
      generation++;
      clearTimeout(deadline);
      deadline = undefined;
      clearInterval(heartbeat);
      heartbeat = undefined;
      pendingOps = 0;
      eventLifetime.abort();
      workerActor = undefined;
      workerConnection?.close();
      if (workerConnection !== undefined) void workerConnection.completion.catch(() => {});
      workerConnection = undefined;
      worker?.terminate();
      worker = undefined;
      nodes.clear();
      listeners.clear();
    };
    // Keep layout/stacking containment and horizontal scrolling without capping inline height.
    container.style.setProperty("contain", "layout style paint", "important");
    container.style.setProperty("isolation", "isolate", "important");
    container.style.setProperty("overflow-x", "auto", "important");
    for (
      const [key, value] of Object.entries({
        position: "relative",
        inset: "auto",
        margin: "0",
        transform: "none",
        "z-index": "0",
        "max-width": "100%",
        "overflow-x": "auto",
        contain: "layout style paint",
      })
    ) {
      boundary.style.setProperty(key, value, "important");
    }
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
    const withWatchdog = async <T>(operation: () => Promise<T>): Promise<T> => {
      if (!worker || !workerConnection || joined.aborted) {
        throw new Error("component_closed");
      }
      if (pendingOps >= 64) {
        fail();
        throw new Error("component_backpressure");
      }
      const opGeneration = generation;
      pendingOps++;
      if (pendingOps === 1) deadline = setTimeout(fail, 1500);
      try {
        const result = await operation();
        if (opGeneration !== generation || joined.aborted) {
          throw new Error("component_stopped");
        }
        return result;
      } finally {
        if (opGeneration === generation) {
          pendingOps = Math.max(0, pendingOps - 1);
          if (pendingOps === 0) {
            clearTimeout(deadline);
            deadline = undefined;
          }
        }
      }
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
      const channel = this.open();
      worker = channel;
      const actorLifetime = eventLifetime;
      const traffic = createComponentTrafficBudget();
      const serve = serveComponentFetch(grant?.http, actorLifetime.signal, traffic);
      const actorGrant = grant?.actor;
      channel.onerror = (event) => {
        event.preventDefault();
        fail();
      };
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
      const applyDomCommands = (commands: readonly ComponentDomCommand[]): void => {
        if (joined.aborted || current !== generation) return;
        if (
          ++messageCount > 128 || !Array.isArray(commands) || commands.length > 1024 ||
          !withinCommandLimit(commands)
        ) throw new Error("component_message_limit");
        for (const raw of commands) {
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
            let cost = 1;
            if (node.hasChildNodes()) {
              const walker = document.createTreeWalker(node, NodeFilter.SHOW_ALL);
              while (walker.nextNode()) cost++;
            }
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
              const activeWorker = workerActor;
              if (!activeWorker) return;
              void withWatchdog(() =>
                activeWorker.event(id, a, {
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
                })
              ).catch(fail);
            }, { signal: actorLifetime.signal });
          } else throw new Error("component_command_policy");
        }
      };
      const hostApi: ComponentHostRpc["host"] = {
        dom(commands) {
          try {
            applyDomCommands(commands);
            return Promise.resolve();
          } catch (error) {
            fail();
            return Promise.reject(error);
          }
        },
        fetch(request, callerSignal) {
          return serve(request, callerSignal);
        },
        async action(actionName, payload) {
          if (
            typeof actionName !== "string" || actionName.length === 0 ||
            actionName.length > 64 || !/^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(actionName)
          ) {
            fail();
            throw new Error("component_action_policy");
          }
          const emitAction = grant?.emitAction;
          if (emitAction === undefined) {
            return {
              ok: false,
              error: { code: "action_unavailable", message: "action_unavailable" },
            };
          }
          try {
            const result = await emitAction(actionName, payload);
            return { ok: true, value: result ?? null };
          } catch (error) {
            return {
              ok: false,
              error: {
                code: typeof (error as { code?: unknown })?.code === "string"
                  ? ((error as { code: string }).code.slice(0, 64))
                  : "action_failed",
                message: error instanceof Error ? error.message.slice(0, 256) : "action_failed",
              },
            };
          }
        },
        async actorInvoke(request) {
          if (actorGrant === undefined) {
            return {
              ok: false,
              error: { code: "actor_access_unavailable", message: "actor_access_unavailable" },
            };
          }
          if (!isActorCallRequest(request)) {
            return {
              ok: false,
              error: { code: "invalid_actor_call", message: "invalid_actor_call" },
            };
          }
          const actorCallSignal = AbortSignal.any([
            actorLifetime.signal,
            connection.signal,
          ]);
          try {
            const result = await actorGrant.call(request, actorCallSignal);
            if (!isActorResultGraph(result)) throw new ActorResultDecodingError();
            return { ok: true, result };
          } catch (error) {
            return { ok: false, error: serializeActorError(error) };
          }
        },
        subscribeState(callerSignal) {
          const streamSignal = callerSignal
            ? AbortSignal.any([actorLifetime.signal, connection.signal, callerSignal])
            : AbortSignal.any([actorLifetime.signal, connection.signal]);
          if (grant?.subscribeState !== undefined) {
            return Promise.resolve(grant.subscribeState(streamSignal));
          }
          const initial: ComponentStateSnapshot = {
            ...(grant?.sessionId === undefined ? {} : { sessionId: grant.sessionId }),
            ...(grant?.theme === undefined ? {} : { theme: grant.theme }),
          };
          const stream: AsyncIterable<ComponentStateSnapshot> = {
            async *[Symbol.asyncIterator]() {
              yield initial;
              if (streamSignal.aborted) return;
              await new Promise<void>((resolve) => {
                streamSignal.addEventListener("abort", () => resolve(), { once: true });
              });
            },
          };
          return Promise.resolve(stream);
        },
        failed() {
          fail();
          return Promise.resolve();
        },
      };
      const transport = fromMessagePort(channelToMessageEndpoint(channel), {
        peerLimits: COMPONENT_PEER_LIMITS,
      });
      const connection = createActorConnection<ComponentWorkerRpc>(transport, {
        actors: { host: hostApi },
        handshakeTimeoutMs: 1500,
        maxPendingCalls: 16,
      });
      workerConnection = connection;
      void connection.closed.then(() => {
        if (!actorLifetime.signal.aborted) fail();
      });
      void connection.completion.catch(() => {});
      await withWatchdog(async () => {
        await connection.ready;
        if (current !== generation || joined.aborted) return;
        const proxy = connection.actor("worker");
        workerActor = proxy;
        await proxy.mount(
          code,
          progressive?.setupKey,
          grant && {
            ...(grant.context ?? {}),
            ...(grant.sessionId === undefined ? {} : { sessionId: grant.sessionId }),
            ...(grant.theme === undefined ? {} : { theme: grant.theme }),
          },
        );
      });
      if (current !== generation || joined.aborted || failed) return;
      if (!mounted) {
        container.replaceChildren(...staging.childNodes);
        nodes.set(0, container);
        mounted = true;
        container.dataset.vueState = "mounted";
      }
      heartbeat = setInterval(() => {
        messageCount = 0;
        const activeWorker = workerActor;
        if (!activeWorker) return;
        void withWatchdog(() => activeWorker.ping()).catch(fail);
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
        if (key !== progressive.setupKey || next.length > 400_000 || failed || !workerActor) {
          return false;
        }
        messageCount = 0;
        const activeWorker = workerActor;
        await withWatchdog(() => activeWorker.update(key, next));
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
