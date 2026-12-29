import {
  isSessionsGroupBySetting,
  isSessionsScopeId,
  isSessionsSortBy,
  isSessionsStatus,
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
  const status: SessionsStatus = isSessionsStatus(stored.status)
    ? stored.status
    : legacy.includeArchived !== undefined
    ? (legacy.includeArchived ? "all" : "active")
    : isSessionsStatus(defaults.status)
    ? defaults.status
    : "active";
  const groupBy = isSessionsGroupBySetting(stored.groupBy)
    ? stored.groupBy
    : isSessionsGroupBySetting(defaults.groupBy)
    ? defaults.groupBy
    : "auto";
  const sortBy = isSessionsSortBy(stored.sortBy)
    ? stored.sortBy
    : isSessionsSortBy(defaults.sortBy)
    ? defaults.sortBy
    : "lastActivity";
  return { scope, status, groupBy, sortBy };
}
