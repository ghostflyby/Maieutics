import type { FrontendClient } from "./client.ts";
import type { StoredSession } from "../maieutics-frontend/frontendProtocol.ts";

/** Owns the shared session list request and its last accepted result. */
export class SessionSynchronizer {
  private sequence = 0;
  private owner: AbortController | undefined;
  private current: Promise<readonly StoredSession[]> | undefined;
  private currentIncludeArchived = false;
  private currentSettled = true;
  private latest: readonly StoredSession[] | undefined;
  private latestIncludeArchived = false;
  constructor(
    private readonly clientOf: (syncProjects?: boolean) => Promise<FrontendClient>,
    private readonly onStored: (sessions: readonly StoredSession[]) => void,
  ) {}
  cached(includeArchived: boolean): readonly StoredSession[] | undefined {
    if (includeArchived && !this.latestIncludeArchived) return undefined;
    return this.latest;
  }
  get syncing(): boolean {
    return this.current !== undefined && !this.currentSettled;
  }
  pending(includeArchived: boolean): Promise<readonly StoredSession[]> | undefined {
    if (!this.syncing) return undefined;
    if (includeArchived && !this.currentIncludeArchived) return undefined;
    return this.current;
  }
  sync(includeArchived: boolean, syncProjects = true): Promise<readonly StoredSession[]> {
    this.owner?.abort();
    const owner = new AbortController();
    this.owner = owner;
    const sequence = ++this.sequence;
    const current = this.load(owner, sequence, includeArchived, syncProjects);
    this.current = current;
    this.currentIncludeArchived = includeArchived;
    this.currentSettled = false;
    const settle = () => {
      if (this.current === current) this.currentSettled = true;
    };
    current.then(settle, settle);
    return current;
  }
  private async load(
    owner: AbortController,
    sequence: number,
    includeArchived: boolean,
    syncProjects: boolean,
  ): Promise<readonly StoredSession[]> {
    try {
      const client = await this.clientOf(syncProjects);
      const sessions = await client.listSessions(owner.signal, includeArchived);
      if (sequence !== this.sequence) return await this.current!;
      this.latest = sessions;
      this.latestIncludeArchived = includeArchived;
      this.onStored(sessions);
      return sessions;
    } catch (error) {
      if (sequence !== this.sequence) return await this.current!;
      throw error;
    }
  }
}
