import { nextTick, type Ref, watch } from "vue";

const FOCUSABLE =
  "button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), a[href], [tabindex='0']";

/** Manage modal focus entry, Escape dismissal, and Tab cycling on an existing semantic root. */
export function useFocusTrap(
  root: Ref<HTMLElement | undefined>,
  active: Ref<boolean>,
  onClose: () => void,
) {
  const focusFirst = () => {
    void nextTick(() => {
      const element = root.value;
      if (!element) return;
      (element.querySelector<HTMLElement>("button, input, [tabindex='0']") ?? element).focus();
    });
  };

  watch(active, (isActive, wasActive) => {
    if (isActive && !wasActive) focusFirst();
  }, { immediate: true });

  const onKeydown = (event: KeyboardEvent) => {
    if (!active.value) return;
    if (event.key === "Escape") {
      event.preventDefault();
      onClose();
      return;
    }
    if (event.key !== "Tab" || !(event.currentTarget instanceof HTMLElement)) return;
    const controls = [
      ...event.currentTarget.querySelectorAll<HTMLElement>(FOCUSABLE),
    ].filter((node) => node.getClientRects().length > 0);
    const first = controls[0];
    const last = controls.at(-1);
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
  };

  return { onKeydown };
}
