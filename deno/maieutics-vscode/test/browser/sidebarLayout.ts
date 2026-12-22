/// <reference lib="dom" />
/// <reference lib="es2024.promise" />
import { assert } from "@std/assert";
import { createApp, h, reactive } from "vue";
import type { SessionsSnapshot } from "../../sessionsProtocol.ts";
import SessionsApp from "../../webview/SessionsApp.vue";

export function mountSidebarLayoutFixture(): void {
  const params = new URLSearchParams(location.search);
  const noWorkspace = params.has("no-workspace");
  const state = reactive<SessionsSnapshot>({
    workspaceRoot: noWorkspace ? undefined : "workspace://fixture",
    workspaceId: noWorkspace ? undefined : "file:///fixture",
    workspaceLabel: noWorkspace ? undefined : "fixture",
    workspaceOwnershipSupported: !params.has("unsupported-scope"),
    currentOnly: false,
    includeArchived: false,
    loading: false,
    error: undefined,
    groups: [],
  });
  const app = createApp({
    render: () =>
      h(SessionsApp, {
        state,
        filter: "",
        collapsed: new Set<string>(),
        onFilter: () => {},
        onToggleGroup: () => {},
        onNew: () => {},
        onSelect: () => {},
        onToggleCurrentOnly: () => {
          state.currentOnly = !state.currentOnly;
        },
        includeArchived: state.includeArchived,
        onToggleArchived: () => {
          state.includeArchived = !state.includeArchived;
        },
        onRefresh: () => {},
        onOpenTasks: () => {},
        onOpenPlugins: () => {},
        onPin: () => {},
        onArchive: () => {},
        onDelete: () => {},
        onAssignWorkspace: () => {},
      }),
  });
  const root = document.getElementById("sessions-app");
  assert(root, "Missing sidebar fixture root");
  app.mount(root);
  globalThis.addEventListener("pagehide", () => app.unmount(), { once: true });
}

function nextFrame(viewport: Window): Promise<void> {
  return new Promise((resolve) => viewport.requestAnimationFrame(() => resolve()));
}

interface SidebarFrame {
  iframe: HTMLIFrameElement;
  document: Document;
  viewport: Window;
  close(): void;
}

async function openSidebar(query: string, width: number): Promise<SidebarFrame> {
  const iframe = document.createElement("iframe");
  iframe.style.cssText = `width:${width}px;height:600px;border:0;display:block`;
  const owner = new AbortController();
  try {
    await new Promise<void>((resolve, reject) => {
      const deadline = setTimeout(
        () => reject(new Error("Sidebar layout fixture did not mount")),
        5_000,
      );
      owner.signal.addEventListener("abort", () => clearTimeout(deadline), { once: true });
      globalThis.addEventListener("message", (event) => {
        if (event.source !== iframe.contentWindow || event.origin !== location.origin) return;
        if (event.data?.sessionsLayoutReady === true) {
          clearTimeout(deadline);
          resolve();
        } else if (typeof event.data?.sessionsLayoutError === "string") {
          clearTimeout(deadline);
          reject(new Error(event.data.sessionsLayoutError));
        }
      }, { signal: owner.signal });
      iframe.src = `/sessions${query}`;
      document.body.append(iframe);
    });
  } catch (error) {
    owner.abort();
    iframe.remove();
    throw error;
  }
  const doc = iframe.contentDocument;
  const viewport = iframe.contentWindow;
  assert(doc && viewport, "Sidebar fixture has no browsing context");
  return {
    iframe,
    document: doc,
    viewport,
    close() {
      owner.abort();
      iframe.remove();
    },
  };
}

function requireFilter(
  doc: Document,
  text: string,
): { button: HTMLButtonElement; label: HTMLElement } {
  const label = [...doc.querySelectorAll<HTMLElement>(".vscode-filter-label")]
    .find((candidate) => candidate.textContent?.trim() === text);
  assert(label, `Missing ${text} filter`);
  const button = label.closest<HTMLButtonElement>("button.vscode-filter-pill");
  assert(button, `${text} filter is not a button`);
  return { button, label };
}

function box(element: Element): DOMRect {
  return element.getBoundingClientRect();
}

function assertAligned(first: HTMLButtonElement, second: HTMLButtonElement): void {
  const a = box(first);
  const b = box(second);
  assert(Math.abs(a.top - b.top) <= 1, "Filter buttons have different top edges");
  assert(Math.abs(a.bottom - b.bottom) <= 1, "Filter buttons have different bottom edges");
}

function assertSeparateOrAligned(first: HTMLButtonElement, second: HTMLButtonElement): void {
  const a = box(first);
  const b = box(second);
  if (Math.abs(a.top - b.top) <= 1) {
    assert(Math.abs(a.bottom - b.bottom) <= 1, "Filter buttons have different bottom edges");
    return;
  }
  assert(a.bottom <= b.top + 1 || b.bottom <= a.top + 1, "Filter buttons overlap");
}

function assertUnclipped(
  doc: Document,
  button: HTMLButtonElement,
  label: HTMLElement,
): void {
  const buttonBox = box(button);
  const labelBox = box(label);
  assert(
    labelBox.left >= buttonBox.left - 1 && labelBox.right <= buttonBox.right + 1,
    "Filter label escapes its button horizontally",
  );
  assert(
    labelBox.top >= buttonBox.top - 1 && labelBox.bottom <= buttonBox.bottom + 1,
    "Filter label escapes its button vertically",
  );
  assert(label.scrollWidth <= label.clientWidth + 1, "Filter label is clipped horizontally");
  assert(label.scrollHeight <= label.clientHeight + 1, "Filter label is clipped vertically");
  const icon = button.querySelector(".mui-icon");
  assert(icon, "Filter button is missing its icon");
  const iconBox = box(icon);
  assert(iconBox.width > 0 && iconBox.height > 0, "Filter icon is hidden");
  assert(
    iconBox.left >= buttonBox.left - 1 && iconBox.right <= buttonBox.right + 1 &&
      iconBox.top >= buttonBox.top - 1 && iconBox.bottom <= buttonBox.bottom + 1,
    "Filter icon escapes its button",
  );
  const root = doc.documentElement;
  assert(
    buttonBox.left >= -1 && buttonBox.right <= root.clientWidth + 1,
    "Filter button escapes the sidebar horizontally",
  );
  assert(root.scrollWidth <= root.clientWidth + 1, "Sidebar overflows horizontally");
}

function assertFocusRing(doc: Document, button: HTMLButtonElement): void {
  button.focus({ preventScroll: true });
  assert(button.matches(":focus-visible"), "Filter button does not expose keyboard focus");
  const style = doc.defaultView?.getComputedStyle(button);
  assert(style, "Filter button has no computed style");
  const ring = parseFloat(style.outlineWidth) + Math.abs(parseFloat(style.outlineOffset));
  assert(ring > 0, "Filter button has no visible focus ring");
  const explorer = doc.querySelector(".mui-session-explorer");
  assert(explorer, "Missing session explorer");
  const visible = box(explorer);
  const target = box(button);
  assert(
    target.left - ring >= visible.left - 1 && target.right + ring <= visible.right + 1 &&
      target.top - ring >= visible.top - 1 && target.bottom + ring <= visible.bottom + 1,
    "Filter focus ring is clipped by the session explorer",
  );
}

function setWidth(sidebar: SidebarFrame, width: number): void {
  sidebar.iframe.style.width = `${width}px`;
}

export async function runSidebarConformance(): Promise<string[]> {
  const sidebar = await openSidebar("", 360);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    const current = requireFilter(doc, "Current workspace");
    const archived = requireFilter(doc, "Archived");
    await nextFrame(viewport);

    const lineHeight = parseFloat(viewport.getComputedStyle(current.label).lineHeight);
    assert(lineHeight > 0, "Filter label has no line height");
    assert(box(current.label).height <= lineHeight * 1.5, "Filter label wraps at wide width");
    assert(box(archived.label).height <= lineHeight * 1.5, "Filter label wraps at wide width");
    assertAligned(current.button, archived.button);
    assert(
      box(current.button).height <= 25 && box(archived.button).height <= 25,
      "Wide sidebar filters are not compact",
    );
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    assert(
      current.button.tabIndex === 0 && archived.button.tabIndex === 0,
      "Filter buttons are not keyboard focusable",
    );

    let narrowWidth: number | undefined;
    for (let width = 340; width >= 100; width -= 1) {
      setWidth(sidebar, width);
      const currentHeight = box(current.label).height;
      const archivedHeight = box(archived.label).height;
      if (
        currentHeight > lineHeight * 1.5 && archivedHeight <= lineHeight * 1.5 &&
        Math.abs(box(current.button).top - box(archived.button).top) <= 1
      ) {
        narrowWidth = width;
        break;
      }
    }
    assert(narrowWidth !== undefined, "No sidebar width wraps only Current workspace");
    await nextFrame(viewport);
    assertAligned(current.button, archived.button);
    assert(
      box(archived.button).height > 25,
      "Archived does not stretch to the taller Current workspace filter",
    );
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    assertFocusRing(doc, archived.button);

    const archivedBox = box(archived.button);
    const extraArea = doc.elementFromPoint(
      archivedBox.left + archivedBox.width / 2,
      archivedBox.top + 2,
    );
    assert(
      extraArea && archived.button.contains(extraArea),
      "Stretched Archived area is not hit-testable",
    );
    const pressed = archived.button.getAttribute("aria-pressed");
    extraArea.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    await nextFrame(viewport);
    assert(
      archived.button.getAttribute("aria-pressed") !== pressed,
      "Clicking the extra Archived area does not toggle it",
    );
    assertAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    archived.button.click();
    await nextFrame(viewport);
    assert(
      archived.button.getAttribute("aria-pressed") === pressed,
      "Archived does not toggle back",
    );
    assertAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);

    setWidth(sidebar, 360);
    await nextFrame(viewport);
    assertAligned(current.button, archived.button);
    assert(box(current.label).height <= lineHeight * 1.5, "Current workspace stays wrapped");
    assert(box(archived.label).height <= lineHeight * 1.5, "Archived stays wrapped");
    assert(
      box(current.button).height <= 25 && box(archived.button).height <= 25,
      "Widening the sidebar does not restore compact filter heights",
    );
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);

    const originalCurrent = current.label.textContent ?? "";
    const originalArchived = archived.label.textContent ?? "";
    setWidth(sidebar, 240);
    current.label.textContent = "Current workspace with a longer label";
    await nextFrame(viewport);
    assertSeparateOrAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    current.label.textContent = originalCurrent;
    archived.label.textContent = "Archived sessions with a longer label";
    await nextFrame(viewport);
    assertSeparateOrAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    current.label.textContent = "Current workspace with a longer label";
    await nextFrame(viewport);
    assert(
      box(current.label).height > lineHeight * 1.5,
      "Long Current workspace label is not wrapping",
    );
    assert(box(archived.label).height > lineHeight * 1.5, "Long Archived label is not wrapping");
    assertSeparateOrAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    current.label.textContent = originalCurrent;
    archived.label.textContent = originalArchived;
    current.label.style.fontSize = "18px";
    archived.label.style.fontSize = "18px";
    await nextFrame(viewport);
    assertSeparateOrAligned(current.button, archived.button);
    assertUnclipped(doc, current.button, current.label);
    assertUnclipped(doc, archived.button, archived.label);
    assertFocusRing(doc, current.button);

    return [
      "the sidebar filters share the row height while labels shrink and wrap",
      "the stretched Archived hit area toggles and focus remains unclipped",
      "wide sidebars keep compact single-line filters",
    ];
  } finally {
    sidebar.close();
  }
}

export async function runSingleFilterConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?no-workspace=1", 360);
  try {
    const doc = sidebar.document;
    await nextFrame(sidebar.viewport);
    const filters = [...doc.querySelectorAll<HTMLButtonElement>(".vscode-filter-pill")];
    assert(filters.length === 1, "Hidden Current workspace filter still occupies a slot");
    const toolbar = doc.querySelector(".vscode-sidebar-filters");
    assert(toolbar, "Missing sidebar filter row");
    const archived = filters[0];
    const toolbarBox = box(toolbar);
    const buttonBox = box(archived);
    assert(
      Math.abs(buttonBox.left - (toolbarBox.left + 8)) <= 1,
      "Lone filter does not start at the sidebar inset",
    );
    assert(
      buttonBox.right < toolbarBox.right - 8,
      "Lone filter reserves space for a hidden sibling",
    );
    return ["a lone Archived filter occupies no space for the hidden Current workspace filter"];
  } finally {
    sidebar.close();
  }
}

export async function runUnsupportedScopeConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?unsupported-scope=1", 360);
  try {
    const doc = sidebar.document;
    await nextFrame(sidebar.viewport);
    const filters = [...doc.querySelectorAll<HTMLButtonElement>(".vscode-filter-pill")];
    assert(filters.length === 1, "Unsupported scope still renders a workspace filter");
    const note = doc.querySelector<HTMLElement>(".vscode-sidebar-note");
    assert(note, "Missing unsupported workspace scope explanation");
    assert(
      note.textContent?.includes("Workspace scope unavailable") === true,
      "Unsupported workspace scope is not explained",
    );
    assert(
      note.getBoundingClientRect().height > 0,
      "Unsupported workspace scope explanation is hidden",
    );
    return ["older kernels explain why workspace scope is unavailable"];
  } finally {
    sidebar.close();
  }
}
