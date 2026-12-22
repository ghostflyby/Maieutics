import {
  isSessionsScopeId,
  type SessionsGroupBySetting,
  type SessionsSortBy,
  type SessionsStatus,
} from "./sessionsProtocol.ts";

export interface SessionViewPreferences {
  scope: string;
  status: SessionsStatus;
  groupBy: SessionsGroupBySetting;
  sortBy: SessionsSortBy;
}

export interface SessionPreferenceDefaults {
  scope?: unknown;
  status?: unknown;
  groupBy?: unknown;
  sortBy?: unknown;
}

export interface SessionPreferenceStored {
  scope?: unknown;
  status?: unknown;
  groupBy?: unknown;
  sortBy?: unknown;
}

export interface SessionPreferenceLegacy {
  currentOnly?: boolean;
  includeArchived?: boolean;
}

const groupBySettings = new Set<SessionsGroupBySetting>([
  "auto",
  "time",
  "workspace",
  "none",
]);
const sortBySettings = new Set<SessionsSortBy>(["lastActivity", "createdAt"]);

function isGroupBySetting(value: unknown): value is SessionsGroupBySetting {
  return typeof value === "string" && groupBySettings.has(value as SessionsGroupBySetting);
}

function isSortBy(value: unknown): value is SessionsSortBy {
  return typeof value === "string" && sortBySettings.has(value as SessionsSortBy);
}

function isStatus(value: unknown): value is SessionsStatus {
  return value === "active" || value === "archived" || value === "all";
}

/** Resolves explicit workspace choices ahead of legacy state and VS Code defaults. */
export function resolveSessionPreferences(
  defaults: SessionPreferenceDefaults,
  stored: SessionPreferenceStored,
  legacy: SessionPreferenceLegacy = {},
): SessionViewPreferences {
  const scope = isSessionsScopeId(stored.scope)
    ? stored.scope
    : legacy.currentOnly !== undefined
    ? (legacy.currentOnly ? "current" : "all")
    : isSessionsScopeId(defaults.scope)
    ? defaults.scope
    : "current";
  const status: SessionsStatus = isStatus(stored.status)
    ? stored.status
    : legacy.includeArchived !== undefined
    ? (legacy.includeArchived ? "all" : "active")
    : isStatus(defaults.status)
    ? defaults.status
    : "active";
  const groupBy = isGroupBySetting(stored.groupBy)
    ? stored.groupBy
    : isGroupBySetting(defaults.groupBy)
    ? defaults.groupBy
    : "auto";
  const sortBy = isSortBy(stored.sortBy)
    ? stored.sortBy
    : isSortBy(defaults.sortBy)
    ? defaults.sortBy
    : "lastActivity";
  return { scope, status, groupBy, sortBy };
}
