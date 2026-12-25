/**
 * Owns the lifecycle of the executable a notebook talks to. Two connection
 * modes:
 *
 * - launch (default): spawn the `maieutics` executable with
 *   `--frontend-discovery <path>`, wait for the discovery file to appear (the
 *   readiness signal), and build a client from it. The spawned process is
 *   owned: disposing the handle stops it and removes the discovery file.
 * - attach: read a discovery file from `maieutics.discoveryFile` when the
 *   executable is launched outside the extension. The process is not owned.
 */

import { randomUUID } from "node:crypto";
import { type ChildProcess, spawn } from "node:child_process";
import { readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { FrontendClient } from "./client.ts";
import type { ConnectionMode, ProjectFolderStatus } from "./connectionDiagnostics.ts";
import {
  type ProjectFolder,
  ProjectMounts,
  WorkspaceRootResolver,
  type WorkspaceRootStorage,
} from "./projectMounts.ts";
import type { Capabilities } from "./protocol.ts";

const LaunchTimeoutMs = 20_000;
const PollIntervalMs = 50;
const HealthCheckTimeoutMs = 5_000;
/** Bounded stderr tail kept for launch-failure diagnostics. */
const StderrTailBytes = 8 * 1024;
/** Grace budget for the SIGTERM stop before escalating to SIGKILL. */
const StopGraceMs = 3_000;

export interface ConnectionOptions {
  executablePath: string;
  /** Attach to an externally launched executable through this discovery file. */
  discoveryFile?: string;
  /** Extension storage binding this editor window to its kernel workspace root. */
  workspaceRootStorage?: WorkspaceRootStorage;
  /** Display label for this editor workspace when creating a new managed workspace. */
  workspaceLabel?: () => string | undefined;
  signal?: AbortSignal;
}

export interface ConnectionConfiguration {
  mode: ConnectionMode;
  discoveryFile?: string;
  executablePath?: string;
}

export interface Connection {
  client: FrontendClient;
  readonly isDisposed: boolean;
  readonly isAlive: boolean;
  readonly mode: ConnectionMode;
  readonly configuration: ConnectionConfiguration;
  readonly agentHome: string | undefined;
  /** Checks whether this handle still matches the transport it was opened from. */
  verify(signal?: AbortSignal): Promise<boolean>;
  onDidExit(listener: (reason: string) => void): { dispose(): void };
  capabilities(signal?: AbortSignal): Promise<Capabilities>;
  ensureWorkspaceRoot(signal?: AbortSignal): Promise<string | undefined>;
  syncProjects(folders: readonly ProjectFolder[]): Promise<void>;
  waitForPendingProjects(): Promise<void>;
  projectStatuses(): readonly ProjectFolderStatus[];
  dispose(): Promise<void>;
}

export async function connect(options: ConnectionOptions): Promise<Connection> {
  if (options.discoveryFile) {
    return await attach(
      options.discoveryFile,
      options.signal,
      options.workspaceRootStorage,
      options.workspaceLabel,
    );
  }

  const discoveryPath = join(tmpdir(), `maieutics-vscode-discovery-${randomUUID()}.json`);
  const args = ["--frontend-discovery", discoveryPath];
  const child = spawn(options.executablePath, args, {
    stdio: ["ignore", "ignore", "pipe"],
    windowsHide: true,
  });
  // Spawn failures (ENOENT etc.) surface here, not through "exit". The
  // watcher is read through a getter because the event fires asynchronously,
  // after this synchronous setup returns.
  let spawnError: Error | undefined;
  child.on("error", (error) => {
    spawnError = error;
  });
  const stderrTail = tailStderr(child);
  try {
    const discovery = await waitForDiscovery(discoveryPath, child, () => spawnError, stderrTail, {
      executablePath: options.executablePath,
    }, options.signal);
    return ownConnection(
      FrontendClient.fromDiscovery(discovery),
      { mode: "launch", executablePath: options.executablePath },
      () => disposeOwned(child, discoveryPath),
      (notify) => watchChildExit(child, notify),
      undefined,
      options.workspaceRootStorage,
      options.workspaceLabel,
    );
  } catch (error) {
    await stopChild(child);
    throw error;
  }
}

async function attach(
  discoveryPath: string,
  signal?: AbortSignal,
  workspaceRootStorage?: WorkspaceRootStorage,
  workspaceLabel?: () => string | undefined,
): Promise<Connection> {
  const discovery = await readDiscovery(discoveryPath, signal);
  const identity = discoveryIdentity(discovery);
  const client = FrontendClient.fromDiscovery(discovery);
  return ownConnection(
    client,
    { mode: "attach", discoveryFile: resolve(discoveryPath) },
    () => Promise.resolve(),
    undefined,
    async (verifySignal) => {
      let current: unknown;
      try {
        current = await readDiscovery(discoveryPath, verifySignal);
      } catch (error) {
        if (verifySignal?.aborted) throw error;
        return false;
      }
      if (!sameDiscoveryIdentity(identity, discoveryIdentity(current))) return false;
      const timeout = AbortSignal.timeout(HealthCheckTimeoutMs);
      const healthSignal = verifySignal ? AbortSignal.any([verifySignal, timeout]) : timeout;
      try {
        await client.capabilities(healthSignal);
        return true;
      } catch (error) {
        if (verifySignal?.aborted) throw error;
        return false;
      }
    },
    workspaceRootStorage,
    workspaceLabel,
  );
}

/** Checks whether a connection was opened from the same mode and target configuration. */
export function sameConnectionConfiguration(
  left: ConnectionConfiguration,
  right: ConnectionConfiguration,
): boolean {
  if (left.mode !== right.mode) return false;
  return left.mode === "attach"
    ? left.discoveryFile === right.discoveryFile
    : left.executablePath === right.executablePath;
}

function ownConnection(
  client: FrontendClient,
  configuration: ConnectionConfiguration,
  disposeTransport: () => Promise<void>,
  watchExit?: (notify: (reason: string) => void) => () => void,
  verifyIdentity?: (signal?: AbortSignal) => Promise<boolean>,
  workspaceRootStorage?: WorkspaceRootStorage,
  workspaceLabel?: () => string | undefined,
): Connection {
  let capabilities: Promise<Capabilities> | undefined;
  let agentHome: string | undefined;
  let disposed = false;
  let exitReason: string | undefined;
  const exitListeners = new Set<(reason: string) => void>();
  let detachExit: (() => void) | undefined;
  const notifyExit = (reason: string) => {
    if (disposed || exitReason !== undefined) return;
    exitReason = reason;
    detachExit?.();
    detachExit = undefined;
    const listeners = [...exitListeners];
    exitListeners.clear();
    for (const listener of listeners) listener(reason);
  };
  if (watchExit !== undefined) detachExit = watchExit(notifyExit);
  const getCapabilities = (signal?: AbortSignal): Promise<Capabilities> =>
    capabilities ??= client.capabilities(signal).then((value) => {
      agentHome = value.workspaceRoot ?? value.workspacesRoot ?? agentHome;
      return value;
    }).catch((error) => {
      capabilities = undefined;
      throw error;
    });
  const workspaceClient = {
    capabilities: getCapabilities,
    executeCommand: (text: string, signal?: AbortSignal) => client.executeCommand(text, signal),
    createOrOpenWorkspace: (
      request: Parameters<FrontendClient["createOrOpenWorkspace"]>[0],
      signal?: AbortSignal,
    ) => client.createOrOpenWorkspace(request, signal),
    mountWorkspaceProject: (
      workspaceRoot: string,
      path: string,
      alias?: string,
      signal?: AbortSignal,
    ) => client.mountWorkspaceProject(workspaceRoot, path, alias, signal),
  };
  const workspaceResolver = new WorkspaceRootResolver(
    workspaceClient,
    workspaceRootStorage,
    workspaceLabel,
  );
  const projects = new ProjectMounts(
    workspaceClient,
    undefined,
    workspaceRootStorage,
    workspaceLabel,
    workspaceResolver,
  );
  let disposal: Promise<void> | undefined;
  return {
    client,
    configuration,
    get mode() {
      return configuration.mode;
    },
    get isDisposed() {
      return disposed;
    },
    get isAlive() {
      return !disposed && exitReason === undefined;
    },
    get agentHome() {
      return workspaceResolver.current ?? projects.workspaceRoot ?? agentHome;
    },
    verify: async (signal) => {
      if (disposed || exitReason !== undefined) return false;
      return verifyIdentity ? await verifyIdentity(signal) : true;
    },
    onDidExit: (listener) => {
      if (exitReason !== undefined) {
        queueMicrotask(() => listener(exitReason ?? "process exited"));
        return { dispose: () => {} };
      }
      if (disposed) return { dispose: () => {} };
      exitListeners.add(listener);
      return {
        dispose: () => {
          exitListeners.delete(listener);
        },
      };
    },
    capabilities: getCapabilities,
    ensureWorkspaceRoot: async (signal) => (await workspaceResolver.resolve(signal)).rootPath,
    syncProjects: (folders) => projects.syncFolders(folders),
    waitForPendingProjects: () => projects.waitForPending(),
    projectStatuses: () => projects.statuses(),
    dispose: () => {
      if (disposal) return disposal;
      disposed = true;
      detachExit?.();
      detachExit = undefined;
      exitListeners.clear();
      const completion = Promise.withResolvers<void>();
      disposal = completion.promise;
      const finish = async () => {
        const results = await Promise.allSettled([
          projects.dispose(),
          client.ideRequests.dispose(),
        ]);
        const failures = results.flatMap((result) =>
          result.status === "rejected" ? [result.reason] : []
        );
        try {
          await disposeTransport();
        } catch (error) {
          failures.push(error);
        }
        if (failures.length) throw new AggregateError(failures, "Connection cleanup failed");
      };
      finish().then(completion.resolve, completion.reject);
      return disposal;
    },
  };
}

interface DiscoveryIdentity {
  version: unknown;
  url: unknown;
  token: unknown;
  pid: unknown;
}

function discoveryIdentity(value: unknown): DiscoveryIdentity {
  const record = typeof value === "object" && value !== null
    ? value as Record<string, unknown>
    : {};
  return {
    version: record.version,
    url: record.url,
    token: record.token,
    pid: record.pid,
  };
}

function sameDiscoveryIdentity(left: DiscoveryIdentity, right: DiscoveryIdentity): boolean {
  return left.version === right.version && left.url === right.url &&
    left.token === right.token && left.pid === right.pid;
}

function watchChildExit(
  child: ChildProcess,
  notify: (reason: string) => void,
): () => void {
  let active = true;
  const listener = (code: number | null, signal: NodeJS.Signals | null) => {
    if (!active) return;
    active = false;
    notify(describeExit({ code, signal }));
  };
  const exited = exitNow(child);
  if (exited !== undefined) {
    queueMicrotask(() => {
      if (!active) return;
      active = false;
      notify(describeExit(exited));
    });
    return () => {
      active = false;
    };
  }
  child.once("exit", listener);
  return () => {
    active = false;
    child.off("exit", listener);
  };
}

async function waitForDiscovery(
  path: string,
  child: ChildProcess,
  spawnError: () => Error | undefined,
  stderrTail: () => string,
  options: { executablePath: string },
  signal?: AbortSignal,
): Promise<unknown> {
  const deadline = Date.now() + LaunchTimeoutMs;
  while (Date.now() < deadline) {
    if (signal?.aborted) throw new Error("The launch was aborted.");
    const spawnFailure = spawnError();
    if (spawnFailure !== undefined) {
      throw new Error(
        `The Maieutics executable '${options.executablePath}' could not be started: ${spawnFailure.message}. ` +
          "GUI-launched VS Code does not inherit a shell profile, so a bare executable name only works if its " +
          "directory is on the system-wide PATH — set maieutics.executablePath to an absolute path if needed." +
          (stderrTail() ? `\nstderr:\n${stderrTail()}` : ""),
      );
    }

    const exited = exitNow(child);
    if (exited !== undefined) {
      throw new Error(
        `The Maieutics executable '${options.executablePath}' exited (${describeExit(exited)}) ` +
          "before publishing discovery." +
          (stderrTail() ? `\nstderr:\n${stderrTail()}` : ""),
      );
    }

    try {
      return await readDiscovery(path, signal);
    } catch {
      await new Promise((resolve) => setTimeout(resolve, PollIntervalMs));
    }
  }

  throw new Error(
    "The Maieutics executable did not publish a discovery file in time." +
      (stderrTail() ? `\nstderr:\n${stderrTail()}` : ""),
  );
}

async function readDiscovery(path: string, signal?: AbortSignal): Promise<unknown> {
  const data = await readFile(path).catch(() => null);
  if (data === null) throw new Error("No discovery file yet.");
  signal?.throwIfAborted();
  return JSON.parse(new TextDecoder().decode(data));
}

async function disposeOwned(child: ChildProcess, discoveryPath: string): Promise<void> {
  await stopChild(child);
  await rm(discoveryPath).catch(() => {});
}

/** Stops an owned child: SIGTERM, one grace budget, then SIGKILL escalation.
 * A child whose spawn never succeeded has no process to stop (its "error"
 * already fired and "exit" will never come). */
async function stopChild(child: ChildProcess): Promise<void> {
  if (child.pid === undefined) return;
  child.kill();
  const stopped = await Promise.race([
    exited(child).then(() => true),
    new Promise<false>((resolve) => setTimeout(() => resolve(false), StopGraceMs)),
  ]);
  if (!stopped && exitNow(child) === undefined) {
    child.kill("SIGKILL");
    await exited(child);
  }
}

function tailStderr(child: ChildProcess): () => string {
  const chunks: Uint8Array[] = [];
  let length = 0;
  child.stderr?.on("data", (chunk: Uint8Array) => {
    chunks.push(chunk);
    length += chunk.byteLength;
    while (length > StderrTailBytes && chunks.length > 1) {
      const first = chunks[0]!;
      length -= first.byteLength;
      chunks.shift();
    }
  });
  return () => new TextDecoder().decode(Buffer.concat(chunks));
}

function exited(child: ChildProcess): Promise<void> {
  return new Promise((resolve) => {
    if (child.exitCode !== null || child.signalCode !== null) resolve();
    else {
      child.once("exit", () => resolve());
      // A failed spawn never emits "exit"; its "error" is the end marker.
      child.once("error", () => resolve());
    }
  });
}

/** Synchronous liveness snapshot: undefined while the process is running,
 * otherwise how it ended. A null code means it was killed by `signal`. */
function exitNow(
  child: ChildProcess,
): { code: number | null; signal: string | null } | undefined {
  if (child.exitCode === null && child.signalCode === null) return undefined;
  return { code: child.exitCode, signal: child.signalCode };
}

function describeExit(exit: { code: number | null; signal: string | null }): string {
  return exit.code !== null ? `code ${exit.code}` : `signal ${exit.signal ?? "unknown"}`;
}
