import { ConversationError, textBytes, type TextContent, utf8Bytes } from "./types.ts";

/** An exact-revision text cache with atomic admission and explicit active-view pins. */
export class TextCache {
  readonly #values = new Map<
    string,
    {
      text: string;
      presentation?: TextContent["presentation"];
      bytes: number;
      utf8: number;
      presentationBytes: number;
    }
  >();
  #bytes = 0;
  constructor(readonly capacity: number) {}
  get bytes(): number {
    return this.#bytes;
  }
  get size(): number {
    return this.#values.size;
  }
  get(key: string): string | undefined {
    return this.content(key)?.text;
  }
  content(key: string): { text: string; presentation?: TextContent["presentation"] } | undefined {
    const value = this.#values.get(key);
    if (!value) return;
    this.#values.delete(key);
    this.#values.set(key, value);
    return { text: value.text, presentation: value.presentation };
  }
  put(
    key: string,
    text: string,
    pinned: ReadonlySet<string> | (() => ReadonlySet<string>),
    presentation?: TextContent["presentation"],
  ): void {
    this.#store(
      key,
      text,
      pinned,
      utf8Bytes(text),
      presentation ? textBytes(JSON.stringify(presentation)) : 0,
      presentation,
    );
  }
  append(base: string, key: string, delta: string, pinned: () => ReadonlySet<string>): boolean {
    const prior = this.#values.get(base);
    if (!prior) return false;
    // A surrogate pair split between frames replaces two UTF-8 replacement characters.
    const last = prior.text.charCodeAt(prior.text.length - 1), first = delta.charCodeAt(0);
    const split = last >= 0xd800 && last <= 0xdbff && first >= 0xdc00 && first <= 0xdfff;
    this.#store(
      key,
      prior.text + delta,
      pinned,
      prior.utf8 + utf8Bytes(delta) - (split ? 2 : 0),
      prior.presentationBytes,
      prior.presentation,
      base,
    );
    return true;
  }
  #store(
    key: string,
    text: string,
    pinned: ReadonlySet<string> | (() => ReadonlySet<string>),
    utf8: number,
    presentationBytes: number,
    presentation?: TextContent["presentation"],
    base?: string,
  ) {
    const bytes = Math.max(text.length * 2, utf8) + presentationBytes;
    let required = this.#bytes - (this.#values.get(key)?.bytes ?? 0) + bytes;
    if (base !== undefined && base !== key) required -= this.#values.get(base)?.bytes ?? 0;
    const pins = required > this.capacity && typeof pinned === "function" ? pinned() : pinned;
    const evictions: string[] = [];
    for (const [candidate, value] of this.#values) {
      if (required <= this.capacity) break;
      if (
        candidate === key || candidate === base ||
        (typeof pins !== "function" && pins.has(candidate))
      ) continue;
      evictions.push(candidate);
      required -= value.bytes;
    }
    if (required > this.capacity) throw new ConversationError("content_capacity");
    if (base !== undefined) this.delete(base);
    for (const candidate of evictions) this.delete(candidate);
    this.delete(key);
    this.#values.set(key, { text, presentation, bytes, utf8, presentationBytes });
    this.#bytes += bytes;
  }
  delete(key: string): void {
    const value = this.#values.get(key);
    if (value) {
      this.#bytes -= value.bytes;
      this.#values.delete(key);
    }
  }
  clear(): void {
    this.#values.clear();
    this.#bytes = 0;
  }
}

/** Keys cannot collide when an entry ID contains punctuation. */
export function contentKey(id: string, revision: string): string {
  return JSON.stringify([id, revision]);
}
