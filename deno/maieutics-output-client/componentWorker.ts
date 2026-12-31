import { componentFetch } from "./componentFetch.ts";
import { createComponentTrafficBudget } from "./componentTraffic.ts";
import {
  COMPONENT_PEER_LIMITS,
  type ComponentDomCommand,
  type ComponentHostRpc,
  type ComponentStateSnapshot,
  type ComponentWorkerRpc,
} from "./componentProtocol.ts";
import * as Vue from "vue";
import {
  type ActorConnection,
  createActorConnection,
  fromMessagePort,
  type MessageEndpoint,
  type Remote,
} from "../maieutics-plugin-sdk/actor-runtime/browser.ts";
import {
  ACTOR_PROXY_BRAND,
  actorErrorFromPayload,
  decodeActorResultGraph,
  encodeActorArguments,
} from "../maieutics-plugin-sdk/actor_values.ts";

type Handler = (event: Record<string, unknown>) => unknown;
type Command = ComponentDomCommand;
const scope = globalThis as unknown as MessageEndpoint;
const nodes = new Map<number, RemoteNode>();
let presenterContext: Readonly<Record<string, unknown>> = Object.freeze({});
const presenterState = Vue.shallowRef<ComponentStateSnapshot>({});
const readonlyPresenterState = Vue.readonly(presenterState);
let serial = 0, queued = false, commands: Command[] = [];
let flushChain: Promise<void> = Promise.resolve();
let hostActor: (Remote<ComponentHostRpc["host"]> & Disposable) | undefined;
const connectionTraffic = createComponentTrafficBudget();
let stateSubscription: AbortController | undefined;
let app:
  | ReturnType<ReturnType<typeof Vue.createRenderer<RemoteNode, RemoteNode>>["createApp"]>
  | undefined;
let render: Vue.ShallowRef<(...args: unknown[]) => unknown> | undefined;
let setupKey: string | undefined;
let failed = false;
function fail() {
  if (!failed) {
    failed = true;
    stateSubscription?.abort();
    void hostActor?.failed().catch(() => {});
  }
}
function emit(command: Command) {
  if (failed) return;
  if (commands.length >= 1024) {
    fail();
    return;
  }
  commands.push(command);
  if (!queued) {
    queued = true;
    queueMicrotask(() => {
      void flush();
    });
  }
}
function flush(): Promise<void> {
  queued = false;
  if (!commands.length || failed || !hostActor) return flushChain;
  const batch = commands;
  commands = [];
  const target = hostActor;
  flushChain = flushChain.then(() => target.dom(batch)).catch(() => {
    fail();
  });
  return flushChain;
}
class RemoteNode {
  readonly id: number;
  parent: RemoteNode | null = null;
  children: RemoteNode[] = [];
  model?: { binding: Vue.DirectiveBinding; vnode: Vue.VNode };
  listeners = new Map<string, Handler[]>();
  props: Record<string, unknown> = {};
  constructor(readonly tag: string, namespace?: string, text?: string) {
    if (nodes.size >= 4096) throw new Error("component_node_limit");
    this.id = ++serial;
    nodes.set(this.id, this);
    emit(["create", this.id, tag, namespace ?? "", text ?? ""]);
  }
  addEventListener(type: string, handler: Handler) {
    const key = `event:${type}`;
    this.listeners.set(key, [...(this.listeners.get(key) ?? []), handler]);
    emit(["listen", this.id, key, type]);
  }
  removeEventListener(type: string, handler: Handler) {
    const key = `event:${type}`;
    this.listeners.set(key, (this.listeners.get(key) ?? []).filter((item) => item !== handler));
  }
  setAttribute(key: string, value: unknown) {
    this.patch(key, value);
  }
  removeAttribute(key: string) {
    this.patch(key, null);
  }
  patch(key: string, value: unknown) {
    this.props[key] = value;
    emit(["prop", this.id, key, value]);
  }
}
function insert(node: RemoteNode, parent: RemoteNode, anchor?: RemoteNode | null) {
  if (node.parent) node.parent.children.splice(node.parent.children.indexOf(node), 1);
  const index = anchor ? parent.children.indexOf(anchor) : -1;
  parent.children.splice(index < 0 ? parent.children.length : index, 0, node);
  node.parent = parent;
  emit(["insert", node.id, parent.id, anchor?.id ?? 0]);
}
function assign(vnode: Vue.VNode, value: unknown) {
  const callback = vnode.props?.["onUpdate:modelValue"];
  if (Array.isArray(callback)) { for (const item of callback) item(value); }
  else if (typeof callback === "function") callback(value);
}
const textModel = {
  created(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    el.addEventListener(binding.modifiers.lazy ? "change" : "input", (event) => {
      if (!el.model) return;
      const { binding, vnode } = el.model;
      if (event.isComposing) return;
      let value: unknown = (event.target as Record<string, unknown>).value;
      if (binding.modifiers.trim && typeof value === "string") value = value.trim();
      if (binding.modifiers.number || vnode.props?.type === "number") {
        const parsed = parseFloat(String(value));
        if (!Number.isNaN(parsed)) value = parsed;
      }
      assign(vnode, value);
    });
  },
  mounted(el: RemoteNode, binding: Vue.DirectiveBinding) {
    el.patch("value", binding.value ?? "");
  },
  beforeUpdate(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    el.patch("value", binding.value ?? "");
  },
};
const selectModel = {
  created(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    el.addEventListener("change", (event) => {
      if (!el.model) return;
      const { binding, vnode } = el.model;
      const target = event.target as { values: string[]; multiple: boolean; value: string };
      assign(
        vnode,
        target.multiple
          ? binding.value instanceof Set ? new Set(target.values) : target.values
          : target.value,
      );
    });
  },
  mounted(el: RemoteNode, binding: Vue.DirectiveBinding) {
    el.patch(
      "selectedValues",
      binding.value instanceof Set
        ? [...binding.value]
        : Array.isArray(binding.value)
        ? binding.value
        : [binding.value],
    );
  },
  updated(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    selectModel.mounted(el, binding);
  },
};
const equivalent = (a: unknown, b: unknown) => String(a) === String(b);
const checkModel = {
  created(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    el.addEventListener("change", (event) => {
      if (!el.model) return;
      const { binding, vnode } = el.model;
      const checked = (event.target as { checked: boolean }).checked;
      const value = vnode.props?.value ?? "on";
      const model = binding.value;
      if (Array.isArray(model)) {
        assign(
          vnode,
          checked
            ? model.some((item) => equivalent(item, value)) ? model : [...model, value]
            : model.filter((item) => !equivalent(item, value)),
        );
      } else if (model instanceof Set) {
        const next = new Set(model);
        if (checked) next.add(value);
        else next.delete(value);
        assign(vnode, next);
      } else {assign(
          vnode,
          checked ? vnode.props?.["true-value"] ?? true : vnode.props?.["false-value"] ?? false,
        );}
    });
  },
  mounted(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    const value = vnode.props?.value ?? "on";
    el.patch(
      "checked",
      Array.isArray(binding.value)
        ? binding.value.some((item) => equivalent(item, value))
        : binding.value instanceof Set
        ? binding.value.has(value)
        : equivalent(binding.value, vnode.props?.["true-value"] ?? true),
    );
  },
  updated(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    checkModel.mounted(el, binding, vnode);
  },
};
const radioModel = {
  created(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    el.addEventListener("change", () => {
      if (el.model) assign(el.model.vnode, el.model.vnode.props?.value);
    });
  },
  mounted(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.patch("checked", equivalent(binding.value, vnode.props?.value));
  },
  updated(el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) {
    el.model = { binding, vnode };
    radioModel.mounted(el, binding, vnode);
  },
};
function modelFor(el: RemoteNode, vnode: Vue.VNode) {
  return el.tag === "select"
    ? selectModel
    : vnode.props?.type === "checkbox"
    ? checkModel
    : vnode.props?.type === "radio"
    ? radioModel
    : textModel;
}
const dynamicModel = Object.fromEntries(
  ["created", "mounted", "beforeUpdate", "updated"].map((
    phase,
  ) => [phase, (el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) => {
    const model = modelFor(el, vnode) as Record<
      string,
      (el: RemoteNode, binding: Vue.DirectiveBinding, vnode: Vue.VNode) => void
    >;
    model[phase]?.(el, binding, vnode);
  }]),
);
const workerVue = {
  ...Vue,
  vModelText: textModel,
  vModelSelect: selectModel,
  vModelCheckbox: checkModel,
  vModelRadio: radioModel,
  vModelDynamic: dynamicModel,
  vShow: {
    mounted: (el: RemoteNode, value: Vue.DirectiveBinding) => el.patch("hidden", !value.value),
    updated: (el: RemoteNode, value: Vue.DirectiveBinding) => el.patch("hidden", !value.value),
  },
};
let pendingActionCount = 0;
async function emitAction(actionName: unknown, payload: unknown): Promise<unknown> {
  if (
    typeof actionName !== "string" || actionName.length === 0 ||
    actionName.length > 64 || !/^[A-Za-z][A-Za-z0-9_-]{0,63}$/.test(actionName)
  ) {
    throw Object.assign(new Error("component_action_policy"), { code: "component_action_policy" });
  }
  if (pendingActionCount >= 16) {
    throw Object.assign(new Error("component_action_limit"), { code: "component_action_limit" });
  }
  let encoded: string;
  try {
    encoded = JSON.stringify(payload ?? null);
  } catch {
    throw Object.assign(new Error("component_action_payload"), {
      code: "component_action_payload",
    });
  }
  if (encoded.length > 131_072) {
    throw Object.assign(new Error("component_action_limit"), { code: "component_action_limit" });
  }
  if (!hostActor || failed) {
    throw Object.assign(new Error("component_action_unavailable"), {
      code: "component_action_unavailable",
    });
  }
  pendingActionCount++;
  try {
    const reply = await hostActor.action(
      actionName,
      payload === undefined ? null : JSON.parse(encoded),
    );
    if (reply.ok) return reply.value ?? null;
    throw Object.assign(
      new Error(reply.error?.message || "plugin_action_failed"),
      { code: reply.error?.code || "plugin_action_failed" },
    );
  } finally {
    pendingActionCount--;
  }
}

const host = Vue.createRenderer<RemoteNode, RemoteNode>({
  createElement: (tag, namespace) => new RemoteNode(tag, namespace),
  createText: (text) => new RemoteNode("#text", undefined, text),
  createComment: (text) => new RemoteNode("#comment", undefined, text),
  setText: (node, text) => emit(["text", node.id, text]),
  setElementText: (node, text) => {
    for (const child of node.children) child.parent = null;
    node.children = [];
    emit(["text", node.id, text]);
  },
  parentNode: (node) => node.parent,
  nextSibling: (node) => node.parent?.children[node.parent.children.indexOf(node) + 1] ?? null,
  setScopeId: (node, id) => node.setAttribute(id, ""),
  insert,
  remove(node) {
    if (node.parent) node.parent.children.splice(node.parent.children.indexOf(node), 1);
    node.parent = null;
    emit(["remove", node.id]);
  },
  patchProp(node, key, _previous, value) {
    if (key.startsWith("onUpdate:")) return;
    if (/^on[A-Z]/.test(key)) {
      node.listeners.set(
        key,
        typeof value === "function" ? [value] : Array.isArray(value) ? value : [],
      );
      emit([
        "listen",
        node.id,
        key,
        key.slice(2).replace(/(?:Once|Capture|Passive)+$/, "").toLowerCase(),
      ]);
    } else if (key !== "true-value" && key !== "false-value") node.patch(key, value);
  },
  insertStaticContent(content, parent, anchor, namespace) {
    const node = new RemoteNode("#static", namespace, content);
    insert(node, parent, anchor);
    return [node, node];
  },
});
async function compile(code: string) {
  const url = URL.createObjectURL(
    new Blob(
      ["export default function(Vue, Maieutics){\n", code, "\n}"],
      { type: "text/javascript" },
    ),
  );
  try {
    return (await import(/* @vite-ignore */ url)).default;
  } finally {
    URL.revokeObjectURL(url);
  }
}

function createImportActor(
  actor: (Remote<ComponentHostRpc["host"]> & Disposable) | undefined,
) {
  if (actor === undefined) {
    return () =>
      new Proxy({} as Record<string, (...args: unknown[]) => Promise<never>>, {
        get(_target, property) {
          if (property === ACTOR_PROXY_BRAND) return true;
          if (property === "then") return undefined;
          if (typeof property !== "string") return undefined;
          return () => Promise.reject(new Error("actor_access_unavailable"));
        },
      });
  }
  let pendingCalls = 0;
  return (actorSpecifier: unknown) => {
    if (typeof actorSpecifier !== "string") throw new Error("invalid_actor_specifier");
    const separator = actorSpecifier.lastIndexOf("#");
    if (separator <= 0 || separator === actorSpecifier.length - 1) {
      throw new Error("invalid_actor_specifier");
    }
    const specifier = actorSpecifier.slice(0, separator);
    const actorName = actorSpecifier.slice(separator + 1);
    return new Proxy({} as Record<string, (...args: unknown[]) => Promise<unknown>>, {
      get(_target, property) {
        if (property === ACTOR_PROXY_BRAND) return true;
        if (property === "then") return undefined;
        if (typeof property !== "string") return undefined;
        return (...args: unknown[]) => {
          if (pendingCalls >= 8) {
            return Promise.reject(
              actorErrorFromPayload({ code: "actor_call_limit" }, "actor_call_limit"),
            );
          }
          pendingCalls++;
          let argumentsGraph: Uint8Array<ArrayBuffer>;
          try {
            argumentsGraph = encodeActorArguments(args);
          } catch (error) {
            pendingCalls--;
            return Promise.reject(error);
          }
          return (async () => {
            try {
              let reply;
              try {
                reply = await actor.actorInvoke({
                  specifier,
                  actor: actorName,
                  method: property,
                  argumentsGraph,
                  argumentCount: args.length,
                });
              } catch (error) {
                if (
                  error instanceof Error &&
                  error.message.includes("pending call budget exceeded")
                ) {
                  throw actorErrorFromPayload({ code: "actor_call_limit" }, "actor_call_limit");
                }
                throw error;
              }
              if (!reply.ok) throw actorErrorFromPayload(reply.error);
              return decodeActorResultGraph(reply.result);
            } finally {
              pendingCalls--;
            }
          })();
        };
      },
    });
  };
}

function startStateSubscription(target: Remote<ComponentHostRpc["host"]>): void {
  stateSubscription?.abort();
  const controller = new AbortController();
  stateSubscription = controller;
  void (async () => {
    try {
      const updates = await target.subscribeState(controller.signal);
      for await (const snapshot of updates) {
        if (controller.signal.aborted || failed) break;
        presenterState.value = Object.freeze({
          ...(snapshot.sessionId === undefined ? {} : { sessionId: snapshot.sessionId }),
          ...(snapshot.theme === undefined ? {} : { theme: snapshot.theme }),
        });
      }
    } catch {
      /* Subscription ends cleanly when the mount is disposed or closed. */
    }
  })();
}

const workerTransport = fromMessagePort(scope, { peerLimits: COMPONENT_PEER_LIMITS });
const workerApi: ComponentWorkerRpc["worker"] = {
  async mount(code, nextSetupKey, context) {
    if (failed || app || typeof code !== "string" || code.length > 400_000) {
      throw new Error("invalid_worker_operation");
    }
    await connection.ready;
    const target = hostActor ??= connection.actor("host");
    presenterContext = Object.freeze(context ?? {});
    presenterState.value = Object.freeze({
      ...(typeof presenterContext.sessionId === "string"
        ? { sessionId: presenterContext.sessionId }
        : {}),
      ...(presenterContext.theme === "light" || presenterContext.theme === "dark" ||
          presenterContext.theme === "high-contrast"
        ? { theme: presenterContext.theme }
        : {}),
    });
    startStateSubscription(target);
    const presenterProps = presenterContext?.props &&
        typeof presenterContext.props === "object" && !Array.isArray(presenterContext.props)
      ? presenterContext.props as Record<string, unknown>
      : {};
    const component = (await compile(code))(
      workerVue,
      Object.freeze({
        context: presenterContext,
        state: readonlyPresenterState,
        onReplyServerOnce: () => {},
        importActor: createImportActor(target),
        useFetch: () => {
          if (!Vue.getCurrentInstance()) throw new Error("plugin_fetch_requires_setup");
          const owner = new AbortController();
          Vue.onScopeDispose(() => owner.abort());
          return componentFetch(
            (request, signal) => target.fetch(request, signal),
            owner.signal,
            connectionTraffic,
          );
        },
        emitAction,
        usePresenter: () =>
          Object.freeze({
            context: presenterContext,
            state: readonlyPresenterState,
            emitAction,
          }),
      }),
    );
    setupKey = nextSetupKey;
    render = Vue.shallowRef(component.render);
    component.render = function (...args: unknown[]) {
      if (nextSetupKey !== undefined && Array.isArray(args[1])) args[1].length = 0;
      const node = render?.value.apply(this, args);
      const deopt = (item: unknown) => {
        if (!Vue.isVNode(item)) return;
        item.patchFlag = -2;
        if (Array.isArray(item.children)) { for (const child of item.children) deopt(child); }
      };
      if (nextSetupKey !== undefined) deopt(node);
      return node;
    };
    app = host.createApp(component, presenterProps);
    app.config.warnHandler = () => {};
    app.config.errorHandler = fail;
    const root = Object.create(RemoteNode.prototype) as RemoteNode;
    Object.assign(root, {
      id: 0,
      tag: "#root",
      parent: null,
      children: [],
      listeners: new Map(),
      props: {},
    });
    nodes.set(0, root);
    app.mount(root);
    await Vue.nextTick();
    await flush();
  },
  async update(nextSetupKey, code) {
    if (
      failed || !app || !render || nextSetupKey !== setupKey ||
      typeof code !== "string" || code.length > 400_000
    ) {
      throw new Error("invalid_worker_operation");
    }
    const next = (await compile(code))(workerVue);
    if (typeof next !== "function") throw new Error("invalid_render_update");
    render.value = next;
    await Vue.nextTick();
    await flush();
  },
  async event(nodeId, key, input) {
    if (failed || !app) throw new Error("invalid_worker_operation");
    const node = nodes.get(nodeId);
    if (!node || typeof key !== "string") throw new Error("unknown_event_target");
    const target = { ...input, id: node.id };
    const delivered = {
      ...input,
      target,
      currentTarget: target,
      stopPropagation() {},
      preventDefault() {},
    };
    for (const callback of node.listeners.get(key) ?? []) await callback(delivered);
    await Vue.nextTick();
    await flush();
  },
  ping() {
    if (failed) return Promise.reject(new Error("component_failed"));
    return Promise.resolve(true as const);
  },
};

const connection: ActorConnection<ComponentHostRpc> = createActorConnection<ComponentHostRpc>(
  workerTransport,
  {
    actors: { worker: workerApi },
    maxPendingCalls: 16,
  },
);
void connection.ready.then(() => {
  if (!failed) hostActor ??= connection.actor("host");
}).catch(() => {
  failed = true;
});
void connection.closed.then(() => {
  failed = true;
  stateSubscription?.abort();
});
void connection.completion.catch(() => {});
