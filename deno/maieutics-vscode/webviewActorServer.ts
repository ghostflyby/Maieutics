/**
 * Extension Host endpoint of the trusted Webview Actor connection.
 *
 * The connection rides VS Code's structured-clone `postMessage` channel:
 * frames are enveloped by {@link actorEnvelope}, so view protocol messages and
 * Actor traffic share one channel without a loopback socket or binary graph
 * codec. The connection and its handshake budget begin with the first frame of
 * the current generation (the Webview has loaded), so panel creation or a
 * background tab cannot time it out.
 */
import { liveState, viewStateCodec } from "./liveState.ts";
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
  readActorEnvelope,
  type ViewSurface,
} from "./actorProtocol.ts";

const MAX_PENDING_CALLS = 128;
const MAX_INBOUND_BYTES = 4 * 1024 * 1024;

export interface WebviewActorServerOptions {
  /** Panel document generation; frames from any other generation are dropped. */
  readonly generation: string;
  /** Handshake budget starts when the Webview is ready, not when the panel is created. */
  readonly handshakeTimeoutMs?: number;
  /** Host-owned surfaces served to the Webview. */
  readonly actors: Omit<ConversationActors, "view" | "live">;
  /** Raw Webview delivery; the envelope is added by this endpoint. */
  post(message: unknown): void | PromiseLike<unknown>;
  readonly signal: AbortSignal;
  log(message: string): void;
}

/** One connection generation: owned by the panel view, never replayed. */
export class WebviewActorServer {
  readonly #failures: unknown[] = [];
  readonly #retired = new Set<Promise<void>>();
  #transport: MessageTransport | undefined;
  #connection: ActorConnection<ConversationActors> | undefined;
  #view: Remote<ViewSurface> | undefined;
  #opened = false;
  #closed = false;
  #closing: Promise<void> | undefined;

  readonly state: ReturnType<typeof liveState>;
  constructor(private readonly options: WebviewActorServerOptions) {
    this.state = liveState(options.signal);
  }

  /** The handshake timer starts only once the Webview document is ready. */
  #start(): void {
    const transport = messageTransport({
      maxChannels: 256,
      maxPendingMessages: MAX_PENDING_CALLS * 2,
      maxPendingBytes: MAX_INBOUND_BYTES,
      send: (frame) => {
        if (this.#transport !== transport) return;
        this.#send(frame);
      },
    });
    this.#transport = transport;
    let connection: ActorConnection<ConversationActors>;
    try {
      connection = createActorConnection<ConversationActors>(transport, {
        actors: { ...this.options.actors, live: { subscribe: this.state.subscribe } },
        codecs: [viewStateCodec],
        signal: this.options.signal,
        handshakeTimeoutMs: this.options.handshakeTimeoutMs,
        maxPendingCalls: MAX_PENDING_CALLS,
      });
    } catch (error) {
      if (this.#transport === transport) this.#transport = undefined;
      throw error;
    }
    this.#connection = connection;
    // A Webview that reloads in place (for example moved between editor groups) disposes its
    // connection with the same generation; the next hello starts a fresh handshake.
    void connection.closed.then(() => {
      if (this.#connection !== connection) return;
      this.#connection = undefined;
      this.#transport = undefined;
      this.#view = undefined;
      this.#opened = false;
    });
    if (this.#closed) connection.close();
  }

  /** Consumes one Webview message; false means it belongs to the view protocol. */
  receive(value: unknown): boolean {
    const envelope = readActorEnvelope(value);
    if (envelope === undefined) return false;
    if (this.#closed || envelope.generation !== this.options.generation) return true;
    // A Webview that reloaded without disposing its previous connection starts a new handshake.
    if (this.#connection && isHello(envelope[ACTOR_ENVELOPE])) this.#retireConnection();
    if (!this.#opened) this.open();
    if (!this.#opened) return true;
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
  }

  /** Calls one typed Webview event; joins the delivery so owners can observe it. */
  postView<K extends keyof ViewSurface>(
    method: K,
    ...args: Parameters<ViewSurface[K]>
  ): Promise<void> {
    const connection = this.#connection;
    if (!connection || this.#closed) return Promise.resolve();
    return connection.ready.then(async () => {
      if (this.#closed || this.#connection !== connection) return;
      this.#view ??= connection.actor("view");
      const call = this.#view[method] as (...values: unknown[]) => Promise<void>;
      await call(...args);
    });
  }

  /** Fire-and-forget View delivery with the endpoint's own failure logging. */
  notifyView<K extends keyof ViewSurface>(
    method: K,
    ...args: Parameters<ViewSurface[K]>
  ): void {
    void this.postView(method, ...args).catch((error) => {
      if (!this.#closed && !this.options.signal.aborted) {
        this.options.log(`Webview Actor delivery failed: ${error}`);
      }
    });
  }

  dispose(): Promise<void> {
    this.#closing ??= (async () => {
      this.state.dispose();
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
      if (connection) {
        try {
          await connection.completion;
        } catch (error) {
          this.#failures.push(error);
        }
      }
      if (this.#retired.size) await Promise.all([...this.#retired]);
      if (this.#failures.length) {
        throw new AggregateError(this.#failures, "Webview Actor cleanup failed");
      }
    })();
    return this.#closing;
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

  #retireConnection(): void {
    const connection = this.#connection;
    if (!connection) return;
    this.#connection = undefined;
    this.#transport = undefined;
    this.#view = undefined;
    this.#opened = false;
    const completion = connection.completion.catch((error) => {
      this.#failures.push(error);
    });
    this.#retired.add(completion);
    void completion.finally(() => this.#retired.delete(completion));
    try {
      connection.close(new ActorTransportError("closed", "Webview document replaced"));
    } catch { /* The previous document is already gone. */ }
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

  #fail(error: unknown, message: string): void {
    if (this.#closed || this.options.signal.aborted) return;
    this.options.log(message);
    this.#closed = true;
    try {
      this.#connection?.close(error);
    } catch (cause) {
      this.#failures.push(cause);
    }
  }
}

function isHello(value: unknown): boolean {
  return typeof value === "object" && value !== null &&
    (value as { type?: unknown }).type === "actor:hello";
}
