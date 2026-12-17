const encoder = new TextEncoder();
const decoder = new TextDecoder();

/** Single-waiter mailbox. The protocol assigns the two header words and the
 * pending state. Write the payload and metadata before publishing a reply. */
export class SyncMailbox {
  static readonly headerBytes = 3 * Int32Array.BYTES_PER_ELEMENT;
  readonly state: Int32Array;
  protected readonly first: Int32Array;
  protected readonly second: Int32Array;
  readonly payload: Uint8Array;

  constructor(
    capacity: number,
    readonly sab: SharedArrayBuffer = new SharedArrayBuffer(SyncMailbox.headerBytes + capacity),
  ) {
    const size = SyncMailbox.headerBytes + capacity;
    if (!(sab instanceof SharedArrayBuffer) || sab.byteLength < size) {
      throw new RangeError(`Mailbox requires at least ${size} shared bytes.`);
    }
    this.state = new Int32Array(sab, 0, 1);
    this.first = new Int32Array(sab, 4, 1);
    this.second = new Int32Array(sab, 8, 1);
    this.payload = new Uint8Array(sab, SyncMailbox.headerBytes, capacity);
  }

  /** Returns the pending state on timeout, even if a late reply arrives. */
  wait(pending: number, timeoutMs: number): number {
    const wake = Atomics.wait(this.state, 0, pending, timeoutMs);
    return wake === "timed-out" ? pending : Atomics.load(this.state, 0);
  }

  publish(state: number): void {
    Atomics.store(this.state, 0, state);
    Atomics.notify(this.state, 0, 1);
  }

  /** Writes whole UTF-8 characters. Compare read with text.length when truncation is forbidden. */
  writeText(
    text: string,
    offset = 0,
    limit = this.payload.length - offset,
  ): TextEncoderEncodeIntoResult {
    return encoder.encodeInto(text, this.#region(offset, limit));
  }

  readText(length: number, offset = 0): string {
    return decoder.decode(this.#region(offset, length));
  }

  #region(offset: number, length: number): Uint8Array {
    if (
      !Number.isSafeInteger(offset) || !Number.isSafeInteger(length) ||
      offset < 0 || length < 0 || offset + length > this.payload.length
    ) {
      throw new RangeError("Mailbox text exceeds the payload region.");
    }
    return this.payload.subarray(offset, offset + length);
  }
}
