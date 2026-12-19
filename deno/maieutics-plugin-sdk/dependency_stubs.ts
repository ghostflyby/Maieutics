import { createRefRpc, releaseRefChannel, type RemoteActor } from "./actor_ref.ts";
import {
  connectChannel,
  getActiveRegistry,
  getWorkerId,
  PayloadCodecRegistry,
  registerControlHandler,
} from "./actor-runtime/codec.ts";
import { attachLazyIterator } from "./actor-runtime/mod.ts";
import { CURRENT_MODULE } from "./reactive.ts";

/**
 * Declares a dependency on another plugin's export module. Returns a lazy
 * reference proxy to the dependency's whole actor surface: `math.double(21)`
 * on the returned object triggers the worker-actor acquire against the owning
 * plugin, after which calls flow over a direct channel. `specifier` is the
 * canonical specifier of the dependency export (`@maieutics/dep/main`).
 *
 * The proxy is a single nested surface (per-export sub-proxies sharing one
 * acquire); there is no per-name runtime stub, so the dependency's export
 * names are never extracted. Compile-time types come from the real module via
 * `depActor<T>` — see below.
 */
export function defineDependency(specifier: string): RemoteActor<Record<string, unknown>> {
  return createDependencyStub(specifier);
}

/**
 * Typed bridge from the real dependency module to its runtime stub. The
 * runtime callable for `math.double` has the same shape
 * (`(n: number) => Promise<number>`) as the type `Remote<typeof real["math"]>`
 * gives at compile time, so bridging through `unknown` keeps the two sides in
 * agreement without any runtime extraction:
 *
 * ```ts
 * import type { math as MathSurface } from "@maieutics/dep/main";
 * const math = depActor<typeof MathSurface>("@maieutics/dep/main", "math");
 * await math.double(21); // typed, runtime stub call
 * ```
 */
export function depActor<T>(
  specifier: string,
  exportName: string,
): RemoteActor<T> {
  const surface = createDependencyStub(specifier);
  return (surface as unknown as Record<string, RemoteActor<T>>)[exportName];
}

/** The SDK entry URL, used by synthesized stubs to import the acquire machinery. */
const SDK_ENTRY_URL = new URL("./mod.ts", import.meta.url).href;

interface DependencyStub {
  surface: RemoteActor<Record<string, unknown>>;
  invalidate(reason: Error): void;
}

const stubs = new Map<string, DependencyStub>();
interface PendingAcquire {
  accept(port: MessagePort): void;
  reject(reason: Error): void;
}
const acquiring = new Map<string, PendingAcquire>();

registerControlHandler("__ref-acquired", ({ refId, port }) => {
  if (!port) return;
  const bind = acquiring.get(refId);
  if (!bind) {
    // Disposal can win the race with the host transferring the port. Only
    // retire our own acquires, since actor references share the control bus.
    const late = /^dependency:[^:]*:\d+:(.+)$/u.exec(refId);
    if (late) {
      releaseRefChannel(connectChannel(port));
      notifyRefReleased(late[1]);
    }
    return;
  }
  acquiring.delete(refId);
  bind.accept(port);
});

registerControlHandler("__ref-denied", (frame) => {
  const refId = frame.refId;
  const code = (frame as { code?: unknown }).code;
  if (typeof refId !== "string") return;
  const bind = acquiring.get(refId);
  if (!bind) return;
  acquiring.delete(refId);
  bind.reject(
    new Error(
      code === "actor_forbidden"
        ? "Actor access is not approved for this plugin."
        : code === "actor_not_found"
        ? "The requested actor is not available."
        : code === "actor_start_failed"
        ? "The requested actor owner could not be started."
        : code === "actor_unavailable"
        ? "The requested actor owner is unavailable."
        : "Actor acquire was denied.",
    ),
  );
});

export function invalidateDependencyStubs(specifier: string): void {
  for (const [key, stub] of stubs) {
    if (key === specifier || key.startsWith(`${specifier}\u0000`)) {
      stub.invalidate(new Error(`Dependency '${specifier}' is restarting; retry the call.`));
    }
  }
}

export function clearDependencyStubs(): void {
  for (const stub of stubs.values()) stub.invalidate(new Error("Plugin disposed"));
  stubs.clear();
}

/**
 * The runtime stub for one dependency specifier: a single lazy surface whose
 * members are method proxies sharing one acquire. `math.double(21)` on the
 * returned object flattens to a call of method `double` over the acquired
 * channel — the same shape `Remote<typeof real["math"]>` gives at compile
 * time. No export names are extracted anywhere; the surface is shape-agnostic.
 * The refId embeds this worker's id and a fresh counter; the main thread maps
 * the specifier to the owner and answers with `__serve-actor` /
 * `__ref-acquired`.
 */
export function createDependencyStub(
  specifier: string,
): RemoteActor<Record<string, unknown>>;
/**
 * Internal: a stub whose acquire targets a specific named surface of the
 * dependency worker (the remote collection of one extension point) instead of
 * its default actor surface. The name rides on the acquire frame so the owner
 * serves exactly that surface. Each named stub is cached independently, so a
 * worker can hold both the default surface and one named collection per
 * extension point.
 */
export function createDependencyStub(
  specifier: string,
  surfaceName: string,
): RemoteActor<Record<string, unknown>>;
export function createDependencyStub(
  specifier: string,
  surfaceName?: string,
): RemoteActor<Record<string, unknown>> {
  const cacheKey = surfaceName === undefined ? specifier : `${specifier}\u0000${surfaceName}`;
  const existing = stubs.get(cacheKey);
  if (existing) return existing.surface;
  return buildDependencyStub(specifier, surfaceName, cacheKey);
}

/**
 * A caller-owned dependency surface for one bounded operation. Unlike the cached
 * stubs, its reference is released by `dispose()` and is not shared with other
 * callers. The host bridge uses it so a lookup does not pin the owner forever.
 */
export function createTemporaryDependencyStub(specifier: string, surfaceName?: string): {
  readonly surface: RemoteActor<Record<string, unknown>>;
  dispose(): Promise<void>;
} {
  const surface = buildDependencyStub(specifier, surfaceName, undefined);
  return {
    surface,
    dispose: () => (surface as unknown as { dispose(): Promise<void> }).dispose(),
  };
}

function buildDependencyStub(
  specifier: string,
  surfaceName: string | undefined,
  cacheKey: string | undefined,
): RemoteActor<Record<string, unknown>> {
  type Reference = ReturnType<typeof createRefRpc>;
  let reference: Reference | undefined;
  let pending: PromiseWithResolvers<Reference> | undefined;
  let refId = "";
  let disposed = false;

  function invalidate(reason: Error): void {
    acquiring.delete(refId);
    pending?.reject(reason);
    pending = undefined;
    reference?.dispose();
    reference = undefined;
  }

  function acquire(): Promise<Reference> {
    if (pending) return pending.promise;
    const request = pending = Promise.withResolvers<Reference>();
    const worker = encodeURIComponent(getWorkerId() ?? "w?");
    refId = `dependency:${worker}:${++dependencyCallCount}:${specifier}`;
    acquiring.set(refId, {
      accept(port) {
        const channel = connectChannel(port);
        try {
          const registry = getActiveRegistry() ?? new PayloadCodecRegistry();
          // registerChannel closes rejected channels before throwing, leaving no
          // opportunity to tell the owner that its reference was abandoned.
          if (registry.closed) throw new Error("Actor codec registry is closed");
          registry.registerChannel(channel);
          reference = createRefRpc(channel, registry);
          request.resolve(reference);
        } catch (error) {
          releaseRefChannel(channel, error);
          notifyRefReleased(specifier);
          request.reject(error);
        }
        pending = undefined;
      },
      reject(reason) {
        pending = undefined;
        request.reject(reason);
      },
    });
    try {
      postAcquireActor(specifier, refId, surfaceName);
    } catch (error) {
      acquiring.delete(refId);
      pending = undefined;
      request.reject(error);
    }
    return request.promise;
  }

  const acquireAndCall = async (method: string, args: unknown[]): Promise<unknown> => {
    if (disposed) throw new Error("Dependency reference is disposed");
    return (reference ?? await acquire()).call(method, args);
  };

  const surface = new Proxy({} as RemoteActor<Record<string, unknown>>, {
    get(_target, prop) {
      if (prop === "then") return undefined;
      if (prop === "dispose") {
        return () => {
          if (!disposed) {
            disposed = true;
            if (cacheKey !== undefined) stubs.delete(cacheKey);
            if (reference) notifyRefReleased(specifier);
            invalidate(new Error("Dependency reference disposed"));
          }
          return Promise.resolve();
        };
      }
      if (typeof prop === "string") {
        // A member proxy for one export of the dependency. Calling
        // `math.double(21)` reaches here with prop === "math"; the member's own
        // method calls forward through the shared acquire as "math.double" —
        // the same flattened method name the owner serves over the channel.
        const member = new Proxy({} as Record<string, (...a: unknown[]) => Promise<unknown>>, {
          get(_m, method) {
            if (method === "then") return undefined;
            if (method === "dispose") {
              return () => acquireAndCall(`${String(prop)}.dispose`, []);
            }
            if (typeof method === "string") {
              return (...args: unknown[]) => {
                const p = acquireAndCall(`${String(prop)}.${method}`, args);
                // A method may return an AsyncIterable over the wire; attach a
                // lazy iterator so `for await` works exactly like worker-actor's
                // Remote<T> projection (the first next() awaits the acquire and
                // iterates the resolved stream). Ordinary single-value methods
                // are unaffected: nobody for-await's them.
                attachLazyIterator(p);
                return p;
              };
            }
            return undefined;
          },
        });
        return member;
      }
      return undefined;
    },
  });
  if (cacheKey !== undefined) stubs.set(cacheKey, { surface, invalidate });
  return surface;
}

/** Posts the Maieutics acquire request; the host's router answers with __serve-actor/__ref-acquired.
 * An optional name addresses a specific surface (a remote collection) instead
 * of the worker's default actor surface. */
export function postAcquireActor(specifier: string, refId: string, name?: string): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage({
    type: "__acquire-actor",
    specifier,
    refId,
    ...(name === undefined ? {} : { name }),
  });
}

/** Tells the host one served channel for `specifier` went away (ADR 0035):
 * the host counts open channels as references, so a release lets it reclaim
 * an otherwise-idle provider worker. */
export function notifyRefReleased(specifier: string): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage({
    type: "__ref-released",
    specifier,
  });
}

let dependencyCallCount = 0;

/**
 * Load hook: intercepts import edges inside the worker's module graph that
 * resolve to a registered actor entry, and serves a synthesized stub whose
 * default export is the lazy acquire surface. Only edges that hit the
 * registry (two-way match below) are redirected; every other import —
 * local files, third-party jsr/npm packages — passes through unchanged. The
 * import map used for `deno check`/editors resolves the same specifiers to
 * the real module (compile-time `Remote<T>`); this hook is the only runtime
 * resolver.
 *
 * The two-way match covers the forms a consumer may write:
 *   - canonical: the raw specifier, normalized (strip `jsr:` prefix, strip the
 *     `@version` segment after the package name) equals a registry specifier;
 *   - resolved: `nextResolve` (which applies the import map) yields a URL that
 *     equals a registry entry URL (import-map aliases, relative paths, ...).
 *
 * Two invariants this hook's shape depends on:
 *   - The unconditional `load` handler is load-bearing: static import edges of
 *     runtime-loaded modules reach the `resolve` hook only while a `load` hook
 *     is installed. Removing the pass-through `load` handler silently breaks
 *     the stub redirect for static imports.
 *   - The `resolve` fallback must stay a pass-through to `nextResolve`. Never
 *     rewrite bare aliases to `jsr:`/`npm:` specifiers here: the hooks
 *     pipeline cannot decline URLs it cannot load, and its registry
 *     concretization is permission-gated and un-declinable (bare aliases
 *     belong to the process import map, which the kernel materializes — see
 *     docs/plugin-import-resolution.md §5.1).
 */
export function installDependencyLoadHook(
  actorEntries: readonly {
    specifier: string;
    entryUrl: string;
    identities?: readonly { exportName: string; name: string; owner: string }[];
  }[],
): void {
  const canonical = new Map(
    actorEntries.map((entry) => [normalizeSpecifier(entry.specifier), entry.specifier]),
  );
  const entryUrls = new Map(
    actorEntries.map((entry) => [normalizeFileUrl(entry.entryUrl), entry.specifier]),
  );
  // Contract identities per dependency specifier, used to synthesize stub
  // identity exports (stub identity replacement).
  const identitiesBySpecifier = new Map(
    actorEntries
      .filter((entry) => (entry.identities?.length ?? 0) > 0)
      .map((entry) => [entry.specifier, entry.identities!]),
  );
  // node:module is CJS; registerHooks is Deno's implemented (sync) form of
  // Node's registerHooks. `import` is hoisted to module top level (fine: the
  // worker runs after the SDK module finished evaluating).
  const { registerHooks } = importNodeModuleHooks();
  registerHooks({
    resolve(specifier: string, context: unknown, nextResolve: (s: string, c: unknown) => unknown) {
      // The stub is keyed by the registered canonical specifier, so the
      // acquire routes to the right owner regardless of the consumer's import
      // form (jsr: prefix, version segment, import-map alias).
      const canonicalSpecifier = canonical.get(normalizeSpecifier(specifier));
      if (canonicalSpecifier !== undefined) {
        return { url: stubUrl(canonicalSpecifier), shortCircuit: true };
      }
      const resolved = nextResolve(specifier, context) as { url: string };
      const byUrl = entryUrls.get(normalizeFileUrl(resolved.url));
      if (byUrl !== undefined) {
        return { url: stubUrl(byUrl), shortCircuit: true };
      }
      return resolved;
    },
    load(url: string, context: unknown, nextLoad: (u: string, c: unknown) => unknown) {
      // Record the module URL before its top-level code runs so
      // defineExtensionPoint can read the defining module from the loader
      // (CURRENT_MODULE). This runs for every module, even with no actor
      // entries, which is why the hook installs unconditionally.
      (globalThis as Record<symbol, unknown>)[CURRENT_MODULE] = url;
      if (url.startsWith(STUB_SCHEME)) {
        const specifier = decodeURIComponent(url.slice(STUB_SCHEME.length));
        return {
          format: "module",
          source: stubSource(specifier, identitiesBySpecifier.get(specifier)),
          shortCircuit: true,
        };
      }
      return nextLoad(url, context);
    },
  });
}

const STUB_SCHEME = "maieutics-stub:";

function stubUrl(specifier: string): string {
  return `${STUB_SCHEME}${encodeURIComponent(specifier)}`;
}

/**
 * Normalizes a specifier to its canonical comparison form: strip a `jsr:`
 * prefix and the `@version` segment between the package name and the first
 * subpath (`jsr:@scope/name@0.1/subpath` → `@scope/name/subpath`). Import-map
 * aliases and relative paths are left as-is; they are covered by the URL match.
 */
function normalizeSpecifier(specifier: string): string {
  let value = specifier.startsWith("jsr:") ? specifier.slice(4) : specifier;
  // jsr specifier shape: `@scope/name@version/subpath`. The version `@` is
  // the second `@` (after the leading scope `@`); strip from it up to the
  // next `/` (the subpath start). `@scope/name@0.1/main` → `@scope/name/main`.
  const at = value.indexOf("@", 1);
  const slashAfterVersion = at === -1 ? -1 : value.indexOf("/", at + 1);
  if (at > 0 && slashAfterVersion !== -1) {
    value = value.slice(0, at) + value.slice(slashAfterVersion);
  }
  return value;
}

/** Normalizes a file URL for comparison (resolves `/tmp` → `/private/tmp` symlinks). */
function normalizeFileUrl(url: string): string {
  if (!url.startsWith("file://")) return url;
  try {
    return new URL(url).href;
  } catch {
    return url;
  }
}

function importNodeModuleHooks(): { registerHooks(hooks: unknown): void } {
  // eslint-disable-next-line @typescript-eslint/no-var-requires
  // deno-lint-ignore no-explicit-any
  const nodeModule = (globalThis as any).process?.getBuiltinModule?.("node:module") ??
    // Deno exposes node: built-ins as static imports; fall back to a no-op
    // when the runtime lacks the hooks API (never in the supported matrix).
    { registerHooks: () => {} };
  return nodeModule as { registerHooks(hooks: unknown): void };
}

function stubSource(
  specifier: string,
  identities?: readonly {
    exportName: string;
    name: string;
    owner: string;
    serviceKind?: "data" | "service";
  }[],
): string {
  // The stub imports the SDK entry module for the acquire machinery: the
  // plugin module graph shares the SDK instance with the worker entry (Deno
  // caches modules by URL per worker), so no re-initialization occurs, and the
  // load hook is installed in this same graph, so the SDK import resolves
  // normally. The default export is the single lazy surface; contract
  // identities of the dependency are exported by their export name as remote
  // identities (stub identity replacement), so `import { ep } from "contract"`
  // yields the identity with the defining worker's specifier.
  const identityExports = (identities ?? []).map((identity) => {
    const value = `createRemoteIdentity(${JSON.stringify(identity.name)}, ${
      JSON.stringify(identity.owner)
    }, ${JSON.stringify(specifier)}, ${JSON.stringify(identity.serviceKind ?? "data")})`;
    return `export const ${identity.exportName} = ${value};`;
  });
  return `
import { createDependencyStub, createRemoteIdentity } from ${JSON.stringify(SDK_ENTRY_URL)};
export default createDependencyStub(${JSON.stringify(specifier)});
${identityExports.join("\n")}
`;
}
