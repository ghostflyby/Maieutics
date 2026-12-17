/**
 * Maieutics plugin SDK.
 *
 * A plugin is a standard Deno package (deno.json with `name`, `version`,
 * `exports`, and the standard `permissions` field). The kernel discovers a
 * plugin by the presence of a `maieutics` marker field in its deno.json and
 * creates one worker per non-`.` exports entry. Each worker imports its export
 * module and scans the top-level exports for actor surfaces and extension
 * points.
 *
 * Actor surfaces (cross-plugin interop) are declared with `defineActor`; their
 * compile-time type is worker-actor's `Remote<T>` projection, and their runtime
 * calls cross to the owning plugin through worker-actor's reference-acquire
 * machinery (`actor_ref.ts`), never through Maieutics-authored RPC frames.
 *
 * Extension points are identified by versioned global symbols
 * (`Symbol.for("maieutics/extensionPoint/v1/...")`). The host and every worker
 * isolate resolve the same symbol through the global registry, so identity
 * does not depend on module singletons. An export value belongs to an
 * extension point when it carries the marker symbol; the value is either an
 * object with a `handler` method or a callable function.
 */

export * from "./extension_points.ts";
export { defineActor, defineService, isService, type RemoteActor } from "./service_proxies.ts";
export { createDependencyStub, defineDependency, depActor } from "./dependency_stubs.ts";
export { callCapability, capabilities } from "./capabilities.ts";
export type {
  IdeQueryToolName,
  MemoryDeleteResult,
  MemoryList,
  MemoryNote,
  MemoryWriteInput,
  ModelCompleteRequest,
  ModelCompleteResult,
  SessionMetadata,
  SessionReadOptions,
  SessionTurn,
  SessionTurns,
  SessionTurnsOptions,
  WorkspaceCallOptions,
  WorkspaceListEntry,
  WorkspaceListing,
  WorkspaceRoot,
  WorkspaceRoots,
  WorkspaceStat,
  WorkspaceText,
} from "./capabilities.ts";
export { initPluginWorker, isCollectionSurface } from "./worker_init.ts";
export { flattenSurface } from "./actor_ref.ts";

export { collectionStreamCodec, markCollectionStream } from "./collection_stream.ts";

// —— Reactive extension points ——

export {
  collection,
  createRemoteIdentity,
  CURRENT_MODULE,
  defineExtensionPoint as defineReactiveExtensionPoint,
  isExtensionPoint,
  isLocalExtensionPoint,
  isRemoteExtensionPoint,
  provide,
  providerCount,
  snapshot,
  subscribe,
  unprovide,
  values,
} from "./reactive.ts";
export type {
  CollectionStream,
  CollectionValue,
  ExtensionPointIdentity,
  ProviderRegistration,
  ReactiveValue,
  Remote,
} from "./reactive.ts";
export {
  computed,
  effectScope,
  getCurrentScope,
  isProxy,
  isReactive,
  isReadonly,
  isRef,
  markRaw,
  onScopeDispose,
  reactive,
  readonly,
  ref,
  shallowReactive,
  shallowReadonly,
  shallowRef,
  toRaw,
  toRef,
  toRefs,
  unref,
  watch,
} from "./reactive.ts";
export { evaluateAdmissionHook, setAdmissionHook } from "./reactive.ts";
export type { AdmissionContext, AdmissionHook } from "./admission.ts";
export { http, HTTP_AGGREGATOR_SPECIFIER } from "./http.ts";
export { httpCodec } from "./http_codec.ts";

export type { ComputedRef, EffectScope, Ref, ShallowRef, WatchHandle } from "./vue_reactivity.ts";

export { MaximumReactiveQueueLength, ReactiveSubscriptionError } from "./reactive.ts";
