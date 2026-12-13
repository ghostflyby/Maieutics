/** The AbortControllers of calls currently executing in this worker, keyed by call id. */
const pendingCalls = new Map<string, AbortController>();

/** Call ids cancelled before their dispatch registered a controller. A cancel frame can
 * reach the worker while it is still starting (the kernel posts it the moment it stops
 * waiting), and the dispatch that follows must observe it: otherwise the handler runs to
 * completion, side effects included, and only the value is discarded. Bounded because a
 * cancel for a call this worker never receives would otherwise accumulate forever. */
const earlyCancels = new Set<string>();
const MAXIMUM_EARLY_CANCELS = 256;
let cancelListenerInstalled = false;

/** Aborts a running call when the kernel's cancel frame reaches this worker. */
export function installCancelListener(): void {
  if (cancelListenerInstalled) return;
  const scope = globalThis as {
    addEventListener?: (type: string, listener: (event: MessageEvent) => void) => void;
  };
  if (typeof scope.addEventListener !== "function") return;
  cancelListenerInstalled = true;
  scope.addEventListener("message", (event: MessageEvent) => {
    const frame = event.data as { type?: unknown; callId?: unknown };
    if (frame?.type !== "tool.cancel" || typeof frame.callId !== "string") return;

    const controller = pendingCalls.get(frame.callId);
    if (controller !== undefined) {
      controller.abort();
      return;
    }

    // No dispatch yet: remember the cancel so the dispatch aborts immediately.
    if (earlyCancels.size >= MAXIMUM_EARLY_CANCELS) {
      // Drop the oldest: an unbounded set would grow for cancels this worker never sees.
      const oldest = earlyCancels.values().next().value;
      if (oldest !== undefined) earlyCancels.delete(oldest);
    }
    earlyCancels.add(frame.callId);
  });
}

export function startCall(callId: string): AbortController {
  const controller = new AbortController();
  if (earlyCancels.delete(callId)) controller.abort();
  pendingCalls.set(callId, controller);
  return controller;
}

export function finishCall(callId: string): void {
  pendingCalls.delete(callId);
}
