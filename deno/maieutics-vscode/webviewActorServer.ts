/**
 * Extension Host endpoint of the trusted Webview Actor connection.
 *
 * The connection rides VS Code's structured-clone `postMessage` channel:
 * frames are enveloped by {@link actorEnvelope}, so view protocol messages and
 * Actor traffic share one channel without a loopback socket or binary graph
 * codec. The connection and its handshake budget begin at {@link open} (the
 * Webview's `ready` request), so a background or not-yet-loaded document cannot
 * time out; early frames wait in a bounded inbox.
 */
import {
  type ActorConnection,
  ActorTransportError,
  createActorConnection,
  type MessageTransport,
  messageTransport,
  type Remote,
} from "@maieutics/plugin-sdk/actor/browser";
import {
  ACTOR_ENVELOPE,
  actorEnvelope,
  type ConversationActors,
  type FormSurfaceUpdates,
  readActorEnvelope,
} from "./actorProtocol.ts";
import { FORM_RENDERER_SOURCE } from "../maieutics-output-client/formBridge.ts";

const MAX_QUEUED_FRAMES = 256;
const MAX_PENDING_CALLS = 128;
const MAX_INBOUND_BYTES = 4 * 1024 * 1024;
const MAX_IDENTITY = 1024;
const MAX_ATTACHMENTS = 128;

export interface WebviewActorServerOptions<Owner> {
  /** Panel document generation; frames from any other generation are dropped. */
  readonly generation: string;
  /** Handshake budget starts when the Webview is ready, not when the panel is created. */
  readonly handshakeTimeoutMs?: number;
  readonly owner: Owner;
  /** Session-bound form bridge owned by this editor generation. */
  handleFormMessage(owner: Owner, message: unknown): Promise<void>;
  /** Raw Webview delivery; the envelope is added by this endpoint. */
  post(message: unknown): void | PromiseLike<unknown>;
  readonly signal: AbortSignal;
  log(message: string): void;
}

/** One connection generation: owned by the panel view, never replayed. */
export class WebviewActorServer<Owner> {
  readonly #inbox: unknown[] = [];
  readonly #pendingPosts: unknown[] = [];
  readonly #failures: unknown[] = [];
  readonly #attachments = new Map<string, string>();
  #transport: MessageTransport | undefined;
  #connection: ActorConnection<ConversationActors> | undefined;
  #view: Remote<FormSurfaceUpdates> | undefined;
  #opened = false;
  #closed = false;
  #closing: Promise<void> | undefined;

  constructor(private readonly options: WebviewActorServerOptions<Owner>) {}

  /** The handshake timer starts only once the Webview document is ready. */
  #start(): void {
    const transport = messageTransport({
      maxChannels: 8,
      maxPendingMessages: MAX_PENDING_CALLS * 2,
      maxPendingBytes: MAX_INBOUND_BYTES,
      send: (frame) => this.#send(frame),
    });
    const connection = createActorConnection<ConversationActors>(transport, {
      actors: {
        forms: {
          mount: async (modelId, viewId) => {
            attachment(modelId, viewId);
            const previous = this.#attachments.get(viewId);
            if (previous === undefined && this.#attachments.size >= MAX_ATTACHMENTS) {
              throw new ActorTransportError("capacity", "Form attachment budget exceeded");
            }
            this.#attachments.set(viewId, modelId);
            try {
              await this.options.handleFormMessage(this.options.owner, {
                source: FORM_RENDERER_SOURCE,
                type: "mount",
                modelId,
                viewId,
              });
            } catch (error) {
              if (previous === undefined) this.#attachments.delete(viewId);
              else this.#attachments.set(viewId, previous);
              throw error;
            }
          },
          unmount: async (modelId, viewId) => {
            attachment(modelId, viewId);
            if (this.#attachments.get(viewId) !== modelId) return;
            this.#attachments.delete(viewId);
            await this.options.handleFormMessage(this.options.owner, {
              source: FORM_RENDERER_SOURCE,
              type: "unmount",
              modelId,
              viewId,
            });
          },
          event: async (modelId, viewId, name, payload) => {
            attachment(modelId, viewId);
            if (this.#attachments.get(viewId) !== modelId) {
              throw new ActorTransportError("protocol", "Form action has no mounted attachment");
            }
            if (name !== "submit" && name !== "cancel") {
              throw new ActorTransportError("protocol", "Invalid form event");
            }
            await this.options.handleFormMessage(this.options.owner, {
              source: FORM_RENDERER_SOURCE,
              type: "event",
              modelId,
              viewId,
              name,
              ...(payload === undefined ? {} : { payload }),
            });
          },
        },
      },
      signal: this.options.signal,
      handshakeTimeoutMs: this.options.handshakeTimeoutMs,
      maxPendingCalls: MAX_PENDING_CALLS,
    });
    this.#transport = transport;
    this.#connection = connection;
    if (this.#closed) connection.close();
  }

  /** Consumes one Webview message; false means it belongs to the view protocol. */
  receive(value: unknown): boolean {
    const envelope = readActorEnvelope(value);
    if (envelope === undefined) return false;
    if (this.#closed || envelope.generation !== this.options.generation) return true;
    if (!this.#opened) {
      this.#enqueue(this.#inbox, envelope[ACTOR_ENVELOPE], "Webview Actor inbound queue exceeded.");
      return true;
    }
    this.#deliver(envelope[ACTOR_ENVELOPE]);
    return true;
  }

  /** Starts the connection once the document is ready, then replays early frames. */
  open(): void {
    if (this.#closed || this.#opened) return;
    this.#opened = true;
    try {
      this.#start();
    } catch (error) {
      this.#fail(error, "Webview Actor startup failed.");
      return;
    }
    for (const frame of this.#inbox.splice(0)) this.#deliver(frame);
    for (const message of this.#pendingPosts.splice(0)) this.#deliverToView(message);
  }

  /** Delivers a form state/closure message through the Webview's view actor. */
  post(message: unknown): void {
    if (this.#closed) return;
    if (!this.#opened) {
      this.#enqueue(this.#pendingPosts, message, "Webview Actor outbound queue exceeded.");
      return;
    }
    this.#deliverToView(message);
  }

  dispose(): Promise<void> {
    this.#closing ??= (async () => {
      const connection = this.#connection;
      if (!this.#closed && connection) {
        try {
          // Let the connection send its dispose frame before sends are closed.
          connection.close();
        } catch (error) {
          this.#failures.push(error);
        }
      }
      this.#closed = true;
      this.#inbox.length = 0;
      this.#pendingPosts.length = 0;
      this.#attachments.clear();
      if (connection) {
        try {
          await connection.completion;
        } catch (error) {
          this.#failures.push(error);
        }
      }
      if (this.#failures.length) {
        throw new AggregateError(this.#failures, "Webview Actor cleanup failed");
      }
    })();
    return this.#closing;
  }

  #deliverToView(message: unknown): void {
    const connection = this.#connection;
    if (!connection) return;
    void connection.ready.then(async () => {
      if (this.#closed) return;
      this.#view ??= connection.actor("view");
      await this.#view.receive(message);
    }).catch((error) => {
      if (!this.#closed && !this.options.signal.aborted) {
        this.options.log(`Webview Actor delivery failed: ${error}`);
      }
    });
  }

  #deliver(frame: unknown): void {
    const transport = this.#transport;
    if (!transport) return;
    try {
      transport.deliver(frame);
    } catch (error) {
      this.#fail(error, "Webview Actor frame delivery failed.");
    }
  }

  #send(frame: unknown): void {
    if (this.#closed) return;
    this.#post(frame);
  }

  #post(frame: unknown): void {
    if (this.#closed) return;
    try {
      const result = this.options.post(actorEnvelope(frame, this.options.generation));
      if (result !== undefined && typeof (result as PromiseLike<unknown>).then === "function") {
        void Promise.resolve(result).then((delivered) => {
          if (delivered === false) {
            if (this.options.signal.aborted) return;
            this.#fail(
              new ActorTransportError("send", "Webview Actor frame was not delivered"),
              "Webview Actor frame was not delivered.",
            );
          }
        }, (error) => this.#fail(error, "Webview Actor frame delivery failed."));
      }
    } catch (error) {
      this.#fail(error, "Webview Actor frame delivery failed.");
    }
  }

  #enqueue(queue: unknown[], value: unknown, message: string): void {
    if (queue.length >= MAX_QUEUED_FRAMES) {
      this.#fail(new ActorTransportError("capacity", message), message);
      return;
    }
    queue.push(value);
  }

  #fail(error: unknown, message: string): void {
    if (this.#closed || this.options.signal.aborted) return;
    this.options.log(message);
    this.#closed = true;
    this.#inbox.length = 0;
    this.#pendingPosts.length = 0;
    this.#attachments.clear();
    try {
      this.#connection?.close(error);
    } catch (cause) {
      this.#failures.push(cause);
    }
  }
}

function identity(value: unknown): value is string {
  return typeof value === "string" && value.length > 0 && value.length <= MAX_IDENTITY;
}

function attachment(modelId: unknown, viewId: unknown): asserts modelId is string {
  if (!identity(modelId) || !identity(viewId)) {
    throw new ActorTransportError("protocol", "Invalid form attachment identity");
  }
}
