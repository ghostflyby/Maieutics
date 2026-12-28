import type { FrontendClient } from "./client.ts";
import { OutputRenderingBridge } from "./outputRendering.ts";
import { AttachmentUploads } from "./attachmentUploads.ts";
import type { WebviewActorServer } from "./webviewActorServer.ts";
import { UiBridgeViews } from "./uiBridge.ts";
import { waitForStartup } from "./startupWait.ts";
import type { FormRendererMessage } from "../maieutics-output-client/formBridge.ts";
import type { OutputResponse } from "../maieutics-output-client/types.d.ts";

interface Options {
  readonly sessionId: string;
  readonly signal: AbortSignal;
  client(): Promise<FrontendClient>;
  readonly actors: WebviewActorServer;
  externalUri(url: string): Promise<string>;
  writeClipboard(text: string): Promise<void>;
  log(message: string): void;
}

/** Owns the rendering and binary form bridges for one document generation. */
export class ConversationPresentation {
  private readonly uploads: AttachmentUploads;
  private readonly rendering: OutputRenderingBridge;
  private readonly forms: UiBridgeViews<object>;
  private readonly owner = {};
  private closing: Promise<void> | undefined;
  constructor(private readonly options: Options) {
    this.uploads = new AttachmentUploads(options);
    this.rendering = new OutputRenderingBridge({
      writeClipboard: options.writeClipboard,
      render: async (
        documentId,
        text,
        cancellation,
        template,
        vue,
        assistant,
        progressive,
        replyId,
      ) => {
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
          replyId,
          {
            sessionId: options.sessionId,
            ...(replyId ? { interactionId: replyId } : {}),
            theme: document.body.classList.contains("vscode-high-contrast")
              ? "high-contrast"
              : document.body.classList.contains("vscode-dark")
              ? "dark"
              : "light",
          },
        );
      },
      post: (message) => options.actors.postView("presentation", message as OutputResponse),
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
      post: (_owner, message) => options.actors.notifyView("form", message as FormRendererMessage),
      log: options.log,
    });
  }
  /** Serves the host form surface; the connection immediately precedes this instance. */
  async handleFormMessage(message: unknown): Promise<void> {
    if (this.options.signal.aborted) return;
    await this.forms.handleRendererMessage(this.owner, message);
  }
  uploadSource(): Promise<string> {
    return this.uploads.uploadSource();
  }
  revokeUpload(attempt: string) {
    return this.uploads.revokeAttempt(attempt);
  }
  offerUpload(signal: AbortSignal) {
    return this.uploads.offerUpload(signal);
  }
  async receive(message: unknown): Promise<void> {
    if (this.options.signal.aborted) return;
    await this.rendering.handle(message, { waitForIdle: false });
  }
  dispose(): Promise<void> {
    this.closing ??= (async () => {
      const results = await Promise.allSettled([
        this.rendering.dispose(),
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
