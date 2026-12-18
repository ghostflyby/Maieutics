import { waitForStartup } from "./startupWait.ts";
import type { FrontendClient } from "./client.ts";
type Client = Pick<FrontendClient, "baseUrl" | "issueUpload" | "revokeUploads">;

/** A single Webview generation owns its scoped grants and the outstanding mint requests. */
export class AttachmentUploads {
  readonly #view = crypto.randomUUID();
  readonly #pending = new Set<Promise<string>>();
  #closing?: Promise<void>;
  #endpoint?: Promise<string>;
  #client?: Client;
  #issued = false;
  constructor(
    private readonly options: {
      sessionId: string;
      signal: AbortSignal;
      client(): Promise<Client>;
      externalUri(url: string): Promise<string>;
    },
  ) {}

  async #resolve(): Promise<string> {
    const client = await waitForStartup(this.options.client(), this.options.signal);
    this.options.signal.throwIfAborted();
    const url = new URL(
      await this.options.externalUri(new URL("/attachment-upload", client.baseUrl).href),
    );
    if (
      url.username || url.password || url.hash || url.search ||
      !(url.protocol === "https:" ||
        url.protocol === "http:" && ["127.0.0.1", "localhost", "[::1]"].includes(url.hostname))
    ) {
      throw new Error("Unsafe upload endpoint");
    }
    this.options.signal.throwIfAborted();
    this.#client = client;
    return url.href;
  }
  async uploadSource(): Promise<string> {
    this.#endpoint ??= this.#resolve();
    return new URL(await this.#endpoint).origin;
  }
  async offerUpload(signal: AbortSignal): Promise<{ url: string; grant: string }> {
    signal.throwIfAborted();
    const url = await this.#endpoint;
    this.options.signal.throwIfAborted();
    if (!url || !this.#client || this.#closing) throw new Error("Upload unavailable");
    this.#issued = true;
    const issue = this.#client.issueUpload(
      this.options.sessionId,
      this.#view,
      AbortSignal.timeout(5000),
    );
    this.#pending.add(issue);
    try {
      const grant = await issue;
      signal.throwIfAborted();
      this.options.signal.throwIfAborted();
      if (this.#closing) throw new Error("View closed");
      return { url, grant };
    } finally {
      this.#pending.delete(issue);
    }
  }
  dispose(): Promise<void> {
    return this.#closing ??= (async () => {
      await Promise.allSettled([...this.#pending]);
      if (this.#client && this.#issued) {
        await this.#client.revokeUploads(
          this.options.sessionId,
          this.#view,
          AbortSignal.timeout(5000),
        );
      }
    })();
  }
}
