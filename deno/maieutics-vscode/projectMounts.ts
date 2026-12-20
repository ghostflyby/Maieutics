import { basename, resolve } from "node:path";
import type { FrontendClient } from "./client.ts";
import {
  displayWorkspaceUri,
  type ProjectFolderStatus,
  type ProjectRegistrationState,
  sanitizeDiagnostic,
} from "./connectionDiagnostics.ts";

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

/** Connection-owned, serialized registration of editor projects in the kernel's fixed home. */
export class ProjectMounts {
  private readonly lifetime = new AbortController();
  private readonly opened = new Set<string>();
  private readonly statusesByKey = new Map<string, ProjectFolderStatus>();
  private targets = new Map<string, FolderTarget>();
  private pending: Promise<void> = Promise.resolve();
  private disposed = false;
  private home: string | undefined;

  constructor(private readonly client: Pick<FrontendClient, "capabilities" | "executeCommand">) {}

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
    const task = this.pending.then(() => this.register(targets));
    // Observe failures while allowing later syncs to retry failed registrations.
    this.pending = task.catch(() => {});
    return task;
  }

  /** Current folder outcomes in the order last supplied by the editor. */
  statuses(): readonly ProjectFolderStatus[] {
    return [...this.statusesByKey.values()].map((status) => ({ ...status }));
  }

  private async register(targets: readonly FolderTarget[]): Promise<void> {
    const files = targets.filter((target) =>
      target.scheme === "file" && target.path !== undefined &&
      this.targets.get(target.key) === target
    );
    if (!files.length) return;
    const signal = AbortSignal.any([this.lifetime.signal, AbortSignal.timeout(20_000)]);
    signal.throwIfAborted();
    this.home ??= (await this.client.capabilities(signal)).workspaceRoot;
    const failures: unknown[] = [];
    for (const target of files) {
      signal.throwIfAborted();
      const path = target.path;
      if (path === undefined || this.targets.get(target.key) !== target) continue;
      if (path === this.home || this.opened.has(path)) {
        this.setStatus(target, "registered");
        continue;
      }
      try {
        if (/[\r\n]/.test(path) || path.trimEnd() !== path) {
          throw new Error("The IDE project path cannot be represented by the workspace command.");
        }
        // An explicit single-token alias disambiguates paths ending in ' as <word>'.
        // Ordinary names and collisions remain the kernel registry's responsibility.
        const ambiguous = /\s+as\s+\S+$/i.test(path);
        const alias = basename(path).replace(/[\s<>:"/\\|?*]+/g, "_");
        await this.client.executeCommand(
          `%workspace open ${path}${ambiguous ? ` as ${alias}` : ""}`,
          signal,
        );
        this.opened.add(path);
        this.setStatus(target, "registered");
      } catch (error) {
        signal.throwIfAborted();
        this.setStatus(
          target,
          "failed",
          sanitizeDiagnostic(error instanceof Error ? error.message : String(error)),
        );
        failures.push(error);
      }
    }
    if (failures.length) {
      throw new AggregateError(
        failures,
        `${failures.length} IDE project registration(s) failed: ${failures.map(String).join("; ")}`,
      );
    }
  }

  private setStatus(
    target: FolderTarget,
    state: ProjectRegistrationState,
    error?: string,
  ): void {
    if (this.targets.get(target.key) !== target) return;
    this.statusesByKey.set(target.key, {
      name: target.name,
      uri: target.uri,
      scheme: target.scheme,
      state,
      ...(error !== undefined ? { error } : {}),
    });
  }

  async dispose(): Promise<void> {
    this.disposed = true;
    this.lifetime.abort();
    await this.pending;
  }
}
