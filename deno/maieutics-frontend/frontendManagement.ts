import type {
  PluginsResponse,
  PluginStatus,
  SessionProfile,
  WorkspaceCreateRequest,
  WorkspaceInfo,
  WorkspaceList,
} from "./frontendProtocol.ts";

export interface ManagementSnapshot {
  configurationVersion: number;
  reloadOutcome: string;
  reloadAttempt: number;
  profile: SessionProfile;
  workspaceRoot: string;
  projects: { name: string; path: string; state: string }[];
  mcp: {
    id: string;
    transport: string;
    state: string;
    availableTools: number;
    totalTools: number;
  }[];
  permissions: {
    kind: string;
    allowAll: boolean;
    denyAll: boolean;
    allows: number;
    denies: number;
  }[];
  pluginHostState: string;
  plugins: PluginStatus[];
  pluginRecommendations?: PluginRecommendation[];
  sandbox?: SandboxStatus;
  prompts?: PromptOrchestration;
  subagentProfiles?: {
    name: string;
    source: string;
    isBuiltIn: boolean;
    enabled: boolean;
  }[];
}

export interface PluginRecommendation {
  name: string;
  source: string;
  ref?: string;
  rationale?: string;
  pluginId?: string;
  installed: boolean;
  approved: boolean;
}

export interface PromptOrchestration {
  contributors: {
    id: string;
    source: string;
    sourceKind: string;
    phase: string;
    priority: number;
    enabled: boolean;
    maxCharacters?: number;
  }[];
  latestReport?: {
    composedAt: string;
    runKind: string;
    baseCharacters: number;
    totalCharacters: number;
    maxInstructionCharacters: number;
    entries: {
      id: string;
      source: string;
      name: string;
      sourceKind: string;
      phase: string;
      effectivePriority: number;
      status: string;
      reason?: string;
      characters: number;
      truncated: boolean;
    }[];
  };
}

export interface SandboxStatus {
  mode: string;
  launcherAvailable: boolean;
  launcher?: string;
  detail: string;
  readMode?: string;
  writableRoots: string[];
  protectedReadPaths: string[];
}

export interface PermissionPattern {
  pattern: string;
  sources: string[];
}

export interface PermissionRule {
  scope: "workspace" | "process" | "web" | "repl";
  kind: string;
  allowAll: boolean;
  denyAll: boolean;
  allow: PermissionPattern[];
  deny: PermissionPattern[];
}

export interface PermissionReport {
  sessionId: string;
  preset: string;
  configuredPreset: string;
  presetOverridden: boolean;
  hasSessionOverride: boolean;
  rules: PermissionRule[];
}

export interface PermissionPatternInput {
  kind: string;
  pattern: string;
}

export interface PermissionUpdate {
  preset?: string;
  resetPreset?: boolean;
  session?: {
    clear?: boolean;
    allow?: PermissionPatternInput[];
    deny?: PermissionPatternInput[];
    removeAllow?: PermissionPatternInput[];
    removeDeny?: PermissionPatternInput[];
  };
}

export interface ApprovalEntry {
  id: string;
  tool: string;
  classification?: { readOnly: boolean; destructive: boolean };
  scope?: { kind: string; value: string };
}

export interface DeclarationItem {
  kind: string;
  name: string;
  value?: string;
}

export interface PluginDeclaration {
  id: string;
  name: string;
  state: string;
  fingerprint: string;
  approvedFingerprint?: string;
  proposed: DeclarationItem[];
  approved?: DeclarationItem[];
}

export interface FileChange {
  id: string;
  runId: string;
  path: string;
  beforeRevision: string;
  afterRevision: string;
  canRevert: boolean;
  reverted: boolean;
}

export interface FileReview {
  file: FileChange;
  diff?: string;
  diffTruncated: boolean;
  beforePreview: string;
  afterPreview: string;
  previewTruncated: boolean;
}

export interface CheckpointSummary {
  id: string;
  runId: string;
  createdAt: string;
  complete: boolean;
  incompleteReason?: string;
  fileCount: number;
  totalBytes: number;
  restored: boolean;
  revision: string;
}

export interface CheckpointFile {
  path: string;
  beforeRevision: string;
  afterRevision: string;
  canRestore: boolean;
  diff?: string;
  diffTruncated: boolean;
  beforePreview: string;
  afterPreview: string;
  previewTruncated: boolean;
}

export interface GitPath {
  path: string;
  status: string;
  staged: boolean;
  unstaged: boolean;
  untracked: boolean;
  conflicted: boolean;
}

export interface GitRepository {
  root: string;
  name: string;
  clean: boolean;
  truncated: boolean;
  branch?: string;
  ahead?: number;
  behind?: number;
  affected: GitPath[];
}

export interface GitStatus {
  available: boolean;
  detail?: string;
  repositories: GitRepository[];
}

export interface CheckpointReview {
  checkpoint: CheckpointSummary;
  files: CheckpointFile[];
  git?: GitStatus;
}

export interface CheckpointRestoreResponse {
  checkpoint: CheckpointSummary;
  git?: GitStatus;
}

export type ManagementRequest = <T>(
  path: string,
  signal: AbortSignal,
  method?: "POST" | "PUT" | "DELETE",
  body?: unknown,
) => Promise<T>;

export function managementClient(
  request: ManagementRequest,
  sessionId: string,
  signal: AbortSignal,
) {
  const session = `/v1/agent/sessions/${encodeURIComponent(sessionId)}`;
  const sessionQuery = `sessionId=${encodeURIComponent(sessionId)}`;
  const plugin = (id: string) => `/v1/plugins/${encodeURIComponent(id)}`;
  const change = (id: string) => `${session}/changes/${encodeURIComponent(id)}`;
  return {
    status: () => request<ManagementSnapshot>(`${session}/management`, signal),
    reloadMcp: () => request<ManagementSnapshot>(`${session}/mcp/reload`, signal, "POST"),
    declaration: (id: string) =>
      request<PluginDeclaration>(`${plugin(id)}/declaration?${sessionQuery}`, signal),
    approve: (review: PluginDeclaration) =>
      request<PluginDeclaration>(`${plugin(review.id)}/approval?${sessionQuery}`, signal, "POST", {
        fingerprint: review.fingerprint,
      }),
    revokePlugin: (id: string) =>
      request<PluginDeclaration>(`${plugin(id)}/approval?${sessionQuery}`, signal, "DELETE"),
    plugins: () =>
      request<PluginsResponse>(
        `/v1/plugins?${sessionQuery}`,
        signal,
      ),
    updatePluginSettings: (pluginId: string, settings: Record<string, unknown>) =>
      request<{ schema?: Record<string, unknown>; settings?: Record<string, unknown> }>(
        `${plugin(pluginId)}/settings?${sessionQuery}`,
        signal,
        "PUT",
        { settings },
      ),
    permissions: () => request<PermissionReport>(`${session}/permissions`, signal),
    updatePermissions: (update: PermissionUpdate) =>
      request<PermissionReport>(`${session}/permissions`, signal, "PUT", update),
    approvals: () => request<{ approvals: ApprovalEntry[] }>(`${session}/approvals`, signal),
    revokeApproval: (id: string) =>
      request<void>(`${session}/approvals/${encodeURIComponent(id)}`, signal, "DELETE"),
    sandbox: () =>
      request<SandboxStatus>(
        `/v1/sandbox/status?sessionId=${encodeURIComponent(sessionId)}`,
        signal,
      ),
    setPluginsEnabled: (enabled: boolean, workspaceRoot?: string) =>
      request<PluginStatus[]>(
        "/v1/plugins/enabled",
        signal,
        "PUT",
        workspaceRoot === undefined ? { enabled } : { enabled, workspaceRoot },
      ),
    workspaces: () => request<WorkspaceList>("/v1/workspaces", signal),
    createOrOpenWorkspace: (body: WorkspaceCreateRequest) =>
      request<WorkspaceInfo>("/v1/workspaces", signal, "POST", body),
    mountWorkspaceProject: (workspaceRoot: string, path: string, alias?: string) =>
      request<WorkspaceInfo>("/v1/workspaces/projects/mount", signal, "POST", {
        workspaceRoot,
        path,
        ...(alias ? { alias } : {}),
      }),
    unmountWorkspaceProject: (workspaceRoot: string, name: string) =>
      request<WorkspaceInfo>("/v1/workspaces/projects/unmount", signal, "POST", {
        workspaceRoot,
        name,
      }),
    changes: (runId?: string) =>
      request<FileChange[]>(
        `${session}/changes${runId ? `?runId=${encodeURIComponent(runId)}` : ""}`,
        signal,
      ),
    review: (id: string) => request<FileReview>(change(id), signal),
    revert: (file: FileChange) =>
      request<FileChange>(`${change(file.id)}/revert`, signal, "POST", {
        expectedRevision: file.afterRevision,
      }),
    checkpoints: (runId?: string) =>
      request<CheckpointSummary[]>(
        `${session}/checkpoints${runId ? `?runId=${encodeURIComponent(runId)}` : ""}`,
        signal,
      ),
    reviewCheckpoint: (id: string) =>
      request<CheckpointReview>(`${session}/checkpoints/${encodeURIComponent(id)}`, signal),
    restoreCheckpoint: (checkpoint: CheckpointSummary) =>
      request<CheckpointRestoreResponse>(
        `${session}/checkpoints/${encodeURIComponent(checkpoint.id)}/restore`,
        signal,
        "POST",
        { expectedRevision: checkpoint.revision },
      ),
    forkCheckpoint: (checkpoint: CheckpointSummary) =>
      request<{ id: string; title?: string }>(`${session}/fork`, signal, "POST", {
        runId: checkpoint.runId,
        checkpoint: { id: checkpoint.id, expectedRevision: checkpoint.revision },
      }),
    gitStatus: () => request<GitStatus>(`${session}/workspace/git`, signal),
  };
}
