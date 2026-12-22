export interface SessionsSnapshotItem {
  id: string;
  title: string;
  subtitle: string;
  tooltip: string;
  active: boolean;
  busy: boolean;
  branch: boolean;
  stored: boolean;
  pinned?: boolean;
  archived?: boolean;
  workspaceRoot?: string;
  workspaceId?: string;
  workspaceLabel?: string;
}

export interface SessionsSnapshotGroup {
  key: string;
  label: string;
  tooltip: string;
  current: boolean;
  items: SessionsSnapshotItem[];
}

export interface SessionsSnapshot {
  workspaceRoot?: string;
  workspaceId?: string;
  workspaceLabel?: string;
  workspaceOwnershipSupported: boolean;
  currentOnly: boolean;
  /** Whether archived sessions are included in this snapshot. */
  includeArchived: boolean;
  loading: boolean;
  error?: string;
  groups: SessionsSnapshotGroup[];
}

export interface SessionsViewConfig {
  version: 1;
  generation: string;
}

export interface SessionsViewEvent {
  version: 1;
  generation: string;
  event: "snapshot";
  state: SessionsSnapshot;
}

export type SessionsMethod =
  | "ready"
  | "new"
  | "open"
  | "resume"
  | "rename"
  | "copyId"
  | "toggleCurrentOnly"
  | "toggleArchived"
  | "refresh"
  | "openTasks"
  | "openPlugins"
  | "openProviders"
  | "pin"
  | "archive"
  | "delete"
  | "assignWorkspace"
  | "mountFolder";

export interface SessionsRequest {
  version: 1;
  generation: string;
  method: SessionsMethod;
  sessionId?: string;
}

const allowedMethods = new Set<SessionsMethod>([
  "ready",
  "new",
  "open",
  "resume",
  "rename",
  "copyId",
  "toggleCurrentOnly",
  "toggleArchived",
  "refresh",
  "openTasks",
  "openPlugins",
  "openProviders",
  "pin",
  "archive",
  "delete",
  "assignWorkspace",
  "mountFolder",
]);

const sessionScopedMethods = new Set<SessionsMethod>([
  "open",
  "resume",
  "rename",
  "copyId",
  "pin",
  "archive",
  "delete",
  "assignWorkspace",
]);

/** Validate a message posted from the sessions sidebar webview against the active generation. */
export function readSessionsRequest(
  value: unknown,
  generation: string,
): SessionsRequest | undefined {
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const record = value as Record<string, unknown>;
  if (record.version !== 1 || record.generation !== generation) return undefined;
  if (typeof record.method !== "string" || !allowedMethods.has(record.method as SessionsMethod)) {
    return undefined;
  }
  const method = record.method as SessionsMethod;
  if (sessionScopedMethods.has(method)) {
    if (
      typeof record.sessionId !== "string" || record.sessionId.length === 0 ||
      record.sessionId.length > 128
    ) {
      return undefined;
    }
    return { version: 1, generation, method, sessionId: record.sessionId };
  }
  if (record.sessionId !== undefined) return undefined;
  return { version: 1, generation, method };
}
