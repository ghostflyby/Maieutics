import {
  type InputContext,
  readStructuredInput,
  type StructuredInput,
} from "../../maieutics-frontend/frontendInput.ts";

/** A passive, recoverable selection; native file handles and bytes stay with the host. */
export interface DraftItem {
  readonly id: string;
  readonly label: string;
  readonly state: "pending" | "ready" | "failed";
  readonly context?: InputContext;
  readonly attempt?: string;
  readonly error?: string;
}
export interface DraftSnapshot {
  readonly text: string;
  readonly items: readonly DraftItem[];
}
export function readDraftSnapshot(value: unknown): DraftSnapshot {
  const snapshot = value as DraftSnapshot | undefined;
  if (
    !snapshot || typeof snapshot.text !== "string" || snapshot.text.length > 64_000 ||
    !Array.isArray(snapshot.items) || snapshot.items.length > 64
  ) throw new Error("invalid_draft");
  const ids = new Set<string>();
  return {
    text: snapshot.text,
    items: snapshot.items.map((item) => {
      if (
        !item || typeof item.id !== "string" || item.id.length > 128 || ids.has(item.id) ||
        typeof item.label !== "string" || item.label.length > 1024 ||
        !["ready", "pending", "failed"].includes(item.state)
      ) throw new Error("invalid_draft_item");
      ids.add(item.id);
      if (item.state === "ready") {
        const context = readStructuredInput({ text: "", context: [item.context] }).context?.[0];
        return { id: item.id, label: item.label, state: "ready", context };
      }
      return {
        id: item.id,
        label: item.label,
        state: "failed",
        error: typeof item.error === "string"
          ? item.error.slice(0, 256)
          : "Select the file again to finish uploading.",
      };
    }),
  };
}

export function snapshotFromInput(input: StructuredInput): DraftSnapshot {
  return {
    text: input.text,
    items: (input.context ?? []).map((context) => ({
      id: crypto.randomUUID(),
      label: context.name,
      state: "ready",
      context,
    })),
  };
}

/** One view owns its draft revision and all uploads. Completion is fenced by item and attempt. */
export class ConversationDraft {
  text = "";
  revision = 0;
  items: readonly DraftItem[] = Object.freeze([]);
  readonly #uploads = new Map<string, AbortController>();
  readonly #tasks = new Set<Promise<void>>();
  constructor(private readonly signal: AbortSignal, private readonly changed: () => void) {}
  get ready(): boolean {
    return this.items.every((item) => item.state === "ready");
  }
  get empty(): boolean {
    return !this.text.trim() && !this.items.length;
  }
  setText(text: string): void {
    this.signal.throwIfAborted();
    if (text.length > 64_000) throw new Error("draft_limit");
    this.text = text;
    this.#change();
  }
  snapshot(): DraftSnapshot {
    return Object.freeze({ text: this.text, items: this.items });
  }
  restore(snapshot: DraftSnapshot): void {
    this.signal.throwIfAborted();
    if (snapshot.text.length > 64_000 || snapshot.items.length > 64) throw new Error("draft_limit");
    const items = Object.freeze(
      snapshot.items.map((item) =>
        Object.freeze(
          item.state === "ready" && item.context
            ? {
              id: item.id,
              label: item.label,
              state: "ready" as const,
              context: readStructuredInput({ text: "", context: [item.context] }).context?.[0],
            }
            : {
              id: item.id,
              label: item.label,
              state: "failed" as const,
              error: item.error ?? "Select the file again to finish uploading.",
            },
        )
      ),
    );
    for (const controller of this.#uploads.values()) controller.abort();
    this.#uploads.clear();
    this.text = snapshot.text;
    this.items = items;
    this.#change();
  }
  select(context: InputContext): void {
    this.signal.throwIfAborted();
    const captured = readStructuredInput({ text: "", context: [context] }).context?.[0];
    if (!captured) throw new Error("invalid_context");
    this.#append({
      id: crypto.randomUUID(),
      state: "ready",
      label: captured.name,
      context: captured,
    });
  }
  remove(id: string): void {
    this.signal.throwIfAborted();
    this.#uploads.get(id)?.abort();
    this.#uploads.delete(id);
    this.items = Object.freeze(this.items.filter((item) => item.id !== id));
    this.#change();
  }
  upload(
    label: string,
    operation: (signal: AbortSignal, itemId: string, attempt: string) => Promise<InputContext>,
  ): Promise<void> {
    this.signal.throwIfAborted();
    const safeLabel = label.slice(0, 1024);
    const id = crypto.randomUUID(), attempt = crypto.randomUUID();
    const owner = new AbortController();
    this.#uploads.set(id, owner);
    try {
      this.#append({ id, attempt, label: safeLabel, state: "pending" });
    } catch (error) {
      this.#uploads.delete(id);
      throw error;
    }
    const signal = AbortSignal.any([this.signal, owner.signal]);
    const task = Promise.resolve().then(() => operation(signal, id, attempt)).then((context) => {
      signal.throwIfAborted();
      const captured = readStructuredInput({ text: "", context: [context] }).context?.[0];
      if (!captured) throw new Error("invalid_context");
      this.#complete(id, attempt, { id, label: safeLabel, state: "ready", context: captured });
    }).catch((error) => {
      if (!signal.aborted) {
        this.#complete(id, attempt, {
          id,
          label: safeLabel,
          state: "failed",
          error: error instanceof Error ? error.message.slice(0, 256) : "Upload failed",
        });
      }
    }).finally(() => {
      if (this.#uploads.get(id) === owner) this.#uploads.delete(id);
      this.#tasks.delete(task);
    });
    this.#tasks.add(task);
    return task;
  }
  input(): StructuredInput {
    if (!this.ready) throw new Error("context_not_ready");
    return readStructuredInput({
      text: this.text,
      context: this.items.map((item) => item.context),
    });
  }
  confirm(revision: number): void {
    if (revision !== this.revision || this.signal.aborted) return;
    this.restore({ text: "", items: [] });
  }
  async settled(): Promise<void> {
    await Promise.all(this.#tasks);
  }
  #append(item: DraftItem): void {
    if (this.items.length >= 64) throw new Error("context_capacity");
    this.items = Object.freeze([...this.items, Object.freeze(item)]);
    this.#change();
  }
  #complete(id: string, attempt: string, replacement: DraftItem): void {
    if (!this.items.some((item) => item.id === id && item.attempt === attempt)) return;
    this.items = Object.freeze(
      this.items.map((item) => item.id === id ? Object.freeze(replacement) : item),
    );
    this.#change();
  }
  #change(): void {
    this.revision++;
    this.changed();
  }
}

/** Originating-host recovery survives view closure, with bounded retention and explicit consumption. */
export class QueueDraftRecovery {
  readonly #items = new Map<
    string,
    { sessionId: string; input: StructuredInput; expires: number }
  >();
  constructor(private readonly now: () => number = Date.now) {}
  remember(sessionId: string, itemId: string, input: StructuredInput): void {
    this.#prune();
    this.#items.set(itemId, {
      sessionId,
      input: readStructuredInput(input),
      expires: this.now() + 30 * 60_000,
    });
    while (this.#items.size > 128) this.#items.delete(this.#items.keys().next().value ?? "");
  }
  get(sessionId: string, itemId: string): StructuredInput | undefined {
    this.#prune();
    const item = this.#items.get(itemId);
    return item?.sessionId === sessionId ? item.input : undefined;
  }
  release(itemId: string): void {
    this.#items.delete(itemId);
  }
  entries(sessionId: string): readonly { itemId: string; input: StructuredInput }[] {
    this.#prune();
    return [...this.#items].filter(([, value]) => value.sessionId === sessionId).map((
      [itemId, value],
    ) => ({ itemId, input: value.input }));
  }
  #prune(): void {
    for (const [id, value] of this.#items) if (value.expires <= this.now()) this.#items.delete(id);
  }
}
