import { type Connection } from "./connection.ts";
import { trustedPermissionUpdate, untrustedPermissionUpdate } from "./managementViews.ts";

const applied = new WeakSet<Connection>();

/** Pins the process preset to Read-Only, clears the active session override, and disables
 * plugin contributions while the workspace is untrusted. A trusted workspace restores the
 * configured preset and plugin contributions. Each connection is handled once. */
export async function applyWorkspaceTrustPolicy(
  handle: Connection,
  isTrusted: () => boolean,
): Promise<void> {
  if (handle.isDisposed || applied.has(handle)) return;
  applied.add(handle);
  const owner = new AbortController();
  try {
    const session = await handle.client.session(owner.signal);
    const management = handle.client.management(session.id, owner.signal);
    if (isTrusted()) {
      await management.setPluginsEnabled(true);
      await management.updatePermissions(trustedPermissionUpdate());
      return;
    }
    await management.setPluginsEnabled(false);
    await management.updatePermissions(untrustedPermissionUpdate());
  } catch {
    // A legacy server without the management capability keeps its configured posture.
  } finally {
    owner.abort();
  }
}

/** Exposes a freshly opened connection only after its trust policy settled, so an untrusted
 * workspace cannot start a turn against the configured preset. The badge refresh runs after
 * the policy and never delays the connection. */
export async function attachTrustedConnection(
  handle: Connection,
  isTrusted: () => boolean,
  refreshBadge: (handle: Connection) => void,
): Promise<Connection> {
  await applyWorkspaceTrustPolicy(handle, isTrusted);
  refreshBadge(handle);
  return handle;
}
