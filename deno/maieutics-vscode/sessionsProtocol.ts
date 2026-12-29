export type SessionsScopeId = string;

export interface SessionsScopeOption {
  id: SessionsScopeId;
  label: string;
  description?: string;
  current?: boolean;
}

export type SessionsStatus = "active" | "archived" | "all";

export type SessionsGroupBy = "time" | "workspace" | "none";

export type SessionsGroupBySetting = SessionsGroupBy | "auto";

export type SessionsGroupKind = "pinned" | "workspace" | "unassigned" | "time" | "all";

export type SessionsSortBy = "lastActivity" | "createdAt";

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
  parentSessionId?: string;
  sortKey?: string;
  searchTitle?: string;
}

export interface SessionsSnapshotGroup {
  key: string;
  kind?: SessionsGroupKind;
  label: string;
  description?: string;
  tooltip: string;
  current: boolean;
  defaultExpanded: boolean;
  items: SessionsSnapshotItem[];
}

export interface SessionsSnapshot {
  workspaceRoot?: string;
  workspaceId?: string;
  workspaceLabel?: string;
  workspaceOwnershipSupported: boolean;
  scope: SessionsScopeId;
  scopeOptions: SessionsScopeOption[];
  status: SessionsStatus;
  groupBy: SessionsGroupBy;
  groupBySetting?: SessionsGroupBySetting;
  autoGroupBy?: SessionsGroupBy;
  sortBy: SessionsSortBy;
  creationTimeAvailable: boolean;
  totalCount: number;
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
  | "setScope"
  | "setStatus"
  | "setGroupBy"
  | "setSortBy"
  | "clearFilters"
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
  scope?: SessionsScopeId;
  status?: SessionsStatus;
  groupBy?: SessionsGroupBySetting;
  sortBy?: SessionsSortBy;
}

const allowedMethods = new Set<SessionsMethod>([
  "ready",
  "new",
  "open",
  "resume",
  "rename",
  "copyId",
  "setScope",
  "setStatus",
  "setGroupBy",
  "setSortBy",
  "clearFilters",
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

const statuses = new Set<SessionsStatus>(["active", "archived", "all"]);
const groupBySettings = new Set<SessionsGroupBySetting>(["auto", "time", "workspace", "none"]);
const sortBySettings = new Set<SessionsSortBy>(["lastActivity", "createdAt"]);

export function isSessionsStatus(value: unknown): value is SessionsStatus {
  return typeof value === "string" && statuses.has(value as SessionsStatus);
}

export function isSessionsGroupBySetting(value: unknown): value is SessionsGroupBySetting {
  return typeof value === "string" && groupBySettings.has(value as SessionsGroupBySetting);
}

export function isSessionsSortBy(value: unknown): value is SessionsSortBy {
  return typeof value === "string" && sortBySettings.has(value as SessionsSortBy);
}

export function isSessionsScopeId(value: unknown): value is SessionsScopeId {
  if (
    typeof value !== "string" || value.length === 0 ||
    value.length > 2048 + "workspace:".length
  ) return false;
  if (value === "current" || value === "all" || value === "unassigned") return true;
  return value.startsWith("workspace:") && value.length > "workspace:".length;
}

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
  if (method === "setScope") {
    if (
      !isSessionsScopeId(record.scope) || record.status !== undefined ||
      record.groupBy !== undefined || record.sortBy !== undefined
    ) return undefined;
    return { version: 1, generation, method, scope: record.scope };
  }
  if (method === "setStatus") {
    if (
      !isSessionsStatus(record.status) || record.scope !== undefined ||
      record.groupBy !== undefined || record.sortBy !== undefined
    ) return undefined;
    return { version: 1, generation, method, status: record.status };
  }
  if (method === "setGroupBy") {
    if (
      !isSessionsGroupBySetting(record.groupBy) || record.scope !== undefined ||
      record.status !== undefined || record.sortBy !== undefined
    ) return undefined;
    return { version: 1, generation, method, groupBy: record.groupBy };
  }
  if (method === "setSortBy") {
    if (
      !isSessionsSortBy(record.sortBy) || record.scope !== undefined ||
      record.status !== undefined || record.groupBy !== undefined
    ) return undefined;
    return { version: 1, generation, method, sortBy: record.sortBy };
  }
  if (
    record.scope !== undefined || record.status !== undefined ||
    record.groupBy !== undefined || record.sortBy !== undefined
  ) return undefined;
  return { version: 1, generation, method };
}
