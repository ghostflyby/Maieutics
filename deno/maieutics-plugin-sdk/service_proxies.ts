import {
  ACTOR_BRAND,
  ACTOR_CODEC_TAG,
  encodeActorValue,
  REF_PROXY_BRAND,
  registerActorExport,
  type RemoteActor,
  remoteActor,
} from "./actor_ref.ts";
import { CODEC_PLACEHOLDER_KEY } from "./actor-runtime/codec.ts";
import { setWorkerSpecifier } from "./reactive.ts";

let ownSpecifierValue = "";

export function bindServiceWorker(specifier: string): void {
  ownSpecifierValue = specifier;
  setWorkerSpecifier(specifier);
}

export function ownSpecifier(): string {
  if (ownSpecifierValue.length === 0) {
    throw new Error("The plugin worker is not initialized yet (no specifier).");
  }
  return ownSpecifierValue;
}

export type { RemoteActor };

/**
 * Declares an actor surface. The returned value is typed as worker-actor's
 * `Remote<T>` projection (methods → promises; non-function members → `never`),
 * which is exactly the shape a dependency's runtime stub implements, so
 * compile-time types and runtime calls agree. The surface is exposed to
 * dependencies under this plugin's canonical specifier.
 */
export function defineActor<T extends Record<string, unknown>>(
  surface: T,
): RemoteActor<T>;

/**
 * Declares a single-function actor surface: the function becomes the `call`
 * member of the surface, so consumers call it as `dep.<export>.call(...)`.
 * This lets a bare function export be converted into a dedicated export.
 */
export function defineActor<T extends (...args: unknown[]) => unknown>(
  fn: T,
): RemoteActor<{ call: T }>;

export function defineActor(
  surfaceOrFn: Record<string, unknown> | ((...args: unknown[]) => unknown),
): RemoteActor<Record<string, unknown>> {
  const surface = typeof surfaceOrFn === "function" ? { call: surfaceOrFn } : surfaceOrFn;
  for (const [name, value] of Object.entries(surface)) {
    if (typeof value !== "function") {
      throw new TypeError(
        `Actor surface member '${name}' must be a function; constants are not exposed.`,
      );
    }
  }
  Object.defineProperty(surface, ACTOR_BRAND, {
    value: true,
    enumerable: false,
    configurable: false,
  });
  return remoteActor(surface, ownSpecifier(), "actor") as RemoteActor<Record<string, unknown>>;
}

// —— Transparent services (original-type instances in collections) ——

// The service brand is an explicit marker: a `defineService`-marked value is
// converted to a remote actor reference placeholder before it enters a service
// extension point's collection. The conversion is NOT gated on the brand — a
// service extension point converts every provided value (see
// convertServiceValue) — but marking makes the intent explicit and lets a
// provider opt a value into reference semantics on a data extension point too.
const SERVICE_BRAND = "maieutics/service/v1";

/**
 * Marks an object as a service: a live instance that should be exposed across
 * workers as a remote reference rather than serialized as data. The returned
 * value is the same object (type `T` unchanged).
 *
 * On a service extension point (`defineServiceExtensionPoint`) the conversion
 * happens automatically for every provided value, so `defineService` is
 * optional there. On a data extension point it has no effect: values are
 * structured-cloned as-is.
 *
 * ```ts
 * const service = { hello(): string { return "hi"; } };
 * provide(ep, shallowRef(defineService(service))); // original instance, no export
 * ```
 */
export function defineService<T extends object>(service: T): T {
  if (typeof service !== "object" || service === null) {
    throw new TypeError("defineService() expects an object.");
  }
  (service as Record<string, unknown>)[SERVICE_BRAND] = true;
  return service;
}

/** True when `value` is a service marked with {@link defineService}. */
export function isService(value: unknown): value is object {
  return (
    typeof value === "object" &&
    value !== null &&
    (value as Record<string, unknown>)[SERVICE_BRAND] === true
  );
}

let serviceRefCount = 0;

/** Service object → its transmittable placeholder. Each service instance is
 * converted once and registered under one service surface name; repeated
 * provide/snapshot reads reuse the same placeholder instead of growing the
 * surface registry. */
let servicePlaceholderByObject = new WeakMap<object, unknown>();

/** Converts a service value to a transmittable remote reference: the service
 * becomes an actor proxy registered under a service surface name, so a
 * consumer's specifier-based acquire resolves it. Already-converted values
 * (placeholders, including services forwarded from another worker) pass
 * through unchanged; plain data also passes through unchanged. Called only for
 * service extension points, whose values are live instances by contract. */
export function convertServiceValue(value: unknown): unknown {
  if (typeof value !== "object" || value === null) return value;
  if ((value as Record<string, unknown>)[CODEC_PLACEHOLDER_KEY] === ACTOR_CODEC_TAG) {
    return value;
  }
  // A received reference proxy (a service forwarded from another worker,
  // decoded at an RPC boundary) is already a remote reference — keep it as-is;
  // re-registering it under a new surface would orphan the routing identity.
  if ((value as Record<symbol, unknown>)[REF_PROXY_BRAND] === true) {
    return value;
  }
  const cached = servicePlaceholderByObject.get(value as object);
  if (cached !== undefined) return cached;
  const name = `__svc:${++serviceRefCount}`;
  // Register the service so a consumer's acquire (specifier + name) can serve
  // it; the surface is the service object itself.
  registerActorExport(name, ownSpecifier(), value);
  const proxy = remoteActor(value, ownSpecifier(), name);
  const placeholder = encodeActorValue(proxy);
  servicePlaceholderByObject.set(value as object, placeholder);
  return placeholder;
}

export function clearServiceProxies(): void {
  servicePlaceholderByObject = new WeakMap();
}
