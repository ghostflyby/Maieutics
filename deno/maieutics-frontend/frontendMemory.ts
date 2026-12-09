import type { ManagementRequest } from "./frontendManagement.ts";

/** One user- or project-scoped persistent memory note. */
export interface MemoryNote {
  id: string;
  scope: "user" | "project";
  text: string;
  createdAt: string;
  updatedAt: string;
}

/** The memory snapshot: both scopes in one ordered list. */
export interface MemorySnapshot {
  notes: MemoryNote[];
}

export interface MemoryWriteRequest {
  scope: "user" | "project";
  id?: string;
  text: string;
}

/** Minimal client for the session-addressed persistent memory inspector. */
export function memoryClient(
  request: ManagementRequest,
  sessionId: string,
  signal: AbortSignal,
) {
  const session = `/v1/agent/sessions/${encodeURIComponent(sessionId)}`;
  return {
    list: () => request<MemorySnapshot>(`${session}/memory`, signal),
    write: (body: MemoryWriteRequest) =>
      request<{ note: MemoryNote }>(`${session}/memory`, signal, "POST", body),
    remove: (note: MemoryNote) =>
      request<{ deleted: boolean }>(
        `${session}/memory/${encodeURIComponent(note.id)}?scope=${encodeURIComponent(note.scope)}`,
        signal,
        "DELETE",
      ),
  };
}
