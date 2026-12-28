import { pluginPagePath } from "../maieutics-frontend/pluginPage.ts";

export interface ConfirmedPluginPageLease {
  readonly pluginId: string;
  readonly workspaceRoot?: string;
  readonly fingerprint: string;
  readonly pageUrl: string;
}

export interface WatchPluginPageLeaseOptions {
  readonly fetchLease: (path: string, signal: AbortSignal) => Promise<Response>;
  readonly pluginId: string;
  readonly sessionId: string;
  readonly workspaceRoot?: string;
  readonly fallbackUrl?: string;
  readonly expectedFingerprint?: string;
  readonly timeoutMs?: number;
  readonly signal: AbortSignal;
  readonly onActive: (lease: ConfirmedPluginPageLease) => void;
  readonly onRevoked: (reason: string) => void;
}

const defaultLeaseTimeoutMs = 10_000;

interface SseEvent {
  readonly event: string;
  readonly data: string;
}

function parseSseBlock(block: string): SseEvent | undefined {
  let event = "message";
  const dataLines: string[] = [];
  for (const rawLine of block.split(/\r?\n/)) {
    if (rawLine.length === 0 || rawLine.startsWith(":")) continue;
    const colon = rawLine.indexOf(":");
    const field = colon === -1 ? rawLine : rawLine.slice(0, colon);
    let value = colon === -1 ? "" : rawLine.slice(colon + 1);
    if (value.startsWith(" ")) value = value.slice(1);
    if (field === "event") event = value;
    else if (field === "data") dataLines.push(value);
  }
  if (dataLines.length === 0 && event === "message") return undefined;
  return { event, data: dataLines.join("\n") };
}

function validateActivePayload(
  rawData: string,
  options: WatchPluginPageLeaseOptions,
): ConfirmedPluginPageLease | undefined {
  let parsed: unknown;
  try {
    parsed = JSON.parse(rawData);
  } catch {
    return undefined;
  }
  if (!parsed || typeof parsed !== "object") return undefined;
  const record = parsed as Record<string, unknown>;
  if (record.pluginId !== options.pluginId) return undefined;
  if (typeof record.fingerprint !== "string" || record.fingerprint.length === 0) return undefined;
  if (
    options.expectedFingerprint !== undefined &&
    record.fingerprint !== options.expectedFingerprint
  ) {
    return undefined;
  }
  const serverWorkspace = typeof record.workspaceRoot === "string" &&
      record.workspaceRoot.length > 0
    ? record.workspaceRoot
    : undefined;
  if (
    options.workspaceRoot !== undefined &&
    serverWorkspace !== undefined &&
    serverWorkspace !== options.workspaceRoot
  ) {
    return undefined;
  }
  const candidateUrl = typeof record.pageUrl === "string" ? record.pageUrl : options.fallbackUrl;
  const validatedUrl = pluginPagePath(candidateUrl, options.pluginId);
  if (!validatedUrl) return undefined;
  return {
    pluginId: options.pluginId,
    workspaceRoot: serverWorkspace ?? options.workspaceRoot,
    fingerprint: record.fingerprint,
    pageUrl: validatedUrl,
  };
}

/**
 * Establishes and watches a `/v1/plugins/{pluginId}/page-lease` SSE stream.
 * Invokes `onActive` only after the server confirms plugin identity, workspace,
 * approval fingerprint, and signed page URL within the establishment timeout.
 */
export async function watchPluginPageLease(options: WatchPluginPageLeaseOptions): Promise<void> {
  if (options.signal.aborted) return;

  const params = new URLSearchParams();
  if (options.workspaceRoot) params.set("workspaceRoot", options.workspaceRoot);
  else if (options.sessionId) params.set("sessionId", options.sessionId);
  const query = params.toString();
  const path = `/v1/plugins/${encodeURIComponent(options.pluginId)}/page-lease${
    query ? `?${query}` : ""
  }`;

  const establishAbort = new AbortController();
  const requestSignal = AbortSignal.any([options.signal, establishAbort.signal]);
  let timedOut = false;
  let confirmed: ConfirmedPluginPageLease | undefined;
  let finished = false;
  const revokeOnce = (reason: string) => {
    if (finished || options.signal.aborted) return;
    finished = true;
    options.onRevoked(reason);
  };

  const timeoutMs = options.timeoutMs ?? defaultLeaseTimeoutMs;
  const timer = setTimeout(() => {
    if (confirmed !== undefined || options.signal.aborted) return;
    timedOut = true;
    establishAbort.abort("plugin_lease_timeout");
  }, timeoutMs);

  let response: Response;
  try {
    response = await options.fetchLease(path, requestSignal);
  } catch {
    clearTimeout(timer);
    if (timedOut) revokeOnce("plugin_lease_timeout");
    else revokeOnce("plugin_lease_unavailable");
    return;
  }

  if (!response.ok || !response.body) {
    clearTimeout(timer);
    revokeOnce("plugin_approval_revoked");
    return;
  }

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  const readAbort = new Promise<never>((_resolve, reject) => {
    const onAbort = () => reject(requestSignal.reason);
    if (requestSignal.aborted) reject(requestSignal.reason);
    else requestSignal.addEventListener("abort", onAbort, { once: true });
  });
  readAbort.catch(() => {});

  try {
    while (!requestSignal.aborted) {
      const next = await Promise.race([reader.read(), readAbort]);
      if (next.done) break;
      buffer += decoder.decode(next.value, { stream: true });
      const blocks = buffer.split(/\r?\n\r?\n/);
      buffer = blocks.pop() ?? "";
      for (const block of blocks) {
        const parsed = parseSseBlock(block);
        if (!parsed) continue;
        if (parsed.event === "revoked") {
          revokeOnce("plugin_approval_revoked");
          return;
        }
        if (parsed.event === "active") {
          const lease = validateActivePayload(parsed.data, options);
          if (!lease) {
            revokeOnce("plugin_lease_mismatch");
            return;
          }
          if (confirmed !== undefined) {
            if (
              lease.fingerprint !== confirmed.fingerprint ||
              lease.workspaceRoot !== confirmed.workspaceRoot
            ) {
              revokeOnce("plugin_approval_revoked");
              return;
            }
            continue;
          }
          clearTimeout(timer);
          confirmed = lease;
          if (!options.signal.aborted && !finished) options.onActive(lease);
        }
      }
    }
    if (timedOut) revokeOnce("plugin_lease_timeout");
    else revokeOnce(confirmed ? "plugin_approval_revoked" : "plugin_lease_unavailable");
  } catch {
    if (timedOut) revokeOnce("plugin_lease_timeout");
    else revokeOnce("plugin_lease_disconnected");
  } finally {
    clearTimeout(timer);
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}
