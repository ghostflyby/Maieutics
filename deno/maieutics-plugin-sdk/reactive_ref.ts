import { createBinaryGraphCodec } from "./actor-runtime/core/binary_graph.ts";
import { createRefProtocol, type ReactiveRef } from "./ref_protocol.ts";
import type { Ref } from "./vue_reactivity.ts";
import type { Codec } from "./actor-runtime/core/codec.ts";

export { type ReactiveRef, ReactiveRefError, type ReactiveRefStatus } from "./ref_protocol.ts";
/** Actor codec tag for binary graph snapshots. */
export const REACTIVE_REF_TAG = "maieutics/reactive-ref/1";
const protocol = createRefProtocol(REACTIVE_REF_TAG, createBinaryGraphCodec());
/** Share a readonly Vue state capability. Dispose the handle or its effect scope to release it. */
export function shareRef<T>(source: Readonly<Ref<T>>): ReactiveRef<T> {
  return protocol.shareRef(source);
}
/** Install on both Actor peers to transfer shared state capabilities. */
export const reactiveRefCodec: Codec<ReactiveRef<unknown>> = protocol.reactiveRefCodec;
