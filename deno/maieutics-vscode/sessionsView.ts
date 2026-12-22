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
import { groupSessions, sessionLabel, type SessionLike } from "./sessionGroups.ts";
import messages from "./locales/en.json" with { type: "json" };
import {
  readSessionsRequest,
  type SessionsRequest,
  type SessionsSnapshot,
  type SessionsSnapshotGroup,
  type SessionsSnapshotItem,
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
  /** Whether the "current workspace only" filter is engaged. */
  currentOnly: boolean;
  /** Whether archived sessions are listed. */
  includeArchived: boolean;
}

export class MaieuticsSessionsViewProvider implements vscode.WebviewViewProvider {
  private view?: vscode.WebviewView;
  private generation = "";
  private listeners: vscode.Disposable[] = [];
  private refreshOwner?: AbortController;
  private refreshSequence = 0;
  private lastSnapshot: SessionsSnapshot = {
    workspaceOwnershipSupported: true,
    currentOnly: false,
    includeArchived: false,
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
    const includeArchived = this.environment().includeArchived;
    const pending = this.sessionSync?.pending(includeArchived);
    if (pending) {
      void this.startRefresh(() => pending);
      return;
    }
    const sessions = this.sessionSync?.cached(includeArchived);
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
      loadSessions ? loadSessions() : this.sessionSync?.sync(this.environment().includeArchived) ??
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
      const snapshot: SessionsSnapshot = {
        ...this.snapshotEnvironment(env),
        loading: false,
        error: error instanceof Error ? error.message : String(error),
        groups: [],
      };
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
      case "toggleCurrentOnly":
        this.runCommand("maieutics.toggleCurrentWorkspaceFilter");
        break;
      case "toggleArchived":
        this.runCommand("maieutics.toggleArchivedSessions");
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

  private snapshotEnvironment(env: SidebarEnvironment) {
    const currentOnly = env.currentOnly && env.workspaceOwnershipSupported &&
      env.workspaceId !== undefined;
    return {
      workspaceRoot: env.workspaceRoot,
      workspaceId: env.workspaceId,
      workspaceLabel: env.workspaceLabel,
      workspaceOwnershipSupported: env.workspaceOwnershipSupported,
      currentOnly,
      includeArchived: env.includeArchived,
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
      return {
        ...this.snapshotEnvironment(env),
        loading: false,
        groups: [],
      };
    }
    if (clientResult.status === "rejected") {
      const error = clientResult.reason;
      return {
        ...this.snapshotEnvironment(env),
        loading: false,
        error: error instanceof Error ? error.message : String(error),
        groups: [],
      };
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
      return {
        ...this.snapshotEnvironment(env),
        loading: false,
        groups: [],
      };
    }
    const stored = (storedResult.status === "fulfilled" ? storedResult.value : [])
      .filter((session) => env.includeArchived || !session.archived);
    const failure = storedResult.status === "rejected" ? storedResult.reason : activeFailure;
    const error = failure === undefined
      ? undefined
      : failure instanceof Error
      ? failure.message
      : String(failure);

    if (active === undefined && stored.length === 0) {
      return {
        ...this.snapshotEnvironment(env),
        loading: false,
        ...(error !== undefined ? { error } : {}),
        groups: [],
      };
    }

    const rows: SessionLike[] = [...stored];
    if (active !== undefined && !rows.some((session) => session.id === active.id)) {
      rows.push({
        id: active.id,
        turns: active.turns,
        lastActivityAt: new Date().toISOString(),
        title: active.title,
        workspaceRoot: env.workspaceRoot,
        workspaceId: active.workspaceId,
        workspaceLabel: active.workspaceLabel,
      });
    }

    const currentOnly = env.currentOnly && env.workspaceOwnershipSupported &&
      env.workspaceId !== undefined;
    const effective = groupSessions(rows, env.workspaceId, currentOnly, {
      unassigned: vscode.l10n.t(messages.workspaceUnassigned),
      workspace: vscode.l10n.t(messages.workspaceFallbackLabel),
    });

    const groups: SessionsSnapshotGroup[] = effective.map((group) => {
      const items: SessionsSnapshotItem[] = [];
      if (active !== undefined && group.sessions.some((session) => session.id === active.id)) {
        const busy = this.activity?.isBusy(active.id) === true;
        items.push({
          id: active.id,
          title: sessionLabel({ ...active, lastActivityAt: "" }),
          subtitle: busy
            ? `active · ${active.turns} turn(s) · running`
            : `active · ${active.turns} turn(s)`,
          tooltip: active.id,
          active: true,
          busy,
          branch: false,
          stored: false,
          pinned: active.pinned,
          archived: active.archived,
          workspaceRoot: group.key ?? undefined,
          workspaceId: active.workspaceId,
          workspaceLabel: active.workspaceLabel,
        });
      }
      for (const session of group.sessions) {
        if (session.id === active?.id) continue;
        const busy = this.activity?.isBusy(session.id) === true;
        const lineage = session.parentSessionId === undefined
          ? ""
          : `branch @ turn ${(session.forkPointSeq ?? 0) + 1} · `;
        items.push({
          id: session.id,
          title: sessionLabel(session),
          subtitle: busy
            ? `${lineage}${session.turns} turn(s) · running`
            : `${lineage}${session.turns} turn(s)`,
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
        });
      }
      return {
        key: group.key ?? "__none__",
        label: group.label,
        tooltip: group.key ?? vscode.l10n.t(messages.workspaceUnassignedTooltip),
        current: group.current,
        items,
      };
    });

    return {
      ...this.snapshotEnvironment(env),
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
