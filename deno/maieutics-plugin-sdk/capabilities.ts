import type { SkillGeneration } from "./extension_points.ts";

interface CapabilityPending {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
}

const capabilityPending = new Map<string, CapabilityPending>();
let capabilitySequence = 0;
const MODEL_COMPLETE_CAPABILITY_TIMEOUT_MS = 35_000;

/**
 * Requests one kernel capability on behalf of this plugin worker. The call is
 * relayed by the plugin host over the authenticated control bus and gated by
 * the kernel twice: the capability must be in the core catalog, and the
 * plugin's manifest (`maieutics.json` `capabilities`) must declare it.
 * Deny-by-default; unknown and undeclared capabilities reject with typed
 * messages. Workers only — outside a plugin worker realm there is no relay.
 */
export function callCapability<T = unknown>(
  capability: string,
  payload?: unknown,
  options?: { timeoutMs?: number },
): Promise<T> {
  const id = `capability-${++capabilitySequence}-${Date.now().toString(36)}`;
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => {
      if (capabilityPending.delete(id)) {
        const error = new Error(
          `The capability call '${capability}' did not settle within its budget.`,
        ) as Error & { code?: string };
        error.code = "capability_timeout";
        reject(error);
      }
    }, options?.timeoutMs ?? 30_000);
    capabilityPending.set(id, {
      resolve: (value: unknown): void => {
        clearTimeout(timer);
        resolve(value as T);
      },
      reject: (error: Error): void => {
        clearTimeout(timer);
        reject(error);
      },
    });
    try {
      scopePostMessage({ type: "capability.request", id, capability, payload });
    } catch (error) {
      clearTimeout(timer);
      capabilityPending.delete(id);
      reject(error);
    }
  });
}

/** The read-only IDE tools addressable through the kernel's `ide.query` capability. */
export type IdeQueryToolName =
  | "ide_diagnostics"
  | "ide_hover"
  | "ide_navigate"
  | "ide_document_symbols"
  | "ide_workspace_symbols"
  | "ide_request";

/** One workspace root exposed to a plugin through `workspace.read`. */
export interface WorkspaceRoot {
  /** Workspace URI of the root (`workspace://local` or `workspace://local/projects/<name>`). */
  readonly uri: string;
  /** Whether this root is the primary workspace or a healthy mounted project. */
  readonly kind: "workspace" | "project";
  /** Display name of the workspace or mounted project. */
  readonly name: string;
}

/** Result of `capabilities.workspace.getRoots()`. */
export interface WorkspaceRoots {
  /** Workspace root followed by every healthy mounted project root. */
  readonly roots: readonly WorkspaceRoot[];
}

/** The bounded result of `stat`. */
export interface WorkspaceStat {
  /** Whether the resolved workspace URI currently exists. */
  readonly exists: boolean;
  /** Canonical workspace URI when the target exists. */
  readonly uri?: string;
  /** Entry kind when the target exists. */
  readonly kind?: "file" | "directory" | "other";
  /** File length in bytes when `kind` is `"file"`. */
  readonly bytes?: number;
}

/** One entry returned by `capabilities.workspace.listEntries()`. */
export interface WorkspaceListEntry {
  /** Canonical workspace URI of the entry. */
  readonly uri: string;
  /** Basename of the entry. */
  readonly name: string;
  /** Whether the entry is a regular file or directory. */
  readonly kind: "file" | "directory";
}

/** Bounded directory listing returned by `capabilities.workspace.listEntries()`. */
export interface WorkspaceListing {
  /** Canonical workspace URI of the listed directory. */
  readonly uri: string;
  /** Discovered entries in breadth-first ordinal order. */
  readonly entries: readonly WorkspaceListEntry[];
  /** Whether traversal stopped early because `maxEntries` was reached. */
  readonly truncated: boolean;
}

/** Bounded UTF-8 text result returned by `capabilities.workspace.readText()`. */
export interface WorkspaceText {
  /** Canonical workspace URI of the file read. */
  readonly uri: string;
  /** Decoded UTF-8 text content. */
  readonly text: string;
  /** UTF-8 byte length of the file read. */
  readonly bytes: number;
}

/** Per-call options for workspace discovery. Reads are bounded by the kernel's global
 * workspace policy (containment, mounted-link health, and app/workspace permission
 * layers); session-scoped overrides are not consulted because capability calls carry
 * no authoritative invocation identity. */
export interface WorkspaceCallOptions {
  /** Optional per-call timeout budget in milliseconds. */
  readonly timeoutMs?: number;
  /** Optional session id whose bound workspace should be addressed. */
  readonly sessionId?: string;
  /** Optional registered workspace root path to address. */
  readonly workspaceRoot?: string;
}

/** Per-call options for memory capabilities. */
export interface MemoryCallOptions {
  /** Optional per-call timeout budget in milliseconds. */
  readonly timeoutMs?: number;
  /** Optional session id for project-scoped memory. */
  readonly sessionId?: string;
}

/** Request for one bounded, tool-free auxiliary model completion. */
export interface ModelCompleteRequest {
  /** Configured model profile id, or omitted for the active default profile. */
  readonly profile?: string;
  /** Optional system instructions, at most 8,192 characters. */
  readonly systemPrompt?: string;
  /** User input text, at most 32,768 characters. */
  readonly input: string;
  /** Requested output token ceiling (default 256, clamped by the kernel to 1-2048). */
  readonly maxOutputTokens?: number;
}

/** Result of one auxiliary model completion. */
export interface ModelCompleteResult {
  /** Generated text, at most 32,768 characters. */
  readonly text: string;
  /** Model identifier that produced the text. */
  readonly modelId: string;
  /** Whether the kernel truncated text at the response ceiling. */
  readonly truncated: boolean;
}

/** One persisted memory note returned by `memory.read` or `memory.write`. */
export interface MemoryNote {
  /** Stable note identifier. */
  readonly id: string;
  /** Note scope: user-wide or workspace-project. */
  readonly scope: "user" | "project";
  /** Stored note text, bounded by the memory store. */
  readonly text: string;
  /** Creation timestamp. */
  readonly createdAt: string;
  /** Last mutation timestamp. */
  readonly updatedAt: string;
}

/** Result of listing one memory scope. */
export interface MemoryList {
  /** Notes in the requested scope, oldest first. */
  readonly notes: readonly MemoryNote[];
  /** Whether the kernel truncated the listing. */
  readonly truncated: boolean;
}

/** Input for creating or replacing one memory note. */
export interface MemoryWriteInput {
  /** Existing note id to replace; omit to create a new note. */
  readonly id?: string;
  /** Note text; the store preserves its existing size bounds. */
  readonly text: string;
}

/** Result of deleting one memory note. */
export interface MemoryDeleteResult {
  /** Whether the note existed and was deleted. */
  readonly deleted: boolean;
  /** Identifier of the deleted note. */
  readonly id: string;
}

/** Read-only session metadata exposed by `session.read`. */
export interface SessionMetadata {
  /** Canonical session identifier. */
  readonly sessionId: string;
  /** Display title, or `null` before a title exists. */
  readonly title: string | null;
  /** Effective title mode (`auto`, `initial`, or `manual`). */
  readonly titleMode: string;
  /** Whether the title was manually authored. */
  readonly manualTitle: boolean;
  /** Number of committed turns. */
  readonly turnCount: number;
  /** Model profile associated with the session, when known. */
  readonly modelProfile: string | null;
  /** Session creation time in ISO-8601 form, when stored. */
  readonly createdAt: string | null;
  /** Last activity time in ISO-8601 form, when stored. */
  readonly updatedAt: string | null;
}

/** One sanitized committed-turn excerpt. */
export interface SessionTurn {
  /** Run that produced the turn. */
  readonly runId: string;
  /** First user text of the turn. */
  readonly userText: string;
  /** Last assistant text of the turn. */
  readonly assistantText: string;
  /** Turn timestamp in ISO-8601 form, when known. */
  readonly createdAt: string | null;
}

/** Ordered committed-turn excerpts returned by `session.read`. */
export interface SessionTurns {
  /** Canonical session identifier. */
  readonly sessionId: string;
  /** Excerpts in chronological order. */
  readonly turns: readonly SessionTurn[];
  /** Whether the kernel truncated or omitted turns to satisfy bounds. */
  readonly truncated: boolean;
}

/** Per-call options for bounded session metadata reads. */
export interface SessionReadOptions {
  /** Optional per-call timeout budget in milliseconds. */
  readonly timeoutMs?: number;
  /** Session to address; omitted reads the foreground session. */
  readonly sessionId?: string;
}

/** Per-call options for bounded recent-turn reads. */
export interface SessionTurnsOptions extends SessionReadOptions {
  /** Maximum turns to return (default 6, capped at 16). */
  readonly maxTurns?: number;
  /** Maximum combined excerpt characters (default 16,384, capped at 32,768). */
  readonly maxCharacters?: number;
}

/**
 * The kernel capability surface available to plugin workers. Every entry maps
 * to one catalogued capability; the kernel remains the sole grant authority.
 */
export const capabilities: {
  invokeTool<T = unknown>(
    name: string,
    args?: Record<string, unknown>,
    options?: { timeoutMs?: number },
  ): Promise<T>;
  ide: {
    /** Invokes a read-only IDE tool. Requires the `ide.query` manifest capability. */
    query<T = unknown>(
      name: IdeQueryToolName,
      args?: Record<string, unknown>,
      options?: { timeoutMs?: number },
    ): Promise<T>;
  };
  permissions: {
    /** Replaces this plugin's active dynamic permission sets in the addressed workspace.
     * Pass [] to withdraw them. Requires permissions.publish. */
    publish(names: readonly string[], options?: WorkspaceCallOptions): Promise<void>;
  };
  skills: {
    publish(
      entries: SkillGeneration[],
      options?: { timeoutMs?: number },
    ): Promise<void>;
  };
  workspace: {
    /** Lists the workspace root and every healthy mounted project root. Requires the
     * `workspace.read` manifest capability. */
    getRoots(options?: WorkspaceCallOptions): Promise<WorkspaceRoots>;
    /** Describes one workspace URI; a missing path reports `{ exists: false }`. */
    stat(uri: string, options?: WorkspaceCallOptions): Promise<WorkspaceStat>;
    /** Lists a bounded directory subtree. Depth defaults to 1 and is capped at 4;
     * entries default to 128 and are capped at 512. */
    listEntries(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxDepth?: number; readonly maxEntries?: number },
    ): Promise<WorkspaceListing>;
    /** Reads bounded UTF-8 text. The kernel defaults to 64 KiB and caps reads at 256 KiB. */
    readText(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxBytes?: number },
    ): Promise<WorkspaceText>;
  };
  model: {
    /** Runs one bounded, tool-free auxiliary completion. Requires `model.complete`;
     * defaults to a 35-second outer timeout so the kernel's 30-second model budget reports
     * `model_timeout`. */
    complete(
      request: ModelCompleteRequest,
      options?: { readonly timeoutMs?: number },
    ): Promise<ModelCompleteResult>;
  };
  session: {
    /** Reads bounded metadata for the current or addressed session. Requires `session.read`. */
    getMetadata(
      options?: SessionReadOptions,
    ): Promise<SessionMetadata>;
    /** Reads sanitized recent turns for the current or addressed session. Requires `session.read`. */
    getRecentTurns(
      options?: SessionTurnsOptions,
    ): Promise<SessionTurns>;
  };
  memory: {
    /** Lists notes in one scope. Requires `memory.read`. */
    list(scope: "user" | "project", options?: MemoryCallOptions): Promise<MemoryList>;
    /** Finds one note by scope and id. Requires `memory.read`. */
    find(
      scope: "user" | "project",
      id: string,
      options?: MemoryCallOptions,
    ): Promise<MemoryNote>;
    /** Creates or replaces one note. Requires `memory.write`. */
    write(
      scope: "user" | "project",
      input: MemoryWriteInput,
      options?: MemoryCallOptions,
    ): Promise<MemoryNote>;
    /** Deletes one note by scope and id. Requires `memory.write`. */
    delete(
      scope: "user" | "project",
      id: string,
      options?: MemoryCallOptions,
    ): Promise<MemoryDeleteResult>;
  };
} = {
  /** Invokes one script-callable kernel tool (the same registry REPL scripts
   * reach through `maieutics.tools.invoke`) and returns its structured result
   * envelope (`{status: "ok", value}` / `{status: "error", ...}`). */
  invokeTool<T = unknown>(
    name: string,
    args?: Record<string, unknown>,
    options?: { timeoutMs?: number },
  ): Promise<T> {
    return callCapability<T>("tools.invoke", { tool: name, arguments: args ?? {} }, options);
  },

  ide: {
    query<T = unknown>(
      name: IdeQueryToolName,
      args?: Record<string, unknown>,
      options?: { timeoutMs?: number },
    ): Promise<T> {
      return callCapability<T>("ide.query", { tool: name, arguments: args ?? {} }, options);
    },
  },

  permissions: {
    publish(names: readonly string[], options?: WorkspaceCallOptions): Promise<void> {
      return callCapability<void>("permissions.publish", {
        names,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.workspaceRoot === undefined ? {} : { workspaceRoot: options.workspaceRoot }),
      }, options);
    },
  },

  skills: {
    /** Replaces this plugin's published skill set (ADR 0039 stage 3). The
     * entries merge into the plugin's catalog contribution below its
     * declarative roots and generated part; an empty array clears the
     * published set. Requires the `skills.publish` manifest capability. */
    publish(
      entries: SkillGeneration[],
      options?: { timeoutMs?: number },
    ): Promise<void> {
      return callCapability<void>("skills.publish", entries, options);
    },
  },

  workspace: {
    getRoots(options?: WorkspaceCallOptions): Promise<WorkspaceRoots> {
      return callCapability<WorkspaceRoots>("workspace.read", {
        method: "getRoots",
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.workspaceRoot === undefined ? {} : { workspaceRoot: options.workspaceRoot }),
      }, options);
    },

    stat(uri: string, options?: WorkspaceCallOptions): Promise<WorkspaceStat> {
      return callCapability<WorkspaceStat>("workspace.read", {
        method: "stat",
        uri,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.workspaceRoot === undefined ? {} : { workspaceRoot: options.workspaceRoot }),
      }, options);
    },

    listEntries(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxDepth?: number; readonly maxEntries?: number },
    ): Promise<WorkspaceListing> {
      return callCapability<WorkspaceListing>("workspace.read", {
        method: "listEntries",
        uri,
        ...(options?.maxDepth === undefined ? {} : { maxDepth: options.maxDepth }),
        ...(options?.maxEntries === undefined ? {} : { maxEntries: options.maxEntries }),
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.workspaceRoot === undefined ? {} : { workspaceRoot: options.workspaceRoot }),
      }, options);
    },

    readText(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxBytes?: number },
    ): Promise<WorkspaceText> {
      return callCapability<WorkspaceText>("workspace.read", {
        method: "readText",
        uri,
        ...(options?.maxBytes === undefined ? {} : { maxBytes: options.maxBytes }),
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.workspaceRoot === undefined ? {} : { workspaceRoot: options.workspaceRoot }),
      }, options);
    },
  },

  model: {
    complete(
      request: ModelCompleteRequest,
      options?: { readonly timeoutMs?: number },
    ): Promise<ModelCompleteResult> {
      return callCapability<ModelCompleteResult>("model.complete", request, {
        timeoutMs: options?.timeoutMs ?? MODEL_COMPLETE_CAPABILITY_TIMEOUT_MS,
      });
    },
  },

  session: {
    getMetadata(
      options?: SessionReadOptions,
    ): Promise<SessionMetadata> {
      return callCapability<SessionMetadata>("session.read", {
        method: "getMetadata",
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
      }, options);
    },

    getRecentTurns(
      options?: SessionTurnsOptions,
    ): Promise<SessionTurns> {
      return callCapability<SessionTurns>("session.read", {
        method: "getRecentTurns",
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.maxTurns === undefined ? {} : { maxTurns: options.maxTurns }),
        ...(options?.maxCharacters === undefined ? {} : { maxCharacters: options.maxCharacters }),
      }, options);
    },
  },

  memory: {
    list(
      scope: "user" | "project",
      options?: MemoryCallOptions,
    ): Promise<MemoryList> {
      return callCapability<MemoryList>("memory.read", {
        method: "list",
        scope,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
      }, options);
    },

    find(
      scope: "user" | "project",
      id: string,
      options?: MemoryCallOptions,
    ): Promise<MemoryNote> {
      return callCapability<MemoryNote>("memory.read", {
        method: "find",
        scope,
        id,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
      }, options);
    },

    write(
      scope: "user" | "project",
      input: MemoryWriteInput,
      options?: MemoryCallOptions,
    ): Promise<MemoryNote> {
      return callCapability<MemoryNote>("memory.write", {
        method: "write",
        scope,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        input: {
          ...(input.id === undefined ? {} : { id: input.id }),
          text: input.text,
        },
      }, options);
    },

    delete(
      scope: "user" | "project",
      id: string,
      options?: MemoryCallOptions,
    ): Promise<MemoryDeleteResult> {
      return callCapability<MemoryDeleteResult>("memory.write", {
        method: "delete",
        scope,
        id,
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
      }, options);
    },
  },
};

export function handleCapabilityResponse(event: MessageEvent): void {
  const frame = event.data as {
    type?: string;
    id?: string;
    ok?: boolean;
    result?: unknown;
    code?: string;
    message?: string;
  };
  if (frame?.type !== "capability.response" || typeof frame.id !== "string") return;
  const pending = capabilityPending.get(frame.id);
  if (pending === undefined) return;
  capabilityPending.delete(frame.id);
  if (frame.ok === true) pending.resolve(frame.result);
  else {
    const reason = frame.message ?? "The capability call failed.";
    const error = new Error(
      frame.code ? `${frame.code}: ${reason}` : reason,
    ) as Error & { code?: string };
    error.code = frame.code;
    pending.reject(error);
  }
}

export function cancelCapabilities(): void {
  for (const pending of capabilityPending.values()) pending.reject(new Error("Plugin disposed"));
  capabilityPending.clear();
}

function scopePostMessage(message: unknown): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage(message);
}
