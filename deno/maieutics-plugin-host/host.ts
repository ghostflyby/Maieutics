/**
 * Plugin host process logic: spawns one permission-scoped plugin worker per
 * export module with worker-actor's `spawn()`, owns the specifier→workerId
 * registry and the `__acquire-actor` main-side router, and orchestrates
 * dependency start order, cascade teardown, crash handling, and hot reload.
 * The bus wiring lives in `mod.ts`; this module is testable without a control
 * channel.
 *
 * Cross-plugin calls reuse worker-actor's reference-acquire machinery: a
 * consumer's first call posts `__acquire-actor { specifier, refId }`; the host
 * maps the specifier to its owner worker id, rewrites the refId prefix, and
 * answers with `__serve-actor` (owner) / `__ref-acquired` (consumer). After
 * acquisition the two workers talk directly; the host is out of the data path.
 */

import { type ActorHandle, type Remote, spawn } from "@maieutics/plugin-sdk/actor";
import { actorRefCodec, collectionStreamCodec } from "../maieutics-plugin-sdk/interop.ts";
import { reactiveRefCodec } from "../maieutics-plugin-sdk/reactive_ref.ts";
import { httpCodec } from "../maieutics-plugin-sdk/http_codec.ts";
import { HTTP_AGGREGATOR_SPECIFIER } from "../maieutics-plugin-sdk/http.ts";
import type { AdmissionRequestFrame } from "../maieutics-plugin-sdk/admission.ts";
import {
  ACTOR_RELAY_CLOSE_WIRE_TYPE,
  ACTOR_RELAY_FRAME_WIRE_TYPE,
  ACTOR_RELAY_MAX_FRAME_BYTES,
  ACTOR_WIRE_VERSION,
  encodeActorWireFrame,
} from "../maieutics-plugin-sdk/actor_wire.ts";
import { STORAGE_FRAME_TYPE } from "../maieutics-runtime/storage_channel.ts";
import { HttpGateway } from "./http.ts";
import { PluginStoragePool } from "./storage_pool.ts";
import {
  BOOTSTRAP_WRAPPER_URL,
  spawnBootstrapWorker,
} from "../maieutics-runtime/worker_factory.ts";

/** Positive permission grant: `true` allows all, `false` denies, a list allows those entries. */
export type PermissionGrant = boolean | readonly string[];

export interface PermissionGrants {
  env?: PermissionGrant;
  net?: PermissionGrant;
  read?: PermissionGrant;
  write?: PermissionGrant;
  run?: PermissionGrant;
  ffi?: PermissionGrant;
  sys?: PermissionGrant;
  import?: PermissionGrant;
}

export interface PluginWorkerConfig {
  /** Export subpath, e.g. "./main"; stable identity within the plugin. */
  exportName: string;
  /** File URL of the plugin export module. */
  entryUrl: string;
  /** Canonical specifier of this export (`<name>/<subpath>`). */
  specifier: string;
}

export interface PluginConfig {
  id: string;
  /** Absolute plugin directory; read access is always injected for it. */
  rootDir: string;
  workers: readonly PluginWorkerConfig[];
  permissions: PermissionGrants;
  /** Declared dependency plugin ids (directory names), resolved by the kernel. */
  dependencies?: readonly string[];
  /** Kernel-assigned per-plugin storage directory (ADR 0022). The authoritative
   * store lives in this host process; the directory is only the persistence
   * target. Omitted configs make plugin storage fail with a typed error. */
  storage?: { readonly dataDir: string };
  /** Manifest-declared triggers (ADR 0036). Watch paths arrive already
   * kernel-expanded through the permission variable table; this host holds the
   * listeners and delivers fires through the wired sinks. */
  triggers?: readonly PluginTriggerConfig[];
}

/** The wire form of one trigger (kernel-validated, ADR 0036). */
export interface PluginTriggerConfig {
  readonly name: string;
  readonly kind: "watch" | "cron" | "interval";
  readonly action: "event" | "rediscover" | { readonly type: "event" | "rediscover" };
  readonly paths?: readonly string[];
  readonly depth?: number;
  readonly expression?: string;
  readonly seconds?: number;
}

/** Where trigger fires are delivered (wired by mod.ts): events wake the owning
 * worker (ADR 0035) and dispatch to its PluginEvent extension point; rediscover
 * sends a plugin.trigger frame to the kernel, which republishes the plugin's MCP
 * registrations. Pure runtime — no worker involvement on the rediscover path. */
export interface TriggerSinks {
  onEvent(pluginId: string, trigger: string, detail: unknown): Promise<void>;
  onRediscover(pluginId: string, trigger: string): void;
}

export interface RegisteredExtension {
  readonly pluginId: string;
  readonly exportName: string;
  readonly extensionPoint: string;
  readonly specifier: string;
}

export interface PluginState {
  readonly pluginId: string;
  readonly exportName: string;
  readonly specifier: string;
  readonly state:
    | "starting"
    | "running"
    | "stopping"
    | "stopped"
    | "failed"
    | "disabled"
    | "crashed";
  readonly failure?: string;
}

export interface HostOptions {
  /** File URL of the SDK module (materialized by the kernel). */
  sdkUrl: string;
  /** File URL of the worker entry module (materialized by the kernel). */
  workerEntryUrl: string;
  plugins: readonly PluginConfig[];
  /** Root directory that contains every plugin's storage data directory
   * (ADR 0022); the storage pool workers receive read+write on it. */
  storageDataRoot?: string;
  /** Invocation timeout per extension point call. */
  invokeTimeoutMs?: number;
  /** Maximum restarts per worker before it is disabled. */
  maxRestarts?: number;
  /** Cooperative teardown window per cascade wave. */
  stopGraceMs?: number;
  /** Service-worker lifecycle (ADR 0035): a worker with zero references is
   * stopped after this idle grace. 0 disables automatic reclamation. */
  idleGraceMs?: number;
}

const DEFAULT_INVOKE_TIMEOUT_MS = 15_000;
/** The retained cancel frames per worker while it is still starting. Bounded so a cancel
 * for a call the worker never receives cannot accumulate. */
const MAXIMUM_PENDING_CANCELS = 64;
const DEFAULT_MAX_RESTARTS = 3;
const DEFAULT_STOP_GRACE_MS = 5_000;
const DEFAULT_IDLE_GRACE_MS = 30_000;

/** Converts a `file:` URL into a host filesystem path for Deno permission grants. */
export function filePathOf(url: string): string {
  const parsed = new URL(url);
  const pathname = decodeURIComponent(parsed.pathname);
  if (parsed.hostname.length > 0 && parsed.hostname.toLowerCase() !== "localhost") {
    return `\\\\${parsed.hostname}${pathname.replaceAll("/", "\\")}`;
  }
  if (/^\/[A-Za-z]:\//.test(pathname)) {
    return pathname.slice(1).replaceAll("/", "\\");
  }
  return pathname;
}

/** Returns the parent directory of a POSIX or Windows filesystem path. */
export function dirnameOf(path: string): string {
  const index = Math.max(path.lastIndexOf("/"), path.lastIndexOf("\\"));
  if (index === 2 && /^[A-Za-z]:$/.test(path.slice(0, 2))) {
    return path.slice(0, 3);
  }
  if (index > 0) return path.slice(0, index);
  return path.startsWith("/") ? "/" : path;
}

function normalize(grant: PermissionGrant | undefined): boolean | string[] {
  if (typeof grant === "boolean" || grant === undefined) {
    return grant === true;
  }
  return [...grant];
}

function buildWorkerPermissions(
  plugin: PluginConfig,
  options: HostOptions,
): Deno.PermissionOptionsObject {
  const declaredRead = normalize(plugin.permissions.read);
  const read: boolean | string[] = typeof declaredRead === "boolean" ? declaredRead : (() => {
    const entries = new Set<string>(declaredRead);
    entries.add(plugin.rootDir);
    // The worker loads the SDK through its entry (and the subpaths it pulls in
    // — runtime, interop, reactive, codecs), so grant the whole SDK directory,
    // not just the entry file. Same for the worker entry module's directory
    // (it lives beside the host implementation) and for the shared runtime
    // directory: a nested worker created through the shared bootstrap enters
    // the wrapper module (worker_bootstrap.ts) and its imports
    // (bootstrap_contract.ts, worker_patch.ts) from that directory.
    entries.add(dirnameOf(filePathOf(options.sdkUrl)));
    entries.add(dirnameOf(filePathOf(options.workerEntryUrl)));
    entries.add(dirnameOf(filePathOf(BOOTSTRAP_WRAPPER_URL)));
    // No DENO_DIR read grant is needed: Deno resolves jsr:/npm: modules
    // internally without a filesystem read permission (the cache is not a
    // user-facing read target), and reading DENO_DIR/HOME here would require
    // env access the broker does not grant.
    return [...entries];
  })();
  // An undeclared import grant (the kernel config serializes it as an empty
  // array) must not deny registry module resolution: Deno's jsr:/npm:
  // concretizer fetches version metadata from these hosts, and a denied fetch
  // inside the hooked worker neither falls back to the cache nor fails fast —
  // it hangs or raises mid-initialization. The default allowlist is the same
  // registry set the host's own bare --allow-import permits, so the worker
  // never exceeds its parent; a declared grant narrows or denies it.
  const declaredImport = plugin.permissions.import;
  const importGrant: PermissionGrant = declaredImport === undefined ||
      (Array.isArray(declaredImport) && declaredImport.length === 0)
    ? ["jsr.io", "npm.jsr.io", "registry.npmjs.org"]
    : declaredImport;
  return {
    env: normalize(plugin.permissions.env),
    net: normalize(plugin.permissions.net),
    read,
    write: normalize(plugin.permissions.write),
    run: normalize(plugin.permissions.run),
    ffi: normalize(plugin.permissions.ffi),
    sys: normalize(plugin.permissions.sys),
    import: normalize(importGrant),
  };
}

/** The worker's RPC surface as seen by the host: extension points by name. */
interface WorkerRpc {
  [method: string]: (payload: unknown) => Promise<unknown>;
}

/** One contract identity exported by a worker's entry module: the export key
 * (what a dependency imports), the extension point name (what providers
 * address), the defining module URL (the identity's owner), and the element
 * kind (data or service). */
interface ContractExportIdentity {
  readonly exportName: string;
  readonly name: string;
  readonly owner: string;
  readonly serviceKind: "data" | "service";
}

/** Identity + runtime handle of one spawned worker. */
interface WorkerHandle {
  plugin: PluginConfig;
  config: PluginWorkerConfig;
  /** Canonical specifier of this worker's export; interop identity. */
  specifier: string;
  actor: Remote<WorkerRpc> & ActorHandle;
  worker: Worker;
  state: "starting" | "running" | "stopping" | "stopped" | "failed" | "disabled" | "crashed";
  failure?: string;
  extensionPoints: Set<string>;
  /** Contract identities (extension points) this worker's entry exports. */
  contractIdentities: ContractExportIdentity[];
  /** Incremented whenever a reload, stop or restart retires this worker generation. */
  generation: number;
  restarts: number;
  /** Cancel frames that arrived while the worker was still starting, replayed once it is
   * running. The plugin module is not loaded before that, so nothing is listening. */
  pendingCancels: string[];
  /** ADR 0035: when the worker last reached zero references (undefined while
   * referenced or running its grace). */
  idleSince?: number;
}

const enum State {
  Starting = "starting",
  Running = "running",
  Stopping = "stopping",
  Stopped = "stopped",
  Failed = "failed",
  Disabled = "disabled",
  Crashed = "crashed",
}

function specifierOf(_plugin: PluginConfig, worker: PluginWorkerConfig): string {
  return worker.specifier;
}

/** Optional owned infrastructure; supplying a resource transfers its lifetime to the host. */
export interface HostResources {
  storage?: PluginStoragePool;
  http?: HttpGateway;
}

export class PluginHost {
  readonly extensions: RegisteredExtension[] = [];

  #workers = new Map<string, WorkerHandle>();
  #bySpecifier = new Map<string, string>(); // specifier → workerKey
  #options: HostOptions;
  /** Live per-plugin config registry (ADR 0037): the boot-time options snapshot was
   * frozen, so triggers could never re-arm after a reload added, replaced, or removed a
   * plugin in-process. Reloads and stops keep this map current; `#installTriggers`
   * reads it instead of the frozen options. */
  #plugins = new Map<string, PluginConfig>();
  /** ADR 0035 reference ledgers: in-flight extension-point invocations and
   * live actor serve channels per worker key. Zero for the whole idle grace
   * makes a running worker reclaimable. */
  #inFlight = new Map<string, number>();
  #openChannels = new Map<string, number>();
  #idleSince = new Map<string, number>();
  #starting = new Map<string, Promise<void>>();
  #idleMonitor: ReturnType<typeof setInterval> | undefined;
  /** Live Kestrel-relayed frontend actor channels keyed by kernel relayId.
   * Registered synchronously as `"opening"` before awaiting worker startup so
   * early frames buffer in FIFO order and early close cancels cleanly without
   * leaking ports or `#openChannels` counts. */
  #actorRelays = new Map<
    string,
    | {
      readonly state: "opening";
      readonly relayId: string;
      readonly workerKey: string;
      readonly pendingFrames: Uint8Array<ArrayBuffer>[];
      pendingBytes: number;
      closed: boolean;
    }
    | {
      readonly state: "open";
      readonly relayId: string;
      readonly workerKey: string;
      readonly port: MessagePort;
    }
  >();
  #actorRelaySender: ((frame: Uint8Array) => void) | undefined;
  /** Trigger delivery sinks (ADR 0036), wired by mod.ts before startAll. */
  #triggerSinks: TriggerSinks | undefined;
  #triggerDisposers: Array<() => void> = [];
  #acquireRouterInstalled = false;
  #http: HttpGateway | undefined;
  #httpStopping: Promise<void> | undefined;
  /** Authoritative per-plugin storage execution pool (ADR 0022): the frame
   * router feeds it, the shutdown path closes it. Inert until a plugin worker
   * posts a frame. */
  readonly #storage: PluginStoragePool;

  /** Kernel capability caller, wired by mod.ts once the bus is up (the same
   * late-wiring pattern as ReplManager's reporter). Requests carry the plugin
   * identity the host derives from its own worker→plugin mapping. */
  #capabilityCaller:
    | ((
      plugin: string,
      capability: string,
      payload: unknown,
    ) => Promise<unknown>)
    | undefined;

  /** Sets (or replaces) the kernel capability caller. Must be non-null before a
   * plugin worker posts a capability.request; earlier requests are refused with
   * a typed capability_unavailable response. */
  setCapabilityCaller(
    caller:
      | ((
        plugin: string,
        capability: string,
        payload: unknown,
      ) => Promise<unknown>)
      | undefined,
  ): void {
    this.#capabilityCaller = caller;
  }

  /** Wires the binary control-bus sender for relayed frontend actor frames. */
  setActorRelaySender(sender: ((frame: Uint8Array) => void) | undefined): void {
    this.#actorRelaySender = sender;
  }

  /** Opens one binary Actor relay channel directly to a worker's exported actor surface. */
  async openActorRelay(
    relayId: string,
    pluginId: string,
    exportName: string,
    actorName: string,
  ): Promise<void> {
    if (
      this.#disposed || relayId.length === 0 || this.#actorRelays.has(relayId) ||
      this.#actorRelays.size >= 64
    ) {
      this.#sendActorRelayClose(relayId, "relay_unavailable", "Actor relay could not be opened.");
      return;
    }
    const key = workerKey(pluginId, exportName);
    if (!this.#workers.has(key)) {
      this.#sendActorRelayClose(
        relayId,
        "actor_not_found",
        "Target plugin worker is not registered.",
      );
      return;
    }
    const opening = {
      state: "opening" as const,
      relayId,
      workerKey: key,
      pendingFrames: [] as Uint8Array<ArrayBuffer>[],
      pendingBytes: 0,
      closed: false,
    };
    this.#actorRelays.set(relayId, opening);
    try {
      await this.#ensureStarted(key);
    } catch (error: unknown) {
      if (this.#actorRelays.get(relayId) === opening) {
        this.#actorRelays.delete(relayId);
        opening.pendingFrames.length = 0;
        if (!opening.closed) {
          opening.closed = true;
          this.#sendActorRelayClose(
            relayId,
            "relay_unavailable",
            error instanceof Error ? error.message : String(error),
          );
        }
      }
      return;
    }
    if (opening.closed || this.#disposed || this.#actorRelays.get(relayId) !== opening) {
      if (this.#actorRelays.get(relayId) === opening) this.#actorRelays.delete(relayId);
      opening.pendingFrames.length = 0;
      if (!opening.closed) {
        opening.closed = true;
        this.#sendActorRelayClose(relayId, "relay_unavailable", "Actor relay was cancelled.");
      }
      return;
    }
    const handle = this.#workers.get(key);
    if (handle === undefined || handle.state !== State.Running || handle.worker === undefined) {
      this.#actorRelays.delete(relayId);
      opening.pendingFrames.length = 0;
      opening.closed = true;
      this.#sendActorRelayClose(
        relayId,
        "relay_unavailable",
        "Target plugin worker is not running.",
      );
      return;
    }

    const { port1, port2 } = new MessageChannel();
    const entry = { state: "open" as const, relayId, workerKey: key, port: port1 };
    this.#actorRelays.set(relayId, entry);
    this.#openChannels.set(key, (this.#openChannels.get(key) ?? 0) + 1);
    port1.onmessage = (event: MessageEvent<unknown>) => {
      const data = event.data;
      if (data instanceof Uint8Array) {
        if (data.byteLength > ACTOR_RELAY_MAX_FRAME_BYTES) {
          this.closeActorRelay(relayId, true, "relay_protocol_error", "Relay frame exceeds limit.");
          return;
        }
        try {
          this.#actorRelaySender?.(encodeActorWireFrame({
            version: ACTOR_WIRE_VERSION,
            type: ACTOR_RELAY_FRAME_WIRE_TYPE,
            relayId,
          }, data));
        } catch {
          this.closeActorRelay(relayId, true, "relay_send_failed", "Failed to relay actor frame.");
        }
        return;
      }
      if (data !== null && typeof data === "object" && "close" in data) {
        const info = data as { code?: unknown; message?: unknown };
        this.closeActorRelay(
          relayId,
          true,
          typeof info.code === "string" ? info.code : "relay_closed",
          typeof info.message === "string" ? info.message : undefined,
        );
        return;
      }
      this.closeActorRelay(relayId, true, "relay_protocol_error", "Invalid worker relay frame.");
    };
    port1.onmessageerror = () => {
      this.closeActorRelay(relayId, true, "relay_protocol_error", "Worker relay port error.");
    };
    port1.start();

    try {
      handle.worker.postMessage(
        {
          type: "maieutics-actor-relay-open",
          relayId,
          actor: actorName,
          port: port2,
        },
        { transfer: [port2] },
      );
    } catch {
      port2.close();
      opening.pendingFrames.length = 0;
      this.closeActorRelay(
        relayId,
        true,
        "relay_unavailable",
        "Worker could not accept relay port.",
      );
      return;
    }

    const buffered = opening.pendingFrames.splice(0);
    for (const queued of buffered) {
      if (this.#actorRelays.get(relayId) !== entry) break;
      try {
        port1.postMessage(queued, { transfer: [queued.buffer] });
      } catch {
        this.closeActorRelay(relayId, true, "relay_closed", "Worker relay port closed.");
        break;
      }
    }
  }

  /** Forwards one binary Actor frame from Kestrel to the worker's relay port. */
  forwardActorRelayFrame(relayId: string, payload: Uint8Array): void {
    const entry = this.#actorRelays.get(relayId);
    if (entry === undefined) {
      this.#sendActorRelayClose(relayId, "relay_not_found", "Unknown actor relay.");
      return;
    }
    if (payload.byteLength > ACTOR_RELAY_MAX_FRAME_BYTES) {
      this.closeActorRelay(relayId, true, "relay_protocol_error", "Relay frame exceeds limit.");
      return;
    }
    const copy = new Uint8Array(payload);
    if (entry.state === "opening") {
      if (
        entry.pendingFrames.length >= 64 ||
        entry.pendingBytes + copy.byteLength > 2 * 1024 * 1024
      ) {
        this.closeActorRelay(
          relayId,
          true,
          "relay_protocol_error",
          "Relay opening buffer exceeded.",
        );
        return;
      }
      entry.pendingBytes += copy.byteLength;
      entry.pendingFrames.push(copy);
      return;
    }
    try {
      entry.port.postMessage(copy, { transfer: [copy.buffer] });
    } catch {
      this.closeActorRelay(relayId, true, "relay_closed", "Worker relay port closed.");
    }
  }

  /** Closes one active or opening actor relay and optionally notifies Kestrel. */
  closeActorRelay(
    relayId: string,
    notifyKernel = false,
    code = "relay_closed",
    message?: string,
  ): void {
    const entry = this.#actorRelays.get(relayId);
    if (entry === undefined) return;
    this.#actorRelays.delete(relayId);
    if (entry.state === "opening") {
      entry.closed = true;
      entry.pendingFrames.length = 0;
      if (notifyKernel) this.#sendActorRelayClose(relayId, code, message);
      return;
    }
    const count = this.#openChannels.get(entry.workerKey) ?? 0;
    if (count <= 1) this.#openChannels.delete(entry.workerKey);
    else this.#openChannels.set(entry.workerKey, count - 1);
    entry.port.onmessage = null;
    entry.port.onmessageerror = null;
    try {
      entry.port.postMessage(null);
    } catch {
      /* Port already closed. */
    }
    try {
      entry.port.close();
    } catch {
      /* Port already closed. */
    }
    if (notifyKernel) this.#sendActorRelayClose(relayId, code, message);
  }

  #closeActorRelaysForWorker(key: string, code: string, message: string): void {
    for (const [relayId, entry] of [...this.#actorRelays]) {
      if (entry.workerKey === key) this.closeActorRelay(relayId, true, code, message);
    }
  }

  #sendActorRelayClose(relayId: string, code: string, message?: string): void {
    if (relayId.length === 0) return;
    try {
      this.#actorRelaySender?.(encodeActorWireFrame({
        version: ACTOR_WIRE_VERSION,
        type: ACTOR_RELAY_CLOSE_WIRE_TYPE,
        relayId,
        code,
        ...(message === undefined ? {} : { message }),
      }));
    } catch {
      /* Control bus already gone. */
    }
  }

  /** The plugin HTTP gateway (aggregator + router), created on first use. */
  httpGateway(): HttpGateway {
    return this.#http ??= new HttpGateway();
  }

  constructor(options: HostOptions, resources: HostResources = {}) {
    this.#options = options;
    this.#http = resources.http;
    // The pool workers' grants are narrower than the host's: read+write on
    // the plugin-data root plus read on the materialized module directories
    // for the pool worker, engine, and storage_channel.ts. The channel
    // statically imports ../maieutics-plugin-sdk/sync_mailbox.ts.
    const moduleDirs = [
      dirnameOf(filePathOf(options.workerEntryUrl)),
      dirnameOf(filePathOf(BOOTSTRAP_WRAPPER_URL)),
    ];
    const dataRoot = options.storageDataRoot;
    this.#storage = resources.storage ?? new PluginStoragePool({
      readDirs: dataRoot === undefined ? moduleDirs : [...moduleDirs, dataRoot],
      writeDirs: dataRoot === undefined ? [] : [dataRoot],
    });
    for (const plugin of options.plugins) {
      this.#plugins.set(plugin.id, plugin);
      for (const workerConfig of plugin.workers) {
        const key = workerKey(plugin.id, workerConfig.exportName);
        this.#workers.set(key, {
          plugin,
          config: workerConfig,
          specifier: specifierOf(plugin, workerConfig),
          actor: undefined as never,
          worker: undefined as never,
          state: State.Stopped,
          extensionPoints: new Set(),
          contractIdentities: [],
          generation: 0,
          restarts: 0,
          pendingCancels: [],
        });
        this.#bySpecifier.set(workerConfig.specifier, key);
      }
    }
    this.#installAcquireRouter();
  }

  /** Starts every worker in topological waves (dependencies first) and collects the registry.
   * One broken plugin fails alone: its worker ends Failed with the reason recorded, its
   * dependents still start (their actor acquisitions will refuse until it is reloaded), and
   * the host process — and with it every healthy plugin — stays up. */
  async startAll(): Promise<readonly RegisteredExtension[]> {
    const waves = this.#computeStartWaves();
    for (const wave of waves) {
      await Promise.all(wave.map((key) =>
        this.#startWorker(key).catch((error: unknown) => {
          const handle = this.#workers.get(key);
          if (handle !== undefined) {
            handle.state = State.Failed;
            handle.failure = error instanceof Error ? error.message : String(error);
          }
          console.error(`[plugin-host] start of '${key.replaceAll("\u0000", "/")}' failed:`, error);
        })
      ));
    }
    const registrations = this.#collectExtensions();
    this.#refreshExtensions(registrations);
    this.#startIdleMonitor();
    this.#installTriggers();
    return registrations;
  }

  /** Wires trigger delivery (ADR 0036); must be set before startAll so the
   * listeners install with the sinks in place. */
  setTriggerSinks(sinks: TriggerSinks | undefined): void {
    this.#triggerSinks = sinks;
  }

  /** Materializes one listener per declared trigger (ADR 0036): watch paths are
   * already kernel-expanded; missing paths are tolerated (a trigger may predate
   * the software it watches). Watch fires coalesce per trigger (500ms, matching
   * the kernel watcher); timers fire at most once per tick. Bounded: one
   * listener per trigger, replaced wholesale on reinstall. */
  #installTriggers(): void {
    // A lifecycle mutation that resumed across dispose() must not re-arm watchers or
    // timers the disposal just cleared (invariant 15): leaked intervals would keep the
    // host process alive after its unload handler.
    if (this.#disposed) return;
    for (const dispose of this.#triggerDisposers.splice(0)) {
      try {
        dispose();
      } catch {
        // already gone
      }
    }

    if (this.#triggerSinks === undefined) return;
    for (const plugin of this.#plugins.values()) {
      for (const trigger of plugin.triggers ?? []) {
        this.#installTrigger(plugin.id, trigger);
      }
    }
  }

  #installTrigger(pluginId: string, trigger: PluginTriggerConfig): void {
    // The action arrives as "rediscover" or the object form {type: "rediscover"}
    // (kernel wire form); normalize once.
    const action = typeof trigger.action === "string"
      ? trigger.action
      : (trigger.action as { type?: string }).type === "rediscover"
      ? "rediscover"
      : "event";
    const fire = (detail: unknown): void => {
      if (this.#disposed) return;
      const sinks = this.#triggerSinks;
      if (sinks === undefined) return;
      if (action === "rediscover") {
        sinks.onRediscover(pluginId, trigger.name);
        return;
      }

      void sinks.onEvent(pluginId, trigger.name, detail).catch((error: unknown) => {
        console.error(
          `[plugin-host] trigger '${pluginId}/${trigger.name}' event delivery failed: ` +
            `${error instanceof Error ? error.message : String(error)}`,
        );
      });
    };

    if (trigger.kind === "interval") {
      const seconds = Math.max(1, trigger.seconds ?? 1);
      const timer = setInterval(() => fire({ kind: "interval", seconds }), seconds * 1_000);
      this.#triggerDisposers.push(() => clearInterval(timer));
      return;
    }

    if (trigger.kind === "cron") {
      const timer = setInterval(
        () => {
          if (this.#cronDue(trigger.expression ?? "", new Date())) {
            fire({ kind: "cron", expression: trigger.expression });
          }
        },
        30_000,
      );
      this.#triggerDisposers.push(() => clearInterval(timer));
      return;
    }

    // watch: coalesce per trigger; Deno.watchFs is recursive but the depth cap
    // bounds the watched tree, and a missing root just ends the watcher (a
    // trigger may predate the software it watches — reinstall checks nothing).
    const roots = (trigger.paths ?? []).map((path) =>
      path.endsWith("/**") ? path.slice(0, -3).replace(/\/$/, "") : path
    );
    let pending: ReturnType<typeof setTimeout> | undefined;
    for (const root of roots) {
      try {
        const watcher = Deno.watchFs(root, { recursive: true });
        this.#triggerDisposers.push(() => {
          try {
            watcher.close();
          } catch {
            // already closed
          }
        });
        void (async () => {
          try {
            for await (const _event of watcher) {
              void _event;
              if (pending !== undefined) clearTimeout(pending);
              pending = setTimeout(() => {
                pending = undefined;
                fire({ kind: "watch", paths: trigger.paths });
              }, 500);
            }
          } catch {
            // watcher closed or root vanished
          }
        })();
      } catch {
        // root does not exist (yet) — tolerated by design
      }
    }
  }

  /** Five-field local-time cron matching (test surface over the private due
   * check; the sampling tick calls it every 30s). `*`, lists, ranges, and steps
   * match the kernel-validated grammar. */
  cronMatches(expression: string, now: Date): boolean {
    return this.#cronDue(expression, now);
  }

  /** Five-field local-time cron matching at a 30s sampling tick. `*`, lists,
   * ranges, and steps match the kernel-validated grammar. */
  #cronDue(expression: string, now: Date): boolean {
    const fields = expression.split(/\s+/).filter((part) => part.length > 0);
    if (fields.length !== 5) return false;
    const values = [
      now.getMinutes(),
      now.getHours(),
      now.getDate(),
      now.getMonth() + 1,
      now.getDay(),
    ];
    return fields.every((field, index) => this.#cronFieldMatches(field, values[index]));
  }

  #cronFieldMatches(field: string, value: number): boolean {
    return field.split(",").some((part) => {
      const [range, stepText] = part.split("/");
      const step = stepText === undefined ? 1 : Math.max(1, Number.parseInt(stepText, 10));
      if (Number.isNaN(step)) return false;
      const ends = range === "*"
        ? [value, value]
        : range.split("-").map((n) => Number.parseInt(n, 10));
      if (ends.some((n) => Number.isNaN(n))) return false;
      const [from, to] = ends.length === 1 ? [ends[0], ends[0]] : ends;
      return value >= from && value <= to && (value - from) % step === 0;
    });
  }

  /** The Service-Worker reclamation monitor (ADR 0035): every tick, a running
   * worker with zero references (no in-flight invocation, no live actor
   * channel, not pinned as a dependency of a running worker) that has stayed
   * unreferenced for the idle grace is stopped cooperatively. Stopped workers
   * keep their registry entries and are restarted on demand. */
  #startIdleMonitor(): void {
    if (this.#idleMonitor !== undefined) return;
    const grace = this.#options.idleGraceMs ?? DEFAULT_IDLE_GRACE_MS;
    if (grace <= 0) return;
    // A quarter of the grace per tick: short graces (tests, tight settings) get
    // timely reclamation without ever busy-looping.
    const tick = Math.max(50, Math.min(1_000, Math.floor(grace / 4)));
    this.#idleMonitor = setInterval(() => {
      void this.reclaimIdleWorkers().catch(() =>
        console.error("[plugin-host] idle reclamation failed")
      );
    }, tick);
  }

  /** Run maintenance at the supplied timestamp and join its queued stops. */
  async reclaimIdleWorkers(now = Date.now()): Promise<void> {
    if (this.#disposed) return;
    const grace = this.#options.idleGraceMs ?? DEFAULT_IDLE_GRACE_MS;
    if (grace <= 0) return;
    const stopped: Promise<void>[] = [];
    for (const key of this.#workers.keys()) {
      const handle = this.#requireHandle(key);
      if (handle.state !== State.Running) {
        this.#idleSince.delete(key);
        continue;
      }

      const referenced = (this.#inFlight.get(key) ?? 0) > 0 ||
        (this.#openChannels.get(key) ?? 0) > 0 ||
        this.#http?.hasProvider(handle.specifier) ||
        this.#isDependencyOfRunningWorker(key);
      if (referenced) {
        this.#idleSince.delete(key);
        continue;
      }

      const since = this.#idleSince.get(key) ?? now;
      this.#idleSince.set(key, since);
      if (now - since >= grace) {
        this.#idleSince.delete(key);
        // Cooperative stop through the serialized lifecycle tail: the
        // provider-dead notification fires and dependents drop contributions,
        // exactly as they would when the worker dies. The next reference
        // restarts it.
        stopped.push(this.#enqueueLifecycle(() => this.#stopWorker(key)));
      }
    }
    await Promise.all(stopped);
  }

  /** True when some RUNNING worker declares (transitively — one edge here)
   * a dependency on this worker: a running consumer pins its dependencies. */
  #isDependencyOfRunningWorker(key: string): boolean {
    for (const handle of this.#workers.values()) {
      if (handle.state !== State.Running) continue;
      if (this.#dependencyOf(workerKey(handle.plugin.id, handle.config.exportName)).includes(key)) {
        return true;
      }
    }

    return false;
  }

  /** Replaces the public registry snapshot with the current per-worker extension points. */
  #refreshExtensions(registrations: RegisteredExtension[]): void {
    this.extensions.length = 0;
    this.extensions.push(...registrations);
  }

  /** Invokes one extension point on the targeted plugin worker. A stopped
   * worker is started on demand (Service-Worker wake, ADR 0035): the
   * requirements closure (transitive dependencies) comes up first, then the
   * worker, then the dispatch. The invocation holds a reference for its whole
   * duration so the reclaimer cannot race it. */
  async invoke(
    pluginId: string,
    exportName: string,
    extensionPoint: string,
    request: unknown,
  ): Promise<unknown> {
    const key = workerKey(pluginId, exportName);
    const initial = this.#requireHandle(key);
    const generation = initial.generation;
    await this.#ensureStarted(key);
    if (extensionPoint === "__maieuticsActorCall") {
      for (;;) {
        const tail = this.#lifecycleTail;
        await tail;
        if (tail === this.#lifecycleTail) break;
      }
      const current = this.#workers.get(key);
      if (
        current !== initial || initial.generation !== generation ||
        initial.state !== State.Running
      ) {
        const error = new Error(
          "The plugin worker generation was retired before Actor dispatch.",
        );
        error.name = "ActorGrantInvalidError";
        throw error;
      }
    }
    const handle = this.#requireHandle(key);
    if (handle.state !== State.Running) {
      throw new Error(
        `Plugin worker '${pluginId}/${exportName}' is not running (state ${handle.state}).`,
      );
    }
    if (extensionPoint !== "__maieuticsActorCall" && !handle.extensionPoints.has(extensionPoint)) {
      throw new Error(
        `Extension point '${extensionPoint}' is not registered by '${pluginId}/${exportName}'.`,
      );
    }
    const actor = handle.actor as unknown as Record<string, (p: unknown) => Promise<unknown>>;
    const call = actor[extensionPoint];
    if (typeof call !== "function") {
      throw new Error(
        `Extension point '${extensionPoint}' has no remote callable on '${pluginId}/${exportName}'.`,
      );
    }
    this.#inFlight.set(key, (this.#inFlight.get(key) ?? 0) + 1);
    try {
      return await call(request);
    } finally {
      const current = this.#inFlight.get(key) ?? 1;
      if (current <= 1) this.#inFlight.delete(key);
      else this.#inFlight.set(key, current - 1);
    }
  }

  /** Posts a cancel frame for one in-flight invocation to the owning worker. The
   * worker's SDK aborts the matching handler signal; a worker that ignores the
   * abort keeps running until the kernel stops it.
   *
   * A cancel that cannot be delivered yet — the worker is still starting or stopped, so
   * its plugin module is not loaded and nothing is listening — is queued and replayed when
   * the worker reaches `Running`. Dropping it would let a cancelled handler start and run
   * to completion, side effects included, with only its value discarded. `Stopped` is NOT
   * terminal: an invocation wakes it on demand (ADR 0035), so a cancel arriving before that
   * wake must be queued too. Only a worker that can never run the call is a genuine no-op.
   * Fire-and-forget by design: the invoke's own result/error still settles the kernel's
   * pending call. */
  cancelInvoke(pluginId: string, exportName: string, callId: string): void {
    const key = workerKey(pluginId, exportName);
    const handle = this.#workers.get(key);
    if (handle === undefined || handle.state === State.Failed || handle.state === State.Disabled) {
      return;
    }

    if (handle.state !== State.Running) {
      // Replayed by #flushPendingCancels once the worker is running. Bounded like every
      // other per-worker queue: a cancel for a call this worker never receives must not
      // accumulate.
      handle.pendingCancels.push(callId);
      if (handle.pendingCancels.length > MAXIMUM_PENDING_CANCELS) handle.pendingCancels.shift();
      return;
    }

    this.#postCancel(handle, callId);
  }

  /** Posts one cancel frame, tolerating a worker that terminated in between. */
  #postCancel(handle: WorkerHandle, callId: string): void {
    try {
      handle.worker.postMessage({ type: "tool.cancel", callId });
    } catch {
      // The worker terminated between the state check and the post; the invoke
      // settles through its own error path.
    }
  }

  /** Replays the cancels that arrived before their worker could receive them. */
  #flushPendingCancels(handle: WorkerHandle): void {
    if (handle.pendingCancels.length === 0) return;
    const pending = handle.pendingCancels.splice(0);
    for (const callId of pending) this.#postCancel(handle, callId);
  }

  /** Ensures a worker is running (ADR 0035 wake): its transitive dependency
   * closure starts first (dependencies before dependents), then the worker.
   * Concurrent wake requests share one start; an explicit wake resets the
   * crash counter — a deliberate reference is not a crash loop. */
  #ensureStarted(key: string): Promise<void> {
    const pending = this.#starting.get(key);
    if (pending !== undefined) return pending;
    const started = this.#enqueueLifecycle(async () => {
      if (this.#disposed) throw new Error("The plugin host was disposed.");
      const handle = this.#requireHandle(key);
      if (handle.state === State.Running) return;
      handle.restarts = 0;
      await this.#startSubgraph(this.#requirementsClosure(key));
      await this.#startWorker(key);
    }).then(
      () => {
        this.#starting.delete(key);
      },
      () => {
        this.#starting.delete(key);
      },
    );
    // The tail mutation itself is what callers await; the cleanup chain keeps
    // the map tidy without changing the awaited outcome.
    this.#starting.set(key, started.then(() => undefined, () => undefined));
    void started;
    return started;
  }

  /** The worker plus its transitive dependencies (the requirements direction —
   * what must run BEFORE this worker can). */
  #requirementsClosure(rootKey: string): string[] {
    const closure = new Set<string>([rootKey]);
    let grew = true;
    while (grew) {
      grew = false;
      for (const key of [...closure]) {
        for (const dep of this.#dependencyOf(key)) {
          if (!closure.has(dep)) {
            closure.add(dep);
            grew = true;
          }
        }
      }
    }

    return [...closure];
  }

  /** Snapshot of per-worker lifecycle states (backward compatible registry field). */
  states(): PluginState[] {
    const result: PluginState[] = [];
    for (const handle of this.#workers.values()) {
      result.push({
        pluginId: handle.plugin.id,
        exportName: handle.config.exportName,
        specifier: handle.specifier,
        state: handle.state,
        ...(handle.failure === undefined ? {} : { failure: handle.failure }),
      });
    }
    return result;
  }

  // Per-plugin count of completed lifecycle mutations (reloads and stops),
  // incremented once per completion BEFORE the registry frame that completion
  // emits goes out (mod.ts sends the frame from the resolved promise). The
  // kernel uses it to tell the post-reload registry frame from an unrelated
  // one: a watched reload's exports may return different results over
  // identical registration records, so the kernel defers its forced
  // rediscovery until a frame reports the epoch it observed when the reload
  // was sent. Monotonic within one host process; a fresh host process starts
  // from zero again (a regression reads as "host restarted").
  #reloadEpochs = new Map<string, number>();

  /** Snapshot of the per-plugin lifecycle completion epochs for registry frames. */
  reloadEpochs(): ReadonlyMap<string, number> {
    return new Map(this.#reloadEpochs);
  }

  #recordReloadEpoch(pluginId: string): void {
    this.#reloadEpochs.set(pluginId, (this.#reloadEpochs.get(pluginId) ?? 0) + 1);
  }

  /** Cascade-disables one worker and every transitive dependent, then restarts topologically.
   * When a replacement {@link PluginConfig} is supplied (permission/config change), the worker's
   * plugin configuration is updated first so the rebuilt workers carry the new grants. */
  // Lifecycle mutations (reload cascades, crash cascades) are serialized through
  // this tail: mod.ts dispatches plugin.reload fire-and-forget and a worker death
  // fires its own cascade, so two cascades could otherwise interleave — a stale
  // cascade stopping a worker a newer reload just started (leaving it Running
  // with cleared extension points), or a Running dependent over a Stopped
  // dependency. One mutation runs at a time; each recomputes its closure fresh.
  #lifecycleTail: Promise<void> = Promise.resolve();

  /** Set synchronously by dispose(); every queued mutation and every wave
   * boundary checks it so an in-flight reload can neither spawn nor resurrect
   * workers after disposal. */
  #disposed = false;

  #enqueueLifecycle<T>(mutation: () => Promise<T>): Promise<T> {
    const run = this.#lifecycleTail.then(mutation);
    this.#lifecycleTail = run.then(
      () => undefined,
      () => undefined,
    );
    return run;
  }

  reload(
    pluginId: string,
    exportName: string,
    nextConfig?: PluginConfig,
  ): Promise<void> {
    // Serialized behind any in-flight lifecycle mutation (another reload or a
    // crash cascade), so cascades never interleave.
    return this.#enqueueLifecycle(() => this.#reloadCore(pluginId, exportName, nextConfig));
  }

  async #reloadCore(
    pluginId: string,
    exportName: string,
    nextConfig?: PluginConfig,
  ): Promise<void> {
    if (this.#disposed) return;
    const key = workerKey(pluginId, exportName);
    let handle = this.#workers.get(key);
    if (nextConfig !== undefined && nextConfig !== null) {
      if (handle === undefined) {
        // Upsert (ADR 0037): a replacement for a worker the host does not know — a
        // plugin activated after boot — creates and starts it instead of being a
        // no-op. The approval activation path rides this. The live plugin registry
        // is updated only once the worker is found, so a replacement naming no such
        // export leaves no half-applied state.
        const created = nextConfig.workers.find((w) => w.exportName === exportName);
        if (created === undefined) return;
        this.#plugins.set(nextConfig.id, nextConfig);
        handle = {
          plugin: nextConfig,
          config: created,
          specifier: specifierOf(nextConfig, created),
          actor: undefined as never,
          worker: undefined as never,
          state: State.Stopped,
          extensionPoints: new Set(),
          contractIdentities: [],
          generation: 0,
          restarts: 0,
          pendingCancels: [],
        };
        this.#workers.set(key, handle);
        this.#bySpecifier.set(handle.specifier, key);
      } else {
        this.#plugins.set(nextConfig.id, nextConfig);
        handle.plugin = nextConfig;
        const nextWorker = nextConfig.workers.find((w) => w.exportName === exportName);
        if (nextWorker !== undefined) {
          // The rebuilt worker must load the replacement entry URL, not the
          // stale one from the pre-reload config.
          handle.config = { ...handle.config, ...nextWorker };
        }
        // Specifier identity is the worker's canonical interop name; a config
        // change may rename an entrypoint, so refresh the by-specifier map.
        await this.#http?.withdrawProvider(handle.specifier);
        this.#bySpecifier.delete(handle.specifier);
        handle.specifier = nextWorker?.specifier ?? handle.specifier;
        this.#bySpecifier.set(handle.specifier, key);
      }
    }
    if (handle === undefined) return;
    handle.generation += 1;
    await this.#cascade(key);
    if (this.#disposed) return;
    // Restart the whole cascaded closure (the worker plus its transitive
    // dependents) in topological waves; restarting only the target would leave
    // dependents permanently Stopped until the next host-process restart.
    await this.#startSubgraph(this.#dependencyClosure(key));
    // Re-check after the restart waves: dispose() during the subgraph start must not
    // refresh extensions or re-arm triggers against a torn-down host.
    if (this.#disposed) return;
    this.#refreshExtensions(this.#collectExtensions());
    this.#installTriggers();
    this.#recordReloadEpoch(pluginId);
  }

  /** The live worker list of one plugin, from the same registry reloads and stops
   * maintain (NOT the frozen boot config): trigger delivery resolves its targets
   * through this, so a plugin activated or reshaped after boot still receives its
   * events (ADR 0036/0037). */
  workersOf(pluginId: string): readonly PluginWorkerConfig[] {
    return this.#plugins.get(pluginId)?.workers ?? [];
  }

  /** Stops one worker and its transitive dependents WITHOUT restarting them and
   * removes the worker from the host set (ADR 0037 revocation): the plugin's approval
   * no longer covers its declarations, so the workers leave entirely instead of
   * rebooting with stale grants. Re-approval re-adds them through a
   * replacement-bearing reload (the upsert path of `reload`). */ stop(
    pluginId: string,
    exportName: string,
  ): Promise<void> {
    // Serialized behind any in-flight lifecycle mutation, like a reload.
    return this.#enqueueLifecycle(() => this.#stopCore(pluginId, exportName));
  }

  async #stopCore(pluginId: string, exportName: string): Promise<void> {
    if (this.#disposed) return;
    const key = workerKey(pluginId, exportName);
    const handle = this.#workers.get(key);
    if (handle === undefined) return;
    handle.generation += 1;
    // The cascade closes the dependents too (they cannot honor their declarations
    // without the dependency); their handles stay so a later re-approval of the
    // dependency restarts them through the upsert closure.
    await this.#cascade(key);
    // Dispose() ran during the awaited cascade: the host is tearing down and must not
    // re-arm triggers (the #installTriggers fence) or mutate registry state behind it.
    if (this.#disposed) return;
    this.#workers.delete(key);
    this.#bySpecifier.delete(handle.specifier);
    let remains = false;
    for (const candidate of this.#workers.keys()) {
      if (candidate.startsWith(`${pluginId}\u0000`)) {
        remains = true;
        break;
      }
    }
    if (!remains) this.#plugins.delete(pluginId);
    this.#refreshExtensions(this.#collectExtensions());
    this.#installTriggers();
    this.#recordReloadEpoch(pluginId);
  }

  /** Collects the current registry snapshot from every worker's extension points. */
  #collectExtensions(): RegisteredExtension[] {
    const registrations: RegisteredExtension[] = [];
    for (const key of this.#workers.keys()) {
      const handle = this.#requireHandle(key);
      for (const name of handle.extensionPoints) {
        registrations.push({
          pluginId: handle.plugin.id,
          exportName: handle.config.exportName,
          extensionPoint: name,
          specifier: handle.specifier,
        });
      }
    }
    return registrations;
  }

  dispose(): void {
    if (this.#disposed) return;
    // Fence first: queued lifecycle mutations and every wave boundary check
    // this, so an in-flight reload can neither finish nor resurrect workers.
    this.#disposed = true;
    for (const dispose of this.#triggerDisposers.splice(0)) {
      try {
        dispose();
      } catch {
        // already gone
      }
    }

    if (this.#idleMonitor !== undefined) {
      clearInterval(this.#idleMonitor);
      this.#idleMonitor = undefined;
    }
    for (const relayId of [...this.#actorRelays.keys()]) {
      this.closeActorRelay(relayId, true, "host_disposed", "Plugin host disposed.");
    }
    this.#httpStopping = this.#http?.dispose();
    void this.#httpStopping?.catch(() =>
      console.error("[plugin-host] HTTP gateway shutdown failed")
    );
    this.#storage.dispose();
    for (const handle of this.#workers.values()) {
      if (handle.actor !== undefined && handle.state !== State.Stopped) {
        try {
          void handle.actor.dispose();
        } catch {
          // best-effort shutdown
        }
      }
      handle.state = State.Stopped;
    }
  }

  /** Closes the storage pool (databases checkpoint on close) and disposes the
   * host. The process exit path (mod.ts) awaits this; `dispose()` alone keeps
   * the fast synchronous teardown used by tests and crash paths (a terminated
   * pool worker is crash-equivalent for SQLite: WAL recovery on reopen). */
  async shutdown(): Promise<void> {
    const failures: unknown[] = [];
    try {
      await this.#storage.shutdown();
    } catch (error) {
      failures.push(error);
    }
    try {
      this.dispose();
    } catch (error) {
      failures.push(error);
    }
    try {
      await this.#httpStopping;
    } catch (error) {
      failures.push(error);
    }
    if (failures.length === 1) throw failures[0];
    if (failures.length > 1) throw new AggregateError(failures, "Plugin host shutdown failed");
  }

  // —— Acquire router (main side) ——

  #installAcquireRouter(): void {
    if (this.#acquireRouterInstalled) return;
    this.#acquireRouterInstalled = true;
    // The router is attached per spawned worker (see #attachAcquireListener);
    // nothing to install at construction.
  }

  /** Attach the acquire router to a freshly spawned worker. */
  #attachAcquireListener(worker: Worker): void {
    worker.addEventListener("message", (event: MessageEvent) => {
      const frame = event.data as {
        type?: string;
        specifier?: unknown;
        refId?: unknown;
        name?: unknown;
        ep?: unknown;
        def?: unknown;
        providerKey?: unknown;
        providerModule?: unknown;
        sab?: unknown;
        id?: unknown;
        capability?: unknown;
        payload?: unknown;
      };
      if (frame?.type === "capability.request") {
        // A plugin worker asks the kernel for one catalogued capability. Identity
        // comes from the worker→plugin mapping, never from the frame (same rule
        // as the storage relay): a worker cannot claim another plugin's grants.
        const requester = event.currentTarget as Worker;
        const sender = [...this.#workers.values()].find((handle) => handle.worker === requester);
        const id = typeof frame.id === "string" ? frame.id : "";
        const capability = typeof frame.capability === "string" ? frame.capability : "";
        if (id === "") return;
        if (
          sender === undefined ||
          capability === "" ||
          this.#capabilityCaller === undefined
        ) {
          requester.postMessage({
            type: "capability.response",
            id,
            ok: false,
            code: sender === undefined ? "capability_unattributed" : "capability_unavailable",
            message: sender === undefined
              ? "The requesting worker is not a registered plugin worker."
              : "The kernel capability caller is not wired yet.",
          });
          return;
        }

        const caller = this.#capabilityCaller;
        void caller(sender.plugin.id, capability, frame.payload).then(
          (result: unknown) => {
            requester.postMessage({ type: "capability.response", id, ok: true, result });
          },
          (error: Error & { code?: string }) => {
            requester.postMessage({
              type: "capability.response",
              id,
              ok: false,
              code: error.code ?? "capability_failed",
              message: error.message,
            });
          },
        );
        return;
      }
      if (frame?.type === STORAGE_FRAME_TYPE) {
        const requester = event.currentTarget as Worker;
        const sender = [...this.#workers.values()].find((handle) => handle.worker === requester);
        if (sender !== undefined && frame.sab instanceof SharedArrayBuffer) {
          // Identity comes from the worker→plugin mapping, never from the
          // frame: a relayed mailbox cannot claim another plugin's store.
          this.#storage.handle(sender.plugin, frame.sab);
        }
        return;
      }
      if (frame?.type === "__admit") {
        const requester = event.currentTarget as Worker;
        const provider = [...this.#workers.values()].find((handle) => handle.worker === requester);
        if (
          provider !== undefined &&
          typeof frame.ep === "string" &&
          typeof frame.def === "string" &&
          typeof frame.providerKey === "string" &&
          typeof frame.providerModule === "string" &&
          frame.sab instanceof SharedArrayBuffer
        ) {
          this.httpGateway().admit(
            frame as AdmissionRequestFrame,
            provider.specifier,
            provider.plugin.id,
          );
        }
        return;
      }
      if (frame?.type !== "__acquire-actor") return;
      const specifier = frame.specifier;
      const refId = frame.refId;
      if (typeof specifier !== "string" || typeof refId !== "string") return;
      const requester = event.currentTarget as Worker;
      const name = typeof frame.name === "string" ? frame.name : undefined;
      void this.#routeAcquire(requester, specifier, refId, name);
    });
    worker.addEventListener("message", (event: MessageEvent) => {
      const frame = event.data as { type?: string; specifier?: unknown };
      if (frame?.type !== "__ref-released") return;
      if (typeof frame.specifier !== "string") return;
      const key = this.#bySpecifier.get(frame.specifier);
      if (key === undefined) return;
      const count = this.#openChannels.get(key) ?? 0;
      if (count <= 1) this.#openChannels.delete(key);
      else this.#openChannels.set(key, count - 1);
    });
  }

  /** Bootstraps the owner↔holder channel for a specifier acquire. A stopped
   * owner is started on demand (ADR 0035): the acquire itself is the reference
   * that wakes it, and the open channel pins it against reclamation. */
  async #routeAcquire(
    requester: Worker,
    specifier: string,
    refId: string,
    name?: string,
  ): Promise<void> {
    if (this.#disposed) return;
    if (specifier === HTTP_AGGREGATOR_SPECIFIER) {
      const provider = [...this.#workers.values()].find((handle) => handle.worker === requester);
      if (!provider) return;
      const { port1, port2 } = new MessageChannel();
      this.httpGateway().serveCollection(port1, {
        pluginId: provider.plugin.id,
        specifier: provider.specifier,
      });
      requester.postMessage(
        { type: "__ref-acquired", refId, port: port2 },
        { transfer: [port2] },
      );
      return;
    }
    const key = this.#bySpecifier.get(specifier);
    if (key === undefined) {
      this.#denyAcquire(requester, refId, "actor_not_found");
      return;
    }
    const requesterHandle = [...this.#workers.values()].find((handle) =>
      handle.worker === requester
    );
    const ownerHandle = this.#workers.get(key);
    if (requesterHandle === undefined) return;
    if (ownerHandle === undefined) {
      this.#denyAcquire(requester, refId, "actor_unavailable");
      return;
    }
    if (
      requesterHandle.plugin.id !== ownerHandle.plugin.id &&
      !(requesterHandle.plugin.dependencies ?? []).includes(ownerHandle.plugin.id)
    ) {
      this.#denyAcquire(requester, refId, "actor_forbidden");
      return;
    }
    try {
      await this.#ensureStarted(key);
    } catch (error: unknown) {
      console.error(
        `[plugin-host] acquire of '${specifier}' failed to start its owner: ` +
          `${error instanceof Error ? error.message : String(error)}`,
      );
      this.#denyAcquire(requester, refId, "actor_start_failed");
      return;
    }
    const owner = this.#requireHandle(key);
    if (owner.state !== State.Running || owner.worker === undefined) {
      console.error(
        `[plugin-host] acquire of '${specifier}' refused: owner is ${owner.state}.`,
      );
      this.#denyAcquire(requester, refId, "actor_unavailable");
      return;
    }
    this.#openChannels.set(key, (this.#openChannels.get(key) ?? 0) + 1);
    const { port1, port2 } = new MessageChannel();
    // serveWorker dispatches __serve-ref / __ref-acquired; the specifier rides
    // on the serve frame so the owner serves the right surface. The optional
    // name addresses a specific surface (a remote collection) when present;
    // the host stays agnostic and forwards it unchanged.
    owner.worker.postMessage(
      {
        type: "__serve-ref",
        refId,
        specifier,
        ...(name === undefined ? {} : { name }),
        port: port1,
      },
      { transfer: [port1] },
    );
    requester.postMessage(
      { type: "__ref-acquired", refId, port: port2 },
      { transfer: [port2] },
    );
  }

  #denyAcquire(requester: Worker, refId: string, code: string): void {
    requester.postMessage({ type: "__ref-denied", refId, code });
  }

  // —— Lifecycle ——

  async #startWorker(key: string): Promise<void> {
    const handle = this.#requireHandle(key);
    if (handle.state === State.Running || handle.state === State.Starting) return;
    handle.state = State.Starting;
    handle.failure = undefined;
    try {
      // The plugin worker is a ROOT worker: the factory spawns it directly at
      // worker_entry.ts (which installs the shared bootstrap before the SDK),
      // preserving the caller's deno permission option exactly.
      const worker = spawnBootstrapWorker(this.#options.workerEntryUrl, {
        profile: "plugin",
        deno: {
          permissions: buildWorkerPermissions(handle.plugin, this.#options),
        },
      });
      // Handle worker error events from the earliest possible moment: Deno
      // rethrows a worker error as an uncaught host error — killing the whole
      // plugin host process — unless an `onerror` property handler is attached
      // at dispatch time. worker-actor's spawn installs its own handler later;
      // this one covers the bootstrap window, and routes through #handleDeath,
      // which ignores non-Running workers so the classification stays coherent.
      worker.onerror = (event) => {
        event.preventDefault?.();
        this.#handleDeath(key, (event as ErrorEvent).error ?? event.message);
      };
      worker.onmessageerror = () => this.#handleDeath(key, "Worker message deserialization error");
      this.#attachAcquireListener(worker);
      // The worker's SDK reads its specifier and the actor-entry registry of
      // its declared dependencies from this per-worker message. It must be
      // posted before spawn() runs the handshake: the SDK awaits the config
      // before calling serveWorker, which is what sends the handshake frame.
      worker.postMessage({
        type: "maieutics-config",
        payload: {
          specifier: handle.specifier,
          actorEntries: this.#dependencyActorEntries(handle),
        },
      });
      const actor = await spawn<WorkerRpc>(worker, {
        codecs: [actorRefCodec, collectionStreamCodec, httpCodec, reactiveRefCodec],
        signal: AbortSignal.timeout(this.#options.invokeTimeoutMs ?? DEFAULT_INVOKE_TIMEOUT_MS),
        onDeath: (reason: unknown) => this.#handleDeath(key, reason),
      });
      handle.actor = actor;
      handle.worker = worker;
      // worker-actor's own onerror classifies the crash internally but never
      // suppresses the event, and Deno rethrows an unsuppressed worker error as
      // an uncaught host error — killing the whole plugin host process. Wrap
      // (not replace) it: preventDefault first, then their handler, then the
      // state classification (#handleDeath ignores non-Running workers, so a
      // double dispatch stays coherent).
      const actorOnError = worker.onerror;
      worker.onerror = (event) => {
        event.preventDefault?.();
        actorOnError?.call(worker, event);
        this.#handleDeath(key, (event as ErrorEvent).error ?? event.message);
      };
      await this.#initWorker(key);
      if (this.#disposed) {
        try {
          worker.terminate();
        } catch {
          // already gone
        }
        throw new Error("The plugin host was disposed during worker startup.");
      }
      handle.state = State.Running;
      // The plugin module is loaded now, so its cancel listener exists: replay the frames
      // that arrived while this worker was starting.
      this.#flushPendingCancels(handle);
    } catch (error) {
      handle.state = State.Failed;
      handle.failure = error instanceof Error ? error.message : String(error);
      if (handle.worker !== undefined) {
        try {
          handle.worker.terminate();
        } catch {
          // already gone
        }
      }
      throw error;
    }
  }

  #initWorker(key: string): Promise<void> {
    const handle = this.#requireHandle(key);
    const ready = new Promise<void>((resolve, reject) => {
      const timeout = setTimeout(() => {
        reject(new Error(`Plugin worker '${key}' did not become ready.`));
      }, this.#options.invokeTimeoutMs ?? DEFAULT_INVOKE_TIMEOUT_MS);
      // addEventListener coexists with spawn's onmessage property (which owns
      // the RPC response channel); the ready/init-error frames are host-side.
      const onMessage = (event: MessageEvent): void => {
        const frame = event.data as {
          type?: string;
          extensionPoints?: string[];
          contractIdentities?: ContractExportIdentity[];
          message?: string;
        };
        if (frame?.type === "ready") {
          handle.worker.removeEventListener("message", onMessage);
          for (const name of frame.extensionPoints ?? []) handle.extensionPoints.add(name);
          handle.contractIdentities = frame.contractIdentities ?? [];
          clearTimeout(timeout);
          resolve();
        } else if (frame?.type === "init-error") {
          handle.worker.removeEventListener("message", onMessage);
          clearTimeout(timeout);
          reject(new Error(frame.message ?? "Plugin worker failed to initialize."));
        }
      };
      handle.worker.addEventListener("message", onMessage);
    });
    handle.worker.postMessage({
      type: "init",
      entryUrl: handle.config.entryUrl,
      specifier: handle.specifier,
    });
    return ready;
  }

  #handleDeath(key: string, reason: unknown): void {
    const handle = this.#workers.get(key);
    if (handle === undefined || handle.state === State.Stopped) return;
    handle.state = State.Crashed;
    handle.failure = reason instanceof Error ? reason.message : String(reason);
    handle.restarts += 1;
    if (handle.restarts > (this.#options.maxRestarts ?? DEFAULT_MAX_RESTARTS)) {
      handle.state = State.Disabled;
    }
    // Serialized behind the lifecycle tail (a crash cascade must not interleave
    // with a reload or a reclamation stop) — the comment on #lifecycleTail.
    void this.#enqueueLifecycle(() => this.#cascade(key));
  }

  async #cascade(rootKey: string): Promise<void> {
    const closure = this.#dependencyClosure(rootKey);
    // Reverse-topological waves: leaves first, wave-parallel, waves-serial.
    const waves = this.#reverseWaves(closure);
    for (const wave of waves) {
      await Promise.all(wave.map((key) => this.#stopWorker(key)));
    }
  }

  async #stopWorker(key: string): Promise<void> {
    const handle = this.#workers.get(key);
    if (handle === undefined || handle.state === State.Stopped || handle.state === State.Failed) {
      return;
    }
    handle.generation += 1;
    this.#closeActorRelaysForWorker(key, "worker_stopped", "Plugin worker stopped.");
    // Before the worker dies, tell every dependency it contributes to that this
    // provider is gone, so the definers drop its remote contributions (the
    // provider's change stream would otherwise hang and the value would linger).
    await this.#http?.withdrawProvider(handle.specifier);
    this.#notifyProviderDead(handle);
    handle.state = State.Stopping;
    const grace = this.#options.stopGraceMs ?? DEFAULT_STOP_GRACE_MS;
    const stopped = Promise.race([
      handle.actor?.dispose().catch(() => {}),
      new Promise<void>((resolve) => setTimeout(resolve, grace)),
    ]);
    await stopped;
    handle.state = State.Stopped;
    // ADR 0035: extension points and contract identities are RETAINED across
    // stops — a Service-Worker registration survives termination, the kernel
    // registry keeps routing (an invoke re-starts the worker), and a cold
    // restart still knows the dependency contract identities. They are
    // replaced only by a reload's fresh registration.
    void handle.extensionPoints;
    void handle.contractIdentities;
  }

  /** Notifies every worker that `stopped` contributes to (its declared
   * dependencies) that the provider is dead, so they drop its contributions.
   * The notification rides the worker-actor RPC surface (a bare postMessage
   * frame would be ignored by the worker runtime's onmessage dispatcher). */
  #notifyProviderDead(stopped: WorkerHandle): void {
    const declared = new Set(stopped.plugin.dependencies ?? []);
    for (const candidate of this.#workers.values()) {
      if (candidate.plugin.id !== stopped.plugin.id && declared.has(candidate.plugin.id)) {
        if (candidate.state === State.Running && candidate.actor !== undefined) {
          try {
            void (candidate.actor as unknown as Record<
              string,
              (specifier: string) => Promise<unknown>
            >)["__maieuticsProviderDead"](stopped.specifier).catch((error: unknown) => {
              console.error(
                `[plugin-host] provider-dead notification to '${candidate.specifier}' failed: ` +
                  `${error instanceof Error ? error.message : String(error)}`,
              );
            });
          } catch {
            // best-effort: the definer may already be stopping
          }
        }
      }
    }
  }

  async #startSubgraph(keys: string[]): Promise<void> {
    const waves = this.#computeStartWaves(keys);
    for (const wave of waves) {
      if (this.#disposed) return;
      await Promise.all(
        wave.map((key) =>
          this.#startWorker(key).catch(() => {
            const handle = this.#workers.get(key);
            if (handle) handle.state = State.Failed;
          })
        ),
      );
    }
  }

  // —— Dependency graph (waves) ——

  /**
   * The actor-entry registry of this worker's declared dependencies: for each
   * dependency plugin id, the canonical specifier and the actual entry file
   * URL of every worker that plugin runs. Both come from spawn-time known
   * data (the plugin manifest exports), never from reading module sources.
   * The consumer worker's load hook uses this to decide which import edges
   * carry actor semantics and must be redirected. The dependency worker's
   * contract identities ride along so the consumer can synthesize stub
   * identity exports for them.
   */
  #dependencyActorEntries(handle: WorkerHandle): Array<{
    specifier: string;
    entryUrl: string;
    identities?: ContractExportIdentity[];
  }> {
    const result: Array<{
      specifier: string;
      entryUrl: string;
      identities?: ContractExportIdentity[];
    }> = [];
    const declared = new Set(handle.plugin.dependencies ?? []);
    for (const candidate of this.#workers.values()) {
      if (candidate.plugin.id !== handle.plugin.id && declared.has(candidate.plugin.id)) {
        if (candidate.specifier.length > 0) {
          result.push({
            specifier: candidate.specifier,
            entryUrl: candidate.config.entryUrl,
            ...(candidate.contractIdentities.length === 0
              ? {}
              : { identities: candidate.contractIdentities }),
          });
        }
      }
    }
    return result;
  }

  #dependencyOf(key: string): string[] {
    const handle = this.#workers.get(key);
    if (handle === undefined) return [];
    const result: string[] = [];
    for (const depId of handle.plugin.dependencies ?? []) {
      for (const [candidateKey, candidate] of this.#workers) {
        if (candidate.plugin.id === depId) result.push(candidateKey);
      }
    }
    return result;
  }

  #computeStartWaves(scope?: string[]): string[][] {
    const keys = scope ?? [...this.#workers.keys()];
    const remaining = new Set(keys);
    const waves: string[][] = [];
    while (remaining.size > 0) {
      const wave = [...remaining].filter((key) =>
        this.#dependencyOf(key).every((dep) => !remaining.has(dep))
      );
      if (wave.length === 0) {
        // Cycle: break it deterministically (start everything left).
        wave.push(...remaining);
      }
      for (const key of wave) remaining.delete(key);
      waves.push(wave);
    }
    return waves;
  }

  #dependencyClosure(rootKey: string): string[] {
    const closure = new Set<string>([rootKey]);
    let grew = true;
    while (grew) {
      grew = false;
      for (const key of this.#workers.keys()) {
        if (closure.has(key)) continue;
        if (this.#dependencyOf(key).some((dep) => closure.has(dep))) {
          closure.add(key);
          grew = true;
        }
      }
    }
    return [...closure];
  }

  #reverseWaves(closure: string[]): string[][] {
    const remaining = new Set(closure);
    const waves: string[][] = [];
    while (remaining.size > 0) {
      const wave = [...remaining].filter((key) =>
        this.#dependencyOf(key).every((dep) => !remaining.has(dep))
      );
      if (wave.length === 0) {
        wave.push(...remaining);
      }
      for (const key of wave) remaining.delete(key);
      waves.push(wave);
    }
    return waves;
  }

  #requireHandle(key: string): WorkerHandle {
    const handle = this.#workers.get(key);
    if (handle === undefined) {
      throw new Error(`No worker for key '${key}'.`);
    }
    return handle;
  }
}

function workerKey(pluginId: string, exportName: string): string {
  return `${pluginId}\u0000${exportName}`;
}
