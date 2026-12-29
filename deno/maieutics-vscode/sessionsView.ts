/**
 * WebviewView provider for the VS Code Sessions sidebar.
 * Reuses the pure `sessionGroups` workspace/lineage grouping logic on the
 * extension host and renders through the shared `SessionExplorer` Vue SFC.
 */

import { randomUUID } from "node:crypto";
import * as vscode from "vscode";
import type { FrontendClient } from "./client.ts";
import type { StoredSession } from "../maieutics-frontend/frontendProtocol.ts";
import type { SessionSynchronizer } from "./sessionSync.ts";
import { escapeHtml } from "./conversationChrome.ts";
import {
  buildScopeOptions,
  groupSessions,
  isDigestWorkspaceId,
  mergeActiveSession,
  resolveGroupBy,
  type SessionGroupLabels,
  sessionLabel,
  type SessionLike,
  workspaceScopeDescription,
  workspaceScopeLabel,
} from "./sessionGroups.ts";
import messages from "./locales/en.json" with { type: "json" };
import {
  readSessionsRequest,
  type SessionsGroupBy,
  type SessionsGroupBySetting,
  type SessionsRequest,
  type SessionsScopeOption,
  type SessionsSnapshot,
  type SessionsSnapshotGroup,
  type SessionsSnapshotItem,
  type SessionsSortBy,
  type SessionsStatus,
  type SessionsViewEvent,
} from "./sessionsProtocol.ts";

/** Window-local facts the grouping needs; the extension owns the values. */
export interface SidebarEnvironment {
  /** The current workspace root (undefined when no real folder is open). */
  workspaceRoot?: string;
  /** The current editor workspace identity, absent for empty windows. */
  workspaceId?: string;
  /** The current editor workspace display label. */
  workspaceLabel?: string;
  /** Whether the connected kernel supports editor workspace ownership. */
  workspaceOwnershipSupported: boolean;
  /** Whether local paths compare case-insensitively (Windows/macOS). */
  caseInsensitive: boolean;
  /** Selected scope id, defaulted before it reaches the provider. */
  scope: string;
  /** Selected status filter. */
  status: SessionsStatus;
  /** Explicit grouping or automatic grouping derived from scope. */
  groupBy: SessionsGroupBySetting;
  /** Selected sort key. */
  sortBy: SessionsSortBy;
}

function resolvedScope(env: SidebarEnvironment): string {
  if (env.workspaceId === undefined || !env.workspaceOwnershipSupported) return "all";
  if (env.scope === "current" || env.scope === "unassigned") return env.scope;
  if (env.scope.startsWith("workspace:") && env.scope.length > "workspace:".length) {
    return env.scope.slice("workspace:".length) === env.workspaceId ? "current" : env.scope;
  }
  return "all";
}

function resolvedGroupBy(
  env: SidebarEnvironment,
  scope: string,
  rows: readonly SessionLike[] = [],
): SessionsGroupBy {
  return resolveGroupBy(env.groupBy, scope, env.workspaceOwnershipSupported, rows, {
    status: env.status,
    currentWorkspaceId: env.workspaceId,
  });
}

function resolvedAutoGroupBy(
  env: SidebarEnvironment,
  scope: string,
  rows: readonly SessionLike[] = [],
): SessionsGroupBy {
  return resolveGroupBy("auto", scope, env.workspaceOwnershipSupported, rows, {
    status: env.status,
    currentWorkspaceId: env.workspaceId,
  });
}

export class MaieuticsSessionsViewProvider implements vscode.WebviewViewProvider {
  private view?: vscode.WebviewView;
  private generation = "";
  private listeners: vscode.Disposable[] = [];
  private refreshOwner?: AbortController;
  private refreshSequence = 0;
  private lastRows: readonly SessionLike[] = [];
  private activeFallbackTimestamp?: { id: string; iso: string };
  private lastSnapshot: SessionsSnapshot = {
    workspaceOwnershipSupported: true,
    scope: "all",
    scopeOptions: [],
    status: "active",
    groupBy: "time",
    groupBySetting: "auto",
    autoGroupBy: "time",
    sortBy: "lastActivity",
    creationTimeAvailable: true,
    totalCount: 0,
    loading: true,
    groups: [],
  };

  constructor(
    private readonly root: vscode.Uri,
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly environment: () => SidebarEnvironment,
    private readonly activity?: { isBusy(sessionId: string): boolean },
    private readonly sessionSync?: SessionSynchronizer,
  ) {}

  currentGroupBy(): SessionsGroupBy {
    const env = this.environment();
    return resolvedGroupBy(env, resolvedScope(env), this.lastRows);
  }

  creationTimeAvailable(): boolean {
    return this.lastSnapshot.creationTimeAvailable;
  }

  resolveWebviewView(webviewView: vscode.WebviewView): void {
    this.detach();
    this.view = webviewView;
    this.generation = randomUUID();
    const generation = this.generation;
    const webview = webviewView.webview;
    webview.options = {
      enableScripts: true,
      localResourceRoots: [vscode.Uri.joinPath(this.root, "dist", "webview")],
    };
    this.listeners.push(
      webview.onDidReceiveMessage((value) => {
        const request = readSessionsRequest(value, generation);
        if (request) this.dispatch(request);
      }),
      webviewView.onDidChangeVisibility(() => {
        if (webviewView.visible) this.refresh();
        else this.cancelRefresh();
      }),
      webviewView.onDidDispose(() => {
        if (this.view === webviewView) this.detach();
      }),
    );
    webview.html = this.documentHtml(webview, generation);
  }

  refresh(): void {
    void this.startRefresh();
  }

  refreshFromCache(): void {
    const pending = this.sessionSync?.pending(true);
    if (pending) {
      void this.startRefresh(() => pending);
      return;
    }
    const sessions = this.sessionSync?.cached(true);
    if (sessions && !this.sessionSync?.syncing) {
      void this.startRefresh(() => Promise.resolve(sessions));
      return;
    }
    void this.startRefresh();
  }

  private startRefresh(
    loadSessions?: () => Promise<readonly StoredSession[]>,
  ): Promise<void> | undefined {
    const view = this.view;
    if (!view || !view.visible) return undefined;
    this.cancelRefresh();
    const owner = new AbortController();
    this.refreshOwner = owner;
    const sequence = ++this.refreshSequence;
    const generation = this.generation;
    return this.loadSnapshot(
      owner.signal,
      loadSessions ? loadSessions() : this.sessionSync?.sync(true) ??
        Promise.reject(new Error("Session synchronization is not available")),
    ).then((snapshot) => {
      if (
        owner.signal.aborted || sequence !== this.refreshSequence || generation !== this.generation
      ) {
        return;
      }
      this.lastSnapshot = snapshot;
      this.postSnapshot(view, generation, snapshot);
    }).catch((error) => {
      if (
        owner.signal.aborted || sequence !== this.refreshSequence || generation !== this.generation
      ) {
        return;
      }
      const env = this.environment();
      const snapshot = this.emptySnapshot(
        env,
        error instanceof Error ? error.message : String(error),
      );
      this.lastSnapshot = snapshot;
      this.postSnapshot(view, generation, snapshot);
    });
  }

  dispose(): void {
    this.detach();
  }

  private detach(): void {
    this.cancelRefresh();
    for (const listener of this.listeners) listener.dispose();
    this.listeners = [];
    this.view = undefined;
    this.generation = "";
    this.activeFallbackTimestamp = undefined;
  }

  private cancelRefresh(): void {
    this.refreshOwner?.abort();
    this.refreshOwner = undefined;
  }

  private dispatch(request: SessionsRequest): void {
    switch (request.method) {
      case "ready": {
        if (this.view) this.postSnapshot(this.view, request.generation, this.lastSnapshot);
        this.refresh();
        break;
      }
      case "new":
        this.runCommand("maieutics.newSession");
        break;
      case "open":
        if (request.sessionId) {
          this.runCommand("maieutics.openSessionConversation", request.sessionId);
        }
        break;
      case "resume":
        if (request.sessionId) {
          this.runCommand("maieutics.resumeSessionFromTree", request.sessionId);
        }
        break;
      case "rename":
        if (request.sessionId) {
          this.runCommand("maieutics.renameSession", request.sessionId);
        }
        break;
      case "copyId":
        if (request.sessionId) {
          this.runCommand("maieutics.copySessionId", request.sessionId);
        }
        break;
      case "pin":
        if (request.sessionId) {
          this.runCommand("maieutics.pinSession", request.sessionId);
        }
        break;
      case "archive":
        if (request.sessionId) {
          this.runCommand("maieutics.archiveSession", request.sessionId);
        }
        break;
      case "delete":
        if (request.sessionId) {
          this.runCommand("maieutics.deleteSession", request.sessionId);
        }
        break;
      case "assignWorkspace":
        if (request.sessionId) {
          this.runCommand("maieutics.assignSessionWorkspace", request.sessionId);
        }
        break;
      case "setScope":
        if (request.scope) {
          this.runCommand("maieutics.setSessionScope", request.scope);
        }
        break;
      case "setStatus":
        if (request.status) {
          this.runCommand("maieutics.setSessionStatus", request.status);
        }
        break;
      case "setGroupBy":
        if (request.groupBy) {
          this.runCommand("maieutics.setSessionGroupBy", request.groupBy);
        }
        break;
      case "setSortBy":
        if (request.sortBy) {
          this.runCommand("maieutics.setSessionSortBy", request.sortBy);
        }
        break;
      case "clearFilters":
        this.runCommand("maieutics.clearSessionFilters");
        break;
      case "refresh":
        this.refresh();
        break;
      case "openTasks":
        this.runCommand("maieutics.listTasks");
        break;
      case "openPlugins":
        this.runCommand("maieutics.listPlugins");
        break;
      case "openProviders":
        this.runCommand("maieutics.manageProviders");
        break;
      case "mountFolder":
        this.runCommand("maieutics.mountSessionsFolder");
        break;
    }
  }

  private runCommand(command: string, ...args: unknown[]): void {
    void Promise.resolve(vscode.commands.executeCommand(command, ...args)).catch((error) => {
      const detail = error instanceof Error ? error.message : String(error);
      void Promise.resolve(
        vscode.window.showErrorMessage(`Maieutics: ${detail}`),
      ).catch(() => {});
      this.refresh();
    });
  }

  private groupLabels(): SessionGroupLabels {
    return {
      unassigned: vscode.l10n.t(messages.workspaceUnassigned),
      workspace: vscode.l10n.t(messages.workspaceFallbackLabel),
      pinned: vscode.l10n.t(messages.sidebarPinned),
      today: vscode.l10n.t(messages.sidebarToday),
      yesterday: vscode.l10n.t(messages.sidebarYesterday),
      previous7: vscode.l10n.t(messages.sidebarPreviousSevenDays),
      older: vscode.l10n.t(messages.sidebarOlder),
    };
  }

  private scopeOptions(
    rows: readonly SessionLike[],
    env: SidebarEnvironment,
    scope: string,
  ): SessionsScopeOption[] {
    if (env.workspaceId === undefined || !env.workspaceOwnershipSupported) return [];
    const options = buildScopeOptions(rows, env.workspaceId, {
      current: vscode.l10n.t(messages.sidebarCurrentWorkspace),
      all: vscode.l10n.t(messages.sidebarAllWorkspaces),
      unassigned: vscode.l10n.t(messages.workspaceUnassigned),
      workspace: vscode.l10n.t(messages.workspaceFallbackLabel),
    });
    if (scope.startsWith("workspace:") && !options.some((option) => option.id === scope)) {
      const workspaceId = scope.slice("workspace:".length);
      options.splice(Math.max(0, options.length - 1), 0, {
        id: scope,
        label: workspaceScopeLabel(workspaceId),
        description: workspaceScopeDescription(workspaceId),
      });
    }
    return options;
  }

  private snapshotEnvironment(
    env: SidebarEnvironment,
    rows: readonly SessionLike[] = [],
  ): Omit<SessionsSnapshot, "loading" | "error" | "groups"> {
    const scope = resolvedScope(env);
    return {
      workspaceRoot: env.workspaceRoot,
      workspaceId: env.workspaceId,
      workspaceLabel: env.workspaceLabel,
      workspaceOwnershipSupported: env.workspaceOwnershipSupported,
      scope,
      scopeOptions: this.scopeOptions(rows, env, scope),
      status: env.status,
      groupBy: resolvedGroupBy(env, scope, rows),
      groupBySetting: env.groupBy,
      autoGroupBy: resolvedAutoGroupBy(env, scope, rows),
      sortBy: env.sortBy,
      creationTimeAvailable: rows.some((session) => session.createdAt !== undefined),
      totalCount: rows.length,
    };
  }

  private emptySnapshot(
    env: SidebarEnvironment,
    error?: string,
    loading = false,
  ): SessionsSnapshot {
    return {
      ...this.snapshotEnvironment(env),
      loading,
      ...(error !== undefined ? { error } : {}),
      groups: [],
    };
  }

  private postSnapshot(
    view: vscode.WebviewView,
    generation: string,
    state: SessionsSnapshot,
  ): void {
    const event: SessionsViewEvent = {
      version: 1,
      generation,
      event: "snapshot",
      state,
    };
    void Promise.resolve(view.webview.postMessage(event)).catch(() => {});
  }

  private sessionSubtitle(
    session: SessionLike,
    turns: number,
    isActive: boolean,
    busy: boolean,
  ): string {
    const parts: string[] = [];
    if (isActive) parts.push(vscode.l10n.t(messages.sidebarSessionActive));
    if (session.parentSessionId !== undefined) {
      parts.push(
        vscode.l10n.t(messages.sidebarSessionBranch, (session.forkPointSeq ?? 0) + 1),
      );
    }
    parts.push(vscode.l10n.t(messages.sidebarSessionTurns, turns));
    if (busy) parts.push(vscode.l10n.t(messages.sidebarSessionRunning));
    return parts.join(" · ");
  }

  private async loadSnapshot(
    signal: AbortSignal,
    storedRequest: Promise<readonly StoredSession[]>,
  ): Promise<SessionsSnapshot> {
    const env = this.environment();
    const [clientResult, storedResult] = await Promise.allSettled([
      this.clientOf(),
      storedRequest,
    ]);
    if (signal.aborted) {
      return this.emptySnapshot(env);
    }
    if (clientResult.status === "rejected") {
      const error = clientResult.reason;
      return this.emptySnapshot(
        env,
        error instanceof Error ? error.message : String(error),
      );
    }
    const client = clientResult.value;
    let active: Awaited<ReturnType<FrontendClient["session"]>> | undefined;
    let activeFailure: unknown;
    try {
      active = await client.session(signal);
    } catch (error) {
      activeFailure = error;
    }
    if (signal.aborted) {
      return this.emptySnapshot(env);
    }
    const stored = storedResult.status === "fulfilled" ? storedResult.value : [];
    const failure = storedResult.status === "rejected" ? storedResult.reason : activeFailure;
    const error = failure === undefined
      ? undefined
      : failure instanceof Error
      ? failure.message
      : String(failure);

    const rows: SessionLike[] = [...stored];
    if (active !== undefined) {
      const index = rows.findIndex((session) => session.id === active.id);
      if (index >= 0) {
        rows[index] = mergeActiveSession(rows[index], active);
      } else {
        const seenAt = this.activeFallbackTimestamp?.id === active.id
          ? this.activeFallbackTimestamp.iso
          : new Date().toISOString();
        this.activeFallbackTimestamp = { id: active.id, iso: seenAt };
        rows.push({
          id: active.id,
          turns: active.turns,
          createdAt: seenAt,
          lastActivityAt: seenAt,
          title: active.title,
          workspaceRoot: env.workspaceRoot,
          workspaceId: active.workspaceId,
          workspaceLabel: active.workspaceLabel,
          archived: active.archived,
          pinned: active.pinned,
        });
      }
    }
    this.lastRows = rows;

    const scope = resolvedScope(env);
    const groupBy = resolvedGroupBy(env, scope, rows);
    const effective = groupSessions(rows, {
      scope,
      status: env.status,
      currentWorkspaceId: env.workspaceId,
      currentWorkspaceLabel: env.workspaceLabel,
      activeSessionId: active?.id,
      groupBy,
      sortBy: env.sortBy,
      labels: this.groupLabels(),
    });

    const groups: SessionsSnapshotGroup[] = effective.map((group) => {
      const items: SessionsSnapshotItem[] = [];
      for (const session of group.sessions) {
        const busy = this.activity?.isBusy(session.id) === true;
        const sortKey = env.sortBy === "createdAt"
          ? session.createdAt ?? session.lastActivityAt
          : session.lastActivityAt;
        const lineageFields = {
          parentSessionId: session.parentSessionId,
          sortKey,
        };
        if (active !== undefined && session.id === active.id) {
          const fullTitle = active.title ?? session.title;
          items.push({
            id: session.id,
            title: sessionLabel({ ...session, title: fullTitle }),
            searchTitle: fullTitle ?? "",
            subtitle: this.sessionSubtitle(session, active.turns, true, busy),
            tooltip: active.id,
            active: true,
            busy,
            branch: session.parentSessionId !== undefined,
            stored: false,
            pinned: session.pinned,
            archived: session.archived,
            workspaceRoot: env.workspaceRoot,
            workspaceId: session.workspaceId,
            workspaceLabel: session.workspaceLabel,
            ...lineageFields,
          });
          continue;
        }
        items.push({
          id: session.id,
          title: sessionLabel(session),
          searchTitle: session.title ?? "",
          subtitle: this.sessionSubtitle(session, session.turns, false, busy),
          tooltip: session.parentSessionId === undefined
            ? `${session.id} · ${session.lastActivityAt}`
            : `${session.id} — fork of ${session.parentSessionId}`,
          active: false,
          busy,
          branch: session.parentSessionId !== undefined,
          stored: true,
          pinned: session.pinned,
          archived: session.archived,
          workspaceRoot: session.workspaceRoot,
          workspaceId: session.workspaceId,
          workspaceLabel: session.workspaceLabel,
          ...lineageFields,
        });
      }
      const workspaceId = group.key.startsWith("workspace:")
        ? group.key.slice("workspace:".length)
        : undefined;
      const tooltip = group.key === "workspace:__unassigned__"
        ? vscode.l10n.t(messages.workspaceUnassignedTooltip)
        : workspaceId !== undefined
        ? (isDigestWorkspaceId(workspaceId) ? group.label : workspaceScopeDescription(workspaceId))
        : group.label;
      return {
        key: group.key,
        kind: group.kind,
        label: group.label,
        ...(group.description !== undefined ? { description: group.description } : {}),
        tooltip,
        current: group.current,
        defaultExpanded: group.defaultExpanded,
        items,
      };
    });

    return {
      ...this.snapshotEnvironment(env, rows),
      loading: false,
      ...(error !== undefined ? { error } : {}),
      groups,
    };
  }

  private documentHtml(webview: vscode.Webview, generation: string): string {
    const uri = (name: string) =>
      webview.asWebviewUri(vscode.Uri.joinPath(this.root, "dist", "webview", name)).toString();
    const nonce = randomUUID();
    const config = JSON.stringify({ version: 1, generation }).replaceAll("<", "\\u003c");
    const localization = JSON.stringify(vscode.l10n.bundle ?? {}).replaceAll("<", "\\u003c");
    return `<!doctype html><html lang="${escapeHtml(vscode.env.language)}"><head>
<meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-${nonce}'; style-src ${webview.cspSource} 'unsafe-inline'; font-src ${webview.cspSource};">
<link rel="stylesheet" href="${uri("conversation.css")}"><link rel="stylesheet" href="${
      uri("conversationTheme.css")
    }">
</head><body><main id="sessions-app" aria-label="Maieutics Sessions"></main>
<script id="localization" nonce="${nonce}" type="application/json">${localization}</script>
<script id="configuration" nonce="${nonce}" type="application/json">${config}</script>
<script type="module" nonce="${nonce}" src="${uri("sessions.js")}"></script>
</body></html>`;
  }
}
