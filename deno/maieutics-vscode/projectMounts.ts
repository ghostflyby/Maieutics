import { basename, resolve } from "node:path";
import type { FrontendClient } from "./client.ts";
import {
  displayWorkspaceUri,
  type ProjectFolderStatus,
  type ProjectRegistrationState,
  sanitizeDiagnostic,
} from "./connectionDiagnostics.ts";

/** Extension-managed persistence binding one editor workspace to its kernel workspaceRoot. */
export interface WorkspaceRootStorage {
  get(): string | undefined;
  set(rootPath: string): Promise<void> | void;
}

/** Minimal workspace-folder shape accepted by project registration. */
export interface ProjectFolder {
  name: string;
  uri: { scheme: string; fsPath: string; toString(): string };
}

interface FolderTarget {
  key: string;
  name: string;
  scheme: string;
  uri: string;
  path?: string;
}

/** Enumerate all disk projects in a VS Code multi-root workspace, preserving folder order. */
export function localProjectPaths(
  folders: readonly { uri: { scheme: string; fsPath: string } }[],
): string[] {
  return folders.filter((folder) => folder.uri.scheme === "file").map((folder) =>
    folder.uri.fsPath
  );
}

function folderTarget(folder: ProjectFolder): FolderTarget {
  const rawUri = folder.uri.toString();
  if (folder.uri.scheme === "file") {
    const path = resolve(folder.uri.fsPath);
    return {
      key: `file:${path}`,
      name: folder.name || basename(path),
      scheme: "file",
      uri: path,
      path,
    };
  }
  return {
    key: `${folder.uri.scheme}:${rawUri}`,
    name: folder.name || folder.uri.scheme,
    scheme: folder.uri.scheme,
    uri: displayWorkspaceUri(rawUri),
  };
}

/** Describes folders before any connection has attempted registration. */
export function initialProjectStatuses(
  folders: readonly ProjectFolder[],
): readonly ProjectFolderStatus[] {
  return folders.map((folder) => {
    const target = folderTarget(folder);
    return {
      name: target.name,
      uri: target.uri,
      scheme: target.scheme,
      state: target.scheme === "file" ? "pending" : "unsupported",
    };
  });
}

/** Resolved workspace root binding shared by one connection and its project mounts. */
export interface ResolvedWorkspaceRoot {
  readonly rootPath: string | undefined;
  readonly usesWorkspaceApi: boolean;
}

/** Single-flight owner resolving and persisting the editor window's kernel workspace root. */
export class WorkspaceRootResolver {
  private resolved: ResolvedWorkspaceRoot | undefined;
  private inflight: Promise<ResolvedWorkspaceRoot> | undefined;

  constructor(
    private readonly client:
      & Pick<FrontendClient, "capabilities">
      & Partial<Pick<FrontendClient, "createOrOpenWorkspace" | "mountWorkspaceProject">>,
    private readonly storage?: WorkspaceRootStorage,
    private readonly workspaceLabel?: () => string | undefined,
  ) {}

  get current(): string | undefined {
    return this.resolved?.rootPath;
  }

  resolve(signal?: AbortSignal): Promise<ResolvedWorkspaceRoot> {
    if (this.resolved !== undefined) return Promise.resolve(this.resolved);
    if (this.inflight === undefined) {
      const pending = this.resolveCore(signal).then((result) => {
        this.resolved = result;
        return result;
      }).catch((error) => {
        if (this.inflight === pending) this.inflight = undefined;
        throw error;
      });
      this.inflight = pending;
    }
    return signal ? waitForAbort(this.inflight, signal) : this.inflight;
  }

  private async resolveCore(signal?: AbortSignal): Promise<ResolvedWorkspaceRoot> {
    const capabilities = signal
      ? await waitForAbort(this.client.capabilities(signal), signal)
      : await this.client.capabilities();
    if (
      capabilities.workspaces?.version === 1 &&
      this.client.createOrOpenWorkspace !== undefined
    ) {
      const label = this.workspaceLabel?.();
      const savedRoot = this.storage?.get()?.trim();
      let ensured;
      if (savedRoot) {
        try {
          const openSaved = this.client.createOrOpenWorkspace(
            { rootPath: savedRoot, label },
            signal,
          );
          ensured = signal ? await waitForAbort(openSaved, signal) : await openSaved;
        } catch (error) {
          if (signal?.aborted) throw error;
          ensured = undefined;
        }
      }
      if (ensured === undefined) {
        const created = this.client.createOrOpenWorkspace({ label }, signal);
        ensured = signal ? await waitForAbort(created, signal) : await created;
      }
      await this.storage?.set(ensured.rootPath);
      return {
        rootPath: ensured.rootPath,
        usesWorkspaceApi: this.client.mountWorkspaceProject !== undefined,
      };
    }

    return {
      rootPath: capabilities.workspaceRoot ?? capabilities.workspacesRoot,
      usesWorkspaceApi: false,
    };
  }
}

/** Connection-owned, serialized registration of editor projects in the editor's kernel workspace. */
export class ProjectMounts {
  private readonly lifetime = new AbortController();
  private readonly opened = new Set<string>();
  private readonly statusesByKey = new Map<string, ProjectFolderStatus>();
  private readonly inflight = new Map<string, Promise<void>>();
  private readonly workspaceResolver: WorkspaceRootResolver;
  private targets = new Map<string, FolderTarget>();
  private queue: Promise<void> = Promise.resolve();
  private disposed = false;
  private home: string | undefined;
  private usesWorkspaceApi = false;

  constructor(
    private readonly client:
      & Pick<FrontendClient, "capabilities" | "executeCommand">
      & Partial<Pick<FrontendClient, "createOrOpenWorkspace" | "mountWorkspaceProject">>,
    private readonly registrationTimeoutMs = 20_000,
    workspaceRootStorage?: WorkspaceRootStorage,
    workspaceLabel?: () => string | undefined,
    workspaceResolver?: WorkspaceRootResolver,
  ) {
    this.workspaceResolver = workspaceResolver ??
      new WorkspaceRootResolver(client, workspaceRootStorage, workspaceLabel);
  }

  /** Resolved kernel workspace root for this editor window, once discovered or created. */
  get workspaceRoot(): string | undefined {
    return this.home ?? this.workspaceResolver.current;
  }

  sync(paths: readonly string[]): Promise<void> {
    return this.syncFolders(paths.map((path) => ({
      name: basename(path),
      uri: { scheme: "file", fsPath: path, toString: () => `file://${path}` },
    })));
  }

  syncFolders(folders: readonly ProjectFolder[]): Promise<void> {
    if (this.disposed) return Promise.reject(new Error("Project registration is disposed."));
    const seen = new Set<string>();
    const targets = folders.map(folderTarget).filter((target) => {
      if (seen.has(target.key)) return false;
      seen.add(target.key);
      return true;
    });
    this.targets = new Map(targets.map((target) => [target.key, target]));
    this.statusesByKey.clear();
    for (const target of targets) {
      this.statusesByKey.set(target.key, {
        name: target.name,
        uri: target.uri,
        scheme: target.scheme,
        state: target.scheme !== "file" ? "unsupported" : target.path !== undefined &&
            (this.opened.has(target.path) || target.path === this.home)
          ? "registered"
          : "pending",
      });
    }
    const requests: Promise<void>[] = [];
    let deadline: AbortSignal | undefined;
    for (const target of targets) {
      const path = target.path;
      if (target.scheme !== "file" || path === undefined) continue;
      if (path === this.home || this.opened.has(path)) continue;
      let task = this.inflight.get(target.key);
      if (task === undefined) {
        deadline ??= AbortSignal.timeout(this.registrationTimeoutMs);
        const created = this.enqueue(target, deadline);
        task = created;
        this.inflight.set(target.key, created);
        void created.then(
          () => this.clearInflight(target.key, created),
          () => this.clearInflight(target.key, created),
        );
      }
      requests.push(task);
    }
    if (requests.length === 0) return Promise.resolve();
    return Promise.allSettled(requests).then((results) => {
      const failures = results.flatMap((result) =>
        result.status === "rejected" ? [result.reason] : []
      );
      if (failures.length === 0) return;
      throw new AggregateError(
        failures,
        `${failures.length} IDE project registration(s) failed: ${failures.map(String).join("; ")}`,
      );
    });
  }

  /** Current folder outcomes in the order last supplied by the editor. */
  statuses(): readonly ProjectFolderStatus[] {
    return [...this.statusesByKey.values()].map((status) => ({ ...status }));
  }

  /** Waits for registration work already in flight without starting new retries. */
  async waitForPending(): Promise<void> {
    while (this.inflight.size > 0) {
      await Promise.allSettled([...this.inflight.values()]);
    }
  }

  private enqueue(target: FolderTarget, deadline: AbortSignal): Promise<void> {
    const task = this.queue.then(() => this.register(target, deadline));
    this.queue = task.catch(() => {});
    return task;
  }

  private clearInflight(key: string, task: Promise<void>): void {
    if (this.inflight.get(key) === task) this.inflight.delete(key);
  }

  private async register(target: FolderTarget, deadline: AbortSignal): Promise<void> {
    if (this.disposed) throw new Error("Project registration is disposed.");
    const path = target.path;
    if (target.scheme !== "file" || path === undefined) return;
    if (!this.targets.has(target.key)) return;
    if (path === this.home || this.opened.has(path)) {
      this.setStatus(target, "registered");
      return;
    }
    const signal = AbortSignal.any([this.lifetime.signal, deadline]);
    try {
      signal.throwIfAborted();
      if (this.home === undefined) {
        const resolved = await this.workspaceResolver.resolve(signal);
        this.home = resolved.rootPath;
        this.usesWorkspaceApi = resolved.usesWorkspaceApi;
      }
      signal.throwIfAborted();
      if (!this.targets.has(target.key)) return;
      if (path === this.home || this.opened.has(path)) {
        this.setStatus(target, "registered");
        return;
      }
      if (
        this.usesWorkspaceApi &&
        this.home !== undefined &&
        this.client.mountWorkspaceProject !== undefined
      ) {
        await waitForAbort(
          this.client.mountWorkspaceProject(this.home, path, undefined, signal),
          signal,
        );
      } else {
        if (/[\r\n]/.test(path) || path.trimEnd() !== path) {
          throw new Error("The IDE project path cannot be represented by the workspace command.");
        }
        // An explicit single-token alias disambiguates paths ending in ' as <word>'.
        // Ordinary names and collisions remain the kernel registry's responsibility.
        const ambiguous = /\s+as\s+\S+$/i.test(path);
        const alias = basename(path).replace(/[\s<>:"/\\|?*]+/g, "_");
        await waitForAbort(
          this.client.executeCommand(
            `%workspace open ${path}${ambiguous ? ` as ${alias}` : ""}`,
            signal,
          ),
          signal,
        );
      }
      signal.throwIfAborted();
      this.opened.add(path);
      this.setStatus(target, "registered");
    } catch (error) {
      if (this.lifetime.signal.aborted) throw error;
      const failure = deadline.aborted
        ? new Error(`Project registration timed out: ${target.name}`)
        : error;
      this.setStatus(
        target,
        "failed",
        sanitizeDiagnostic(failure instanceof Error ? failure.message : String(failure)),
      );
      throw failure instanceof Error ? failure : new Error(String(failure));
    }
  }

  private setStatus(
    target: FolderTarget,
    state: ProjectRegistrationState,
    error?: string,
  ): void {
    const current = this.targets.get(target.key);
    if (current === undefined) return;
    this.statusesByKey.set(target.key, {
      name: current.name,
      uri: current.uri,
      scheme: current.scheme,
      state,
      ...(error !== undefined ? { error } : {}),
    });
  }

  async dispose(): Promise<void> {
    this.disposed = true;
    this.lifetime.abort();
    await this.queue;
  }
}

function waitForAbort<T>(promise: Promise<T>, signal: AbortSignal): Promise<T> {
  if (signal.aborted) return Promise.reject(signal.reason);
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => reject(signal.reason);
    signal.addEventListener("abort", onAbort, { once: true });
    promise.then(
      (value) => {
        signal.removeEventListener("abort", onAbort);
        resolve(value);
      },
      (error) => {
        signal.removeEventListener("abort", onAbort);
        reject(error);
      },
    );
  });
}
