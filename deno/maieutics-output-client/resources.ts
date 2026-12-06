import messages from "./locales/en.json" with { type: "json" };

/** A content-addressed reference, never an inline binary string or an arbitrary URL. */
export interface OutputObject {
  readonly sha256: string;
  readonly size: number;
  readonly mediaType: string;
  readonly name?: string;
}
interface Item {
  readonly ref: OutputObject;
  readonly controller: AbortController;
  promise: Promise<string>;
  url?: string;
  refs: number;
}
interface Scope {
  readonly key: string;
  readonly owner: AbortController;
  readonly figures: HTMLElement[];
}
const maximumBytes = 32 * 1024 * 1024;
const maximumObject = 24 * 1024 * 1024;

/** Bounded binary presentation cache. Each mounted row owns exactly its object leases. */
export class PresentationResources {
  private readonly items = new Map<string, Item>();
  private readonly scopes = new Map<string, Scope>();
  private readonly reads = new Set<Promise<unknown>>();
  private readonly downloads = new WeakMap<HTMLAnchorElement, string>();
  private retained = 0;
  private closed = false;
  private closing: Promise<void> | undefined;
  constructor(
    private readonly open: (
      sha256: string,
      signal: AbortSignal,
    ) => Promise<ReadableStream<Uint8Array>>,
    private readonly localize: (message: string) => string = (message) => message,
  ) {}
  async render(
    id: string,
    references: readonly OutputObject[],
    element: HTMLElement,
    signal: AbortSignal,
  ) {
    if (this.closed) return;
    signal.throwIfAborted();
    const key = JSON.stringify(references);
    const previous = this.scopes.get(id);
    if (previous?.key === key && !previous.owner.signal.aborted) {
      for (const figure of previous.figures) {
        if (figure.parentElement !== element) element.append(figure);
      }
      return;
    }
    this.release(id);
    if (!references.length) return;
    const owner = new AbortController();
    // A row lease survives content revisions; recycling explicitly releases it.
    const joined = owner.signal;
    const scope: Scope = { key, owner, figures: [] };
    this.scopes.set(id, scope);
    for (const reference of references.slice(0, 4)) {
      if (joined.aborted || this.scopes.get(id) !== scope) return;
      const figure = document.createElement("figure");
      figure.className = "maieutics-object";
      const caption = document.createElement("figcaption");
      caption.textContent = `${
        reference.name?.slice(0, 512) ?? reference.mediaType
      } · ${reference.size} B`;
      figure.append(caption);
      element.append(figure);
      scope.figures.push(figure);
      try {
        const lease = await this.acquire(reference, joined);
        if (joined.aborted || this.scopes.get(id) !== scope) {
          lease.release();
          return;
        }
        if (/^image\/(png|jpeg|webp|gif)$/.test(reference.mediaType)) {
          const image = document.createElement("img");
          image.src = lease.url;
          image.alt = reference.name?.slice(0, 512) ?? this.localize(messages.image);
          image.addEventListener("error", () => {
            caption.textContent = `${reference.name?.slice(0, 512) ?? reference.mediaType} · ${
              this.localize(messages.imageUnavailable)
            }`;
          }, { signal: joined, once: true });
          figure.prepend(image);
        }
        const download = document.createElement("a");
        download.href = lease.url;
        download.download = reference.name?.slice(0, 512) ?? reference.sha256;
        download.textContent = this.localize(messages.downloadObject);
        this.downloads.set(download, lease.url);
        figure.append(download);
        joined.addEventListener("abort", lease.release, { once: true });
      } catch {
        if (!joined.aborted) {
          caption.textContent += " · " +
            this.localize(messages.objectUnavailable);
        }
      }
    }
    if (references.length > 4 && !joined.aborted) {
      const note = document.createElement("p");
      note.textContent = this.localize(
        messages.objectDisplayLimit,
      );
      element.append(note);
      scope.figures.push(note);
    }
  }
  /** Keep native downloads for links generated from this cache's owned Blob URLs. */
  ownsDownload(link: HTMLAnchorElement): boolean {
    const url = this.downloads.get(link);
    return url !== undefined && link.hasAttribute("download") && link.href === url;
  }
  release(id: string) {
    const scope = this.scopes.get(id);
    if (!scope) return;
    this.scopes.delete(id);
    scope.owner.abort();
    for (const figure of scope.figures) figure.remove();
  }
  private evict(hash: string, item: Item) {
    if (this.items.get(hash) !== item) return;
    this.items.delete(hash);
    this.retained -= item.ref.size;
    item.controller.abort();
    if (item.url) URL.revokeObjectURL(item.url);
  }
  private async acquire(
    ref: OutputObject,
    signal: AbortSignal,
  ): Promise<{ url: string; release(): void }> {
    signal.throwIfAborted();
    if (
      !/^[a-f0-9]{64}$/.test(ref.sha256) || !Number.isSafeInteger(ref.size) || ref.size < 0 ||
      ref.size > maximumObject
    ) throw new Error("object_limit");
    let item = this.items.get(ref.sha256);
    if (item && (item.ref.size !== ref.size || item.ref.mediaType !== ref.mediaType)) {
      throw new Error("object_reference_conflict");
    }
    if (!item) {
      for (const [hash, candidate] of this.items) {
        if (this.items.size < 16 && this.retained + ref.size <= maximumBytes) break;
        if (candidate.refs === 0) this.evict(hash, candidate);
      }
      if (this.items.size >= 16 || this.retained + ref.size > maximumBytes) {
        throw new Error("object_capacity");
      }
      item = { ref, refs: 0, controller: new AbortController(), promise: Promise.resolve("") };
      this.items.set(ref.sha256, item);
      this.retained += ref.size;
      const admitted = item;
      item.promise = this.read(admitted).catch((error) => {
        this.evict(ref.sha256, admitted);
        throw error;
      });
      const observed = item.promise.catch(() => {});
      this.reads.add(observed);
      void observed.finally(() => this.reads.delete(observed));
    }
    this.items.delete(ref.sha256);
    this.items.set(ref.sha256, item);
    const lease = item;
    lease.refs++;
    let released = false;
    const release = () => {
      if (released) return;
      released = true;
      signal.removeEventListener("abort", release);
      lease.refs--;
      if (lease.refs === 0 && !lease.url) this.evict(ref.sha256, lease);
    };
    signal.addEventListener("abort", release, { once: true });
    const cancelled = Promise.withResolvers<never>();
    const abort = () => cancelled.reject(signal.reason);
    signal.addEventListener("abort", abort, { once: true });
    try {
      const url = await Promise.race([lease.promise, cancelled.promise]);
      signal.throwIfAborted();
      return { url, release };
    } catch (error) {
      release();
      throw error;
    } finally {
      signal.removeEventListener("abort", abort);
    }
  }
  private async read(item: Item): Promise<string> {
    const signal = item.controller.signal;
    const stream = await this.open(item.ref.sha256, signal);
    if (signal.aborted) {
      await stream.cancel(signal.reason);
      signal.throwIfAborted();
    }
    const reader = stream.getReader();
    const cancel = () => {
      void reader.cancel(signal.reason).catch(() => {});
    };
    signal.addEventListener("abort", cancel, { once: true });
    const chunks: Uint8Array<ArrayBuffer>[] = [];
    let size = 0;
    try {
      while (true) {
        signal.throwIfAborted();
        const { value, done } = await reader.read();
        if (done) break;
        size += value.byteLength;
        if (size > item.ref.size || size > maximumObject) {
          await reader.cancel();
          throw new Error("object_limit");
        }
        chunks.push(value.slice());
      }
      if (size !== item.ref.size) throw new Error("object_size_mismatch");
      signal.throwIfAborted();
      const url = URL.createObjectURL(new Blob(chunks, { type: item.ref.mediaType }));
      item.url = url;
      return url;
    } finally {
      signal.removeEventListener("abort", cancel);
      reader.releaseLock();
    }
  }
  dispose(): Promise<void> {
    return this.closing ??= this.close();
  }
  private async close() {
    if (this.closed) return;
    this.closed = true;
    for (const id of [...this.scopes.keys()]) this.release(id);
    for (const [hash, item] of this.items) this.evict(hash, item);
    await Promise.all([...this.reads]);
  }
}

/** Canonical tool image references and binary MIME descriptors share the same object plane. */
export function outputObjects(kind: string | undefined, value: unknown): OutputObject[] {
  const object = (data: unknown): Record<string, unknown> =>
    data && typeof data === "object" && !Array.isArray(data) ? data as Record<string, unknown> : {};
  let candidates: unknown;
  if (kind === "mime") {
    candidates = Object.entries(object(value)).filter(([mime]) =>
      /^(image\/|audio\/|video\/|application\/pdf$)/.test(mime)
    ).map(([mediaType, item]) => {
      const ref = object(item);
      if (typeof ref.$object === "string") {
        const path = /^\/v1\/objects\/([a-f0-9]{64})$/.exec(ref.$object);
        return { sha256: path?.[1], size: ref.byteLength, mediaType };
      }
      return { ...ref, mediaType };
    });
  } else if (kind === "tool") {
    // The view tool record contains the Agent result envelope as its `result`.
    candidates = object(object(value).result).images;
  }
  return (Array.isArray(candidates) ? candidates : []).slice(0, 128).flatMap((item) => {
    const ref = object(item);
    return typeof ref.sha256 === "string" && /^[a-f0-9]{64}$/.test(ref.sha256) &&
        typeof ref.mediaType === "string" && Number.isSafeInteger(ref.size) && Number(ref.size) >= 0
      ? [{
        sha256: ref.sha256,
        size: Number(ref.size),
        mediaType: ref.mediaType,
        name: typeof ref.name === "string"
          ? ref.name
          : typeof ref.uri === "string"
          ? ref.uri
          : undefined,
      }]
      : [];
  });
}
