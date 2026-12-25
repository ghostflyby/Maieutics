import { type Connection } from "./connection.ts";
import { trustedPermissionUpdate, untrustedPermissionUpdate } from "./managementViews.ts";

const applied = new WeakSet<Connection>();

/** Pins the process preset to Read-Only, clears the active session override, and disables
 * plugin contributions while the workspace is untrusted. A trusted workspace restores the
 * configured preset and plugin contributions. An untrusted workspace fails closed when the
 * policy cannot be applied; a trusted one keeps its restrictive posture. Each connection is
 * handled once. */
export async function applyWorkspaceTrustPolicy(
  handle: Connection,
  isTrusted: () => boolean,
): Promise<void> {
  if (handle.isDisposed || applied.has(handle)) return;
  applied.add(handle);
  const owner = new AbortController();
  try {
    if (isTrusted()) {
      try {
        const session = await handle.client.session(owner.signal);
        const management = handle.client.management(session.id, owner.signal);
        const workspaceRoot = handle.agentHome ?? session.workspaceRoot;
        await management.setPluginsEnabled(true, workspaceRoot);
        await management.updatePermissions(trustedPermissionUpdate());
      } catch {
        // A trusted workspace keeps its restrictive posture when the management
        // capability is unavailable.
      }
      return;
    }
    const session = await handle.client.session(owner.signal);
    const management = handle.client.management(session.id, owner.signal);
    const workspaceRoot = handle.agentHome ?? session.workspaceRoot;
    await management.setPluginsEnabled(false, workspaceRoot);
    await management.updatePermissions(untrustedPermissionUpdate());
  } finally {
    owner.abort();
  }
}

/** Exposes a freshly opened connection only after its trust policy settled, so an untrusted
 * workspace cannot start a turn against the configured preset. A connection whose untrusted
 * policy fails is disposed instead of exposed. The badge refresh runs after the policy and
 * never delays the connection. */
export async function attachTrustedConnection(
  handle: Connection,
  isTrusted: () => boolean,
  refreshBadge: (handle: Connection) => void,
): Promise<Connection> {
  try {
    await applyWorkspaceTrustPolicy(handle, isTrusted);
  } catch (error) {
    try {
      await handle.dispose();
    } catch {
      // The abandoned connection's disposal failure must not mask the policy failure.
    }
    throw error;
  }
  refreshBadge(handle);
  return handle;
}
