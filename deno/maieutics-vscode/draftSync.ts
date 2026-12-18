import {
  type ConversationDraft,
  type DraftSnapshot,
  readDraftSnapshot,
} from "../maieutics-ui/core/draft.ts";

/** The owner echoes edits in order. Ignore older snapshots until it acknowledges our latest edit. */
export class DraftSync {
  #draft: DraftSnapshot = { text: "", items: [] };
  #revision = 0;
  #restoring = false;
  #pending?: string;
  constructor(private readonly publish: (snapshot: DraftSnapshot) => void) {}
  attach(input: ConversationDraft) {
    this.#restoring = true;
    try {
      input.restore(this.#draft);
    } finally {
      this.#revision = input.revision;
      this.#restoring = false;
    }
  }
  receive(value: DraftSnapshot, input?: ConversationDraft) {
    const next = readDraftSnapshot(value);
    if (this.#pending !== undefined) {
      if (JSON.stringify(next) === this.#pending) this.#pending = undefined;
      return;
    }
    this.#draft = next;
    if (input) this.attach(input);
  }
  changed(input: ConversationDraft) {
    if (this.#restoring || input.revision === this.#revision) return;
    this.#revision = input.revision;
    this.#draft = input.snapshot();
    this.#pending = JSON.stringify(readDraftSnapshot(this.#draft));
    this.publish(this.#draft);
  }
}
