import { createRefProtocol, type ReactiveRef } from "../maieutics-plugin-sdk/ref_protocol.ts";
import { shallowRef, watch } from "../maieutics-plugin-sdk/vue_reactivity.ts";
import type {
  ContextUsage,
  PlanState,
  SessionProfile,
  UsageSummary,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { DraftSnapshot } from "../maieutics-ui/core/draft.ts";

type Fields = {
  profile: SessionProfile;
  context: ContextUsage;
  usage: UsageSummary;
  plan: PlanState;
  draft: DraftSnapshot;
};
export type LiveRefs = { [K in keyof Fields]: ReactiveRef<Fields[K] | null> };
const encoder = new TextEncoder();
const decoder = new TextDecoder("utf-8", { fatal: true });
const maxBytes = 4 * 1024 * 1024;
function validateRecord(value: unknown): void {
  let remaining = maxBytes;
  let count = 0;
  function visit(item: unknown, depth: number): void {
    if (depth > 64 || ++count > 65536) throw new RangeError("View state exceeds structural budget");
    if (
      item === null || typeof item === "boolean" ||
      typeof item === "number" && Number.isFinite(item)
    ) return;
    if (typeof item === "string") {
      remaining -= item.length;
      if (remaining < 0) throw new RangeError("View state exceeds budget");
      return;
    }
    if (typeof item !== "object") throw new TypeError("Invalid view state value");
    const array = Array.isArray(item);
    const proto = Object.getPrototypeOf(item);
    if (array ? proto !== Array.prototype : proto !== Object.prototype && proto !== null) {
      throw new TypeError("View state requires data records");
    }
    let index = 0;
    for (const key of Reflect.ownKeys(item)) {
      if (array && key === "length") continue;
      const field = Object.getOwnPropertyDescriptor(item, key);
      if (
        typeof key !== "string" || !field?.enumerable || !("value" in field) ||
        array && key !== String(index++)
      ) throw new TypeError("Invalid view state property");
      remaining -= key.length;
      if (remaining < 0) throw new RangeError("View state exceeds budget");
      visit(field.value, depth + 1);
    }
    if (array && index !== item.length) throw new TypeError("Sparse view state array");
  }
  visit(value, 0);
}

export const viewSnapshots = {
  encode(value: unknown) {
    validateRecord(value);
    const bytes = encoder.encode(JSON.stringify(value));
    if (bytes.length > maxBytes) throw new RangeError("View state exceeds budget");
    return bytes;
  },
  decode(bytes: Uint8Array): unknown {
    if (bytes.length > maxBytes) throw new RangeError("View state exceeds budget");
    const value: unknown = JSON.parse(decoder.decode(bytes));
    validateRecord(value);
    return value;
  },
};
const protocol = createRefProtocol("maieutics/view-state/1", viewSnapshots, { shallow: true });
export const viewStateCodec = protocol.reactiveRefCodec;

export function liveState(signal: AbortSignal) {
  signal.throwIfAborted();
  const sources = {
    profile: shallowRef<SessionProfile | null>(null),
    context: shallowRef<ContextUsage | null>(null),
    usage: shallowRef<UsageSummary | null>(null),
    plan: shallowRef<PlanState | null>(null),
    draft: shallowRef<DraftSnapshot | null>(null),
  };
  const refs: LiveRefs = {
    profile: protocol.shareRef(sources.profile),
    context: protocol.shareRef(sources.context),
    usage: protocol.shareRef(sources.usage),
    plan: protocol.shareRef(sources.plan),
    draft: protocol.shareRef(sources.draft),
  };
  const dispose = () => {
    signal.removeEventListener("abort", dispose);
    for (const ref of Object.values(refs)) ref[Symbol.dispose]();
  };
  signal.addEventListener("abort", dispose, { once: true });
  return { sources, subscribe: () => refs, dispose };
}

export function observeState(
  refs: LiveRefs,
  signal: AbortSignal,
  apply: { [K in keyof Fields]: (value: Fields[K] | null) => void },
) {
  const stops: (() => void)[] = [];
  const release = () => {
    for (const stop of stops) stop();
    for (const ref of Object.values(refs)) ref[Symbol.dispose]();
  };
  if (signal.aborted) return release();
  signal.addEventListener("abort", release, { once: true });
  for (const key of Object.keys(refs) as (keyof Fields)[]) {
    const update = apply[key] as (value: unknown) => void;
    stops.push(watch(() => refs[key].value, update, { immediate: true }));
  }
}
