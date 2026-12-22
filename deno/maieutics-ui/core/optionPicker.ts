export interface AnchoredPickerEntry {
  readonly token: string;
  readonly label: string;
  readonly description?: string;
  readonly detail?: string;
  readonly group?: string;
  readonly current?: boolean;
}

export interface AnchoredPickerRect {
  readonly left: number;
  readonly right: number;
  readonly top: number;
  readonly bottom: number;
  readonly width: number;
  readonly height: number;
}

export interface AnchoredPickerPlacement {
  readonly left: number;
  readonly top: number;
  readonly width: number;
  readonly maxHeight: number;
  readonly above: boolean;
}

const viewportMargin = 8;
const anchorGap = 6;
const preferredMaxHeight = 384;
const preferredWidth = 360;

/** Places a fixed anchored list inside the visible area, flipping above near the bottom. */
export function placeAnchoredPicker(
  anchor: AnchoredPickerRect,
  viewport: { readonly width: number; readonly height: number },
  naturalHeight: number,
): AnchoredPickerPlacement {
  const availableWidth = Math.max(0, viewport.width - viewportMargin * 2);
  const width = Math.floor(Math.min(preferredWidth, availableWidth));
  const left = Math.round(
    Math.min(
      Math.max(anchor.left, viewportMargin),
      Math.max(viewportMargin, viewport.width - width - viewportMargin),
    ),
  );
  const aboveSpace = Math.max(0, anchor.top - anchorGap - viewportMargin);
  const belowSpace = Math.max(0, viewport.height - anchor.bottom - anchorGap - viewportMargin);
  const natural = Number.isFinite(naturalHeight) ? Math.max(0, naturalHeight) : 0;
  const preferred = Math.min(preferredMaxHeight, viewport.height * 0.55);
  let above = aboveSpace >= Math.min(natural, preferred);
  if (aboveSpace < Math.min(natural, preferred) && belowSpace >= Math.min(natural, preferred)) {
    above = false;
  } else if (
    aboveSpace < Math.min(natural, preferred) && belowSpace < Math.min(natural, preferred)
  ) {
    above = aboveSpace >= belowSpace;
  }
  const maxHeight = Math.floor(Math.min(preferred, above ? aboveSpace : belowSpace));
  const height = Math.min(natural, maxHeight);
  const top = above
    ? Math.max(viewportMargin, anchor.top - anchorGap - height)
    : Math.min(viewport.height - viewportMargin - height, anchor.bottom + anchorGap);
  return {
    left,
    top: Math.max(0, Math.round(top)),
    width,
    maxHeight,
    above,
  };
}
