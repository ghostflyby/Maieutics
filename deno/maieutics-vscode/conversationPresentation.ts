import type { FrontendClient } from "./client.ts";
import { OutputRenderingBridge } from "./outputRendering.ts";
import { AttachmentUploadGateway } from "./attachmentUploadGateway.ts";
import { WebviewActorServer } from "./webviewActorServer.ts";
import { UiBridgeViews } from "./uiBridge.ts";
import { waitForStartup } from "./startupWait.ts";

interface Options {
  readonly sessionId: string;
  readonly generation: string;
  readonly signal: AbortSignal;
  client(): Promise<FrontendClient>;
  post(message: unknown): Promise<void>;
  /** Raw Webview delivery for Actor frames (the envelope is added by the server). */
  postFrame(message: unknown): void | PromiseLike<unknown>;
  externalUri(url: string): Promise<string>;
  writeClipboard(text: string): Promise<void>;
  log(message: string): void;
}

/** Owns the rendering and binary form bridges for one document generation. */
export class ConversationPresentation {
  private readonly uploads: AttachmentUploadGateway;
  private readonly rendering: OutputRenderingBridge;
  private readonly actors: WebviewActorServer<object>;
  private readonly forms: UiBridgeViews<object>;
  private readonly owner = {};
  private closing: Promise<void> | undefined;
  constructor(private readonly options: Options) {
    this.uploads = new AttachmentUploadGateway(options);
    this.rendering = new OutputRenderingBridge({
      writeClipboard: options.writeClipboard,
      render: async (documentId, text, cancellation, template, vue, assistant, progressive) => {
        const signal = AbortSignal.any([cancellation, options.signal]);
        const client = await waitForStartup(options.client(), signal);
        const capabilities = await client.capabilities(signal);
        if (
          capabilities.rendering?.version !== 1 ||
          (template && capabilities.rendering.templateVersion !== 1) ||
          (vue && capabilities.rendering.vueVersion !== 1)
        ) return undefined;
        return await client.renderMarkdown(
          documentId,
          text,
          signal,
          template,
          vue,
          assistant && capabilities.rendering.assistantVersion === 1 &&
            (!progressive?.streaming || capabilities.rendering.progressiveVersion === 1),
          capabilities.rendering.progressiveVersion === 1 ? progressive : undefined,
        );
      },
      post: options.post,
      log: options.log,
    });
    this.forms = new UiBridgeViews({
      session: () => options.sessionId,
      visible: () => !options.signal.aborted,
      connect: async (sessionId, cancellation) => {
        const signal = AbortSignal.any([cancellation, options.signal]);
        const client = await waitForStartup(options.client(), signal);
        const capabilities = await client.capabilities(signal);
        if (!capabilities.comm) throw new Error("comm_unavailable");
        return client.commSocket(sessionId, { signal });
      },
      post: (_owner, message) => this.actors.post(message),
      log: options.log,
    });
    this.actors = new WebviewActorServer({
      generation: options.generation,
      owner: this.owner,
      handleFormMessage: (owner, message) => this.forms.handleRendererMessage(owner, message),
      post: options.postFrame,
      signal: options.signal,
      log: options.log,
    });
  }
  uploadSource(): Promise<string> {
    return this.uploads.uploadSource(this.options.signal);
  }
  offerUpload(
    signal: AbortSignal,
    maxBytes: number,
    handle: (stream: ReadableStream<Uint8Array>, signal: AbortSignal) => Promise<unknown>,
  ): Promise<string> {
    return this.uploads.offerUpload(
      AbortSignal.any([signal, this.options.signal]),
      maxBytes,
      handle,
    );
  }
  receiveActor(value: unknown): boolean {
    if (this.options.signal.aborted) return false;
    return this.actors.receive(value);
  }
  openActors(): void {
    if (!this.options.signal.aborted) this.actors.open();
  }
  async receive(message: unknown): Promise<void> {
    if (this.options.signal.aborted) return;
    await this.rendering.handle(message, { waitForIdle: false });
  }
  dispose(): Promise<void> {
    this.closing ??= (async () => {
      const results = await Promise.allSettled([
        this.rendering.dispose(),
        this.actors.dispose(),
        this.forms.dispose(),
        this.uploads.dispose(),
      ]);
      const errors = results.flatMap((result) =>
        result.status === "rejected" ? [result.reason] : []
      );
      if (errors.length) {
        throw new AggregateError(errors, "Conversation presentation cleanup failed");
      }
    })();
    return this.closing;
  }
}
