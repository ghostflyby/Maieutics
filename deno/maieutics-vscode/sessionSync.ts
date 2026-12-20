import type { FrontendClient } from "./client.ts";
import type { StoredSession } from "../maieutics-frontend/frontendProtocol.ts";

/** Owns the shared session list request and its last accepted result. */
export class SessionSynchronizer {
  private sequence = 0;
  private owner: AbortController | undefined;
  private current: Promise<readonly StoredSession[]> | undefined;
  private latest: readonly StoredSession[] | undefined;
  private latestIncludeArchived = false;
  constructor(
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly onStored: (sessions: readonly StoredSession[]) => void,
  ) {}
  cached(includeArchived: boolean): readonly StoredSession[] | undefined {
    if (includeArchived && !this.latestIncludeArchived) return undefined;
    return this.latest;
  }
  sync(includeArchived: boolean): Promise<readonly StoredSession[]> {
    this.owner?.abort();
    const owner = new AbortController();
    this.owner = owner;
    const sequence = ++this.sequence;
    const current = this.load(owner, sequence, includeArchived);
    this.current = current;
    return current;
  }
  private async load(
    owner: AbortController,
    sequence: number,
    includeArchived: boolean,
  ): Promise<readonly StoredSession[]> {
    try {
      const client = await this.clientOf();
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
