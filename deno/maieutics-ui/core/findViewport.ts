export interface ClipRect {
  left: number;
  top: number;
  right: number;
  bottom: number;
}

export const clipRect = (element: HTMLElement): ClipRect => {
  const rect = element.getBoundingClientRect();
  const left = rect.left + element.clientLeft;
  const top = rect.top + element.clientTop;
  return { left, top, right: left + element.clientWidth, bottom: top + element.clientHeight };
};

export const isScrollableOverflow = (value: string): boolean =>
  value === "auto" || value === "scroll" || value === "overlay";

export const pointerInScrollableDescendant = (
  event: MouseEvent,
  stop: HTMLElement | undefined,
): boolean => {
  for (const node of event.composedPath()) {
    if (node === stop) break;
    if (node instanceof HTMLElement) {
      const style = getComputedStyle(node);
      if (isScrollableOverflow(style.overflowX) || isScrollableOverflow(style.overflowY)) {
        return true;
      }
    }
  }
  return false;
};

export const clippingAncestors = (range: Range, stop: HTMLElement): HTMLElement[] => {
  const ancestors: HTMLElement[] = [];
  let current: Node | null = range.commonAncestorContainer;
  while (current && current !== stop) {
    if (current instanceof HTMLElement) {
      const style = getComputedStyle(current);
      if (style.overflowX !== "visible" || style.overflowY !== "visible") ancestors.push(current);
    }
    if (current.parentNode) current = current.parentNode;
    else if (current instanceof ShadowRoot) current = current.host;
    else break;
  }
  return ancestors;
};

export const visibleRangeRect = (range: Range, stop: HTMLElement): DOMRect | undefined => {
  const rects = Array.from(range.getClientRects()).filter((rect) =>
    rect.width > 0 || rect.height > 0
  );
  if (!rects.length) {
    const rect = range.getBoundingClientRect();
    if (rect.width > 0 || rect.height > 0) rects.push(rect);
  }
  if (!rects.length) return undefined;
  const clips = [...clippingAncestors(range, stop).map(clipRect), clipRect(stop)];
  for (const rect of rects) {
    if (
      clips.every((clip) =>
        rect.right > clip.left && rect.left < clip.right &&
        rect.bottom > clip.top && rect.top < clip.bottom
      )
    ) return rect;
  }
  return undefined;
};

export const scrollRangeIntoAncestors = (range: Range, stop: HTMLElement): void => {
  const margin = 12;
  for (const ancestor of clippingAncestors(range, stop)) {
    const style = getComputedStyle(ancestor);
    const rect = range.getBoundingClientRect();
    if (!rect.width && !rect.height) return;
    const clip = clipRect(ancestor);
    if (isScrollableOverflow(style.overflowX)) {
      const marginX = Math.min(margin, Math.max(0, (clip.right - clip.left - rect.width) / 2));
      if (rect.left < clip.left + marginX || rect.right > clip.right - marginX) {
        const delta = rect.left - clip.left -
          Math.max(0, (clip.right - clip.left - rect.width) / 2);
        const next = Math.max(
          0,
          Math.min(
            ancestor.scrollLeft + delta,
            Math.max(0, ancestor.scrollWidth - ancestor.clientWidth),
          ),
        );
        if (Math.abs(next - ancestor.scrollLeft) >= 1) ancestor.scrollLeft = next;
      }
    }
    if (isScrollableOverflow(style.overflowY)) {
      const marginY = Math.min(margin, Math.max(0, (clip.bottom - clip.top - rect.height) / 2));
      if (rect.top < clip.top + marginY || rect.bottom > clip.bottom - marginY) {
        const delta = rect.top - clip.top -
          Math.max(0, (clip.bottom - clip.top - rect.height) / 2);
        const next = Math.max(
          0,
          Math.min(
            ancestor.scrollTop + delta,
            Math.max(0, ancestor.scrollHeight - ancestor.clientHeight),
          ),
        );
        if (Math.abs(next - ancestor.scrollTop) >= 1) ancestor.scrollTop = next;
      }
    }
  }
};

export const scrollViewportToRange = (
  range: Range,
  element: HTMLElement,
  onProgrammaticScrollTop: (scrollTop: number) => void,
): void => {
  const rect = range.getBoundingClientRect();
  if (!rect.width && !rect.height) return;
  const clip = clipRect(element);
  const margin = 24;
  const marginX = Math.min(margin, Math.max(0, (clip.right - clip.left - rect.width) / 2));
  if (rect.left < clip.left + marginX || rect.right > clip.right - marginX) {
    const delta = rect.left - clip.left -
      Math.max(0, (clip.right - clip.left - rect.width) / 2);
    const next = Math.max(
      0,
      Math.min(element.scrollLeft + delta, Math.max(0, element.scrollWidth - element.clientWidth)),
    );
    if (Math.abs(next - element.scrollLeft) >= 1) element.scrollLeft = next;
  }
  const marginY = Math.min(margin, Math.max(0, (clip.bottom - clip.top - rect.height) / 2));
  if (rect.top >= clip.top + marginY && rect.bottom <= clip.bottom - marginY) return;
  const target = element.scrollTop + rect.top - clip.top -
    Math.max(0, (clip.bottom - clip.top - rect.height) / 2);
  const clamped = Math.max(0, Math.min(target, element.scrollHeight - element.clientHeight));
  if (Math.abs(clamped - element.scrollTop) < 1) return;
  onProgrammaticScrollTop(clamped);
  element.scrollTop = clamped;
};

export const rangeInViewport = (range: Range, element: HTMLElement): boolean =>
  visibleRangeRect(range, element) !== undefined;
