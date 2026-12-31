import { finishCall, installCancelListener, startCall } from "./callCancellation.ts";
import {
  ActorResultDecodingError,
  isActorArgumentsGraph,
  isActorResultGraph,
} from "./actor_result.ts";
import {
  ACTOR_BRAND,
  actorRefCodec,
  clearActorExports,
  clearNamespaceSurface,
  COMPONENT_ACTOR_CONTRACT_SURFACE,
  decodeActorValue,
  flattenSurface,
  registerActorExport,
  setNamespaceSurface,
  setSpecifierAcquire,
} from "./actor_ref.ts";

import {
  ActorTransportError,
  createActorConnection,
  createBinaryGraphCodec,
  DEFAULT_PEER_LIMITS,
  type LinkHandle,
  messageTransport,
  serveWorker,
} from "./actor-runtime/worker.ts";
import { ACTOR_RELAY_MAX_FRAME_BYTES } from "./actor_wire.ts";
import { ExtensionPoint } from "./extension_points.ts";
import { cancelCapabilities, handleCapabilityResponse } from "./capabilities.ts";
import {
  clearDependencyStubs,
  createDependencyStub,
  createTemporaryDependencyStub,
  installDependencyLoadHook,
  invalidateDependencyStubs,
  notifyRefReleased,
  postAcquireActor,
} from "./dependency_stubs.ts";
import {
  bindServiceWorker,
  clearServiceProxies,
  convertServiceValue,
  ownSpecifier,
} from "./service_proxies.ts";
import {
  bindDefiningWorker,
  evaluateAdmissionHook,
  type ExtensionPointIdentity,
  isExtensionPoint,
  provide,
  providerCount,
  type ProviderRegistration,
  type ReactiveValue,
  setRemoteProvide,
  setRemoteUnprovide,
  setValueTransformer,
  setValueUntransformer,
  shallowRef,
  subscribe,
  unprovide,
} from "./reactive.ts";
import { collectionStreamCodec, markCollectionStream } from "./collection_stream.ts";
import { admissionMailboxFor, type AdmissionRequestFrame, answerAdmission } from "./admission.ts";
import { reactiveRefCodec } from "./reactive_ref.ts";
import { httpCodec } from "./http_codec.ts";

/** Host config the kernel writes into the worker's environment. */
interface WorkerInitConfig {
  /** Canonical specifier of this worker's plugin export. */
  specifier: string;
  /**
   * Actor-entry registry of the declared dependencies: the canonical specifier
   * and entry file URL of each dependency worker this plugin may call. The
   * load hook redirects only import edges that resolve to one of these.
   */
  actorEntries: readonly {
    specifier: string;
    entryUrl: string;
    /**
     * Contract identities (extension points) the dependency worker exports,
     * reported by the host from its ready frame. The load hook synthesizes
     * stub exports for these, so `import { ep } from "contract"` yields a
     * remote identity carrying the defining worker's specifier.
     */
    identities?: readonly { exportName: string; name: string; owner: string }[];
  }[];
}

const servingApi: Record<string, (...args: unknown[]) => unknown> = {};
let configResolve: ((config: WorkerInitConfig) => void) | undefined;
let configReject: ((error: Error) => void) | undefined;
let configPromise: Promise<WorkerInitConfig> | undefined;

function awaitConfig(): Promise<WorkerInitConfig> {
  if (configPromise === undefined) {
    configPromise = new Promise<WorkerInitConfig>((resolve, reject) => {
      configResolve = resolve;
      configReject = reject;
    });
  }
  return configPromise;
}

/**
 * Initializes the plugin worker runtime. Called once from the worker entry:
 * waits for the host's per-worker config (`maieutics-config`), registers the
 * worker-actor runtime (`serveWorker`) with the actor-ref codec, wires the
 * host `init`/`dispose` control frames, and installs the load hook that
 * redirects dependency specifiers to synthesized stubs.
 */
export async function initPluginWorker(): Promise<void> {
  if (initStarted) return;
  initStarted = true;

  const scope = self as unknown as {
    addEventListener(type: string, listener: (event: MessageEvent) => void): void;
  };
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as { type?: string; payload?: unknown };
    if (frame?.type !== "maieutics-config") return;
    const parsed = frame.payload as Partial<WorkerInitConfig>;
    if (typeof parsed.specifier !== "string" || parsed.specifier.length === 0) {
      configReject?.(new Error("The host config is missing the worker specifier."));
      return;
    }
    configResolve?.({
      specifier: parsed.specifier,
      actorEntries: Array.isArray(parsed.actorEntries) ? parsed.actorEntries : [],
    });
  });

  const config = await awaitConfig();
  bindServiceWorker(config.specifier);
  setRemoteProvide(remoteProvideImpl);
  setRemoteUnprovide(remoteUnprovideImpl);
  // Specifier-addressed acquires (decoded service references in collections)
  // route through the host's __acquire-actor frame.
  setSpecifierAcquire(postAcquireActor);
  // Service values (defineService-marked) become remote actor references; the
  // actorRefCodec encodes them to cloneable placeholders on the wire. Received
  // placeholders decode back to Remote<T> proxies.
  setValueTransformer(convertServiceValue);
  setValueUntransformer(decodeActorValue);

  installDependencyLoadHook(config.actorEntries);

  serveWorker(servingApi, {
    codecs: [actorRefCodec, collectionStreamCodec, httpCodec, reactiveRefCodec],
    onLink(link: LinkHandle): void {
      // A peer linked directly (host or another worker). Expose the flattened
      // plugin namespace over the link; the peer calls through link.rpc.
      const surface = flattenSurface(linkedSurface);
      link.serve(surface);
    },
  });

  // The init/dispose listener is separate from the config listener above; both
  // coexist on the same worker (serveWorker uses its own onmessage property).
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as { type?: string; entryUrl?: string };
    if (frame?.type === "init") {
      initialize(frame.entryUrl ?? "").catch((error) => {
        scopePostMessage({
          type: "init-error",
          message: error instanceof Error ? error.message : String(error),
        });
      });
    } else if (frame?.type === "dispose") {
      disposePlugin();
    }
  });

  scope.addEventListener("message", handleCapabilityResponse);

  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as {
      type?: string;
      relayId?: unknown;
      actor?: unknown;
      port?: unknown;
    };
    if (frame?.type !== "maieutics-actor-relay-open") return;
    const port = frame.port instanceof MessagePort
      ? frame.port
      : event.ports[0] instanceof MessagePort
      ? event.ports[0]
      : undefined;
    if (port === undefined) return;
    const actorName = typeof frame.actor === "string" ? frame.actor : "";
    openFrontendActorRelay(port, actorName);
  });

  // Admission verdicts (ADR 0021 decision 9): when this worker defines a
  // contract, the host relays providers' `__admit` frames here. The hook runs
  // synchronously inside the message handler — the providing worker is parked
  // on the shared buffer. Without a hook the contract accepts everything, but
  // the verdict is always written so the provider never waits out its timeout.
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as Partial<AdmissionRequestFrame>;
    if (frame?.type !== "__admit" || !(frame.sab instanceof SharedArrayBuffer)) {
      return;
    }
    answerAdmission(admissionMailboxFor(frame.sab), () =>
      evaluateAdmissionHook(frame.ep ?? "", {
        extensionPoint: frame.ep ?? "",
        providerSpecifier: contributorPrefix(frame.providerKey ?? ""),
        providerModule: frame.providerModule ?? "",
        existingProviders: existingContributorPrefixes(frame.ep ?? ""),
      }));
  });
}

let initStarted = false;

interface InitFrame {
  type: "init";
  entryUrl: string;
}

let linkedSurface: Record<string, unknown> = {};

async function initialize(entryUrl: string): Promise<void> {
  if (entryUrl.length === 0) {
    throw new Error("The init frame is missing the plugin entry URL.");
  }
  installCancelListener();
  const namespace = (await import(entryUrl)) as Record<string, unknown>;
  linkedSurface = namespace;
  setNamespaceSurface(namespace);
  scanExports(namespace);
  // serveWorker resolved methods at call time through the api object; the
  // extension points are known only after init, so repopulate the object now.
  for (const key of Object.keys(servingApi)) delete servingApi[key];
  for (const [name, impl] of extensionPoints) {
    const invoke = (request: unknown): unknown => {
      const raw = typeof impl === "function"
        ? (impl as (context: unknown) => unknown)(request)
        : (impl as { handler(context: unknown): unknown }).handler(request);
      // A handler returning an AsyncIterable must be passed through untouched:
      // awaiting it would flatten the stream into an object and break the
      // worker-actor iterable codec. Only promise values are awaited.
      if (raw instanceof Promise) return raw;
      return raw;
    };
    if (name === "Command" || name === "ContextProvider" || name === "ResourceProvider") {
      servingApi[name] = async (request: unknown) => {
        if (
          !request || typeof request !== "object" || !("callId" in request) ||
          typeof request.callId !== "string"
        ) {
          throw new TypeError("invalid_provider_call");
        }
        const { callId, ...context } = request;
        const { signal } = startCall(callId);
        try {
          signal.throwIfAborted();
          const value = await invoke({ ...context, signal });
          signal.throwIfAborted();
          return value;
        } finally {
          finishCall(callId);
        }
      };
    } else servingApi[name] = invoke;
  }
  // Internal host hook: a declared dependency provider stopped; drop its remote
  // contributions. Exposed on the RPC surface because the host notifies through
  // the worker-actor channel (a bare postMessage frame would be ignored by the
  // worker runtime's onmessage dispatcher).
  servingApi["__maieuticsProviderDead"] = (specifier: unknown): void => {
    if (typeof specifier !== "string") return;
    removeContributionsByProvider(specifier);
    // ADR 0035: the provider will be restarted on demand — cached stubs and
    // pending acquires against the dead instance must be invalidated so the
    // next dependency call re-acquires from the restarted worker.
    invalidateDependencyStubs(specifier);
  };
  // Host-side actor bridge. The host has no dependency-stub channel of its own, so
  // it asks a worker of the requesting plugin to perform one binary-graph actor
  // call under that worker's own plugin identity and dependency permissions.
  servingApi["__maieuticsActorCall"] = async (request: unknown) => {
    if (!request || typeof request !== "object") throw new TypeError("invalid_actor_call");
    const { specifier, actor, method, argumentsGraph, argumentCount, callId } = request as {
      specifier?: unknown;
      actor?: unknown;
      method?: unknown;
      argumentsGraph?: unknown;
      argumentCount?: unknown;
      callId?: unknown;
    };
    const argumentsEnvelope = { argumentsGraph, argumentCount };
    if (
      typeof specifier !== "string" || typeof actor !== "string" || typeof method !== "string" ||
      !isActorArgumentsGraph(argumentsEnvelope) ||
      actor.length === 0 || method.length === 0 ||
      typeof callId !== "string" || callId.length === 0 || callId.length > 128
    ) throw new TypeError("invalid_actor_call");
    const { signal } = startCall(callId);
    let temporary: ReturnType<typeof createTemporaryDependencyStub> | undefined;
    const abort = () => {
      const current = temporary;
      if (current !== undefined) void current.dispose().catch(() => {});
    };
    signal.addEventListener("abort", abort, { once: true });
    try {
      signal.throwIfAborted();
      temporary = createTemporaryDependencyStub(specifier, COMPONENT_ACTOR_CONTRACT_SURFACE);
      signal.throwIfAborted();
      const surface = temporary.surface as unknown as Record<
        string,
        Record<string, (...parameters: unknown[]) => unknown>
      >;
      const member = surface[actor];
      const call = member?.[method];
      if (typeof call !== "function") throw new Error("Actor method is unavailable.");
      const result = await call(argumentsEnvelope);
      signal.throwIfAborted();
      if (!isActorResultGraph(result)) throw new ActorResultDecodingError();
      return result;
    } finally {
      signal.removeEventListener("abort", abort);
      const current = temporary;
      temporary = undefined;
      if (current !== undefined) await current.dispose();
      finishCall(callId);
    }
  };
  scopePostMessage({
    type: "ready",
    specifier: ownSpecifier(),
    extensionPoints: [...extensionPoints.keys()],
    // Contract identities (export key + extension point name + defining module
    // URL) are reported to the host so dependency workers can synthesize stub
    // identity exports for them (stub identity replacement).
    contractIdentities: [...contractExportIdentities],
  });
}

function scanExports(namespace: Record<string, unknown>): void {
  const extensions = new Map<string, unknown>();
  const actors = new Map<string, object>();
  const contractExports: ContractExportIdentity[] = [];
  for (const [name, value] of Object.entries(namespace)) {
    if (typeof value === "function" || (typeof value === "object" && value !== null)) {
      for (
        const [extensionName, symbol] of Object.entries(ExtensionPoint as Record<string, symbol>)
      ) {
        if ((value as Record<symbol, unknown>)[symbol] === true) {
          if (extensions.has(extensionName)) {
            // The registry is keyed by extension point, so a second export claiming the
            // same point would silently replace the first. Say so instead: a carrier
            // module declares at most one export per extension point.
            console.error(
              `[maieutics] More than one export declares the '${extensionName}' extension point; ` +
                `'${name}' replaces the earlier one.`,
            );
          }
          extensions.set(extensionName, value);
        }
      }
      // Reactive (contract-mode) extension point identities: bind the defining
      // worker specifier and register a remote collection actor under the
      // extension point's name so providers in other workers can route their
      // contributions to this worker's collection. Identities are not host
      // callable, so they stay out of extensionPoints (the servingApi surface).
      // The surface is keyed by the identity name (what providers address), not
      // the export key, so `provide(ep, ...)` on an imported identity routes
      // here regardless of the local export spelling.
      if (isExtensionPoint(value)) {
        bindDefiningWorker(value, ownSpecifier());
        const identityName = value.name;
        extensionPointIdentities.set(identityName, value);
        contractExports.push({
          exportName: name,
          name: identityName,
          owner: value.owner,
          serviceKind: value.serviceKind,
        });
        registerActorExport(identityName, ownSpecifier(), collectionActorSurface(identityName));
      }
      if ((value as Record<symbol, unknown>)[ACTOR_BRAND] === true) actors.set(name, value);
    }
  }
  extensionPoints = extensions;
  contractExportIdentities = contractExports;
  exportedActors.clear();
  for (const [name, surface] of actors) {
    // The defineActor proxy exposes the real surface via __surface so the
    // owner can flatten it (a Proxy cannot be Object.entries-enumerated).
    const realSurface = (surface as { __surface?: object }).__surface ?? surface;
    registerActorExport(name, ownSpecifier(), realSurface);
    const methods: Record<string, (...args: unknown[]) => unknown> = {};
    for (const [method, fn] of Object.entries(realSurface)) {
      if (typeof fn === "function") methods[method] = fn as (...args: unknown[]) => unknown;
    }
    exportedActors.set(name, methods);
  }
}

const exportedActors = new Map<string, Record<string, (...args: unknown[]) => unknown>>();
const activeFrontendRelays = new Set<() => void>();

function openFrontendActorRelay(port: MessagePort, actorName: string): void {
  const surface = exportedActors.get(actorName);
  if (surface === undefined) {
    try {
      port.postMessage({
        close: true,
        code: "actor_not_found",
        message: "The requested frontend actor is not exported by this worker.",
      });
    } catch {
      /* Port already closed. */
    }
    port.close();
    return;
  }

  let closed = false;
  const binaryCodec = createBinaryGraphCodec({ maxBytes: ACTOR_RELAY_MAX_FRAME_BYTES });
  const transport = messageTransport({
    peerLimits: DEFAULT_PEER_LIMITS,
    maxPendingBytes: DEFAULT_PEER_LIMITS.maxFrameBytes * 4,
    messageSize(message): number {
      const size = message instanceof Uint8Array
        ? message.byteLength
        : message instanceof ArrayBuffer
        ? message.byteLength
        : -1;
      if (size < 0 || size > ACTOR_RELAY_MAX_FRAME_BYTES) {
        throw new ActorTransportError("capacity", "Actor relay frame exceeds maximum size.");
      }
      return size;
    },
    send(value) {
      const encoded = binaryCodec.encode(value);
      if (encoded.byteLength > ACTOR_RELAY_MAX_FRAME_BYTES) {
        throw new ActorTransportError(
          "capacity",
          "Actor relay outbound frame exceeds maximum size.",
        );
      }
      const copy = encoded.buffer instanceof ArrayBuffer &&
          encoded.byteOffset === 0 &&
          encoded.byteLength === encoded.buffer.byteLength
        ? encoded
        : new Uint8Array(encoded);
      port.postMessage(copy, { transfer: [copy.buffer] });
    },
    decode(message, signal) {
      if (!(message instanceof Uint8Array || message instanceof ArrayBuffer)) {
        throw new ActorTransportError("protocol", "Unsupported Actor relay frame.");
      }
      return binaryCodec.decode(message, signal);
    },
  });

  const connection = createActorConnection(transport, {
    actors: { [actorName]: surface },
    maxPendingCalls: DEFAULT_PEER_LIMITS.maxConcurrentCalls,
  });

  const teardown = (code = "relay_closed", message?: string) => {
    if (closed) return;
    closed = true;
    activeFrontendRelays.delete(disposeEntry);
    port.onmessage = null;
    port.onmessageerror = null;
    if (!transport.closed) transport.close(new ActorTransportError("closed", message ?? code));
    try {
      port.postMessage({ close: true, code, message });
    } catch {
      /* Port already closed. */
    }
    port.close();
  };

  const disposeEntry = () => teardown("worker_disposed", "Plugin worker disposed.");
  activeFrontendRelays.add(disposeEntry);

  transport.onClose((reason) => {
    const code = reason instanceof ActorTransportError &&
        (reason.code === "protocol" || reason.code === "capacity" || reason.code === "decode")
      ? "relay_protocol_error"
      : "relay_closed";
    const message = reason instanceof Error ? reason.message : undefined;
    teardown(code, message);
  });

  port.onmessage = (ev: MessageEvent<unknown>) => {
    if (closed) return;
    const data = ev.data;
    if (data === null || (typeof data === "object" && data !== null && "close" in data)) {
      transport.close(new ActorTransportError("closed", "Relay closed by host."));
      return;
    }
    if (data instanceof Uint8Array || data instanceof ArrayBuffer) {
      transport.deliver(data);
      return;
    }
    transport.close(new ActorTransportError("protocol", "Unsupported Actor relay frame."));
  };
  port.onmessageerror = () => {
    transport.close(new ActorTransportError("decode", "Actor relay port message error."));
  };
  port.start?.();
  void connection.closed.catch(() => {});
}

/**
 * The remote collection actor surface exposed by the defining worker for one
 * extension point. Providers in other workers acquire this surface (via the
 * dependency stub under the extension point's name) and call `add` to
 * contribute; `changes` streams the aggregated collection snapshots.
 *
 * The surface carries a marker so the acquire router prefers ordinary actor
 * surfaces when a worker exports both an actor and a collection under the
 * same specifier.
 */
const COLLECTION_SURFACE_MARKER = Symbol.for("maieutics/extensionPoint/v1/collectionSurface");

/** One remote contribution tracked by the defining worker: the local shallowRef
 * plus the pull-loop stop, so `remove`/dispose can withdraw it. */
interface RemoteContribution {
  registration: ProviderRegistration<unknown>;
  stop: () => void;
}

/** Remote contributions by extension point name, keyed by provider identity
 * (the acquiring worker's refId prefix serves as the per-provider key; one
 * provider contributes once per extension point). */
const remoteContributions = new Map<string, Map<string, RemoteContribution>>();

/**
 * The contributing worker's canonical specifier: everything before the last
 * `:` of a provider key (`<specifier>:<uuid>`). Specifiers never contain `:`
 * (they are `<plugin>/<entrypoint>`), so the split is unambiguous.
 */
function contributorPrefix(providerKey: string): string {
  const cut = providerKey.lastIndexOf(":");
  return cut === -1 ? providerKey : providerKey.slice(0, cut);
}

/**
 * Specifiers of the contract's current live contributors — the aggregate's
 * `existingProviders` view for admission hooks (ADR 0021 decision 9). Remote
 * contributions come from the provider keys; a local contribution is this
 * worker itself.
 */
function existingContributorPrefixes(name: string): string[] {
  const prefixes = new Set<string>();
  for (const key of remoteContributions.get(name)?.keys() ?? []) {
    prefixes.add(contributorPrefix(key));
  }
  try {
    const identity = lookupIdentity(name);
    if (identity !== undefined && providerCount(identity) > 0) {
      prefixes.add(ownSpecifier());
    }
  } catch {
    // Pre-init (no specifier): local providers cannot exist yet.
  }
  return [...prefixes];
}

/** The provider identity of an incoming contribution: the caller's worker id
 * prefix from the acquire refId (rewritten by the host to the owner id, but
 * the original holder prefix survives in the frame's refId — see below). */
let remoteContributionCounter = 0;

function collectionActorSurface(name: string): object {
  return {
    [COLLECTION_SURFACE_MARKER]: true,
    add(
      initial: unknown,
      changes: AsyncIterable<unknown>,
      providerKey?: string,
    ): Promise<void> {
      const ep = lookupIdentity(name);
      if (ep === undefined) return Promise.resolve();
      applyRemoteContribution(ep, initial, changes, providerKey);
      return Promise.resolve();
    },
    remove(providerKey?: string): Promise<void> {
      const ep = lookupIdentity(name);
      if (ep === undefined) return Promise.resolve();
      if (providerKey === undefined) {
        removeAllRemoteContributions(name);
      } else {
        removeRemoteContribution(name, providerKey);
      }
      return Promise.resolve();
    },
    changes(): AsyncIterable<unknown[]> {
      const ep = lookupIdentity(name);
      // Mark the stream so the collection-stream codec transports its elements
      // through the registry (services arrive as Remote<T> proxies, not
      // structured-clone failures).
      return ep === undefined
        ? emptyAsyncIterable()
        : markCollectionStream(subscribe(ep) as AsyncIterable<unknown[]>);
    },
  };
}

/** True when a registered surface is a remote collection actor. */
export function isCollectionSurface(surface: object): boolean {
  return (surface as Record<symbol, unknown>)[COLLECTION_SURFACE_MARKER] === true;
}

function lookupIdentity(name: string): ExtensionPointIdentity | undefined {
  return extensionPointIdentities.get(name);
}

function emptyAsyncIterable<T>(): AsyncIterable<T> {
  return {
    async *[Symbol.asyncIterator](): AsyncIterator<T> {
      // never yields
    },
  };
}

/** Applies a remote provider's contribution to the local collection: register
 * the initial value, then keep pulling the change stream and updating the
 * shallowRef. The pull loop runs independently of any consumer so the producer's
 * values stream continuously; the shallowRef stays registered until the provider's
 * stream ends (undefined values simply drop the contribution from snapshots).
 *
 * `providerKey` identifies the contributing provider (a client-generated id)
 * so a later `remove`/`unprovide` can withdraw exactly this contribution and a
 * repeated `add` with the same key replaces the previous contribution instead
 * of stacking duplicates.
 *
 * The loop must never throw outward: a failed/ended stream unregisters the
 * contribution (the provider is gone or the channel closed). */
function applyRemoteContribution(
  extensionPoint: ExtensionPointIdentity,
  initial: unknown,
  changes: AsyncIterable<unknown>,
  providerKey?: string,
): void {
  const name = extensionPoint.name;
  const key = providerKey ?? `remote:${++remoteContributionCounter}`;
  // Replace a previous contribution from the same provider (idempotent add).
  removeRemoteContribution(name, key);

  const value = shallowRef<unknown | undefined>(initial as unknown | undefined);
  const registration = provide(extensionPoint, value as ReactiveValue<unknown | undefined>);
  let stopped = false;
  const stop = (): void => {
    if (stopped) return;
    stopped = true;
    unprovide(registration);
    const byName = remoteContributions.get(name);
    if (byName?.get(key)?.registration === registration) {
      byName.delete(key);
      if (byName.size === 0) remoteContributions.delete(name);
    }
  };
  // Merge into the existing per-name map instead of replacing it: replacing
  // would drop references to contributions registered under other keys, whose
  // signals would linger unremovable in the collection.
  const byName = remoteContributions.get(name) ?? new Map<string, RemoteContribution>();
  byName.set(key, { registration, stop });
  remoteContributions.set(name, byName);

  void (async () => {
    try {
      const iterator = changes[Symbol.asyncIterator]();
      while (!stopped) {
        const next = await iterator.next();
        if (stopped) return;
        if (next.done) return stop();
        value.value = next.value as unknown | undefined;
      }
    } catch {
      // The provider's stream ended or was abandoned; withdraw the contribution.
      stop();
    }
  })();
}

/** Withdraws the remote contribution identified by `providerKey`, stopping its
 * pull loop and unregistering its shallowRef from the collection. */
function removeRemoteContribution(name: string, providerKey: string): void {
  const byName = remoteContributions.get(name);
  if (byName === undefined) return;
  byName.get(providerKey)?.stop();
}

/** Withdraws every contribution whose providerKey carries `providerSpecifier`
 * as its prefix (the provider worker is dead or stopped). Each withdrawal also
 * releases one served channel so the host's reference count follows. */
function removeContributionsByProvider(providerSpecifier: string): void {
  const prefix = `${providerSpecifier}:`;
  for (const byName of remoteContributions.values()) {
    for (const [key, contribution] of byName) {
      if (key.startsWith(prefix)) {
        contribution.stop();
        notifyRefReleased(providerSpecifier);
      }
    }
  }
}

/** Withdraws every remote contribution of one extension point. */
function removeAllRemoteContributions(name: string): void {
  const byName = remoteContributions.get(name);
  if (byName === undefined) return;
  for (const contribution of byName.values()) contribution.stop();
}

/** Routes provide() to the defining worker's remote collection. The providerKey
 * (generated on the providing side) identifies this contribution so a later
 * unprovide can withdraw exactly it. */
async function remoteProvideImpl(
  specifier: string,
  name: string,
  initial: unknown,
  changes: AsyncIterable<unknown>,
  providerKey: string,
): Promise<void> {
  const stub = createDependencyStub(specifier, name);
  const collection = (stub as unknown as Record<string, unknown>)[name] as {
    add(
      initial: unknown,
      changes: AsyncIterable<unknown>,
      providerKey: string,
    ): Promise<void>;
  };
  await collection.add(initial, markCollectionStream(changes), providerKey);
}

/** Routes unprovide() of a remote contribution back to the defining worker,
 * which withdraws the contribution by providerKey. */
async function remoteUnprovideImpl(
  specifier: string,
  name: string,
  providerKey: string,
): Promise<void> {
  const stub = createDependencyStub(specifier, name);
  const collection = (stub as unknown as Record<string, unknown>)[name] as {
    remove(providerKey: string): Promise<void>;
  };
  await collection.remove(providerKey);
}

let extensionPoints = new Map<string, unknown>();
const extensionPointIdentities = new Map<string, ExtensionPointIdentity>();

/** One contract identity exported by this worker's entry module: the export
 * key (what a dependency imports), the extension point name (what providers
 * address), the defining module URL (the identity's owner), and the element
 * kind (data or service) so imported identities carry the same category. */
interface ContractExportIdentity {
  readonly exportName: string;
  readonly name: string;
  readonly owner: string;
  readonly serviceKind: "data" | "service";
}

/** Contract identities reported in the ready frame; cleared on dispose. */
let contractExportIdentities: ContractExportIdentity[] = [];

function disposePlugin(): void {
  for (const closeRelay of [...activeFrontendRelays]) closeRelay();
  activeFrontendRelays.clear();
  exportedActors.clear();
  // Stop every remote pull loop; each stop unregisters its contribution.
  for (const byName of remoteContributions.values()) {
    for (const contribution of byName.values()) contribution.stop();
  }
  remoteContributions.clear();
  clearActorExports();
  clearServiceProxies();
  cancelCapabilities();
  extensionPoints.clear();
  extensionPointIdentities.clear();
  contractExportIdentities = [];
  linkedSurface = {};
  clearNamespaceSurface();
  clearDependencyStubs();
}

function scopePostMessage(message: unknown): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage(message);
}
