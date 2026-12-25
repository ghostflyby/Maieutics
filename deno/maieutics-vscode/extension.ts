import * as vscode from "vscode";
import { QuickInputCoordinator } from "./quickInput.ts";
import { ConversationPanels } from "./conversationPanels.ts";
import {
  connect,
  type Connection,
  type ConnectionConfiguration,
  sameConnectionConfiguration,
} from "./connection.ts";
import { initialProjectStatuses, type ProjectFolder } from "./projectMounts.ts";
import {
  type ConnectionDiagnostics,
  type ConnectionMode,
  type ConnectionPhase,
  connectionPickerItems,
  connectionStatusBar,
  type ProjectFolderStatus,
  sanitizeDiagnostic,
} from "./connectionDiagnostics.ts";
import { transcriptOutput } from "../maieutics-frontend/transcriptView.ts";
import { usageDetails, usagePickerItems } from "../maieutics-frontend/usageDetails.ts";
import { platform } from "node:os";
import { resolve } from "node:path";
import { FrontendClient } from "./client.ts";
import { FrontendError, type TaskListEntry, type Transcript } from "./protocol.ts";
import { SessionSynchronizer } from "./sessionSync.ts";
import { sessionLabel, type SessionLike } from "./sessionGroups.ts";
import { MaieuticsSessionsViewProvider, type SidebarEnvironment } from "./sessionsView.ts";
import { resolveSessionPreferences } from "./sessionPreferences.ts";
import { isSessionsScopeId, isSessionsStatus, type SessionsStatus } from "./sessionsProtocol.ts";
import { editorWorkspaceAssociation, type WorkspaceAssociation } from "./workspaceIdentity.ts";
import { shortTaskId, taskDetailText, taskPicks, TasksEmptyHint } from "./taskPicks.ts";
import { type PluginPick, pluginPicks, PluginsEmptyHint } from "./pluginPicks.ts";
import { showMemoryInspector } from "./memoryInspector.ts";
import { emptyNotebook } from "../maieutics-frontend/notebookFormat.ts";
import { MaieuticsFileSystemProvider, type SessionLens, VfsScheme } from "./vfs.ts";
import { attachTrustedConnection } from "./workspaceTrust.ts";
import {
  approvalSummary,
  declarationSummary,
  managementSummary,
  permissionSummary,
  sandboxSummary,
  trustedPermissionUpdate,
} from "./managementViews.ts";
import { TerminalViews } from "./terminalView.ts";
import { showChatGptAuthStatus, signInChatGpt, signOutChatGpt } from "./chatGptAuth.ts";
import { ProvidersPanel } from "./providersPanel.ts";
import { manageModelProbes } from "./modelProbes.ts";
import type { ConversationViewCommand } from "./actorProtocol.ts";
import messages from "./locales/en.json" with { type: "json" };

export const ExecutablePathSetting = "maieutics.executablePath";
export const DiscoveryFileSetting = "maieutics.discoveryFile";
const LegacyCurrentOnlyStateKey = "maieutics.currentOnlySessions";
const LegacyArchivedStateKey = "maieutics.archivedSessions";
const ScopeStateKey = "maieutics.sessions.scope";
const StatusStateKey = "maieutics.sessions.status";
const GroupByStateKey = "maieutics.sessions.groupBy";
const SortByStateKey = "maieutics.sessions.sortBy";
const WorkspaceRootStateKey = "maieutics.workspaceRoot";

let output: vscode.OutputChannel | undefined;
let extensionWorkspaceState: vscode.Memento | undefined;
let connection: Connection | undefined;
let connecting: Promise<Connection> | undefined;
let connectionStartup: AbortController | undefined;
let conversations: ConversationPanels | undefined;
let pendingPluginsBadge: vscode.StatusBarItem | undefined;
let connectionBadge: vscode.StatusBarItem | undefined;
let connectionPhase: ConnectionPhase = "disconnected";
let connectionError: string | undefined;
let reconnectAttempt: Promise<boolean> | undefined;
let fsProvider: MaieuticsFileSystemProvider | undefined;
let terminalViews: TerminalViews | undefined;
let providersPanel: ProvidersPanel | undefined;
let sessionSynchronizer: SessionSynchronizer | undefined;
let refreshSessionsView: (() => void) | undefined;
const treeEnvironment: SidebarEnvironment = {
  workspaceOwnershipSupported: true,
  caseInsensitive: false,
  scope: "all",
  status: "active",
  groupBy: "auto",
  sortBy: "lastActivity",
};

function caseInsensitivePaths(): boolean {
  return platform() === "win32" || platform() === "darwin";
}

function currentWorkspaceAssociation(): WorkspaceAssociation | undefined {
  return editorWorkspaceAssociation(
    vscode.workspace,
    caseInsensitivePaths(),
    vscode.l10n.t(messages.workspaceFallbackLabel),
  );
}

function refreshEditorWorkspace(): void {
  const workspace = currentWorkspaceAssociation();
  treeEnvironment.workspaceId = workspace?.id;
  treeEnvironment.workspaceLabel = workspace?.label;
  updateWorkspaceScopeContext();
}

function applySessionPreferences(context: vscode.ExtensionContext): void {
  const settings = vscode.workspace.getConfiguration("maieutics");
  const preferences = resolveSessionPreferences({
    scope: settings.get("sessions.defaultScope"),
    status: settings.get("sessions.defaultStatus"),
    groupBy: settings.get("sessions.defaultGroupBy"),
    sortBy: settings.get("sessions.defaultSortBy"),
  }, {
    scope: context.workspaceState.get(ScopeStateKey),
    status: context.workspaceState.get(StatusStateKey),
    groupBy: context.workspaceState.get(GroupByStateKey),
    sortBy: context.workspaceState.get(SortByStateKey),
  }, {
    currentOnly: context.workspaceState.get<boolean>(LegacyCurrentOnlyStateKey),
    includeArchived: context.workspaceState.get<boolean>(LegacyArchivedStateKey),
  });
  treeEnvironment.scope = preferences.scope;
  treeEnvironment.status = preferences.status;
  treeEnvironment.groupBy = preferences.groupBy;
  treeEnvironment.sortBy = preferences.sortBy;
}

function updateWorkspaceScopeContext(): void {
  const available = treeEnvironment.workspaceId !== undefined &&
    treeEnvironment.workspaceOwnershipSupported;
  void vscode.commands.executeCommand(
    "setContext",
    "maieutics.workspaceScopeAvailable",
    available,
  );
}

export function activate(context: vscode.ExtensionContext): void {
  extensionWorkspaceState = context.workspaceState;
  const quickInputs = new QuickInputCoordinator();
  context.subscriptions.push(quickInputs);
  output = vscode.window.createOutputChannel("Maieutics");
  pendingPluginsBadge = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  pendingPluginsBadge.name = "Maieutics Plugin Approvals";
  pendingPluginsBadge.command = "maieutics.listPlugins";
  context.subscriptions.push(output, pendingPluginsBadge);
  connectionBadge = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 94);
  connectionBadge.name = "Maieutics Connection";
  connectionBadge.command = "maieutics.showConnectionDetails";
  context.subscriptions.push(connectionBadge);
  refreshConnectionStatusBar();
  context.subscriptions.push(vscode.workspace.onDidGrantWorkspaceTrust(() => {
    void handleWorkspaceTrustGranted();
  }));
  terminalViews = new TerminalViews(clientOf);
  providersPanel = new ProvidersPanel(context.extensionUri, clientOf, () => {
    treeProvider.refreshFromCache();
  });
  context.subscriptions.push(terminalViews, providersPanel);
  conversations = new ConversationPanels(
    context.extensionUri,
    clientOf,
    (message) => output?.appendLine(message),
    quickInputs,
    () => {
      void syncSessions().catch((error) => output?.appendLine(`Session sync failed: ${error}`));
    },
  );
  context.subscriptions.push(conversations);
  const conversationCommands: readonly (readonly [string, ConversationViewCommand])[] = [
    ["maieutics.focusComposer", { kind: "focusComposer" }],
    ["maieutics.selectModel", { kind: "selectModel" }],
    ["maieutics.addContext", { kind: "addContext" }],
    ["maieutics.inspectAttachments", { kind: "inspectAttachments" }],
    ["maieutics.toggleDraftPreview", { kind: "togglePreview" }],
    ["maieutics.submitConversation", { kind: "submit" }],
    ["maieutics.manageQueue", { kind: "manageQueue" }],
    ["maieutics.reopenInput", { kind: "reopenInput" }],
    ["maieutics.stopGeneration", { kind: "stop" }],
    ["maieutics.reloadConversation", { kind: "reload" }],
    ["maieutics.searchConversationHistory", { kind: "searchHistory" }],
    ["maieutics.findConversation", { kind: "find" }],
    ["maieutics.findNextMatch", { kind: "findNext" }],
    ["maieutics.findPreviousMatch", { kind: "findPrevious" }],
    ["maieutics.closeConversationFind", { kind: "closeFind" }],
    ["maieutics.exportConversationHistory", { kind: "exportHistory" }],
    ["maieutics.reviewFileChanges", { kind: "fileChanges" }],
    ["maieutics.workspaceCheckpoints", { kind: "checkpoints" }],
  ];
  for (const [name, command] of conversationCommands) {
    context.subscriptions.push(
      vscode.commands.registerCommand(name, () => conversations?.command(command)),
    );
  }
  context.subscriptions.push(
    vscode.commands.registerCommand(
      "maieutics.showConnectionDetails",
      () => showConnectionDetails(quickInputs),
    ),
    vscode.commands.registerCommand(
      "maieutics.showConversationUsage",
      () => showConversationUsage(quickInputs),
    ),
    vscode.commands.registerCommand(
      "maieutics.reconnectConnection",
      () => reconnectConnection(),
    ),
  );

  const fs = new MaieuticsFileSystemProvider({
    listSessions: () => clientOf().then((client) => client.listSessions()),
    fetchTranscript: (sessionId) =>
      clientOf().then(async (client) => {
        let transcript: Transcript;
        try {
          transcript = await client.transcript(sessionId);
        } catch (error) {
          // Transcripts are served per session, but lazily: reading a stored
          // session that is not live yet resumes it. On legacy single-active
          // servers the read fails with session_not_active for a non-foreground
          // session; resuming first keeps both server shapes working.
          if (!(error instanceof FrontendError) || error.code !== "session_not_active") throw error;
          await client.resumeSession(sessionId);
          transcript = await client.transcript(sessionId);
        }
        const notebook = emptyNotebook();
        notebook.cells = [];
        notebook.session = { serverSessionId: sessionId };
        for (const turn of transcript.turns) {
          const input = turn.messages[0]?.parts.find((part) => part.kind === "text")?.text ?? "";
          notebook.cells.push({
            kind: "agent",
            text: input,
            output: transcriptOutput(turn),
            turn: turn.runId === "" ? undefined : { runId: turn.runId, input },
          });
        }
        return notebook;
      }),
    currentWorkspace: () => ({
      root: treeEnvironment.workspaceRoot,
      caseInsensitive: treeEnvironment.caseInsensitive,
    }),
  });
  fsProvider = fs;
  const sessionSync = new SessionSynchronizer(clientOf, (storedSessions) => {
    fs.syncSessions(storedSessions.filter((session) => !session.archived));
  });
  sessionSynchronizer = sessionSync;
  context.subscriptions.push(
    vscode.workspace.registerFileSystemProvider(VfsScheme, fs, {
      isCaseSensitive: true,
    }),
  );

  applySessionPreferences(context);
  refreshEditorWorkspace();
  const treeProvider = new MaieuticsSessionsViewProvider(
    context.extensionUri,
    clientOf,
    () => treeEnvironment,
    conversations.activity,
    sessionSync,
  );
  context.subscriptions.push(
    treeProvider,
    ...registerActivitySurface(conversations.activity, {
      refresh: () => treeProvider.refresh(),
    }),
    vscode.window.registerWebviewViewProvider("maieutics.sessions", treeProvider),
  );
  refreshSessionsView = () => treeProvider.refreshFromCache();
  const persistSessionChoice = async (key: string, value: string): Promise<void> => {
    await context.workspaceState.update(key, value);
    applySessionPreferences(context);
    treeProvider.refreshFromCache();
  };
  const applySessionChoice = (key: string, value: string): void => {
    void persistSessionChoice(key, value).catch((error) => {
      output?.appendLine(`Session view preference could not persist: ${String(error)}`);
    });
  };
  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration((event) => {
      if (!event.affectsConfiguration("maieutics.sessions")) return;
      applySessionPreferences(context);
      treeProvider.refreshFromCache();
    }),
    vscode.commands.registerCommand("maieutics.refreshSessions", () => treeProvider.refresh()),
    vscode.commands.registerCommand("maieutics.setSessionScope", (scope: string) => {
      if (!isSessionsScopeId(scope)) return;
      if (
        scope === "current" &&
        (treeEnvironment.workspaceId === undefined ||
          !treeEnvironment.workspaceOwnershipSupported)
      ) {
        void vscode.window.showInformationMessage(
          vscode.l10n.t(messages.workspaceScopeUnavailableNotice),
        );
        return;
      }
      applySessionChoice(ScopeStateKey, scope);
    }),
    vscode.commands.registerCommand("maieutics.setSessionStatus", (status: SessionsStatus) => {
      if (!isSessionsStatus(status)) return;
      applySessionChoice(StatusStateKey, status);
    }),
    vscode.commands.registerCommand("maieutics.clearSessionFilters", () => {
      void Promise.all([
        context.workspaceState.update(ScopeStateKey, "all"),
        context.workspaceState.update(StatusStateKey, "active"),
      ]).then(() => {
        applySessionPreferences(context);
        treeProvider.refreshFromCache();
      }, (error) => {
        output?.appendLine(`Session filters could not be cleared: ${String(error)}`);
      });
    }),
    vscode.commands.registerCommand("maieutics.toggleCurrentWorkspaceFilter", () => {
      if (
        treeEnvironment.workspaceId === undefined ||
        !treeEnvironment.workspaceOwnershipSupported
      ) {
        void vscode.window.showInformationMessage(
          vscode.l10n.t(messages.workspaceScopeUnavailableNotice),
        );
        return;
      }
      applySessionChoice(ScopeStateKey, treeEnvironment.scope === "current" ? "all" : "current");
    }),
    vscode.commands.registerCommand("maieutics.groupSessionsBy", async () => {
      const effective = treeProvider.currentGroupBy();
      const explicit = treeEnvironment.groupBy;
      const currentLabel = vscode.l10n.t(messages.sidebarCurrentChoice);
      const groupLabels: Record<"auto" | "time" | "workspace" | "none", string> = {
        auto: vscode.l10n.t(messages.sidebarGroupAuto),
        time: vscode.l10n.t(messages.sidebarGroupTime),
        workspace: vscode.l10n.t(messages.sidebarGroupWorkspace),
        none: vscode.l10n.t(messages.sidebarGroupNone),
      };
      const choices: (vscode.QuickPickItem & {
        id: "auto" | "time" | "workspace" | "none";
      })[] = [
        {
          label: groupLabels.auto,
          id: "auto",
          description: explicit === "auto"
            ? `${currentLabel} · ${groupLabels[effective]}`
            : undefined,
        },
        {
          label: groupLabels.time,
          id: "time",
          description: explicit === "time" ? currentLabel : undefined,
        },
        {
          label: groupLabels.workspace,
          id: "workspace",
          description: explicit === "workspace" ? currentLabel : undefined,
        },
        {
          label: groupLabels.none,
          id: "none",
          description: explicit === "none" ? currentLabel : undefined,
        },
      ];
      const choice = await quickInputs.pick(choices, {
        title: vscode.l10n.t(messages.sidebarGroupBy),
      });
      if (choice === undefined) return;
      applySessionChoice(GroupByStateKey, choice.id);
    }),
    vscode.commands.registerCommand("maieutics.sortSessionsBy", async () => {
      const currentLabel = vscode.l10n.t(messages.sidebarCurrentChoice);
      const choices: (vscode.QuickPickItem & { id: "lastActivity" | "createdAt" })[] = [
        {
          label: vscode.l10n.t(messages.sidebarSortLastActivity),
          id: "lastActivity",
          description: treeEnvironment.sortBy === "lastActivity" ? currentLabel : undefined,
        },
      ];
      if (treeProvider.creationTimeAvailable()) {
        choices.push({
          label: vscode.l10n.t(messages.sidebarSortCreatedAt),
          id: "createdAt",
          description: treeEnvironment.sortBy === "createdAt" ? currentLabel : undefined,
        });
      }
      const choice = await quickInputs.pick(choices, {
        title: vscode.l10n.t(messages.sidebarSortBy),
      });
      if (choice === undefined) return;
      applySessionChoice(SortByStateKey, choice.id);
    }),
  );

  context.subscriptions.push(vscode.workspace.onDidChangeWorkspaceFolders(() => {
    refreshEditorWorkspace();
    treeProvider.refreshFromCache();
    refreshConnectionStatusBar();
    // Registration work is serialized and owned by the connection; folder changes
    // do not start an otherwise-unused kernel or close persisted project links.
    if (connection !== undefined) {
      const handle = connection;
      void syncEditorProjects(handle).catch((error) => {
        if (!handle.isDisposed) {
          output?.appendLine(
            `IDE project registration warning: ${sanitizeDiagnostic(String(error))}`,
          );
        }
      });
    }
  }));

  context.subscriptions.push(
    vscode.commands.registerCommand("maieutics.toggleArchivedSessions", () => {
      applySessionChoice(
        StatusStateKey,
        treeEnvironment.status === "active" ? "all" : "active",
      );
    }),
    vscode.commands.registerCommand("maieutics.newSession", async () => {
      const client = await clientOf();
      const workspaceRoot = connection?.agentHome ?? treeEnvironment.workspaceRoot;
      const session = await client.newSession(
        undefined,
        currentWorkspaceAssociation(),
        workspaceRoot,
      );
      treeProvider.refresh();
      conversations?.open(session.id);
    }),
    vscode.commands.registerCommand("maieutics.showStatus", async () => {
      const client = await clientOf();
      const capabilities =
        await (connection?.client === client ? connection.capabilities() : client.capabilities());
      if (capabilities.management?.version !== 1) {
        output?.appendLine(await client.statusMarkdown());
        output?.show();
        return;
      }
      const owner = new AbortController();
      try {
        const management = client.management(
          conversations?.activeSessionId ?? (await client.session(owner.signal)).id,
          owner.signal,
        );
        const state = await management.status();
        output?.appendLine(managementSummary(state));
        output?.show();
        if (!state.plugins.length) return;
        const plugin = await quickInputs.pick(
          state.plugins.map((item) => ({
            label: item.name,
            description: item.state,
            id: item.id,
          })),
          { title: "Review plugin declarations" },
          undefined,
          { signal: owner.signal },
        );
        if (!plugin) return;
        const declaration = await management.declaration(plugin.id);
        output?.appendLine(declarationSummary(declaration));
        output?.show();
        if (declaration.state !== "PendingApproval") return;
        const approve = await vscode.window.showWarningMessage(
          `Approve the reviewed declaration for ${declaration.name}?`,
          { modal: true },
          "Approve",
        );
        if (approve === "Approve") {
          const updated = await management.approve(declaration);
          output?.appendLine(`${updated.name} · ${updated.state}`);
        }
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.managePermissions", async () => {
      if (!vscode.workspace.isTrusted) {
        await vscode.window.showWarningMessage(
          "Maieutics keeps this untrusted workspace at Read-Only until it is trusted.",
        );
        return;
      }
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const management = client.management(session.id, owner.signal);
        const report = await management.permissions();
        const action = await quickInputs.pick(
          [
            { label: "Change preset", description: report.preset, action: "preset" },
            { label: "Allow a pattern", action: "allow" },
            { label: "Deny a pattern", action: "deny" },
            { label: "Clear session override", action: "clear" },
          ],
          { title: "Maieutics permissions" },
          undefined,
          { signal: owner.signal },
        );
        if (!action) return;
        if (action.action === "preset") {
          const preset = await quickInputs.pick(
            [
              { label: "Read-only", id: "read-only" },
              { label: "Workspace-write", id: "workspace-write" },
              { label: "Full-access", id: "full-access" },
            ],
            { title: "Active permission preset" },
            undefined,
            { signal: owner.signal },
          );
          if (!preset) return;
          output?.appendLine(permissionSummary(
            await management.updatePermissions({ preset: preset.id }),
          ));
        } else if (action.action === "clear") {
          output?.appendLine(permissionSummary(
            await management.updatePermissions({ session: { clear: true } }),
          ));
        } else {
          const kinds = [
            "read",
            "write",
            "net",
            "env",
            "run",
            "ffi",
            "sys",
            "import",
            "instructions",
          ];
          const kind = await quickInputs.pick(
            kinds.map((value) => ({ label: value })),
            { title: "Permission kind" },
            undefined,
            { signal: owner.signal },
          );
          if (!kind) return;
          const pattern = await quickInputs.input(
            {
              title: action.action === "allow" ? "Allow pattern" : "Deny pattern",
              prompt: "Absolute path or ${env.*}/${var.*} token for path kinds.",
            },
            undefined,
            { signal: owner.signal },
          );
          if (!pattern) return;
          const input = { kind: kind.label, pattern };
          output?.appendLine(permissionSummary(
            await management.updatePermissions({
              session: action.action === "allow" ? { allow: [input] } : { deny: [input] },
            }),
          ));
        }
        output?.show();
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.revokeApproval", async () => {
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const management = client.management(session.id, owner.signal);
        const { approvals } = await management.approvals();
        if (approvals.length === 0) {
          await vscode.window.showInformationMessage("Maieutics: no remembered approvals.");
          return;
        }
        const picked = await quickInputs.pick(
          approvals.map((entry) => ({
            label: entry.tool,
            description: entry.scope ? `${entry.scope.kind}: ${entry.scope.value}` : "whole tool",
            id: entry.id,
          })),
          { title: "Revoke a remembered approval" },
          undefined,
          { signal: owner.signal },
        );
        if (!picked) return;
        await management.revokeApproval(picked.id);
        output?.appendLine(approvalSummary((await management.approvals()).approvals));
        output?.show();
        await vscode.window.showInformationMessage(
          `Revoked the remembered approval for ${picked.label}.`,
        );
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.manageMemory", async () => {
      const client = await clientOf();
      const capabilities = await client.capabilities();
      if (capabilities.memory?.version !== 1) {
        await vscode.window.showInformationMessage(
          "Maieutics: this kernel has no memory inspector.",
        );
        return;
      }
      await showMemoryInspector(client, conversations?.activeSessionId ?? capabilities.session.id);
    }),
    vscode.commands.registerCommand("maieutics.sandboxStatus", async () => {
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const management = client.management(session.id, owner.signal);
        output?.appendLine(sandboxSummary(await management.sandbox()));
        output?.show();
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.refreshModelDiscovery", async () => {
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const sources = await client.modelSources(owner.signal);
        if (sources.length === 0) {
          await vscode.window.showInformationMessage(
            "Maieutics: no model sources are configured.",
          );
          return;
        }
        const picked = await quickInputs.pick(
          sources.map((source) => ({ label: source })),
          { title: "Refresh model discovery" },
          undefined,
          { signal: owner.signal },
        );
        if (!picked) return;
        const groups = await client.discoverModels(picked.label, owner.signal);
        const discovered = groups.reduce((total, group) => total + group.models.length, 0);
        output?.appendLine(
          `Model discovery for ${picked.label}: ${discovered} model(s) across ${groups.length} source(s).`,
        );
        output?.show();
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.manageModelProbes", async () => {
      await manageModelProbes(await clientOf(), quickInputs, output);
    }),
    vscode.commands.registerCommand("maieutics.manageProviders", () => {
      providersPanel?.show("chatgpt");
    }),
    vscode.commands.registerCommand("maieutics.signInChatGpt", async () => {
      await signInChatGpt(await clientOf(), quickInputs, output);
    }),
    vscode.commands.registerCommand("maieutics.signOutChatGpt", async () => {
      await signOutChatGpt(await clientOf(), quickInputs, output);
    }),
    vscode.commands.registerCommand("maieutics.chatGptAuthStatus", async () => {
      await showChatGptAuthStatus(await clientOf(), output);
    }),
    vscode.commands.registerCommand("maieutics.mountProject", async () => {
      const client = await clientOf();
      const picked = await vscode.window.showOpenDialog({
        canSelectFiles: false,
        canSelectFolders: true,
        canSelectMany: false,
        openLabel: "Mount project",
      });
      if (!picked?.length) return;
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const management = client.management(session.id, owner.signal);
        const workspaceRoot = connection?.agentHome ??
          treeEnvironment.workspaceRoot ??
          (await management.status()).workspaceRoot;
        await client.mountWorkspaceProject(
          workspaceRoot,
          picked[0].fsPath,
          undefined,
          owner.signal,
        );
        const state = await management.status();
        output?.appendLine(managementSummary(state));
        output?.show();
        treeProvider.refresh();
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.unmountProject", async () => {
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const management = client.management(session.id, owner.signal);
        const state = await management.status();
        if (state.projects.length === 0) {
          await vscode.window.showInformationMessage(
            "Maieutics: no mounted projects.",
          );
          return;
        }
        const picked = await quickInputs.pick(
          state.projects.map((project) => ({
            label: project.name,
            description: `${project.state} · ${project.path}`,
            name: project.name,
          })),
          { title: "Unmount a project" },
          undefined,
          { signal: owner.signal },
        );
        if (!picked) return;
        const confirmation = await vscode.window.showWarningMessage(
          `Unmount the project ${picked.name}? Its files stay on disk; the workspace link and its permission grant are removed.`,
          { modal: true },
          "Unmount",
        );
        if (confirmation !== "Unmount") return;
        await client.unmountWorkspaceProject(state.workspaceRoot, picked.name, owner.signal);
        output?.appendLine(managementSummary(await management.status()));
        output?.show();
        treeProvider.refresh();
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.reloadMcpServers", async () => {
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const session = await client.session(owner.signal);
        const state = await client.management(session.id, owner.signal).reloadMcp();
        output?.appendLine(managementSummary(state));
        output?.show();
        await vscode.window.showInformationMessage("Maieutics: MCP servers reloaded.");
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.revokePluginApproval", async () => {
      if (!vscode.workspace.isTrusted) {
        await vscode.window.showWarningMessage(
          "Maieutics plugins stay disabled until this workspace is trusted.",
        );
        return;
      }
      const client = await clientOf();
      const owner = new AbortController();
      try {
        const pluginScope = treeEnvironment.workspaceRoot
          ? { workspaceRoot: treeEnvironment.workspaceRoot }
          : undefined;
        const { plugins } = await client.plugins(owner.signal, pluginScope);
        const approved = plugins.filter((plugin) => plugin.approvalState === "Approved");
        if (approved.length === 0) {
          await vscode.window.showInformationMessage("Maieutics: no approved plugin to revoke.");
          return;
        }
        const picked = await quickInputs.pick(
          approved.map((plugin) => ({ label: plugin.name, id: plugin.id })),
          { title: "Revoke a plugin approval" },
          undefined,
          { signal: owner.signal },
        );
        if (!picked) return;
        const session = await client.session(owner.signal);
        const review = await client.management(session.id, owner.signal).revokePlugin(picked.id);
        output?.appendLine(`${review.name} · ${review.state}`);
        output?.show();
        void refreshPendingPluginsBadge(connection);
      } catch (error) {
        if (!(error instanceof DOMException && error.name === "AbortError")) {
          void vscode.window.showErrorMessage(
            error instanceof Error ? error.message : String(error),
          );
        }
      } finally {
        owner.abort();
      }
    }),
    vscode.commands.registerCommand("maieutics.listSessions", async () => {
      const client = await clientOf();
      const sessions = await client.listSessions();
      if (sessions.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no stored sessions yet.");
        return;
      }

      const picked = await quickInputs.pick(
        sessions.map((session) => ({
          label: sessionLabel(session),
          description: pickDescription(session),
          id: session.id,
        })),
        { placeHolder: "Resume a stored session" },
      );
      if (picked) {
        await client.resumeSession(picked.id);
        treeProvider.refresh();
        conversations?.open(picked.id);
      }
    }),
    vscode.commands.registerCommand("maieutics.openTerminal", async () => {
      const client = await clientOf();
      const sessionId = conversations?.activeSessionId ?? (await client.session()).id;
      const terminals = await client.listTerminals(sessionId);
      if (terminals.length === 0) {
        await vscode.window.showInformationMessage(
          "Maieutics: no live terminals. Agent terminal commands appear here while they run.",
        );
        return;
      }
      const picked = await quickInputs.pick(
        terminals.map((terminal) => ({
          label: `$(terminal) ${terminal.kind} ${terminal.sessionId.slice(-8)}`,
          description: terminal.exitCode === undefined
            ? terminal.state
            : `${terminal.state} · exit ${terminal.exitCode}`,
          terminal,
        })),
        { placeHolder: "Attach to a live session terminal" },
      );
      if (picked) await terminalViews?.show(sessionId, picked.terminal);
    }),
    vscode.commands.registerCommand("maieutics.endTerminal", async () => {
      const client = await clientOf();
      const capabilities = await client.capabilities();
      if (capabilities.terminal?.close !== true) {
        await vscode.window.showInformationMessage(
          "Maieutics: this kernel cannot end session terminals.",
        );
        return;
      }
      const sessionId = conversations?.activeSessionId ?? (await client.session()).id;
      const terminals = await client.listTerminals(sessionId);
      if (terminals.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no live terminals.");
        return;
      }
      const picked = await quickInputs.pick(
        terminals.map((terminal) => ({
          label: `$(terminal) ${terminal.kind} ${terminal.sessionId.slice(-8)}`,
          description: terminal.state,
          id: terminal.sessionId,
        })),
        { title: "End a session terminal" },
      );
      if (!picked) return;
      const choice = await vscode.window.showWarningMessage(
        `End terminal ${picked.id.slice(-8)} and stop its process?`,
        { modal: true },
        "End Terminal",
      );
      if (choice === "End Terminal") await client.terminalClose(sessionId, picked.id);
    }),
    vscode.commands.registerCommand("maieutics.terminalScrollback", async () => {
      const client = await clientOf();
      const capabilities = await client.capabilities();
      if (capabilities.terminal?.scrollback !== true) {
        await vscode.window.showInformationMessage(
          "Maieutics: this kernel has no terminal scrollback.",
        );
        return;
      }
      const sessionId = conversations?.activeSessionId ?? capabilities.session.id;
      const terminals = await client.listTerminals(sessionId);
      if (terminals.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no live terminals.");
        return;
      }
      const picked = await quickInputs.pick(
        terminals.map((terminal) => ({
          label: `$(terminal) ${terminal.kind} ${terminal.sessionId.slice(-8)}`,
          description: terminal.state,
          id: terminal.sessionId,
        })),
        { title: "Show session terminal scrollback" },
      );
      if (!picked) return;
      const { lines } = await client.terminalScrollback(sessionId, picked.id);
      if (lines.length === 0) {
        await vscode.window.showInformationMessage("Maieutics: no earlier terminal output.");
        return;
      }
      const document = await vscode.workspace.openTextDocument({ content: lines.join("\n") });
      await vscode.window.showTextDocument(document, { preview: true });
    }),
    vscode.commands.registerCommand("maieutics.listTasks", async () => {
      const client = await clientOf();
      await runTaskQuickPick(
        client,
        conversations?.activeSessionId ?? (await client.session()).id,
        quickInputs,
      );
    }),
    vscode.commands.registerCommand("maieutics.listPlugins", async () => {
      if (!vscode.workspace.isTrusted) {
        await vscode.window.showWarningMessage(
          "Maieutics plugins stay disabled until this workspace is trusted.",
        );
        return;
      }
      const client = await clientOf();
      const pluginScope = treeEnvironment.workspaceRoot
        ? { workspaceRoot: treeEnvironment.workspaceRoot }
        : undefined;
      const { plugins } = await client.plugins(undefined, pluginScope);
      if (plugins.length === 0) {
        await vscode.window.showInformationMessage(PluginsEmptyHint);
        return;
      }

      let active: PluginPick[] = pluginPicks(plugins);
      while (active.length > 0) {
        const picked = await quickInputs.pick(active, {
          placeHolder: "Maieutics plugins — pick a form to open or a page to view",
          ignoreFocusOut: false,
        });
        if (picked === undefined) return;
        if (
          picked.publishForm && plugins.some((item) =>
            item.id === picked.pluginId &&
            (item.hasSubmitTool || item.slots?.length)
          )
        ) {
          const id = conversations?.activeSessionId ?? (await client.session()).id;
          await conversations?.openPlugin(id, picked.pluginId);
          return;
        }
        if (picked.publishForm) {
          await client.publishPluginForm(picked.pluginId);
          await vscode.window.showInformationMessage(
            `Plugin form '${picked.pluginId}' published to the live conversation.`,
          );
          return;
        }
        if (picked.pageUrl !== undefined) {
          const page = new URL(picked.pageUrl, client.baseUrl);
          await vscode.env.openExternal(vscode.Uri.parse(page.href));
          return;
        }
        active = active.filter((candidate) => candidate.pluginId !== picked.pluginId);
      }
    }),
    vscode.commands.registerCommand(
      "maieutics.titleSettings",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Task title settings",
          quickInputs,
        );
        if (target === undefined) return;
        const id = target.session.id;
        const metadata = await client.sessionInfo(id);
        const choice = await quickInputs.pick([
          { label: "Rename", description: "Set and lock a manual title", action: "rename" },
          {
            label: "Title mode",
            description: `Current: ${metadata.titleMode ?? "manual"}`,
            action: "mode",
          },
          {
            label: "Clear title and unlock",
            description: "The selected title mode still applies",
            action: "unlock",
          },
          {
            label: "Regenerate title",
            description: "Generate once using the current conversation",
            action: "regenerate",
          },
        ], { placeHolder: metadata.title ?? "Task title" });
        if (choice === undefined) return;
        if (choice.action === "rename") {
          await vscode.commands.executeCommand("maieutics.renameSession", id);
          return;
        }
        if (choice.action === "unlock") await client.renameSession(id, "");
        if (choice.action === "mode") {
          const mode = await quickInputs.pick(
            [
              {
                label: "auto",
                description: "Initial title once; Agent may rename when the task changes",
              },
              { label: "initial", description: "Generate once; later changes are manual" },
              { label: "manual", description: "Use a preview or your manual title" },
            ] as const,
            { placeHolder: "Task title mode" },
          );
          if (mode === undefined) return;
          await client.titlePolicy(id, { mode: mode.label });
        }
        if (choice.action === "regenerate") {
          if (metadata.titleLocked || metadata.titleMode === "manual") {
            await vscode.window.showInformationMessage(
              "Unlock the title and select auto or initial mode before regenerating.",
            );
            return;
          }
          await client.titlePolicy(id, { regenerate: true });
        }
        treeProvider.refresh();
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.renameSession",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Rename a session",
          quickInputs,
        );
        if (target === undefined) return;

        const title = await quickInputs.input({
          prompt: `Title for session ${
            target.session.id.slice(0, 12)
          } (empty clears the lock; the selected mode still applies)`,
          value: target.session.title ?? "",
          ignoreFocusOut: true,
        });
        if (title === undefined) return;

        await client.renameSession(target.session.id, title);
        treeProvider.refresh();
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.copySessionId",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Copy a session id",
          quickInputs,
        );
        if (target === undefined) return;
        await vscode.env.clipboard.writeText(target.session.id);
        await vscode.window.showInformationMessage("Maieutics: session id copied.");
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.pinSession",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Pin a session",
          quickInputs,
        );
        if (target === undefined) return;
        const updated = await client.pinSession(target.session.id, !target.session.pinned);
        treeProvider.refresh();
        await vscode.window.showInformationMessage(
          `Maieutics: ${sessionLabel(target.session)} is ${
            updated.pinned ? "pinned" : "unpinned"
          }.`,
        );
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.archiveSession",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Archive a session",
          quickInputs,
        );
        if (target === undefined) return;
        const updated = await client.archiveSession(target.session.id, !target.session.archived);
        treeProvider.refresh();
        await vscode.window.showInformationMessage(
          `Maieutics: ${sessionLabel(target.session)} is ${
            updated.archived ? "archived" : "active"
          }.`,
        );
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.assignSessionWorkspace",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const capabilities = await client.capabilities();
        if (capabilities.workspaceOwnership?.version !== 1) {
          await vscode.window.showWarningMessage(
            vscode.l10n.t(messages.workspaceOwnershipRequired),
          );
          return;
        }
        const workspace = currentWorkspaceAssociation();
        if (workspace === undefined) {
          await vscode.window.showWarningMessage(
            vscode.l10n.t(messages.workspaceAssignmentNeedsWorkspace),
          );
          return;
        }
        let sessionId = unwrapSessionRef(argument);
        let label: string | undefined;
        if (sessionId === undefined) {
          const unassigned = (await client.listSessions()).filter((session) =>
            !session.workspaceId
          );
          if (unassigned.length === 0) {
            await vscode.window.showInformationMessage(
              vscode.l10n.t(messages.workspaceNoUnassignedSessions),
            );
            return;
          }
          const picked = await quickInputs.pick(
            unassigned.map((session) => ({
              label: sessionLabel(session),
              description: pickDescription(session),
              session,
            })),
            {
              title: vscode.l10n.t(messages.workspaceAssignTitle),
              placeHolder: vscode.l10n.t(messages.workspaceAssignPlaceholder),
            },
          );
          if (picked === undefined) return;
          sessionId = picked.session.id;
          label = sessionLabel(picked.session);
        }
        try {
          const workspaceRoot = connection?.agentHome ?? treeEnvironment.workspaceRoot;
          const updated = await client.assignWorkspace(
            sessionId,
            workspace,
            undefined,
            workspaceRoot,
          );
          treeProvider.refresh();
          const assignedLabel = label ?? sessionLabel({
            id: updated.id,
            turns: updated.turns,
            title: updated.title,
            lastActivityAt: "",
          });
          await vscode.window.showInformationMessage(
            vscode.l10n.t(messages.workspaceAssigned, assignedLabel, workspace.label),
          );
        } catch (error) {
          if (!(error instanceof DOMException && error.name === "AbortError")) {
            void vscode.window.showErrorMessage(
              error instanceof Error ? error.message : String(error),
            );
          }
        }
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.deleteSession",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const target = await pickSession(
          client,
          unwrapSessionRef(argument),
          "Delete a session",
          quickInputs,
        );
        if (target === undefined) return;
        const session = target.session;
        const choice = await vscode.window.showWarningMessage(
          `Delete "${
            sessionLabel(session)
          }"? Its history leaves the session list. Sessions that fork from it must be deleted first.`,
          { modal: true },
          "Delete",
        );
        if (choice !== "Delete") return;
        try {
          const answer = await client.deleteSession(
            session.id,
            undefined,
            currentWorkspaceAssociation(),
          );
          treeProvider.refresh();
          conversations?.forgetBranchDraft(session.id);
          if (conversations?.activeSessionId === session.id && answer.session?.id) {
            conversations.open(answer.session.id);
          }
        } catch (error) {
          if (!(error instanceof DOMException && error.name === "AbortError")) {
            void vscode.window.showErrorMessage(
              error instanceof Error ? error.message : String(error),
            );
          }
        }
      },
    ),
    vscode.commands.registerCommand("maieutics.pruneObjects", async () => {
      const client = await clientOf();
      const active = await client.session();
      const raw = await quickInputs.input({
        prompt: "Object GC grace period in hours",
        value: "24",
        ignoreFocusOut: true,
      });
      if (raw === undefined) return;
      const graceHours = Number(raw);
      if (!Number.isInteger(graceHours) || graceHours < 0) {
        await vscode.window.showErrorMessage(
          "Maieutics: the grace period must be a non-negative number of hours.",
        );
        return;
      }

      const markdown = await client.pruneObjects(active.id, graceHours);
      await vscode.window.showInformationMessage(`Maieutics: ${markdown.replace(/\*\*/g, "")}`);
    }),
    vscode.commands.registerCommand("maieutics.repairObjectView", async () => {
      const client = await clientOf();
      const active = await client.session();
      const markdown = await client.repairObjectView(active.id);
      await vscode.window.showInformationMessage(`Maieutics: ${markdown.replace(/\*\*/g, "")}`);
    }),
    vscode.commands.registerCommand("maieutics.restartServer", async () => {
      await conversations?.resetInteractions();
      try {
        await stopConnection();
        fsProvider?.reset();
        await clientOf();
      } finally {
        conversations?.reload();
      }
      treeProvider.refresh();
      void Promise.resolve(vscode.window.showInformationMessage("Maieutics: server restarted."))
        .catch((error) => output?.appendLine(`Server restart notification failed: ${error}`));
    }),
    vscode.commands.registerCommand(
      "maieutics.openSessionConversation",
      async (argument?: CommandArgument) => {
        const sessionId = unwrapSessionRef(argument) ?? conversations?.activeSessionId;
        conversations?.open(sessionId ?? (await (await clientOf()).session()).id);
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.resumeSessionFromTree",
      async (sessionId: string) => {
        const client = await clientOf();
        await client.resumeSession(sessionId);
        treeProvider.refresh();
        conversations?.open(sessionId);
      },
    ),
    vscode.commands.registerCommand(
      "maieutics.switchBranch",
      async (argument?: CommandArgument) => {
        const client = await clientOf();
        const currentId = unwrapSessionRef(argument) ?? conversations?.activeSessionId ??
          (await client.session()).id;
        const sessions = await client.listSessions().catch(() => []);
        const byId = new Map(sessions.map((session) => [session.id, session]));
        const current = byId.get(currentId);
        if (current === undefined) {
          await vscode.window.showInformationMessage(
            "Maieutics: this session has no stored branches.",
          );
          return;
        }

        // The family: everything connected through parent links. Both walks
        // are depth-bounded — the server caps chains at 64, and a corrupted
        // cyclic parent link must not spin the extension host.
        const parentOf = new Map(sessions.map((session) => [session.id, session.parentSessionId]));
        const depthOf = new Map<string, number>([[currentId, 0]]);
        let cursor = current.parentSessionId;
        for (let depth = 0; cursor !== undefined && byId.has(cursor) && depth < 64; depth++) {
          depthOf.set(cursor, (depthOf.get(cursor) ?? 0) - 1);
          cursor = parentOf.get(cursor);
        }
        for (const session of sessions) {
          let cursor: string | undefined = session.id;
          let depth = 0;
          while (cursor !== undefined && !depthOf.has(cursor) && depth < 16) {
            cursor = parentOf.get(cursor);
            depth++;
          }
          if (cursor !== undefined && depthOf.has(cursor)) {
            depthOf.set(session.id, (depthOf.get(cursor) ?? 0) + depth);
          }
        }

        const picks = sessions
          .filter((session) => session.id !== currentId && depthOf.has(session.id))
          .sort((a, b) => (depthOf.get(a.id) ?? 0) - (depthOf.get(b.id) ?? 0))
          .map((session) => ({
            label: `${session.parentSessionId === currentId ? "$(git-branch) " : ""}${
              sessionLabel(session)
            }`,
            description: `branch @ turn ${(session.forkPointSeq ?? 0) + 1}`,
            id: session.id,
          }));
        const parent = current.parentSessionId === undefined
          ? undefined
          : byId.get(current.parentSessionId);
        if (parent !== undefined) {
          picks.unshift({
            label: `$(arrow-up) ${sessionLabel(parent)}`,
            description: "parent conversation",
            id: parent.id,
          });
        }
        if (picks.length === 0) {
          await vscode.window.showInformationMessage(
            "Maieutics: no sibling branches.",
          );
          return;
        }

        const picked = await quickInputs.pick(picks, {
          placeHolder: `Switch this conversation to another branch (current: ${
            sessionLabel(current)
          })`,
        });
        if (picked === undefined) return;

        await client.resumeSession(picked.id);
        treeProvider.refresh();
        conversations?.open(picked.id);
      },
    ),
    vscode.commands.registerCommand("maieutics.mountSessionsFolder", async () => {
      const lens = await quickInputs.pick(
        [
          {
            label: "All Sessions",
            detail: "Every stored session",
            lens: "sessions" as SessionLens,
          },
          {
            label: "This Workspace",
            detail: "Sessions created in this workspace",
            lens: "workspace" as SessionLens,
          },
          {
            label: "Recent",
            detail: "The 20 most recently active sessions",
            lens: "recent" as SessionLens,
          },
        ],
        { placeHolder: "Which Maieutics sessions view should be mounted?" },
      );
      if (lens === undefined) return;

      // One Maieutics folder at a time: re-running the command with a different
      // lens replaces the mounted one instead of silently keeping it.
      const mountedIndex = vscode.workspace.workspaceFolders?.findIndex(
        (folder) => folder.uri.scheme === VfsScheme,
      ) ?? -1;
      if (mountedIndex >= 0) {
        vscode.workspace.updateWorkspaceFolders(mountedIndex, 1, {
          uri: lensFolderUri(lens.lens),
          name: `Maieutics ${lens.label}`,
        });
      } else {
        const insertAt = vscode.workspace.workspaceFolders?.length ?? 0;
        const added = vscode.workspace.updateWorkspaceFolders(insertAt, 0, {
          uri: lensFolderUri(lens.lens),
          name: `Maieutics ${lens.label}`,
        });
        if (!added) {
          await vscode.window.showErrorMessage(
            "Maieutics: the sessions folder could not be added to this workspace.",
          );
          return;
        }
      }

      await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Window, title: "Maieutics: syncing sessions" },
        () => syncSessions(),
      );
    }),
  );

  // A restored workspace that already contains a sessions folder must show its
  // files without the user running a command first. Best effort: an
  // unreachable server leaves the folder empty until a refresh.
  if (vscode.workspace.workspaceFolders?.some((folder) => folder.uri.scheme === VfsScheme)) {
    void syncSessions().catch((error) => output?.appendLine(`Session sync failed: ${error}`));
  }
}

export async function deactivate(): Promise<void> {
  connectionStartup?.abort();
  conversations?.dispose();
  await conversations?.settled();
  await stopConnection();
}

/** What session-scoped commands accept: an explicit id string, a webview context
 * payload (`data-vscode-context` passes `{ sessionId }`), or a legacy tree element. */
type CommandArgument =
  | string
  | { session?: { id: string; title?: string }; sessionId?: string }
  | undefined;

/** The run-activity surface: one status-bar item while any session has a run
 * in flight (click opens the Sessions view) and a tree refresh whenever the
 * busy set changes so the spinner badges follow. */
function registerActivitySurface(
  activity: {
    busySessions(): readonly string[];
    onDidChange(listener: () => void): { dispose(): void };
  },
  tree: { refresh(): void },
): vscode.Disposable[] {
  const item = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 95);
  item.name = "Maieutics Run Activity";
  item.command = "workbench.view.extension.maieutics";
  const refresh = () => {
    const busy = activity.busySessions();
    tree.refresh();
    if (busy.length === 0) {
      item.hide();
      return;
    }

    item.text = `$(sync~spin) Maieutics: ${busy.length} run${
      busy.length === 1 ? "" : "s"
    } in flight`;
    item.tooltip = "Maieutics: agent turn(s) running. Click to open the Sessions view.";
    item.show();
  };
  refresh();
  return [item, activity.onDidChange(refresh)];
}

/** The active-task quick pick (ADR 0028): lists the session's task-plane
 * resources — subagent child runs and timed-out one-shot terminal commands —
 * cancels working ones, and shows settled ones' bounded detail. Every action
 * re-opens the pick so the next screen is a fresh server read, not a local
 * guess; Esc leaves the surface. */
async function runTaskQuickPick(
  client: FrontendClient,
  sessionId: string,
  quickInputs: QuickInputCoordinator,
): Promise<void> {
  while (true) {
    const tasks = await client.listTasks(sessionId).then(
      (found) => found,
      (error: unknown) => {
        output?.appendLine(`Task list failed: ${error}`);
        return undefined;
      },
    );
    if (tasks === undefined) {
      // Most likely a server without the task plane yet, but any transport
      // failure lands here too — the output channel carries the real cause.
      await vscode.window.showErrorMessage(
        "Maieutics: the task list is unavailable on this server.",
      );
      return;
    }
    if (tasks.length === 0) {
      await vscode.window.showInformationMessage(`Maieutics: no active tasks. ${TasksEmptyHint}`);
      return;
    }

    const picked = await quickInputs.pick(taskPicks(tasks), {
      placeHolder: `Active tasks of session ${
        sessionId.slice(0, 12)
      } — pick a working task to cancel it, a settled one for detail`,
    });
    if (picked === undefined) return;
    if (picked.action.kind === "detail") {
      await showTaskDetail(picked.action.task);
      continue;
    }
    await cancelPickedTask(client, sessionId, picked.action.task);
  }
}

/** Cancels one picked task. Agent children cancel through the run endpoint,
 * which already resolves live child runs; every other authority goes through
 * the task plane's uniform cancel, so an unknown future kind still cancels by
 * URI. The wait is cooperative and may be slow (a stuck child keeps the
 * progress toast up); the refresh happens when the pick loop re-lists. */
async function cancelPickedTask(
  client: FrontendClient,
  sessionId: string,
  task: TaskListEntry,
): Promise<void> {
  if (task.kind === "terminal") {
    // Cancelling a one-shot closes its terminal session for real — confirm.
    const answer = await vscode.window.showWarningMessage(
      `Cancel one-shot terminal ${shortTaskId(task)}? This closes its terminal session.`,
      { modal: true },
      "Cancel Task",
    );
    if (answer !== "Cancel Task") return;
  }

  const cancellation = task.kind === "agent" && task.agent?.runId !== undefined
    ? client.cancelRun(task.agent.runId)
    : client.cancelTask(sessionId, task.uri);
  try {
    await vscode.window.withProgress(
      {
        location: vscode.ProgressLocation.Notification,
        title: `Maieutics: cancelling ${shortTaskId(task)}…`,
      },
      async () => {
        await cancellation;
      },
    );
  } catch (error) {
    const message = error instanceof FrontendError ? error.message : String(error);
    await vscode.window.showErrorMessage(`Maieutics: cancel failed — ${message}`);
  }
}

/** Shows one settled task's bounded detail: a report preview goes to the
 * output channel (modals choke on the 2000-character budget), short state
 * detail stays a modal. Never fetches a child transcript — the plane does
 * not expose one. */
async function showTaskDetail(task: TaskListEntry): Promise<void> {
  const text = taskDetailText(task);
  if (task.agent?.report !== undefined) {
    output?.appendLine(`— task detail —\n${text}`);
    output?.show(false);
    return;
  }
  await vscode.window.showInformationMessage(text, { modal: true });
}

function unwrapSessionRef(argument: CommandArgument): string | undefined {
  if (typeof argument === "string") return argument;
  return argument?.sessionId ?? argument?.session?.id;
}

/** Picks a session when a command carries no tree argument: the stored list
 * with display labels in server order, most recently active first. */
async function pickSession(
  client: FrontendClient,
  sessionId: string | undefined,
  placeHolder: string,
  quickInputs: QuickInputCoordinator,
): Promise<{ session: SessionLike } | undefined> {
  if (sessionId !== undefined) {
    const stored = await client.listSessions().catch(() => []);
    const match = stored.find((session) => session.id === sessionId);
    if (match) return { session: match };
    const active = await client.sessionInfo(sessionId).catch(() =>
      client.session().catch(() => undefined)
    );
    return active && active.id === sessionId
      ? { session: { id: active.id, turns: active.turns, lastActivityAt: "", title: active.title } }
      : undefined;
  }

  const sessions = await client.listSessions().catch(() => []);
  if (sessions.length === 0) {
    await vscode.window.showInformationMessage("Maieutics: no stored sessions yet.");
    return undefined;
  }
  const picked = await quickInputs.pick(
    sessions.map((session) => ({
      label: sessionLabel(session),
      description: pickDescription(session),
      session,
    })),
    { placeHolder },
  );
  return picked ? { session: picked.session } : undefined;
}

function pickDescription(session: SessionLike): string {
  const workspace = session.workspaceLabel ?? vscode.l10n.t(messages.workspaceUnassigned);
  return `${session.turns} turn(s) · ${workspace} · last active ${session.lastActivityAt}`;
}

/** Refreshes the descriptor cache and re-lists every mounted lens. Content
 * materializes on demand when a file is opened, so this stays one HTTP call. */
async function syncSessions(): Promise<void> {
  const synchronizer = sessionSynchronizer;
  if (!synchronizer) throw new Error("Session synchronization is not ready");
  await synchronizer.sync(true);
  refreshSessionsView?.();
}

function lensFolderUri(lens: SessionLens): vscode.Uri {
  return vscode.Uri.from({ scheme: VfsScheme, path: `/${lens}` });
}

async function handleWorkspaceTrustGranted(): Promise<void> {
  if (pendingPluginsBadge) void refreshPendingPluginsBadge(connection);
  if (!connection || connection.isDisposed) return;
  const owner = new AbortController();
  try {
    const session = await connection.client.session(owner.signal);
    const management = connection.client.management(session.id, owner.signal);
    const workspaceRoot = connection.agentHome ?? session.workspaceRoot;
    await management.setPluginsEnabled(true, workspaceRoot);
    await management.updatePermissions(trustedPermissionUpdate());
  } catch {
    // The next connection applies the configured preset.
  } finally {
    owner.abort();
  }
}

/** A non-blocking startup badge: a warning count of plugins awaiting declaration approval.
 * Untrusted workspaces hide it because plugins stay disabled there. */
async function refreshPendingPluginsBadge(handle: Connection | undefined): Promise<void> {
  if (!pendingPluginsBadge) return;
  if (!handle || handle.isDisposed || !vscode.workspace.isTrusted) {
    pendingPluginsBadge.hide();
    return;
  }
  try {
    const workspaceRoot = handle.agentHome ?? treeEnvironment.workspaceRoot;
    const { plugins } = await handle.client.plugins(
      undefined,
      workspaceRoot ? { workspaceRoot } : undefined,
    );
    const pending = plugins.filter((plugin) => plugin.approvalState === "PendingApproval").length;
    if (pending === 0) {
      pendingPluginsBadge.hide();
      return;
    }
    pendingPluginsBadge.text = `$(warning) Maieutics: ${pending} plugin approval${
      pending === 1 ? "" : "s"
    }`;
    pendingPluginsBadge.tooltip = "Plugins are waiting for declaration approval. Click to review.";
    pendingPluginsBadge.show();
  } catch {
    pendingPluginsBadge.hide();
  }
}

async function clientOf(waitForProjects = true): Promise<FrontendClient> {
  const attached = connecting !== undefined
    ? await connecting
    : connection ?? await startConnection();
  if (waitForProjects) await attached.waitForPendingProjects();
  if (connection !== attached || !attached.isAlive) {
    throw new Error("The connection changed during project registration.");
  }
  return attached.client;
}

function configuredConnectionMode(): ConnectionMode {
  const discoveryFile = vscode.workspace.getConfiguration().get<string>(DiscoveryFileSetting);
  return discoveryFile ? "attach" : "launch";
}

function configuredConnectionConfiguration(): ConnectionConfiguration {
  const settings = vscode.workspace.getConfiguration();
  const discoveryFile = settings.get<string>(DiscoveryFileSetting);
  if (discoveryFile) return { mode: "attach", discoveryFile: resolve(discoveryFile) };
  return {
    mode: "launch",
    executablePath: settings.get<string>(ExecutablePathSetting) ?? "maieutics",
  };
}

function editorProjectFolders(): readonly ProjectFolder[] {
  return (vscode.workspace.workspaceFolders ?? []).map((folder) => ({
    name: folder.name,
    uri: folder.uri,
  }));
}

function connectionDiagnosticsSnapshot(): ConnectionDiagnostics {
  const live = connection !== undefined && !connection.isDisposed ? connection : undefined;
  const statuses = live?.projectStatuses() ?? [];
  const folders: readonly ProjectFolderStatus[] = live &&
      (statuses.length > 0 || editorProjectFolders().length === 0)
    ? statuses
    : initialProjectStatuses(editorProjectFolders());
  return {
    phase: connectionPhase,
    mode: live?.mode ?? configuredConnectionMode(),
    ...(live?.agentHome ? { agentHome: live.agentHome } : {}),
    ...(connectionError ? { error: connectionError } : {}),
    folders,
  };
}

function refreshConnectionStatusBar(): void {
  if (!connectionBadge) return;
  const presentation = connectionStatusBar(connectionDiagnosticsSnapshot());
  connectionBadge.text = presentation.text;
  connectionBadge.tooltip = presentation.tooltip;
  connectionBadge.show();
}

function setConnectionPhase(phase: ConnectionPhase, error?: string): void {
  connectionPhase = phase;
  connectionError = error === undefined ? undefined : sanitizeDiagnostic(error);
  refreshConnectionStatusBar();
}

/** The extension owns startup even when a conversation cancels its own wait. */
function startConnection(): Promise<Connection> {
  if (connecting !== undefined) return connecting;
  const startup = new AbortController();
  connectionStartup = startup;
  setConnectionPhase("connecting");
  return connecting = openConnection(startup.signal).then(async (attached) => {
    await attachTrustedConnection(
      attached,
      () => vscode.workspace.isTrusted,
      (handle) => void refreshPendingPluginsBadge(handle),
    );
    connection = attached;
    attached.onDidExit((reason) => handleConnectionExit(attached, reason));
    if (!attached.isAlive) {
      connection = undefined;
      void attached.dispose().catch((error) =>
        output?.appendLine(
          `Kernel cleanup failed: ${sanitizeDiagnostic(String(error))}`,
        )
      );
      throw new Error("The Maieutics kernel exited during startup.");
    }
    setConnectionPhase("connected");
    await syncEditorProjects(attached);
    if (connection !== attached || !attached.isAlive) {
      throw new Error("The connection ended during startup.");
    }
    return attached;
  }).catch((error) => {
    // Forget the failed attempt so the next command retries instead of
    // replaying a stale rejection until an explicit restart.
    connecting = undefined;
    if (startup.signal.aborted) {
      setConnectionPhase("disconnected");
    } else {
      setConnectionPhase(
        "failed",
        error instanceof Error ? error.message : String(error),
      );
    }
    throw error;
  }).finally(() => {
    if (connectionStartup === startup) connectionStartup = undefined;
    refreshConnectionStatusBar();
  });
}

function handleConnectionExit(handle: Connection, reason: string): void {
  if (connection !== handle) return;
  connection = undefined;
  connecting = undefined;
  const detail = `The Maieutics kernel exited (${reason}).`;
  setConnectionPhase("failed", detail);
  output?.appendLine(detail);
  void handle.dispose().catch((error) => {
    output?.appendLine(`Kernel cleanup failed: ${sanitizeDiagnostic(String(error))}`);
  });
}

async function stopConnection(): Promise<void> {
  const startup = connectionStartup;
  startup?.abort();
  try {
    await connecting;
  } catch {
    if (!startup?.signal.aborted) {
      output?.appendLine("Kernel startup failed before connection shutdown.");
    }
  }
  try {
    await connection?.dispose();
  } finally {
    connection = undefined;
    connecting = undefined;
    setConnectionPhase("disconnected");
  }
}

const projectWarnings = new WeakMap<Connection, string>();

/** Project availability is advisory; a broken editor root must not disable the kernel. */
async function syncEditorProjects(handle: Connection): Promise<boolean> {
  const task = handle.syncProjects(editorProjectFolders());
  if (connection === handle) refreshConnectionStatusBar();
  try {
    await task;
    projectWarnings.delete(handle);
    return true;
  } catch (error) {
    if (handle.isDisposed) throw error;
    const warning = sanitizeDiagnostic(String(error));
    if (projectWarnings.get(handle) !== warning) {
      projectWarnings.set(handle, warning);
      output?.appendLine(`IDE project registration warning (kernel remains available): ${warning}`);
    }
    return false;
  } finally {
    if (connection === handle) refreshConnectionStatusBar();
  }
}

function reconnectConnection(): Promise<boolean> {
  if (reconnectAttempt !== undefined) return reconnectAttempt;
  const attempt = (async () => {
    let existing = connection !== undefined && connection.isAlive ? connection : undefined;
    if (
      existing !== undefined &&
      !sameConnectionConfiguration(existing.configuration, configuredConnectionConfiguration())
    ) {
      if (existing.mode === "launch") {
        output?.appendLine(
          "Reconnect requires an explicit server restart to apply a changed launch configuration.",
        );
        void Promise.resolve(
          vscode.window.showWarningMessage(
            "Maieutics: the launch configuration changed while the kernel is running. Use Restart Server to replace it.",
          ),
        ).catch((notificationError) => {
          output?.appendLine(`Restart notice failed: ${String(notificationError)}`);
        });
        refreshConnectionStatusBar();
        return false;
      }
      existing = undefined;
    }
    setConnectionPhase("connecting");
    try {
      if (existing !== undefined && !(await existing.verify())) existing = undefined;
      if (existing !== undefined) {
        await syncEditorProjects(existing);
        if (connection !== existing || !existing.isAlive) {
          throw new Error("The connection changed during reconnect.");
        }
      } else {
        if (connection !== undefined || connecting !== undefined) {
          await stopConnection();
        }
        setConnectionPhase("connecting");
        fsProvider?.reset();
        await clientOf();
        const attached = connection;
        if (!attached || !attached.isAlive) {
          throw new Error("The replacement connection is not available.");
        }
        await conversations?.resetInteractions();
      }
      const active = connection;
      if (!active || !active.isAlive) {
        throw new Error("The connection ended during reconnect.");
      }
      conversations?.reload();
      setConnectionPhase("connected");
      try {
        await syncSessions();
      } catch (error) {
        const detail = sanitizeDiagnostic(error instanceof Error ? error.message : String(error));
        output?.appendLine(`Session refresh after reconnect failed: ${detail}`);
        void Promise.resolve(
          vscode.window.showWarningMessage(
            `Maieutics: connected, but session refresh failed — ${detail}`,
          ),
        ).catch((notificationError) => {
          output?.appendLine(`Session warning failed: ${String(notificationError)}`);
        });
      }
      return true;
    } catch (error) {
      const detail = sanitizeDiagnostic(error instanceof Error ? error.message : String(error));
      setConnectionPhase("failed", detail);
      output?.appendLine(`Connection retry failed: ${detail}`);
      void Promise.resolve(
        vscode.window.showErrorMessage(`Maieutics: reconnecting failed — ${detail}`),
      ).catch((notificationError) => {
        output?.appendLine(`Reconnect notification failed: ${String(notificationError)}`);
      });
      return false;
    }
  })();
  reconnectAttempt = attempt;
  void attempt.finally(() => {
    if (reconnectAttempt === attempt) reconnectAttempt = undefined;
  });
  return attempt;
}

async function showConnectionDetails(quickInputs: QuickInputCoordinator): Promise<void> {
  const choice = await quickInputs.pick(
    connectionPickerItems(connectionDiagnosticsSnapshot()),
    {
      title: "Maieutics Connection",
      placeHolder: "Connection details and actions",
    },
  );
  switch (choice?.action) {
    case "reconnect":
      await reconnectConnection();
      break;
    case "showOutput":
      output?.show();
      break;
    case "openSettings":
      await vscode.commands.executeCommand(
        "workbench.action.openSettings",
        "@ext:ghostflyby.maieutics",
      );
      break;
  }
}

async function showConversationUsage(quickInputs: QuickInputCoordinator): Promise<void> {
  const panel = conversations?.activePanel;
  if (!panel) {
    await vscode.window.showInformationMessage(
      "Maieutics: open a conversation to inspect its usage.",
    );
    return;
  }
  const details = usageDetails(panel.usageInput());
  await quickInputs.pick(usagePickerItems(details), {
    title: "Conversation Usage",
    placeHolder: "Press Escape to close",
  });
}

async function openConnection(cancellation: AbortSignal): Promise<Connection> {
  const settings = vscode.workspace.getConfiguration();
  const discoveryFile = settings.get<string>(DiscoveryFileSetting);
  const executablePath = settings.get<string>(ExecutablePathSetting) ?? "maieutics";
  // Editor folders are project targets, while capabilities.workspaceRoot is the fixed Agent home.
  // They normally differ and must never be compared as a connection mismatch.
  treeEnvironment.caseInsensitive = platform() === "win32" || platform() === "darwin";
  const signal = AbortSignal.any([cancellation, AbortSignal.timeout(20_000)]);
  const workspaceRootStorage = extensionWorkspaceState === undefined ? undefined : {
    get: () => extensionWorkspaceState?.get<string>(WorkspaceRootStateKey),
    set: async (rootPath: string) => {
      await extensionWorkspaceState?.update(WorkspaceRootStateKey, rootPath);
    },
  };
  const workspaceLabel = () => currentWorkspaceAssociation()?.label;
  const handle = await connect({
    executablePath,
    discoveryFile: discoveryFile || undefined,
    workspaceRootStorage,
    workspaceLabel,
    signal,
  });
  try {
    const capabilities = await handle.capabilities(signal);
    let resolvedWorkspaceRoot = capabilities.workspaceRoot;
    if (capabilities.workspaces?.version === 1) {
      const label = workspaceLabel();
      const savedRoot = workspaceRootStorage?.get()?.trim();
      let ensured;
      if (savedRoot) {
        try {
          ensured = await handle.client.createOrOpenWorkspace(
            { rootPath: savedRoot, label },
            signal,
          );
        } catch (error) {
          if (signal.aborted) throw error;
          ensured = undefined;
        }
      }
      ensured ??= await handle.client.createOrOpenWorkspace({ label }, signal);
      await workspaceRootStorage?.set(ensured.rootPath);
      resolvedWorkspaceRoot = ensured.rootPath;
    }
    treeEnvironment.workspaceRoot = resolvedWorkspaceRoot ?? capabilities.workspacesRoot;
    treeEnvironment.workspaceOwnershipSupported = capabilities.workspaceOwnership?.version === 1;
    updateWorkspaceScopeContext();
    refreshSessionsView?.();
    output?.appendLine(`Connected to ${sanitizeDiagnostic(handle.client.baseUrl)}.`);
    return handle;
  } catch (error) {
    await handle.dispose();
    throw error;
  }
}
