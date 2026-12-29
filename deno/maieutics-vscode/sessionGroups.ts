/**
 * Pure grouping and naming rules for the sessions tree (and any other session
 * picker). No VSCode imports: the tree provider fetches data and renders; this
 * module decides what the hierarchy looks like.
 *
 * Display-name fallback chain: title → preview (one line, truncated) → id
 * prefix. Scope and status narrow every candidate before grouping; pinned
 * matches lead once, then the selected grouping orders the remaining rows.
 */

import type {
  SessionsGroupBy,
  SessionsGroupBySetting,
  SessionsGroupKind,
  SessionsSortBy,
  SessionsStatus,
} from "./sessionsProtocol.ts";

/** The subset of the wire's StoredSession the grouping needs. */
export interface SessionLike {
  id: string;
  turns: number;
  createdAt?: string;
  lastActivityAt: string;
  title?: string;
  preview?: string;
  workspaceRoot?: string;
  /** Optional editor workspace identity recorded when the session was created. */
  workspaceId?: string;
  /** Display label recorded with the editor workspace identity. */
  workspaceLabel?: string;
  /** The session this one forked from; absent for root sessions. */
  parentSessionId?: string;
  /** How many of the parent's turns the fork keeps; absent for roots. */
  forkPointSeq?: number;
  /** The user archived this session; it stays resumable. */
  archived?: boolean;
  /** The user pinned this session to the top of the session list. */
  pinned?: boolean;
}

/** One collapsible session group with a stable key across refreshes and filters. */
export interface SessionGroup {
  key: string;
  kind: SessionsGroupKind;
  label: string;
  description?: string;
  current: boolean;
  defaultExpanded: boolean;
  sessions: SessionLike[];
}

/** Display labels for groups without an explicit editor workspace label. */
export interface SessionGroupLabels {
  unassigned?: string;
  workspace?: string;
  pinned?: string;
  today?: string;
  yesterday?: string;
  previous7?: string;
  older?: string;
}

export type SessionTimeBucket = "today" | "yesterday" | "previous7" | "older";

export interface SessionGroupOptions {
  scope: string;
  status: SessionsStatus;
  currentWorkspaceId?: string;
  currentWorkspaceLabel?: string;
  activeSessionId?: string;
  groupBy: SessionsGroupBy;
  sortBy: SessionsSortBy;
  now?: Date | number;
  labels?: SessionGroupLabels;
}

export interface ActiveSessionMetadata {
  id: string;
  turns: number;
  title?: string;
  workspaceId?: string;
  workspaceLabel?: string;
  archived?: boolean;
  pinned?: boolean;
}

/** The displayed name of a session: title, else preview, else id prefix.
 * Newlines in stored titles (the wire keeps them verbatim) collapse to spaces
 * so tree and quick-pick labels stay single-line. */
export function sessionLabel(session: SessionLike, previewLimit = 60): string {
  const raw = session.title || session.preview;
  if (!raw) return session.id.slice(0, 12);
  const oneLine = raw.replace(/\s+/g, " ").trim();
  if (oneLine.length === 0) return session.id.slice(0, 12);
  return oneLine.length <= previewLimit ? oneLine : `${oneLine.slice(0, previewLimit)}…`;
}

/** The tree label for a workspace group: the root's basename, or the whole
 * root when it has no usable basename. */
export function workspaceGroupLabel(root: string): string {
  const normalized = root.replace(/[\\/]+$/, "");
  const base = normalized.split(/[\\/]/).pop() ?? "";
  return base.length > 0 ? base : root;
}

/** Normalizes a root for comparison: trailing separators dropped, and case
 * folded when the platform filesystem is case-insensitive. */
function normalizeRoot(root: string, caseInsensitive: boolean): string {
  const trimmed = root.replace(/[\\/]+$/, "");
  return caseInsensitive ? trimmed.toLowerCase() : trimmed;
}

/** Whether a session's stamped root matches the current workspace root. A
 * session without a root never matches. */
export function matchesWorkspace(
  sessionRoot: string | undefined,
  currentRoot: string,
  caseInsensitive: boolean,
): boolean {
  if (sessionRoot === undefined) return false;
  return normalizeRoot(sessionRoot, caseInsensitive) ===
    normalizeRoot(currentRoot, caseInsensitive);
}

/** Whether a session's editor workspace identity matches the current workspace. */
export function matchesWorkspaceIdentity(
  sessionWorkspaceId: string | undefined,
  currentWorkspaceId: string | undefined,
): boolean {
  return sessionWorkspaceId !== undefined && currentWorkspaceId !== undefined &&
    sessionWorkspaceId === currentWorkspaceId;
}

const PinnedGroupKey = "pinned";
const AllGroupKey = "all";
const UnassignedGroupKey = "workspace:__unassigned__";

function sessionWorkspaceId(session: SessionLike): string | undefined {
  const id = session.workspaceId?.trim();
  return id ? id : undefined;
}

function sessionTimestamp(session: SessionLike, sortBy: SessionsSortBy): string {
  return sortBy === "createdAt"
    ? session.createdAt ?? session.lastActivityAt
    : session.lastActivityAt;
}

function sortTimestamp(session: SessionLike, sortBy: SessionsSortBy): number {
  const parsed = Date.parse(sessionTimestamp(session, sortBy));
  return Number.isFinite(parsed) ? parsed : 0;
}

function compareSessions(
  a: SessionLike,
  b: SessionLike,
  sortBy: SessionsSortBy,
): number {
  const delta = sortTimestamp(b, sortBy) - sortTimestamp(a, sortBy);
  if (delta !== 0) return delta;
  return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

/** Orders sessions newest first for the selected timestamp, with id as a stable tiebreak. */
export function sortSessions(
  sessions: readonly SessionLike[],
  sortBy: SessionsSortBy,
): SessionLike[] {
  return [...sessions].sort((a, b) => compareSessions(a, b, sortBy));
}

export function matchesSessionStatus(session: SessionLike, status: SessionsStatus): boolean {
  if (status === "active") return session.archived !== true;
  if (status === "archived") return session.archived === true;
  return true;
}

/** Applies the live foreground session metadata over its cached stored row. */
export function mergeActiveSession(
  row: SessionLike,
  active: ActiveSessionMetadata,
): SessionLike {
  return {
    ...row,
    turns: active.turns,
    title: active.title ?? row.title,
    workspaceId: active.workspaceId ?? row.workspaceId,
    workspaceLabel: active.workspaceLabel ?? row.workspaceLabel,
    archived: active.archived ?? row.archived,
    pinned: active.pinned ?? row.pinned,
  };
}

export function workspaceScopeId(workspaceId: string): string {
  return `workspace:${workspaceId}`;
}

/** Whether one session belongs to the selected scope, including the active row. */
export function matchesSessionScope(
  session: SessionLike,
  scopeId: string,
  currentWorkspaceId?: string,
): boolean {
  if (scopeId === "all") return true;
  if (scopeId === "current") {
    return matchesWorkspaceIdentity(sessionWorkspaceId(session), currentWorkspaceId);
  }
  if (scopeId === "unassigned") return sessionWorkspaceId(session) === undefined;
  if (!scopeId.startsWith("workspace:")) return false;
  return sessionWorkspaceId(session) === scopeId.slice("workspace:".length);
}

export function filterSessions(
  sessions: readonly SessionLike[],
  options: {
    scope: string;
    status: SessionsStatus;
    currentWorkspaceId?: string;
  },
): SessionLike[] {
  return sessions.filter((session) =>
    matchesSessionScope(session, options.scope, options.currentWorkspaceId) &&
    matchesSessionStatus(session, options.status)
  );
}

/**
 * Orders one group's sessions with lineage adjacency: every session is followed
 * immediately by its fork descendants, depth first. A child whose parent is not
 * in this set is promoted to a root and ordered by the same comparator.
 */
export function orderWithLineage(
  sessions: SessionLike[],
  sortBy: SessionsSortBy = "lastActivity",
): SessionLike[] {
  const byId = new Map(sessions.map((session) => [session.id, session]));
  const children = new Map<string, SessionLike[]>();
  for (const session of sessions) {
    const parent = session.parentSessionId;
    if (parent === undefined || !byId.has(parent)) continue;
    const siblings = children.get(parent) ?? [];
    siblings.push(session);
    children.set(parent, siblings);
  }

  for (const siblings of children.values()) {
    siblings.sort((a, b) => compareSessions(a, b, sortBy));
  }

  const ordered: SessionLike[] = [];
  const visited = new Set<string>();
  const visit = (session: SessionLike): void => {
    if (visited.has(session.id)) return;
    visited.add(session.id);
    ordered.push(session);
    for (const child of children.get(session.id) ?? []) visit(child);
  };

  const orderedRoots = sortSessions(sessions, sortBy);
  for (const session of orderedRoots) {
    if (session.parentSessionId === undefined || !byId.has(session.parentSessionId)) {
      visit(session);
    }
  }
  for (const session of orderedRoots) visit(session);
  return ordered;
}

/** Computes visible fork depth for each session inside one group; promoted orphans have depth 0. */
export function lineageDepths(sessions: readonly SessionLike[]): Map<string, number> {
  const byId = new Map(sessions.map((session) => [session.id, session]));
  const depths = new Map<string, number>();
  const compute = (id: string, visiting: Set<string>): number => {
    const cached = depths.get(id);
    if (cached !== undefined) return cached;
    const session = byId.get(id);
    const parent = session?.parentSessionId;
    if (parent === undefined || !byId.has(parent) || visiting.has(parent)) {
      depths.set(id, 0);
      return 0;
    }
    visiting.add(id);
    const depth = compute(parent, visiting) + 1;
    visiting.delete(id);
    depths.set(id, depth);
    return depth;
  };
  for (const session of sessions) compute(session.id, new Set());
  return depths;
}

function localDayStart(now: Date, daysBack: number): number {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() - daysBack).getTime();
}

/** Local calendar bucket for the session time grouping, with disjoint ranges. */
export function sessionTimeBucket(
  timestamp: string | undefined,
  now: Date | number = Date.now(),
): SessionTimeBucket {
  const instant = Date.parse(timestamp ?? "");
  const date = now instanceof Date ? now : new Date(now);
  if (!Number.isFinite(instant)) return "older";
  if (instant >= localDayStart(date, 0)) return "today";
  if (instant >= localDayStart(date, 1)) return "yesterday";
  if (instant >= localDayStart(date, 8)) return "previous7";
  return "older";
}

export interface SessionScopeOption {
  id: string;
  label: string;
  description?: string;
  current?: boolean;
}

export interface SessionScopeLabels {
  current?: string;
  all?: string;
  unassigned?: string;
  workspace?: string;
}

/** Whether a workspace identity is a SHA-256 digest rather than a readable URI. */
export function isDigestWorkspaceId(workspaceId: string): boolean {
  return workspaceId.startsWith("workspace-sha256:") ||
    workspaceId.startsWith("workspace-set-sha256:");
}

/** Readable identifier for a workspace scope beside its recorded display label. */
export function workspaceScopeDescription(workspaceId: string): string {
  const match = /^([a-zA-Z][a-zA-Z0-9+.-]*):\/\/([^/]*)(\/.*)?$/.exec(workspaceId);
  if (!match) return workspaceId;
  const scheme = match[1].toLowerCase();
  const authority = match[2];
  const path = match[3] ?? "";
  if (scheme === "file") {
    if (authority.length > 0) return `//${authority}${path}`;
    return path || workspaceId;
  }
  const readable = `${scheme}://${authority}${path}`;
  return readable || workspaceId;
}

/** Fallback label when a selected workspace no longer has a loaded session. */
export function workspaceScopeLabel(workspaceId: string): string {
  const description = workspaceScopeDescription(workspaceId).replace(/[\\/]+$/, "");
  const base = description.split(/[\\/]/).pop();
  return base ? base : workspaceId;
}

/** Scope choices derived from stored and active candidates without changing ownership. */
export function buildScopeOptions(
  sessions: readonly SessionLike[],
  currentWorkspaceId: string | undefined,
  labels: SessionScopeLabels = {},
): SessionScopeOption[] {
  const options: SessionScopeOption[] = [];
  if (currentWorkspaceId !== undefined) {
    options.push({
      id: "current",
      label: labels.current ?? "Current workspace",
      description: workspaceScopeDescription(currentWorkspaceId),
      current: true,
    });
  }
  options.push({ id: "all", label: labels.all ?? "All workspaces" });
  const named = new Map<string, string>();
  for (const session of sessions) {
    const id = sessionWorkspaceId(session);
    if (id === undefined || id === currentWorkspaceId) continue;
    const label = session.workspaceLabel?.trim() || labels.workspace || "Workspace";
    if (!named.has(id)) named.set(id, label);
  }
  const sortedNamed = [...named.entries()].sort((a, b) =>
    a[1].localeCompare(b[1]) || (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0)
  );
  for (const [id, label] of sortedNamed) {
    options.push({
      id: workspaceScopeId(id),
      label,
      description: workspaceScopeDescription(id),
    });
  }
  options.push({ id: "unassigned", label: labels.unassigned ?? "Unassigned" });
  return options;
}

/** Resolves automatic grouping from scope, capability, and visible non-pinned sessions. */
export function resolveGroupBy(
  setting: SessionsGroupBySetting,
  scope: string,
  workspaceOwnershipSupported: boolean,
  sessions: readonly SessionLike[] = [],
  options: {
    status?: SessionsStatus;
    currentWorkspaceId?: string;
  } = {},
): SessionsGroupBy {
  if (setting !== "auto") return setting;
  if (scope !== "all" || !workspaceOwnershipSupported) return "time";
  const visible = filterSessions(sessions, {
    scope,
    status: options.status ?? "all",
    currentWorkspaceId: options.currentWorkspaceId,
  });
  const remaining = visible.filter((session) => session.pinned !== true);
  if (
    remaining.length > 0 &&
    !remaining.some((session) => sessionWorkspaceId(session) !== undefined)
  ) {
    return "time";
  }
  return "workspace";
}

/** Computes the collapsed group keys for the current snapshot and search query.
 * Explicit user collapses persist across query changes; default-collapsed groups expand while searching. */
export function computeCollapsedGroups(
  groups: readonly { key: string; defaultExpanded: boolean }[],
  explicitCollapsed: ReadonlySet<string>,
  explicitExpanded: ReadonlySet<string>,
  filter: string,
): Set<string> {
  const searching = filter.trim().length > 0;
  const collapsed = new Set<string>();
  for (const group of groups) {
    if (explicitCollapsed.has(group.key)) collapsed.add(group.key);
    else if (!searching && !explicitExpanded.has(group.key) && !group.defaultExpanded) {
      collapsed.add(group.key);
    }
  }
  return collapsed;
}

/** Groups filtered sessions with pinned matches first, then the selected grouping. */
export function groupSessions(
  sessions: readonly SessionLike[],
  options: SessionGroupOptions,
): SessionGroup[] {
  const labels = options.labels ?? {};
  const filtered = filterSessions(sessions, {
    scope: options.scope,
    status: options.status,
    currentWorkspaceId: options.currentWorkspaceId,
  });
  const pinned = filtered.filter((session) => session.pinned === true);
  const remaining = filtered.filter((session) => session.pinned !== true);
  const groups: SessionGroup[] = [];
  if (pinned.length > 0) {
    groups.push({
      key: PinnedGroupKey,
      kind: "pinned",
      label: labels.pinned ?? "Pinned",
      current: false,
      defaultExpanded: true,
      sessions: orderWithLineage(pinned, options.sortBy),
    });
  }
  if (options.groupBy === "none") {
    if (remaining.length > 0) {
      groups.push({
        key: AllGroupKey,
        kind: "all",
        label: "",
        current: false,
        defaultExpanded: true,
        sessions: orderWithLineage(remaining, options.sortBy),
      });
    }
    return groups;
  }
  if (options.groupBy === "workspace") {
    const grouped = new Map<string | undefined, SessionLike[]>();
    for (const session of remaining) {
      const workspaceId = sessionWorkspaceId(session);
      const members = grouped.get(workspaceId) ?? [];
      members.push(session);
      grouped.set(workspaceId, members);
    }
    const currentLabel = options.currentWorkspaceLabel?.trim();
    const entries = [...grouped.entries()].map(([workspaceId, members]) => {
      const current = matchesWorkspaceIdentity(workspaceId, options.currentWorkspaceId);
      const recordedLabel = members.find((session) => session.workspaceLabel?.trim())
        ?.workspaceLabel?.trim();
      const label = workspaceId === undefined
        ? labels.unassigned ?? "Unassigned"
        : (current && currentLabel) || recordedLabel ||
          (!isDigestWorkspaceId(workspaceId) ? workspaceScopeLabel(workspaceId) : undefined) ||
          labels.workspace || "Workspace";
      const latest = members.reduce(
        (max, session) => Math.max(max, sortTimestamp(session, options.sortBy)),
        0,
      );
      const containsActive = options.activeSessionId !== undefined &&
        members.some((session) => session.id === options.activeSessionId);
      return { workspaceId, label, current, latest, containsActive, members };
    });
    entries.sort((a, b) => {
      if (a.current !== b.current) return a.current ? -1 : 1;
      if ((a.workspaceId === undefined) !== (b.workspaceId === undefined)) {
        return a.workspaceId === undefined ? 1 : -1;
      }
      if (a.latest !== b.latest) return b.latest - a.latest;
      const labelOrder = a.label.localeCompare(b.label);
      if (labelOrder !== 0) return labelOrder;
      const idA = a.workspaceId ?? "";
      const idB = b.workspaceId ?? "";
      return idA < idB ? -1 : idA > idB ? 1 : 0;
    });
    const labelCounts = new Map<string, number>();
    for (const entry of entries) {
      if (entry.workspaceId === undefined) continue;
      labelCounts.set(entry.label, (labelCounts.get(entry.label) ?? 0) + 1);
    }
    for (const [index, entry] of entries.entries()) {
      const description = entry.workspaceId !== undefined &&
          (labelCounts.get(entry.label) ?? 0) > 1 &&
          !isDigestWorkspaceId(entry.workspaceId)
        ? workspaceScopeDescription(entry.workspaceId)
        : undefined;
      groups.push({
        key: entry.workspaceId === undefined
          ? UnassignedGroupKey
          : workspaceScopeId(entry.workspaceId),
        kind: entry.workspaceId === undefined ? "unassigned" : "workspace",
        label: entry.label,
        ...(description !== undefined ? { description } : {}),
        current: entry.current,
        defaultExpanded: entry.current || index === 0 || entry.containsActive ||
          entries.length <= 3,
        sessions: orderWithLineage(entry.members, options.sortBy),
      });
    }
    return groups;
  }
  const buckets: SessionLike[][] = [[], [], [], []];
  const bucketIndex: Record<SessionTimeBucket, number> = {
    today: 0,
    yesterday: 1,
    previous7: 2,
    older: 3,
  };
  for (const session of remaining) {
    const timestamp = sessionTimestamp(session, options.sortBy);
    buckets[bucketIndex[sessionTimeBucket(timestamp, options.now)]].push(session);
  }
  const definitions: readonly (readonly [SessionTimeBucket, string])[] = [
    ["today", labels.today ?? "Today"],
    ["yesterday", labels.yesterday ?? "Yesterday"],
    ["previous7", labels.previous7 ?? "Previous 7 days"],
    ["older", labels.older ?? "Older"],
  ];
  let first = true;
  for (const [index, [bucket, label]] of definitions.entries()) {
    const members = buckets[index];
    if (members.length === 0) continue;
    const containsActive = options.activeSessionId !== undefined &&
      members.some((session) => session.id === options.activeSessionId);
    groups.push({
      key: `time:${bucket}`,
      kind: "time",
      label,
      current: false,
      defaultExpanded: bucket !== "older" || first || containsActive,
      sessions: orderWithLineage(members, options.sortBy),
    });
    first = false;
  }
  return groups;
}
