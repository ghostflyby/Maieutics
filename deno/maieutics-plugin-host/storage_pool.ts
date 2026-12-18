/**
 * Storage execution pool (ADR 0022): a bounded, lazily-grown set of dedicated
 * workers that own the per-plugin SQLite databases, plus the host-side router
 * that feeds them.
 *
 * The host main isolate is a pure router: it resolves the sending worker to
 * its owning plugin, validates the mailbox binding, and forwards the frame to
 * the plugin's bound pool worker. The pool worker executes the synchronous
 * SQLite op and writes the reply into the mailbox directly — the main isolate
 * never blocks on storage.
 *
 * Ownership and concurrency contract:
 *   - Each plugin database is opened by exactly ONE pool worker at a time
 *     (sticky first-op assignment). Single-connection ownership keeps the
 *     ordinal counter and quota accounting correct without database-side
 *     transaction protocols; the pool must never route one plugin's frames to
 *     two workers. Rebinding happens on this single-threaded router before
 *     any frame is forwarded.
 *   - Pool workers acknowledge a forwarded frame ON RECEIPT (before
 *     executing). The pending registry therefore only covers the
 *     route→ack window; a worker crashing later leaves the realm parked on
 *     its own bounded `Atomics.wait` timeout (typed `StorageTimeout`), the
 *     same failure shape as the responder dying entirely. Because a realm
 *     has at most one outstanding op, an unacked pending's realm is by
 *     definition still parked on it — a failure reply can never race that
 *     realm's next request, so the mailbox protocol needs no sequence
 *     numbers.
 *   - On worker `error` (crash) every unacked pending of that worker is
 *     failed with a typed error reply and its plugins are unbound; the next
 *     op for such a plugin reopens the database on another worker (WAL
 *     recovery replays committed writes).
 *
 * Pool workers are trusted internal Deno children (ADR 0018 §8): they receive
 * read+write on the plugin-data root plus read on the materialized module
 * directories — narrower than the host main isolate's full grants, and
 * unrelated to plugin worker grants (plugin workers stay zero-permission for
 * storage).
 */

import { KeyedReceiptPool } from "../maieutics-plugin-sdk/actor-runtime/keyed_pool.ts";
import {
  type StorageMailbox,
  storageMailboxFor,
  writeStorageResponse,
} from "../maieutics-runtime/storage_channel.ts";

/** Frame the router forwards to a pool worker (the plugin realm's frame,
 * annotated with the router-resolved identity — a client-declared id is never
 * consulted). */
export const STORAGE_OP_FRAME_TYPE = "maieutics-storage-op";

/** Frame a pool worker sends back on receipt (before executing). */
export const STORAGE_ACK_FRAME_TYPE = "maieutics-storage-ack";

/** Frame the router sends on shutdown; the worker closes its databases. */
export const STORAGE_CLOSE_FRAME_TYPE = "maieutics-storage-close";

/** Frame a pool worker sends after closing its databases. */
export const STORAGE_CLOSED_FRAME_TYPE = "maieutics-storage-closed";

/** The slice of PluginConfig the router needs per frame. */
export interface PluginStorageOwner {
  id: string;
  storage?: { readonly dataDir: string };
}

export interface PluginStoragePoolOptions {
  /** Upper bound on pool workers; further plugins attach to owned workers. */
  maxWorkers?: number;
  /** Read grants for pool workers: the plugin-data root plus the materialized
   * module directories (the engine and the channel module). */
  readDirs: readonly string[];
  /** Write grant for pool workers: the plugin-data root. */
  writeDirs: readonly string[];
  /** Worker construction seam (tests inject a recording factory). */
  spawnWorker?: (url: URL, options: WorkerOptions) => Worker;
}

const DEFAULT_MAX_WORKERS = 4;

export class PluginStoragePool {
  readonly #pool: KeyedReceiptPool<string, Worker, { pluginId: string; mailbox: StorageMailbox }>;
  readonly #mailboxes = new WeakMap<SharedArrayBuffer, string>();
  readonly #closing = new Map<Worker, () => void>();
  #shutdown?: Promise<void>;
  readonly #readDirs: readonly string[];
  readonly #writeDirs: readonly string[];
  readonly #spawnWorker: (url: URL, options: WorkerOptions) => Worker;
  #disposed = false;

  constructor(options: PluginStoragePoolOptions) {
    this.#pool = new KeyedReceiptPool(
      options.maxWorkers ?? DEFAULT_MAX_WORKERS,
      () => this.#spawn(),
    );
    this.#readDirs = options.readDirs;
    this.#writeDirs = options.writeDirs;
    this.#spawnWorker = options.spawnWorker ??
      ((url, workerOptions) => new Worker(url, workerOptions));
  }

  /** Entry from the host's frame router. Synchronous and never throws: the
   * reply — success (via the pool worker) or a typed error (via this router)
   * — always reaches the mailbox, so a parked realm never waits past its
   * bounded `Atomics.wait`. */
  handle(plugin: PluginStorageOwner, sab: SharedArrayBuffer): void {
    let mailbox: StorageMailbox;
    try {
      mailbox = storageMailboxFor(sab);
    } catch {
      return; // Malformed frame: nothing to reply to that the client sent.
    }
    if (this.#disposed) {
      writeStorageResponse(mailbox, {
        ok: false,
        name: "StorageUnavailable",
        message: "The plugin storage host is shutting down.",
      });
      return;
    }
    const bound = this.#mailboxes.get(sab);
    if (bound !== undefined && bound !== plugin.id) {
      writeStorageResponse(mailbox, {
        ok: false,
        name: "StorageAccessDenied",
        message: "This storage mailbox is bound to another plugin.",
      });
      return;
    }
    this.#mailboxes.set(sab, plugin.id);
    if (plugin.storage === undefined || plugin.storage.dataDir.length === 0) {
      writeStorageResponse(mailbox, {
        ok: false,
        name: "StorageUnavailable",
        message: "The kernel did not configure a storage directory for this plugin.",
      });
      return;
    }
    const reservation = this.#pool.reserve(plugin.id, { pluginId: plugin.id, mailbox });
    if (reservation === undefined) {
      // Spawn failed; the failure is already logged. Reply inline.
      writeStorageResponse(mailbox, {
        ok: false,
        name: "StorageError",
        message: "The storage pool could not spawn a worker.",
      });
      return;
    }

    try {
      reservation.member.postMessage({
        receipt: reservation.receipt,
        type: STORAGE_OP_FRAME_TYPE,
        sab,
        pluginId: plugin.id,
        dataDir: plugin.storage.dataDir,
      });
    } catch (error) {
      // A terminated member drops messages silently on some runtimes; fail
      // the pending instead of letting the realm wait out its timeout.
      this.#pool.acknowledge(reservation.member, reservation.receipt);
      this.#failPending(plugin.id, mailbox, error);
    }
  }

  /** Graceful shutdown: ask every worker to close its databases, wait bounded
   * for the acks, then terminate whatever is left. */
  shutdown(timeoutMs = 2000): Promise<void> {
    this.#disposed = true;
    return this.#shutdown ??= this.#drain(timeoutMs);
  }

  async #drain(timeoutMs: number): Promise<void> {
    const timer = setTimeout(() => this.dispose(), timeoutMs);
    try {
      await Promise.all(this.#pool.members.map((worker) =>
        new Promise<void>((resolve) => {
          this.#closing.set(worker, resolve);
          try {
            worker.postMessage({ type: STORAGE_CLOSE_FRAME_TYPE });
          } catch {
            this.#retire(worker);
          }
        })
      ));
    } finally {
      clearTimeout(timer);
      this.dispose();
    }
  }
  /** Terminate members and release all router-owned calls. */
  dispose(): void {
    this.#disposed = true;
    for (const worker of this.#pool.members) this.#retire(worker);
  }
  /** Worker currently bound to the database. */
  workerOf(pluginId: string): Worker | undefined {
    return this.#pool.owner(pluginId);
  }

  #spawn(): Worker | undefined {
    const url = new URL("./storage_pool_worker.ts", import.meta.url);
    let worker: Worker;
    try {
      worker = this.#spawnWorker(url, {
        type: "module",
        deno: { permissions: { read: [...this.#readDirs], write: [...this.#writeDirs] } },
      });
    } catch (error) {
      console.error("[plugin-host] storage pool worker spawn failed:", error);
      return undefined;
    }
    worker.onmessage = ({ data }) => {
      if (data?.type === STORAGE_ACK_FRAME_TYPE) this.#pool.acknowledge(worker, data.receipt);
      if (data?.type === STORAGE_CLOSED_FRAME_TYPE && this.#closing.has(worker)) {
        this.#retire(worker);
      }
    };
    worker.onerror = (event) => {
      event.preventDefault();
      console.error("[plugin-host] storage pool worker crashed");
      this.#retire(worker);
    };
    worker.onmessageerror = () => this.#retire(worker);
    return worker;
  }

  #retire(worker: Worker): void {
    worker.onmessage = worker.onerror = worker.onmessageerror = null;
    worker.terminate();
    for (const { pluginId, mailbox } of this.#pool.retire(worker)) {
      writeStorageResponse(mailbox, {
        ok: false,
        name: "StorageError",
        message: `The storage pool worker crashed or stopped (plugin '${pluginId}').`,
      });
    }
    this.#closing.get(worker)?.();
    this.#closing.delete(worker);
  }

  #failPending(pluginId: string, mailbox: StorageMailbox, error: unknown): void {
    writeStorageResponse(mailbox, {
      ok: false,
      name: "StorageError",
      message: `The storage op for plugin '${pluginId}' could not be forwarded: ` +
        `${error instanceof Error ? error.message : String(error)}`,
    });
  }
}
