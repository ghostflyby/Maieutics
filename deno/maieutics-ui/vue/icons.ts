import { h, type VNode } from "vue";

export type IconName =
  | "plus"
  | "send"
  | "stop"
  | "paperclip"
  | "sidebar"
  | "panelLeft"
  | "panelRight"
  | "menu"
  | "more"
  | "layers"
  | "folder"
  | "filter"
  | "plug"
  | "checklist"
  | "copy"
  | "settings"
  | "search"
  | "diff"
  | "queue"
  | "branch"
  | "refresh"
  | "close"
  | "chevronDown"
  | "chevronRight"
  | "file"
  | "edit"
  | "eye"
  | "download"
  | "check"
  | "alert"
  | "sparkles"
  | "pin"
  | "archive"
  | "trash"
  | "arrowDown"
  | "arrowUp";

export const iconPaths: Record<IconName, readonly string[]> = {
  plus: ["M12 5v14", "M5 12h14"],
  send: ["M12 19V5", "M5 12l7-7 7 7"],
  stop: ["M6 6h12v12H6z"],
  paperclip: [
    "M21.44 11.05l-9.19 9.19a6 6 0 0 1-8.49-8.49l9.19-9.19a4 4 0 0 1 5.66 5.66l-9.2 9.19a2 2 0 0 1-2.83-2.83l8.49-8.48",
  ],
  sidebar: ["M3 5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5z", "M9 3v18"],
  panelLeft: [
    "M3 5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5z",
    "M9 3v18",
  ],
  panelRight: [
    "M3 5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5z",
    "M15 3v18",
  ],
  menu: ["M4 6h16", "M4 12h16", "M4 18h16"],
  more: [
    "M5.5 12a.5.5 0 1 0 1 0 .5.5 0 1 0-1 0",
    "M11.5 12a.5.5 0 1 0 1 0 .5.5 0 1 0-1 0",
    "M17.5 12a.5.5 0 1 0 1 0 .5.5 0 1 0-1 0",
  ],
  layers: ["M12 2L2 7l10 5 10-5-10-5z", "M2 17l10 5 10-5", "M2 12l10 5 10-5"],
  folder: ["M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"],
  filter: ["M22 3H2l8 9.46V19l4 2v-8.54L22 3z"],
  plug: ["M12 22v-5", "M9 8V2", "M15 8V2", "M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8h12z"],
  checklist: ["M9 11l3 3L22 4", "M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11"],
  copy: [
    "M9 9h11a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H9a2 2 0 0 1-2-2v-9a2 2 0 0 1 2-2z",
    "M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1",
  ],
  settings: [
    "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z",
    "M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9c.26.6.85 1 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z",
  ],
  search: ["M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z", "M21 21l-4.35-4.35"],
  diff: ["M12 3v18", "M5 9h4", "M7 7v4", "M15 15h4"],
  queue: ["M4 6h16", "M4 12h16", "M4 18h10"],
  branch: [
    "M6 3v12",
    "M18 9a3 3 0 1 0 0-6 3 3 0 0 0 0 6z",
    "M6 21a3 3 0 1 0 0-6 3 3 0 0 0 0 6z",
    "M18 9a9 9 0 0 1-9 9",
  ],
  refresh: ["M21 12a9 9 0 1 1-2.64-6.36", "M21 3v6h-6"],
  close: ["M18 6L6 18", "M6 6l12 12"],
  chevronDown: ["M6 9l6 6 6-6"],
  chevronRight: ["M9 18l6-6-6-6"],
  file: [
    "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z",
    "M14 2v6h6",
  ],
  edit: [
    "M12 20h9",
    "M16.5 3.5a2.12 2.12 0 0 1 3 3L7 19l-4 1 1-4L16.5 3.5z",
  ],
  eye: [
    "M1 12s4-7 11-7 11 7 11 7-4 7-11 7-11-7-11-7z",
    "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z",
  ],
  download: ["M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4", "M7 10l5 5 5-5", "M12 15V3"],
  check: ["M20 6L9 17l-5-5"],
  alert: [
    "M12 9v4",
    "M12 17h.01",
    "M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z",
  ],
  sparkles: [
    "M12 3l1.9 5.8L20 11l-6.1 2.2L12 19l-1.9-5.8L4 11l6.1-2.2L12 3z",
  ],
  pin: [
    "M12 17v5",
    "M9 3h6l-1 6 3 3v2H7v-2l3-3-1-6z",
  ],
  archive: [
    "M3 4h18v4H3z",
    "M5 8v11a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1V8",
    "M10 12h4",
  ],
  trash: [
    "M3 6h18",
    "M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2",
    "M6 6l1 15a1 1 0 0 0 1 1h8a1 1 0 0 0 1-1l1-15",
  ],
  arrowDown: ["M12 5v14", "M19 12l-7 7-7-7"],
  arrowUp: ["M12 19V5", "M5 12l7-7 7 7"],
};

/** Decorative inline SVG icon; produces no text nodes so accessible button labels remain exact. */
export function uiIcon(name: IconName, size = 15): VNode {
  return h(
    "svg",
    {
      class: "mui-icon",
      viewBox: "0 0 24 24",
      width: size,
      height: size,
      fill: name === "stop" ? "currentColor" : "none",
      stroke: "currentColor",
      "stroke-width": 1.8,
      "stroke-linecap": "round",
      "stroke-linejoin": "round",
      "aria-hidden": "true",
    },
    iconPaths[name].map((d) => h("path", { d })),
  );
}
