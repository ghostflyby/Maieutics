import { vueWorkerSource } from "./dist/build/vue_worker_source.js";
import { type CompiledVueComponent, VueComponentError } from "./vueComponent.ts";

const workerUrl = new URL("data:application/javascript," + encodeURIComponent(vueWorkerSource));

function spawn(): Worker {
  return new Worker(workerUrl, { type: "module", deno: { permissions: "none" } });
}

/** Keeps fresh isolates ready. A realm that evaluated authored code must never serve another document. */
export class VueWorkerPool implements Disposable {
  readonly #idle: Worker[] = [];
  readonly #waiting = new Set<() => void>();
  readonly #lifetime = new AbortController();
  #active = 0;

  async render(component: CompiledVueComponent, signal?: AbortSignal): Promise<string> {
    const lifetime = this.#lifetime.signal;
    const active = signal ? AbortSignal.any([lifetime, signal]) : lifetime;
    active.throwIfAborted();
    while (this.#active >= 2) {
      const { promise, resolve, reject } = Promise.withResolvers<void>();
      const abort = () => reject(active.reason);
      this.#waiting.add(resolve);
      active.addEventListener("abort", abort, { once: true });
      try {
        await promise;
      } finally {
        this.#waiting.delete(resolve);
        active.removeEventListener("abort", abort);
      }
      active.throwIfAborted();
    }
    this.#active++;
    try {
      const worker = this.#idle.pop() ?? spawn();
      return await evaluate(worker, component, active);
    } finally {
      this.#active--;
      const next = this.#waiting.values().next().value;
      if (next) {
        this.#waiting.delete(next);
        next();
      }
      if (!lifetime.aborted && this.#active + this.#idle.length < 2) {
        const replacement = spawn();
        replacement.onerror = (event) => {
          event.preventDefault();
          const index = this.#idle.indexOf(replacement);
          if (index >= 0) this.#idle.splice(index, 1);
          replacement.terminate();
        };
        this.#idle.push(replacement);
      }
    }
  }

  [Symbol.dispose]() {
    this.#lifetime.abort();
    for (const worker of this.#idle.splice(0)) worker.terminate();
  }
}

/** Renders a standalone component in a new permissionless isolate. */
export function renderVueComponent(
  component: CompiledVueComponent,
  signal?: AbortSignal,
): Promise<string> {
  if (signal?.aborted) return Promise.reject(signal.reason);
  return evaluate(spawn(), component, signal);
}

async function evaluate(
  worker: Worker,
  component: CompiledVueComponent,
  signal?: AbortSignal,
): Promise<string> {
  const channel = new MessageChannel();
  let timer: ReturnType<typeof setTimeout> | undefined;
  let abort: (() => void) | undefined;
  try {
    return await new Promise<string>((resolve, reject) => {
      abort = () => {
        worker.terminate();
        channel.port1.close();
        channel.port2.close();
        reject(signal?.reason ?? new DOMException("Cancelled", "AbortError"));
      };
      signal?.addEventListener("abort", abort, { once: true });
      let unexpected = 0;
      worker.onmessage = () => {
        if (++unexpected > 4) reject(new VueComponentError("component_failed"));
      };
      worker.onerror = (event) => {
        event.preventDefault();
        reject(new VueComponentError("component_failed"));
      };
      channel.port1.onmessage = ({ data }) => {
        if (typeof data?.html === "string" && data.html.length <= 4_000_000) resolve(data.html);
        else reject(new VueComponentError("component_failed"));
      };
      timer = setTimeout(() => reject(new VueComponentError("component_timeout")), 5000);
      worker.postMessage({ code: component.ssrCode ?? component.code, port: channel.port2 }, [
        channel.port2,
      ]);
    });
  } finally {
    if (timer !== undefined) clearTimeout(timer);
    if (abort) signal?.removeEventListener("abort", abort);
    channel.port1.close();
    channel.port2.close();
    worker.onmessage = null;
    worker.onerror = null;
    worker.terminate();
  }
}
