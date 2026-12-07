import * as vscode from "vscode";
import { executeDocumentMethod } from "./ideDocuments.ts";
import {
  buildRgArgs,
  bundledRgPath,
  codeActionsToWire,
  collectDirty,
  collectProblems,
  defaultTreeSearchBounds,
  dirtyBufferAnswer,
  fsEntriesAnswer,
  fsRootsAnswer,
  ideCommandArgs,
  IdeFolderRegistry,
  ideMethodCommands,
  isCoveredLocalTarget,
  isValidIdeFsSegment,
  type LaunchConfiguration,
  localFsEntriesAnswer,
  localFsError,
  normalizedHoverAnswer,
  parseLaunchConfigurations,
  parseRgMatchEvent,
  passesSearchFilters,
  searchTree,
  type SearchTreeFs,
  sha256Hex,
  textEditsToWire,
  type TrackedDebugSession,
  transitionDebugSession,
  workspaceEditToWire,
} from "./ide.ts";
import { type ChildProcess, spawn } from "node:child_process";

/** Executes one catalog IDE method against the VS Code language services
 * (ADR 0042 stage A). Params arrive kernel-translated — physical `file://` URIs,
 * LSP 0-based positions — and results return verbatim except hover contents,
 * which normalize to MarkupContent, and Problems, which filter to the
 * workspace. Only the fixed table dispatches; arbitrary command names never
 * reach executeCommand. */
const ideFolders = new IdeFolderRegistry();

/** Maps the editor's FileSystemError family onto the typed fs codes; the
 * physical target URI is stripped before any of this crosses to the model.
 * The mapping itself is the pure stage-F superset both fs families share. */
function ideFsError(error: unknown): Error {
  return localFsError(error);
}

/** Executes the maieutics/fs methods against vscode.workspace.fs (ADR 0042
 * decision 11): the root list answers the folder registry; folder enumeration
 * and reads resolve the id, validate every relative segment (defense in
 * depth — Uri.joinPath normalizes dot segments), and serve through
 * workspace.fs so every FileSystemProvider scheme works identically. */
async function executeIdeFs(
  method: string,
  params: Record<string, unknown>,
  registry: IdeFolderRegistry,
): Promise<unknown> {
  const segments = Array.isArray(params.segments)
    ? (params.segments as unknown[]).filter((s): s is string => typeof s === "string")
    : [];
  for (const segment of segments) {
    if (!isValidIdeFsSegment(segment)) {
      throw Object.assign(new Error("The path segment is not a valid workspace-path segment."), {
        code: "ide_invalid_arguments",
      });
    }
  }

  const folderId = typeof params.folderId === "string" ? params.folderId : undefined;
  if (method === "maieutics/fs/list" && folderId === undefined) {
    const roots = (vscode.workspace.workspaceFolders ?? []).map((folder) => ({
      id: registry.register(folder.uri.toString()),
      uri: folder.uri.toString(),
    }));
    return fsRootsAnswer(roots);
  }

  if (folderId === undefined) {
    throw Object.assign(
      new Error("The uri must address a file inside a folder."),
      { code: "ide_invalid_arguments" },
    );
  }

  const folderUri = registry.resolve(folderId);
  if (folderUri === undefined) {
    throw Object.assign(
      new Error("The folder id is not registered on this activation; re-list the roots."),
      { code: "fs_no_folder" },
    );
  }

  const base = vscode.Uri.parse(folderUri, true);
  const target = segments.length === 0 ? base : vscode.Uri.joinPath(base, ...segments);

  if (method === "maieutics/fs/search") {
    return await executeIdeFsSearch(target, params);
  }

  if (method === "maieutics/fs/list") {
    let listed: [string, vscode.FileType][];
    try {
      listed = await vscode.workspace.fs.readDirectory(target);
    } catch (error) {
      throw ideFsError(error);
    }
    return fsEntriesAnswer(
      listed.map(([name, fileType]) => ({
        name,
        isDirectory: fileType === vscode.FileType.Directory,
      })),
      typeof params.cursor === "string" ? params.cursor : undefined,
    );
  }

  // Editor semantics (decision 12 applied to the virtual family): a dirty open
  // document answers its buffer — unsaved edits on a remote or extension-scheme
  // file are visible the same way the local family serves them. Clean or closed
  // files answer the provider bytes below; untitled:/virtual schemes can never
  // match the joined folder URI, which keeps them excluded.
  const virtualUri = `idefs:///${folderId}${segments.map((segment) => `/${segment}`).join("")}`;
  const buffer = dirtyBufferAnswer(
    vscode.workspace.textDocuments.map((document) => ({
      uriString: document.uri.toString(),
      isDirty: document.isDirty,
      text: document.getText(),
    })),
    target.toString(),
  );
  if (buffer !== undefined) {
    if (new TextEncoder().encode(buffer).byteLength > 1024 * 1024) {
      throw Object.assign(
        new Error("The read is bounded at 1 MiB of text; split the file or window the source."),
        { code: "fs_too_large" },
      );
    }
    return { uri: virtualUri, content: buffer };
  }

  let bytes: Uint8Array;
  try {
    bytes = await vscode.workspace.fs.readFile(target);
  } catch (error) {
    throw ideFsError(error);
  }
  if (bytes.byteLength > 1024 * 1024) {
    throw Object.assign(
      new Error("The read is bounded at 1 MiB of text; split the file or window the source."),
      { code: "fs_too_large" },
    );
  }

  let text: string;
  try {
    text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  } catch {
    throw Object.assign(new Error("The file is not valid UTF-8 text."), { code: "fs_not_text" });
  }

  return {
    uri: virtualUri,
    content: text,
  };
}

/** The bridge's read of one file's current state (ADR 0042 decision 12):
 * a dirty open document answers its buffer; otherwise the file's bytes,
 * fatal-decoded. Returns undefined only for a missing file, so the write
 * precondition's `fs_conflict` and the exclusive create's `fs_exists` stay
 * distinguishable. */
async function readLocalState(
  target: vscode.Uri,
): Promise<string | undefined> {
  const open = vscode.workspace.textDocuments.find(
    (document) => document.uri.toString() === target.toString(),
  );
  if (open !== undefined && open.isDirty) return open.getText();
  let bytes: Uint8Array;
  try {
    bytes = await vscode.workspace.fs.readFile(target);
  } catch (error) {
    if ((error as { code?: unknown }).code === "FileNotFound") return undefined;
    throw localFsError(error);
  }
  try {
    return new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes);
  } catch {
    // A binary target has no text state to hash or answer; callers that read
    // for the model already failed typed in their own handler.
    return undefined;
  }
}

/** Adapts vscode.workspace.fs onto the pure scan's fs surface: paths are
 * canonical Uri strings, so the scan stays scheme-agnostic and the pure half
 * never imports vscode. */
function workspaceSearchTreeFs(): SearchTreeFs {
  return {
    list: async (path) =>
      await vscode.workspace.fs.readDirectory(vscode.Uri.parse(path, true)).then((entries) =>
        entries.map(([name, fileType]) => [name, fileType as number])
      ),
    read: async (path) => await vscode.workspace.fs.readFile(vscode.Uri.parse(path, true)),
    join: (base, segments) =>
      vscode.Uri.joinPath(vscode.Uri.parse(base, true), ...segments).toString(),
  };
}

/** The search answer shape both executors return. */
interface IdeFsSearchAnswer {
  matches: Array<{ path: string; line: number; column: number; preview: string }>;
  truncated: boolean;
  scannedBytes: number;
}

/** The filter knobs parsed from any search request. */
interface IdeFsSearchFilter {
  include: string[] | undefined;
  exclude: string[] | undefined;
  respectIgnore: boolean;
}

function parseSearchFilter(params: Record<string, unknown>): IdeFsSearchFilter {
  const read = (name: string): string[] | undefined => {
    if (!Array.isArray(params[name])) return undefined;
    const values = (params[name] as unknown[]).filter((v): v is string => typeof v === "string")
      .filter((v) => v.length > 0 && v.length <= 128 && !v.includes("\u0000"));
    return values.length === 0 ? undefined : values.slice(0, 16);
  };
  return {
    include: read("include"),
    exclude: read("exclude"),
    respectIgnore: params.respectIgnore !== false,
  };
}

/** Ripgrep resolution: the install's bundled rg first (it always exists on
 * desktop builds and ships with the remote server), then the PATH. Cached;
 * null means the grep and provider fallbacks take over. */
let rgResolution: Promise<string | null> | undefined;

function probeRgPath(candidate: string): Promise<string | null> {
  return new Promise((resolve) => {
    let child: ChildProcess;
    try {
      child = spawn(candidate, ["--version"], { stdio: ["ignore", "pipe", "ignore"] });
    } catch {
      resolve(null);
      return;
    }
    child.on("error", () => resolve(null));
    child.on("close", (code) => resolve(code === 0 ? candidate : null));
  });
}

async function resolveRg(): Promise<string | null> {
  rgResolution ??= (async () => {
    const bundled = await probeRgPath(bundledRgPath(vscode.env.appRoot));
    if (bundled !== null) return bundled;
    return await probeRgPath("rg");
  })();
  return await rgResolution;
}

/** Runs ripgrep with the kernel's match bound: stdout parses incrementally and
 * the child is killed once the ceiling is reached — the cancellation and the
 * bound are the same mechanism. Returns null when rg could not run at all. */
function rgSearch(
  rgPath: string,
  root: vscode.Uri,
  query: string,
  regex: boolean,
  caseSensitive: boolean,
  filter: IdeFsSearchFilter,
  maximumMatches: number,
): Promise<IdeFsSearchAnswer | null> {
  return new Promise((resolve) => {
    let child: ChildProcess;
    try {
      child = spawn(
        rgPath,
        buildRgArgs(query, regex, caseSensitive, filter),
        { cwd: root.fsPath, stdio: ["ignore", "pipe", "pipe"] },
      );
    } catch {
      resolve(null);
      return;
    }

    const matches: IdeFsSearchAnswer["matches"] = [];
    let truncated = false;
    let settled = false;
    const finish = (result: IdeFsSearchAnswer | null): void => {
      if (settled) return;
      settled = true;
      if (result === null) child.kill();
      resolve(result);
    };

    // The wall clock is the ReDoS/runaway backstop; a partial answer beats a
    // hang, and the truncation flag makes the cut visible to the model.
    const budget = setTimeout(() => {
      truncated = true;
      child.kill();
      finish({ matches, truncated, scannedBytes: 0 });
    }, 20_000);

    let buffer = "";
    child.stdout?.on("data", (chunk: Buffer) => {
      buffer += chunk.toString("utf-8");
      let newline = buffer.indexOf("\n");
      while (newline >= 0) {
        const eventLine = buffer.slice(0, newline);
        buffer = buffer.slice(newline + 1);
        const match = parseRgMatchEvent(eventLine);
        if (match !== null && passesSearchFilters(match.path, filter)) matches.push(match);
        if (matches.length >= maximumMatches) {
          clearTimeout(budget);
          child.kill();
          finish({ matches, truncated: true, scannedBytes: 0 });
          return;
        }
        newline = buffer.indexOf("\n");
      }
    });
    child.on("error", () => {
      clearTimeout(budget);
      finish(null);
    });
    child.on("close", (code) => {
      if (settled) return;
      clearTimeout(budget);
      if (code === 0 || code === 1) {
        finish({ matches, truncated, scannedBytes: 0 });
        return;
      }

      // Exit 2 with parsed matches still answers them (truncated); a total
      // failure — the kernel pre-validates patterns, so this is environmental —
      // falls back to the slower executors.
      finish(matches.length > 0 ? { matches, truncated: true, scannedBytes: 0 } : null);
    });
  });
}

/** The universal grep fallback: line numbers and previews, every column a 1
 * (grep has no per-match column), `--null` separating the path so paths with
 * colons still parse. Degraded but present on every machine. */
function grepSearch(
  root: vscode.Uri,
  query: string,
  caseSensitive: boolean,
  filter: IdeFsSearchFilter,
  maximumMatches: number,
): Promise<IdeFsSearchAnswer | null> {
  return new Promise((resolve) => {
    const args = [
      "-r",
      "-n",
      "-I",
      "--binary-files=without-match",
      "--null",
      ...(caseSensitive ? [] : ["-i"]),
      "-F",
      "-e",
      query,
      ".",
    ];
    let child: ChildProcess;
    try {
      child = spawn("grep", args, { cwd: root.fsPath, stdio: ["ignore", "pipe", "pipe"] });
    } catch {
      resolve(null);
      return;
    }

    const matches: IdeFsSearchAnswer["matches"] = [];
    let truncated = false;
    let settled = false;
    const finish = (result: IdeFsSearchAnswer | null): void => {
      if (settled) return;
      settled = true;
      if (result === null) child.kill();
      resolve(result);
    };
    const budget = setTimeout(() => {
      truncated = true;
      child.kill();
      finish({ matches, truncated, scannedBytes: 0 });
    }, 20_000);

    let buffer = "";
    child.stdout?.on("data", (chunk: Buffer) => {
      buffer += chunk.toString("utf-8");
      let newline = buffer.indexOf("\n");
      while (newline >= 0) {
        const record = buffer.slice(0, newline);
        buffer = buffer.slice(newline + 1);
        const nul = record.indexOf("\u0000");
        const colon = nul >= 0 ? record.indexOf(":", nul) : record.indexOf(":");
        if (nul < 0 || colon < 0) {
          newline = buffer.indexOf("\n");
          continue;
        }
        const path = record.slice(0, nul).replace(/^\.\//, "").replace(/\\/g, "/");
        const line = Number(record.slice(nul + 1, colon));
        const text = record.slice(colon + 1);
        if (Number.isFinite(line) && passesSearchFilters(path, filter)) {
          matches.push({ path, line, column: 1, preview: text.slice(0, 512) });
        }
        if (matches.length >= maximumMatches) {
          clearTimeout(budget);
          child.kill();
          finish({ matches, truncated: true, scannedBytes: 0 });
          return;
        }
        newline = buffer.indexOf("\n");
      }
    });
    child.on("error", () => {
      clearTimeout(budget);
      finish(null);
    });
    child.on("close", () => {
      if (settled) return;
      clearTimeout(budget);
      finish({ matches, truncated, scannedBytes: 0 });
    });
  });
}

/** Runs the search for both fs families: ripgrep for local-disk roots (the
 * install's bundled rg — fast, ignore-aware), grep as the universal fallback,
 * and the bounded provider scan for every other scheme and as the last
 * resort. `maximumMatches` is the kernel's own 1-200 bound. */
async function executeIdeFsSearch(
  root: vscode.Uri,
  params: Record<string, unknown>,
): Promise<unknown> {
  const query = typeof params.query === "string" ? params.query : undefined;
  if (query === undefined || query.length === 0) {
    throw Object.assign(new Error("The search requires a non-empty query."), {
      code: "ide_invalid_arguments",
    });
  }
  const regex = params.regex === true;
  const caseSensitive = params.caseSensitive !== false;
  const maximumMatches =
    typeof params.maximumMatches === "number" && Number.isFinite(params.maximumMatches)
      ? Math.max(1, Math.min(200, Math.floor(params.maximumMatches)))
      : 200;
  const filter = parseSearchFilter(params);

  if (root.scheme === "file") {
    const rgPath = await resolveRg();
    if (rgPath !== null) {
      const fast = await rgSearch(
        rgPath,
        root,
        query,
        regex,
        caseSensitive,
        filter,
        maximumMatches,
      );
      if (fast !== null) return fast;
    }
    const grep = await grepSearch(root, query, caseSensitive, filter, maximumMatches);
    if (grep !== null) return grep;
  }

  const result = await searchTree(
    workspaceSearchTreeFs(),
    root.toString(),
    defaultTreeSearchBounds(query, regex, caseSensitive, maximumMatches),
  );
  return {
    matches: result.matches.filter((match) => passesSearchFilters(match.path, filter)),
    truncated: result.truncated,
    scannedBytes: result.scannedBytes,
  };
}

/** Executes the maieutics/fs/local methods — the workspace repository file
 * system served through the IDE (ADR 0042 decision 12). Params carry
 * kernel-translated physical `file://` URIs (the stage-A translation
 * authority; no containment re-check here — the kernel owns the workspace
 * domain). Reads answer the IDE's text state (dirty buffers included);
 * writes precondition on the hash of the state a read would answer, so a
 * concurrent IDE-side change fails `fs_conflict` instead of silently
 * winning, and land through workspace.fs so watchers update open editors. */
async function executeIdeFsLocal(
  method: string,
  params: Record<string, unknown>,
): Promise<unknown> {
  const rawUri = typeof params.uri === "string" ? params.uri : undefined;
  if (rawUri === undefined || !rawUri.startsWith("file:")) {
    throw Object.assign(
      new Error("The local fs family takes a kernel-translated file:// uri."),
      { code: "ide_invalid_arguments" },
    );
  }
  const target = vscode.Uri.parse(rawUri, true);
  // The coverage ruling (ADR 0042 decision 12): this window serves only what its
  // workspace folders cover — defense in depth behind the kernel's cached prefix
  // check, and the authority when folders changed since the kernel fetched them.
  if (
    !isCoveredLocalTarget(
      target.fsPath,
      (vscode.workspace.workspaceFolders ?? []).map((folder) => folder.uri.fsPath),
    )
  ) {
    throw Object.assign(new Error("the path is outside this frontend's workspace folders"), {
      code: "fs_not_covered",
    });
  }

  if (method === "maieutics/fs/local/search") {
    return await executeIdeFsSearch(target, params);
  }

  if (method === "maieutics/fs/local/read") {
    // Buffer-authoritative: the dirty buffer is the point of the bridge. A
    // clean or closed file answers a fatal-decoded byte read, which keeps
    // binary files typed `fs_not_text` instead of surfacing replacement mush.
    const open = vscode.workspace.textDocuments.find(
      (document) => document.uri.toString() === target.toString(),
    );
    if (open !== undefined && open.isDirty) return { content: open.getText() };
    let bytes: Uint8Array;
    try {
      bytes = await vscode.workspace.fs.readFile(target);
    } catch (error) {
      throw localFsError(error);
    }
    if (bytes.byteLength > 8 * 1024 * 1024) {
      throw Object.assign(
        new Error("The read is bounded at 8 MiB of text."),
        { code: "fs_too_large" },
      );
    }
    try {
      return { content: new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes) };
    } catch {
      throw Object.assign(new Error("The file is not valid UTF-8 text."), { code: "fs_not_text" });
    }
  }

  if (method === "maieutics/fs/local/list") {
    const maximum =
      typeof params.maximumEntries === "number" && Number.isFinite(params.maximumEntries)
        ? Math.max(0, Math.floor(params.maximumEntries))
        : 10_000;
    let listed: [string, vscode.FileType][];
    try {
      listed = await vscode.workspace.fs.readDirectory(target);
    } catch (error) {
      throw localFsError(error);
    }
    return localFsEntriesAnswer(
      listed.map(([name, fileType]) => [name, fileType as number]),
      maximum,
    );
  }

  if (method === "maieutics/fs/local/write") {
    const content = typeof params.content === "string" ? params.content : undefined;
    if (content === undefined) {
      throw Object.assign(new Error("The write requires string content."), {
        code: "ide_invalid_arguments",
      });
    }
    const expectedHash = typeof params.expectedHash === "string" ? params.expectedHash : undefined;
    const createExclusive = params.createExclusive === true;
    const current = await readLocalState(target);
    if (expectedHash !== undefined) {
      if (current === undefined || (await sha256Hex(current)) !== expectedHash) {
        throw Object.assign(
          new Error("The file changed since the kernel read it; re-read and retry."),
          { code: "fs_conflict" },
        );
      }
    } else if (createExclusive && current !== undefined) {
      throw Object.assign(new Error("The workspace path already exists."), { code: "fs_exists" });
    }
    await vscode.workspace.fs.writeFile(target, new TextEncoder().encode(content));
    return {};
  }

  if (method === "maieutics/fs/local/delete") {
    try {
      await vscode.workspace.fs.delete(target, { recursive: false });
    } catch (error) {
      throw localFsError(error);
    }
    return {};
  }

  if (method === "maieutics/fs/local/restore") {
    const revision = params.expectedRevision;
    const content = params.content;
    if (
      typeof revision !== "string" ||
      (revision !== "missing" && !/^[a-f0-9]{64}$/.test(revision)) ||
      (content != null && typeof content !== "string")
    ) {
      throw Object.assign(new Error("The restore requires a captured file revision."), {
        code: "ide_invalid_arguments",
      });
    }
    let current = "missing";
    try {
      const bytes = await vscode.workspace.fs.readFile(target);
      if (bytes.byteLength > 8 * 1024 * 1024) {
        throw Object.assign(new Error("The file exceeds the review limit."), {
          code: "fs_conflict",
        });
      }
      const digest = await crypto.subtle.digest("SHA-256", Uint8Array.from(bytes));
      current = Array.from(new Uint8Array(digest), (byte) => byte.toString(16).padStart(2, "0"))
        .join("");
    } catch (error) {
      if ((error as { code?: string }).code === "fs_conflict") throw error;
      if ((error as { code?: string }).code !== "FileNotFound") throw localFsError(error);
    }
    const dirty = vscode.workspace.textDocuments.some((document) =>
      document.uri.toString() === target.toString() && document.isDirty
    );
    if (dirty || revision !== current) {
      throw Object.assign(
        new Error("The current file or editor buffer differs from the reviewed revision."),
        { code: "fs_conflict" },
      );
    }
    try {
      if (typeof content === "string") {
        await vscode.workspace.fs.writeFile(target, new TextEncoder().encode(content));
      } else await vscode.workspace.fs.delete(target, { recursive: false });
    } catch (error) {
      throw localFsError(error);
    }
    return {};
  }

  throw Object.assign(new Error(`The method '${method}' is not supported.`), {
    code: "ide_method_unsupported",
  });
}

const localMutations = new Map<string, Promise<unknown>>();

async function executeLocalMutation(
  method: string,
  params: Record<string, unknown>,
  signal?: AbortSignal,
) {
  const key = String(params.uri);
  const pending = localMutations.get(key);
  const operation = (pending ?? Promise.resolve()).catch(() => {}).then(() => {
    signal?.throwIfAborted();
    return executeIdeFsLocal(method, params);
  });
  localMutations.set(key, operation);
  try {
    return await operation;
  } finally {
    if (localMutations.get(key) === operation) localMutations.delete(key);
  }
}

// ---------- debug bridge (decision 13) ----------

/** The tracked debug sessions (decision 13): state transitions land here from
 * the debug events, and the kernel's state/wait tool reads or waits on them.
 * Sessions are visible in the debug UI by design — the user ruled the UI
 * impact acceptable for the bridge. */
const debugSessions = new Map<string, TrackedDebugSession>();
const debugWatchers = new Map<string, Array<(session: TrackedDebugSession) => void>>();
const debugObjects = new Map<string, vscode.DebugSession>();

function applyDebugTransition(
  sessionId: string,
  event: Parameters<typeof transitionDebugSession>[1],
): TrackedDebugSession {
  const next = transitionDebugSession(debugSessions.get(sessionId), event);
  debugSessions.set(sessionId, next);
  const watchers = debugWatchers.get(sessionId);
  if (watchers !== undefined && watchers.length > 0) {
    debugWatchers.set(
      sessionId,
      watchers.filter((watcher) => {
        watcher(next);
        return false;
      }),
    );
  }
  return next;
}

/** The debug event wiring runs once at module load: the listeners live for the
 * extension host's lifetime, matching the bridge's app-level role. */
vscode.debug.onDidStartDebugSession((session) => {
  debugObjects.set(session.id, session);
  applyDebugTransition(session.id, { kind: "start" });
});
vscode.debug.onDidReceiveDebugSessionCustomEvent((event) => {
  if (event.event !== "stopped") return;
  const body = (event.body ?? {}) as { reason?: unknown; threadId?: unknown };
  applyDebugTransition(event.session.id, {
    kind: "stopped",
    reason: typeof body.reason === "string" ? body.reason : undefined,
    threadId: typeof body.threadId === "number" ? body.threadId : undefined,
  });
});
vscode.debug.onDidTerminateDebugSession((session) => {
  applyDebugTransition(session.id, { kind: "terminated" });
});

/** Reads the first workspace folder's launch.json through workspace.fs.
 * A missing file is an empty list; anything unreadable is typed. */
async function readLaunchConfigurations(): Promise<LaunchConfiguration[]> {
  const folder = vscode.workspace.workspaceFolders?.[0];
  if (folder === undefined) {
    throw Object.assign(new Error("No workspace folder is open."), {
      code: "ide_invalid_arguments",
    });
  }
  const uri = vscode.Uri.joinPath(folder.uri, ".vscode", "launch.json");
  let text: string;
  try {
    text = new TextDecoder().decode(await vscode.workspace.fs.readFile(uri));
  } catch (error) {
    if ((error as { code?: unknown }).code === "FileNotFound") return [];
    throw localFsError(error);
  }
  return parseLaunchConfigurations(text);
}

function debugStateAnswer(sessionId: string, session: TrackedDebugSession): unknown {
  return {
    sessionId,
    version: session.version,
    state: session.state,
    ...(session.reason === undefined ? {} : { reason: session.reason }),
    ...(session.threadId === undefined ? {} : { threadId: session.threadId }),
  };
}

/** Waits for the session's next state transition, bounded; the current state
 * answers immediately when it is not running (nothing to wait for). */
function waitForDebugState(sessionId: string, waitSeconds: number): Promise<TrackedDebugSession> {
  const current = debugSessions.get(sessionId);
  if (current === undefined) {
    throw Object.assign(new Error("debug_no_session: no such debug session is tracked."), {
      code: "debug_no_session",
    });
  }
  if (current.state !== "running" || waitSeconds <= 0) {
    return Promise.resolve(current);
  }
  return new Promise((resolve) => {
    const list = debugWatchers.get(sessionId) ?? [];
    const onTransition = (session: TrackedDebugSession): void => {
      clearTimeout(timer);
      resolve(session);
    };
    const timer = setTimeout(() => {
      debugWatchers.set(
        sessionId,
        (debugWatchers.get(sessionId) ?? []).filter((watcher) => watcher !== onTransition),
      );
      resolve(debugSessions.get(sessionId) ?? current);
    }, waitSeconds * 1000);
    list.push(onTransition);
    debugWatchers.set(sessionId, list);
  });
}

async function executeIdeDebug(
  method: string,
  params: Record<string, unknown>,
): Promise<unknown> {
  const fail = (code: string, message: string): Error =>
    Object.assign(new Error(message), { code });

  switch (method) {
    case "maieutics/debug/configurations": {
      const configs = await readLaunchConfigurations();
      return {
        configs: configs.map((config) => ({
          name: config.name,
          type: config.type,
          request: config.request,
        })),
      };
    }

    case "maieutics/debug/start": {
      const launchName = typeof params.launchName === "string" ? params.launchName : undefined;
      const inline = (params.configuration ?? undefined) as Record<string, unknown> | undefined;
      if ((launchName === undefined) === (inline === undefined)) {
        throw fail(
          "ide_invalid_arguments",
          "Provide exactly one of 'launchName' or 'configuration'.",
        );
      }
      let config: vscode.DebugConfiguration;
      if (launchName !== undefined) {
        const configs = await readLaunchConfigurations();
        const found = configs.find((entry) => entry.name === launchName);
        if (found === undefined) {
          throw fail(
            "debug_config_unknown",
            "No launch configuration named '" + launchName + "' (available: " +
              (configs.map((entry) => entry.name).join(", ") || "none") + ").",
          );
        }
        config = {
          type: found.type,
          request: found.request,
          name: found.name,
          ...found.configuration,
        };
      } else {
        if (
          typeof inline !== "object" || inline === null ||
          typeof inline.type !== "string" || typeof inline.request !== "string"
        ) {
          throw fail(
            "ide_invalid_arguments",
            "'configuration' must be a debug configuration object with string 'type' and 'request'.",
          );
        }
        config = { ...inline } as vscode.DebugConfiguration;
      }
      if (params.stopOnEntry === true) config.stopOnEntry = true;

      const folder = vscode.workspace.workspaceFolders?.[0];
      // The start event may carry the id of a session the user was already
      // debugging — only a session that is NEW since this call answers.
      const before = new Set(debugSessions.keys());
      const started = await vscode.debug.startDebugging(folder, config);
      if (!started) {
        throw fail("debug_start_failed", "The debug start was canceled or rejected.");
      }
      const fresh = [...debugSessions.keys()].find((id) => !before.has(id));
      const sessionId = fresh ??
        (await new Promise<string>((resolve, reject) => {
          const disposable = vscode.debug.onDidStartDebugSession((session) => {
            if (before.has(session.id)) return;
            clearTimeout(timer);
            disposable.dispose();
            resolve(session.id);
          });
          const timer = setTimeout(() => {
            disposable.dispose();
            reject(
              fail("debug_start_timeout", "The debug session did not start within 10 seconds."),
            );
          }, 10_000);
        }));
      return { sessionId, state: debugSessions.get(sessionId)?.state ?? "running" };
    }

    case "maieutics/debug/state": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      if (sessionId.length === 0) throw fail("ide_invalid_arguments", "sessionId is required.");
      const waitSeconds =
        typeof params.waitSeconds === "number" && Number.isFinite(params.waitSeconds)
          ? Math.max(0, Math.min(20, Math.floor(params.waitSeconds)))
          : 0;
      const session = await waitForDebugState(sessionId, waitSeconds);
      return debugStateAnswer(sessionId, session);
    }

    case "maieutics/debug/stack": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      const session = debugObjects.get(sessionId);
      if (session === undefined) throw fail("debug_no_session", "No such debug session is live.");
      const threadId = typeof params.threadId === "number" ? params.threadId : undefined;
      const stack = await session.customRequest("stackTrace", {
        ...(threadId === undefined ? {} : { threadId }),
      }) as { stackFrames?: Array<Record<string, unknown>> };
      return { stackFrames: stack.stackFrames ?? [] };
    }

    case "maieutics/debug/variables": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      const session = debugObjects.get(sessionId);
      if (session === undefined) throw fail("debug_no_session", "No such debug session is live.");
      const variablesReference = typeof params.variablesReference === "number"
        ? params.variablesReference
        : undefined;
      const frameId = typeof params.frameId === "number" ? params.frameId : undefined;
      if (variablesReference !== undefined) {
        const children = await session.customRequest("variables", { variablesReference }) as {
          variables?: Array<Record<string, unknown>>;
        };
        return { variables: children.variables ?? [] };
      }
      if (frameId === undefined) {
        throw fail(
          "ide_invalid_arguments",
          "Provide either 'frameId' (flattened scopes) or 'variablesReference' (direct children).",
        );
      }
      const scopes = await session.customRequest("scopes", { frameId }) as {
        scopes?: Array<{ name?: string; variablesReference?: number }>;
      };
      const named = await Promise.all((scopes.scopes ?? []).map(async (scope) => {
        if (typeof scope.variablesReference !== "number") {
          return { name: scope.name ?? "", variables: [] };
        }
        const children = await session.customRequest("variables", {
          variablesReference: scope.variablesReference,
        }) as { variables?: Array<Record<string, unknown>> };
        return { name: scope.name ?? "", variables: children.variables ?? [] };
      }));
      return { scopes: named };
    }

    case "maieutics/debug/evaluate": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      const session = debugObjects.get(sessionId);
      if (session === undefined) throw fail("debug_no_session", "No such debug session is live.");
      const expression = typeof params.expression === "string" ? params.expression : "";
      if (expression.length === 0) throw fail("ide_invalid_arguments", "expression is required.");
      const frameId = typeof params.frameId === "number" ? params.frameId : undefined;
      return await session.customRequest("evaluate", {
        expression,
        context: "repl",
        ...(frameId === undefined ? {} : { frameId }),
      });
    }

    case "maieutics/debug/breakpoints": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      const session = debugObjects.get(sessionId);
      if (session === undefined) throw fail("debug_no_session", "No such debug session is live.");
      const uriText = typeof params.uri === "string" ? params.uri : "";
      if (!uriText.startsWith("file:")) {
        throw fail("ide_invalid_arguments", "'uri' must be a file:// source path.");
      }
      const lines = Array.isArray(params.lines)
        ? (params.lines as unknown[]).filter((v): v is number => typeof v === "number" && v >= 1)
        : [];
      // The kernel contract is 1-based; DAP is 0-based — the bridge converts
      // both ways so the model's breakpoint lines match the source view.
      const result = await session.customRequest("setBreakpoints", {
        source: { path: vscode.Uri.parse(uriText, true) },
        breakpoints: lines.map((line) => ({ line: line - 1 })),
      }) as { breakpoints?: Array<{ line?: number; verified?: boolean }> };
      return {
        breakpoints: (result.breakpoints ?? []).map((breakpoint) => ({
          ...breakpoint,
          ...(typeof breakpoint.line === "number" ? { line: breakpoint.line + 1 } : {}),
        })),
      };
    }

    case "maieutics/debug/control": {
      const sessionId = typeof params.sessionId === "string" ? params.sessionId : "";
      const action = typeof params.action === "string" ? params.action : "";
      const threadId = typeof params.threadId === "number" ? params.threadId : undefined;
      const session = debugObjects.get(sessionId);
      if (session === undefined) throw fail("debug_no_session", "No such debug session is live.");
      if (action === "terminate") {
        await vscode.debug.stopDebugging(session);
        applyDebugTransition(sessionId, { kind: "terminated" });
        return debugStateAnswer(sessionId, debugSessions.get(sessionId)!);
      }
      const thread = threadId ?? debugSessions.get(sessionId)?.threadId;
      switch (action) {
        case "continue":
          await session.customRequest("continue", { threadId: thread ?? 0 });
          break;
        case "stepOver":
          await session.customRequest("next", { threadId: thread ?? 0 });
          break;
        case "stepIn":
          await session.customRequest("stepIn", { threadId: thread ?? 0 });
          break;
        case "stepOut":
          await session.customRequest("stepOut", { threadId: thread ?? 0 });
          break;
        default:
          throw fail(
            "ide_invalid_arguments",
            "action must be one of: continue, stepOver, stepIn, stepOut, terminate.",
          );
      }
      applyDebugTransition(sessionId, { kind: "resumed" });
      return debugStateAnswer(sessionId, debugSessions.get(sessionId)!);
    }

    default:
      throw fail("ide_method_unsupported", "The method '" + method + "' is not supported.");
  }
}

export async function executeIdeMethod(
  method: string,
  params: Record<string, unknown>,
  signal?: AbortSignal,
): Promise<unknown> {
  if (
    method === "maieutics/documents/read" || method === "maieutics/documents/apply" ||
    method === "maieutics/documents/dirty" || method === "maieutics/documents/save"
  ) {
    return await executeDocumentMethod(method, params, signal);
  }
  if (method.startsWith("maieutics/debug/")) {
    return await executeIdeDebug(method, params);
  }
  if (method === "maieutics/problems") {
    const wanted = typeof params.uri === "string" ? vscode.Uri.parse(params.uri) : undefined;
    const roots = (vscode.workspace.workspaceFolders ?? []).map((folder) => folder.uri.fsPath);
    const entries = wanted === undefined
      ? vscode.languages.getDiagnostics() as [
        uri: { fsPath?: string; toString(): string },
        diagnostics: unknown,
      ][]
      : [[wanted, vscode.languages.getDiagnostics(wanted)] as [
        uri: { fsPath?: string; toString(): string },
        diagnostics: unknown,
      ]];
    return collectProblems(entries, wanted?.toString(), roots);
  }

  if (method === "maieutics/dirty") {
    const wanted = Array.isArray(params.uris)
      ? (params.uris as unknown[]).filter((u): u is string => typeof u === "string")
      : [];
    const documents = vscode.workspace.textDocuments.map((document) => ({
      fsPath: document.uri.fsPath,
      isDirty: document.isDirty,
    }));
    return { entries: collectDirty(documents, wanted, (uri) => vscode.Uri.parse(uri).fsPath) };
  }

  if (
    method === "maieutics/fs/list" || method === "maieutics/fs/read" ||
    method === "maieutics/fs/search"
  ) {
    return await executeIdeFs(method, params, ideFolders);
  }

  if (method.startsWith("maieutics/fs/local/")) {
    if (
      ["maieutics/fs/local/write", "maieutics/fs/local/delete", "maieutics/fs/local/restore"]
        .includes(method)
    ) {
      return await executeLocalMutation(method, params, signal);
    }
    return await executeIdeFsLocal(method, params);
  }

  const command = ideMethodCommands[method];
  if (!Object.hasOwn(ideMethodCommands, method)) {
    throw Object.assign(new Error("The requested IDE method is not supported."), {
      code: "ide_method_unsupported",
    });
  }
  const args = ideCommandArgs(method, params).map(materializeIdeArg);
  if (
    (method === "textDocument/rename" || method === "textDocument/codeAction") &&
    args[0] instanceof vscode.Uri
  ) {
    await vscode.workspace.openTextDocument(args[0]);
  }
  const computedVersions = new Map(
    vscode.workspace.textDocuments.map((document) =>
      [document.uri.toString(), document.version] as const
    ),
  );
  const result = await vscode.commands.executeCommand(command, ...args);
  if (method === "textDocument/hover") {
    // The provider command answers Hover[] (one entry per registered
    // provider); the wire answer is the documented single {contents, range}
    // shape with MarkupContent contents (ADR 0042 decision 4) — a raw SDK
    // hover never crosses the bridge. When no provider answered with a
    // payload yet, the raw result passes through so polling callers keep
    // seeing "not yet".
    const answer = normalizedHoverAnswer(result);
    if (answer !== undefined) return answer;
  }

  // Write group (stage C): compute-only — the answers flatten to plain data
  // and the kernel's gated write path does any applying.
  if (method === "textDocument/rename") {
    if (typeof result !== "object" || result === null || !("entries" in result)) {
      return { changes: {} };
    }
    return await versionedWorkspaceEdit(
      workspaceEditToWire(result as { entries(): readonly (readonly [unknown, unknown])[] }),
      computedVersions,
    );
  }
  if (method === "textDocument/codeAction") {
    return await Promise.all(
      codeActionsToWire(Array.isArray(result) ? result : []).map(async (action) => {
        const item = action as { edit?: ReturnType<typeof workspaceEditToWire> };
        return item.edit === undefined
          ? action
          : { ...item, edit: await versionedWorkspaceEdit(item.edit, computedVersions) };
      }),
    );
  }
  if (method === "textDocument/formatting" && Array.isArray(result)) {
    return textEditsToWire(result);
  }

  return result;
}

async function versionedWorkspaceEdit(
  edit: ReturnType<typeof workspaceEditToWire>,
  computedVersions: ReadonlyMap<string, number>,
): Promise<ReturnType<typeof workspaceEditToWire> & { versions: Record<string, number> }> {
  const versions: Record<string, number> = {};
  if (Object.keys(edit.changes).length > 64) {
    throw Object.assign(new Error("The edit exceeds 64 documents."), { code: "ide_edit_rejected" });
  }
  for (const uri of Object.keys(edit.changes)) {
    const document = await vscode.workspace.openTextDocument(vscode.Uri.parse(uri));
    versions[uri] = computedVersions.get(uri) ?? document.version;
  }
  return { ...edit, versions };
}

/** Converts URI strings and URI-bearing hierarchy items into the vscode objects
 * the built-in provider commands accept; everything else passes through. */
function materializeIdeArg(value: unknown): unknown {
  if (typeof value === "string") {
    return value.startsWith("file:") ? vscode.Uri.parse(value) : value;
  }
  if (Array.isArray(value)) return value.map(materializeIdeArg);
  if (typeof value === "object" && value !== null) {
    const record = value as Record<string, unknown>;
    if (typeof record.line === "number" && typeof record.character === "number") {
      return new vscode.Position(record.line, record.character);
    }
    if (typeof record.start === "object" && typeof record.end === "object") {
      return new vscode.Range(
        materializeIdeArg(record.start) as vscode.Position,
        materializeIdeArg(record.end) as vscode.Position,
      );
    }
    if (typeof record.uri === "string") {
      return { ...record, uri: vscode.Uri.parse(record.uri) };
    }
  }
  return value;
}
