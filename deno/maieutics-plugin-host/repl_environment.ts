/**
 * REPL child environment contract (ADR 0020, B5a).
 *
 * The kernel supplies the complete child environment in a `host.repl.derive`
 * instruction. The host layers it over its own environment, fills the session
 * identity for direct callers that omit it, and forwards the permission-broker
 * address it received under MAIEUTICS_PERMISSION_BROKER as
 * DENO_PERMISSION_BROKER_PATH. Environment names are case-insensitive on
 * Windows, so a higher layer replaces every case variant of a name it
 * overrides.
 */

export const SESSION_ENV = "MAIEUTICS_REPL_SESSION";
export const GENERATION_ENV = "MAIEUTICS_REPL_GENERATION";
/** The kernel hands the broker address to the host under this name; the host
 * itself must NOT consult the broker (it runs with full launch-time grants and
 * no registered policy) and only forwards the address to the REPL child as
 * DENO_PERMISSION_BROKER_PATH (B2 env contract). */
export const BROKER_ENV = "MAIEUTICS_PERMISSION_BROKER";
/** Deno's own broker env: when set at process launch the broker is the single
 * authority for every explicit permission check the process makes. */
export const BROKER_PATH_ENV = "DENO_PERMISSION_BROKER_PATH";

/**
 * Builds the complete environment for a derived REPL child.
 *
 * Precedence, lowest to highest: the host environment, the kernel environment,
 * the session identity (only when the kernel omits it), and the host-forwarded
 * broker address. A kernel value always wins over a host value.
 */
export function buildReplChildEnvironment(
  hostEnv: Record<string, string>,
  kernelEnv: Record<string, string>,
  identity: { sessionId: string; generation: number },
  broker: string | undefined,
  caseInsensitive = Deno.build.os === "windows",
): Record<string, string> {
  const merged: Record<string, string> = {};
  const write = (name: string, value: string): void => {
    if (caseInsensitive) {
      const upper = name.toUpperCase();
      for (const existing of Object.keys(merged)) {
        if (existing.toUpperCase() === upper) delete merged[existing];
      }
    }
    merged[name] = value;
  };
  for (const [name, value] of Object.entries(hostEnv)) write(name, value);
  for (const [name, value] of Object.entries(kernelEnv)) write(name, value);
  if (!hasEnvironmentName(kernelEnv, SESSION_ENV, caseInsensitive)) {
    write(SESSION_ENV, identity.sessionId);
  }
  if (!hasEnvironmentName(kernelEnv, GENERATION_ENV, caseInsensitive)) {
    write(GENERATION_ENV, String(identity.generation));
  }
  if (broker !== undefined && broker.length > 0) write(BROKER_PATH_ENV, broker);
  return merged;
}

function hasEnvironmentName(
  env: Record<string, string>,
  name: string,
  caseInsensitive: boolean,
): boolean {
  if (!caseInsensitive) return Object.hasOwn(env, name);
  const upper = name.toUpperCase();
  return Object.keys(env).some((key) => key.toUpperCase() === upper);
}
