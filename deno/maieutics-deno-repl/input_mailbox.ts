/**
 * Blocking input mailbox: lets the REPL worker's prompt/confirm/alert recover
 * their original synchronous signatures even though the actual input round trip
 * (WebSocket -> .NET host) is asynchronous.
 *
 * Design: the worker BLOCKS its own thread with Atomics.wait on a
 * SharedArrayBuffer, while the main thread (repl_client, whose event loop is
 * alive) performs the async round trip and writes the answer — or an interrupt
 * — back into the same buffer, then notifies. Because the two sides are
 * different threads, the wait does not deadlock the reply.
 *
 * Request direction is postMessage (synchronous, does not need the blocked
 * thread's event loop); reply direction is the SAB mailbox.
 *
 * Mailbox layout (one SharedArrayBuffer per request, shared by both sides):
 *   bytes 0-3    status:  0=pending, 1=answered, 2=interrupted, 3=failed
 *   bytes 4-7    kind:    1=prompt, 2=confirm, 3=alert
 *   bytes 8-11   answer:  prompt length in bytes, or 0/1 for confirm, 0 for alert
 *   bytes 12+    UTF-8 answer text (prompt only)
 *
 * The kind + answer slots are written by the answering side together with the
 * status, so a prompt answer can never be mistaken for a confirm boolean: the
 * waiting side reads the kind slot, not a shared length slot.
 */

import { SyncMailbox } from "../maieutics-plugin-sdk/sync_mailbox.ts";

export const INPUT_MAILBOX_TEXT_BYTES = 4096;
export const INPUT_MAILBOX_BYTES = SyncMailbox.headerBytes + INPUT_MAILBOX_TEXT_BYTES;
export const INPUT_MAILBOX_TIMEOUT_MS = 5 * 60_000;

export const InputMailboxStatus = {
  pending: 0,
  answered: 1,
  interrupted: 2,
} as const;

export type InputMailboxStatus = (typeof InputMailboxStatus)[keyof typeof InputMailboxStatus];

export const InputMailboxKind = {
  prompt: 1,
  confirm: 2,
  alert: 3,
} as const;

export type InputMailboxKind = (typeof InputMailboxKind)[keyof typeof InputMailboxKind];

/** Worker-side handle over one request's SharedArrayBuffer. */
export class InputMailbox extends SyncMailbox {
  readonly status = this.state;
  readonly kind = this.first;
  readonly answer = this.second;
  readonly text = this.payload;

  constructor(sab?: SharedArrayBuffer) {
    super(INPUT_MAILBOX_TEXT_BYTES, sab);
  }
}

/** The kind of input request, mirrored on the wire so the server knows how to reply. */
export type InputMailboxRequestKind = "prompt" | "confirm" | "alert";

/** One worker -> main-thread input request, sent over the input mailbox channel. */
export interface InputMailboxRequest {
  /** The SharedArrayBuffer this request's answer is written into. */
  sab: SharedArrayBuffer;
  kind: InputMailboxRequestKind;
  prompt: string;
}

/** Create a fresh mailbox buffer for one blocking request. */
export function createInputMailbox(): InputMailbox {
  return new InputMailbox();
}

/** Map a wire kind string to the mailbox kind code. */
export function mailboxKindCode(kind: InputMailboxRequestKind): number {
  return InputMailboxKind[kind];
}

/** The mailbox view for a buffer that arrived from the worker. */
export function mailboxFor(sab: SharedArrayBuffer): InputMailbox {
  return new InputMailbox(sab);
}

/** Main-thread writer: write a text answer (prompt). */
export function writeInputMailboxAnswer(
  mailbox: InputMailbox,
  kind: InputMailboxRequestKind,
  value: string,
): void {
  mailbox.answer[0] = mailbox.writeText(value).written;
  mailbox.kind[0] = mailboxKindCode(kind);
  mailbox.publish(InputMailboxStatus.answered);
}

/** Main-thread writer: write a boolean answer (confirm). */
export function writeInputMailboxBoolean(
  mailbox: InputMailbox,
  value: boolean,
): void {
  mailbox.kind[0] = InputMailboxKind.confirm;
  mailbox.answer[0] = value ? 1 : 0;
  mailbox.publish(InputMailboxStatus.answered);
}

/** Main-thread writer: acknowledge a plain alert (no answer value). */
export function writeInputMailboxAck(mailbox: InputMailbox): void {
  mailbox.kind[0] = InputMailboxKind.alert;
  mailbox.answer[0] = 0;
  mailbox.publish(InputMailboxStatus.answered);
}

/** Main-thread writer: interrupt a pending input (status=2 wakes the worker early). */
export function interruptInputMailbox(mailbox: InputMailbox): void {
  mailbox.publish(InputMailboxStatus.interrupted);
}

/** Main-thread writer: fail a pending input that can never be answered (status=3). */
export function failInputMailbox(mailbox: InputMailbox, error: unknown): void {
  const message = error instanceof Error ? error.message : String(error);
  mailbox.answer[0] = mailbox.writeText(message).written;
  mailbox.kind[0] = InputMailboxKind.prompt;
  mailbox.publish(3);
}

/** Worker-side reader: block until the answer, an interrupt, the timeout, or an error. */
export function waitForInputMailbox(
  mailbox: InputMailbox,
  timeoutMs: number = INPUT_MAILBOX_TIMEOUT_MS,
): {
  status: InputMailboxStatus | 3;
  answer?: string;
  ok?: boolean;
  error?: string;
} {
  const state = mailbox.wait(InputMailboxStatus.pending, timeoutMs);
  switch (state) {
    case InputMailboxStatus.interrupted:
      return { status: InputMailboxStatus.interrupted };
    case 3:
      return {
        status: 3,
        error: mailbox.readText(mailbox.answer[0]),
      };
    case InputMailboxStatus.answered:
      switch (mailbox.kind[0]) {
        case InputMailboxKind.prompt:
          return {
            status: InputMailboxStatus.answered,
            answer: mailbox.readText(mailbox.answer[0]),
          };
        case InputMailboxKind.confirm:
          return { status: InputMailboxStatus.answered, ok: mailbox.answer[0] === 1 };
        case InputMailboxKind.alert:
          return { status: InputMailboxStatus.answered };
        default:
          return { status: InputMailboxStatus.answered };
      }
    default:
      return { status: InputMailboxStatus.pending };
  }
}
