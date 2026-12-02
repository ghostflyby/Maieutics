import type { ConversationRow } from "./types.ts";

/** A bounded geometry snapshot keeps the native scrollbar's coordinate system fixed during input. */
export class FrozenScrollLayout {
  readonly #spans: { from: number; count: number; delta: number; before: number }[] = [];
  constructor(
    rows: readonly ConversationRow[],
    measured: ReadonlyMap<string, number>,
    readonly estimate: number,
    readonly extent: number,
  ) {
    let before = 0;
    for (const row of rows) {
      const from = row.type === "entry" ? row.ordinal : row.from;
      const count = row.type === "entry" ? 1 : row.count;
      const delta = (measured.get(row.key) ?? count * estimate) / count - estimate;
      if (delta === 0) continue;
      this.#spans.push({ from, count, delta, before });
      before += count * delta;
    }
  }
  #prefix(ordinal: number): number {
    let low = 0, high = this.#spans.length;
    while (low < high) {
      const middle = low + Math.floor((high - low) / 2);
      if (this.#spans[middle].from < ordinal) low = middle + 1;
      else high = middle;
    }
    const span = this.#spans[low - 1];
    return span ? span.before + Math.min(ordinal - span.from, span.count) * span.delta : 0;
  }
  height(row: ConversationRow): number {
    const from = row.type === "entry" ? row.ordinal : row.from;
    const count = row.type === "entry" ? 1 : row.count;
    return count * this.estimate + this.#prefix(from + count) - this.#prefix(from);
  }
  /** Keep the logical position when a loaded page is split, merged, or evicted during the gesture. */
  locate(row: ConversationRow, offset: number): { ordinal: number; inside: number } {
    if (row.type === "entry") return { ordinal: row.ordinal, inside: Math.max(0, offset) };
    let low = row.from, high = row.from + row.count;
    while (low + 1 < high) {
      const middle = low + Math.floor((high - low) / 2);
      const before = (middle - row.from) * this.estimate + this.#prefix(middle) -
        this.#prefix(row.from);
      if (before <= offset) low = middle;
      else high = middle;
    }
    const before = (low - row.from) * this.estimate + this.#prefix(low) - this.#prefix(row.from);
    return { ordinal: low, inside: Math.max(0, offset - before) };
  }
}
