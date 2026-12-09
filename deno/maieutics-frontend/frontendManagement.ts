import type { SessionProfile } from "./frontendProtocol.ts";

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
  plugins: { id: string; name: string; state: string; workers: number }[];
  sandbox?: {
    mode: string;
    launcherAvailable: boolean;
    launcher?: string;
    detail: string;
  };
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

export type ManagementRequest = <T>(
  path: string,
  signal: AbortSignal,
  method?: "POST" | "DELETE",
  body?: unknown,
) => Promise<T>;

export function managementClient(
  request: ManagementRequest,
  sessionId: string,
  signal: AbortSignal,
) {
  const session = `/v1/agent/sessions/${encodeURIComponent(sessionId)}`;
  const plugin = (id: string) => `/v1/plugins/${encodeURIComponent(id)}`;
  const change = (id: string) => `${session}/changes/${encodeURIComponent(id)}`;
  return {
    status: () => request<ManagementSnapshot>(`${session}/management`, signal),
    declaration: (id: string) => request<PluginDeclaration>(`${plugin(id)}/declaration`, signal),
    approve: (review: PluginDeclaration) =>
      request<PluginDeclaration>(`${plugin(review.id)}/approval`, signal, "POST", {
        fingerprint: review.fingerprint,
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
  };
}
