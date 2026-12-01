import type { VNode } from "vue";
/** Add focus behavior to an existing semantic root; no extra dialog/frame DOM. */
export function focusBoundary(active: boolean, onClose: () => void) {
  const focus = (node: VNode) => {
    const root = node.el;
    if (root instanceof HTMLElement) {
      (root.querySelector<HTMLElement>("button, input, [tabindex='0']") ?? root).focus();
    }
  };
  return {
    role: active ? "dialog" : undefined,
    "aria-modal": active ? "true" : undefined,
    tabindex: active ? -1 : undefined,
    onVnodeMounted: (node: VNode) => {
      if (active) focus(node);
    },
    onVnodeUpdated: (node: VNode, previous: VNode) => {
      if (active && previous.props?.role !== "dialog") focus(node);
    },
    onKeydown: (event: KeyboardEvent) => {
      if (!active) return;
      if (event.key === "Escape") {
        event.preventDefault();
        onClose();
        return;
      }
      if (event.key !== "Tab" || !(event.currentTarget instanceof HTMLElement)) return;
      const controls = [
        ...event.currentTarget.querySelectorAll<HTMLElement>(
          "button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), a[href], [tabindex='0']",
        ),
      ].filter((node) => node.getClientRects().length > 0);
      const first = controls[0], last = controls.at(-1);
      if (!first || !last) {
        event.preventDefault();
        return;
      }
      if (
        event.shiftKey &&
        (document.activeElement === first || document.activeElement === event.currentTarget)
      ) {
        event.preventDefault();
        last.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      }
    },
  };
}
