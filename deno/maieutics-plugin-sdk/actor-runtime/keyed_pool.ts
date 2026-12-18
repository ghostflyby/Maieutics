/** Lazy, sticky routing. A receipt transfers responsibility for a call to the member. */
export class KeyedReceiptPool<K, M extends object, T> {
  readonly #owners = new Map<K, M>();
  readonly #live = new Map<M, { keys: Set<K>; pending: Map<number, T> }>();
  #next = 0;
  constructor(private readonly limit: number, private readonly spawn: () => M | undefined) {
    if (!Number.isSafeInteger(limit) || limit < 1) throw new RangeError("Invalid pool size");
  }

  /** Currently routable members, in creation order. */
  get members(): M[] {
    return [...this.#live.keys()];
  }
  /** Existing affinity, without spawning. */
  owner(key: K): M | undefined {
    return this.#owners.get(key);
  }

  /** Reserve a receipt before forwarding. Reuse the least loaded member at capacity. */
  reserve(key: K, call: T): { member: M; receipt: number } | undefined {
    let member = this.owner(key);
    if (!member && this.#live.size < this.limit) {
      member = this.spawn();
      if (member && this.#live.has(member)) throw new Error("Pool factory reused a live member");
      if (member) this.#live.set(member, { keys: new Set(), pending: new Map() });
    }
    if (!member) {
      let load = Infinity;
      for (const [candidate, state] of this.#live) {
        if (state.keys.size < load) {
          member = candidate;
          load = state.keys.size;
        }
      }
    }
    if (!member) return;
    const state = this.#live.get(member);
    if (!state) throw new Error("Retired pool member");
    state.keys.add(key);
    this.#owners.set(key, member);
    const receipt = ++this.#next;
    state.pending.set(receipt, call);
    return { member, receipt };
  }
  /** Remove only the matching member's receipt on acceptance or send failure. */
  acknowledge(member: M, receipt: number): boolean {
    return this.#live.get(member)?.pending.delete(receipt) ?? false;
  }
  /** Release affinity and return only calls still owned by the router. */
  retire(member: M): T[] {
    const state = this.#live.get(member);
    if (!state) return [];
    this.#live.delete(member);
    for (const key of state.keys) this.#owners.delete(key);
    return [...state.pending.values()];
  }
}
