/** Memoizes pure render fragments within one renderer, counting keys and values in UTF-16. */
export class RenderCache {
  readonly #entries = new Map<string, string>();
  #units = 0;
  constructor(private readonly capacity: number, private readonly limit = 1024 * 1024) {}

  get(key: string) {
    const value = this.#entries.get(key);
    if (value !== undefined) {
      this.#entries.delete(key);
      this.#entries.set(key, value);
    }
    return value;
  }

  set(key: string, value: string) {
    const units = key.length + value.length;
    if (units > this.limit) return;
    const previous = this.#entries.get(key);
    if (previous !== undefined) {
      this.#units -= key.length + previous.length;
      this.#entries.delete(key);
    }
    while (this.#entries.size >= this.capacity || this.#units + units > this.limit) {
      const first = this.#entries.entries().next().value;
      if (!first) break;
      this.#entries.delete(first[0]);
      this.#units -= first[0].length + first[1].length;
    }
    this.#entries.set(key, value);
    this.#units += units;
  }
}
