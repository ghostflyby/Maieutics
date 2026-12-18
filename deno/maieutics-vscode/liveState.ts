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
const protocol = createRefProtocol("maieutics/view-state/1", {
  encode(value) {
    const bytes = encoder.encode(JSON.stringify(value, (_, item) => {
      if (item instanceof ArrayBuffer || ArrayBuffer.isView(item)) {
        throw new TypeError("View state requires data records");
      }
      return item;
    }));
    if (bytes.length > maxBytes) throw new RangeError("View state exceeds budget");
    return bytes;
  },
  decode(bytes) {
    if (bytes.length > maxBytes) throw new RangeError("View state exceeds budget");
    return JSON.parse(decoder.decode(bytes));
  },
});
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
