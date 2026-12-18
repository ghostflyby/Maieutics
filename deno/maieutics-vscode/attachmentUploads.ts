import { waitForStartup } from "./startupWait.ts";
import type { FrontendClient } from "./client.ts";
type Client = Pick<FrontendClient, "baseUrl" | "issueUpload" | "revokeUploads">;

/** A single Webview generation owns its scoped grants and the outstanding mint requests. */
export class AttachmentUploads {
  readonly #view = crypto.randomUUID();
  readonly #pending = new Set<Promise<void>>();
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
  async offerUpload(signal: AbortSignal): Promise<{ url: string; grant: string; attempt: string }> {
    const admission = AbortSignal.any([signal, this.options.signal, AbortSignal.timeout(5000)]);
    admission.throwIfAborted();
    if (!this.#endpoint) throw new Error("Upload unavailable");
    const url = await waitForStartup(this.#endpoint, admission);
    admission.throwIfAborted();
    if (!this.#client || this.#closing) throw new Error("Upload unavailable");
    this.#issued = true;
    const attempt = crypto.randomUUID();
    const done = Promise.withResolvers<void>();
    this.#pending.add(done.promise);
    try {
      const grant = await this.#client.issueUpload(
        this.options.sessionId,
        this.#view,
        admission,
        attempt,
      );
      admission.throwIfAborted();
      if (this.#closing) throw new Error("View closed");
      return { url, grant, attempt };
    } catch (error) {
      if (!this.#closing) await this.revokeAttempt(attempt);
      throw error;
    } finally {
      this.#pending.delete(done.promise);
      done.resolve();
    }
  }
  async revokeAttempt(attempt: string): Promise<void> {
    if (!this.#client || this.#closing) return;
    if (!/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(attempt)) {
      throw new Error("Invalid upload attempt");
    }
    await this.#client.revokeUploads(
      this.options.sessionId,
      this.#view,
      AbortSignal.timeout(5000),
      attempt,
    );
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
