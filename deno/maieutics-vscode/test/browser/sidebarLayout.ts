/// <reference lib="dom" />
/// <reference lib="es2024.promise" />
import { assert } from "@std/assert";
import { createApp, h, reactive } from "vue";
import type {
  SessionsGroupBySetting,
  SessionsSnapshot,
  SessionsSortBy,
  SessionsStatus,
} from "../../sessionsProtocol.ts";
import SessionsApp from "../../webview/SessionsApp.vue";

export function mountSidebarLayoutFixture(): void {
  const params = new URLSearchParams(location.search);
  const noWorkspace = params.has("no-workspace");
  const unsupportedScope = params.has("unsupported-scope");
  const sample = params.has("sample");
  const lineage = params.has("lineage");
  const manyScopes = params.has("many-scopes");
  const search = params.has("search");
  const grouping = params.has("grouping");
  const fixture = reactive({
    filter: "",
    clearCount: 0,
    collapsed: new Set<string>(),
  });
  const scopeOptions = noWorkspace || unsupportedScope ? [] : manyScopes
    ? [
      { id: "current", label: "Current workspace", current: true, description: "/repos/current" },
      { id: "all", label: "All workspaces" },
      ...Array.from({ length: 24 }, (_, index) => ({
        id: `workspace:file:///repo-${index + 1}`,
        label: `Workspace ${String(index + 1).padStart(2, "0")}`,
        description: `/repos/team/workspace-${index + 1}`,
      })),
      { id: "unassigned", label: "Unassigned" },
    ]
    : [
      { id: "current", label: "Current workspace", current: true, description: "/repos/current" },
      { id: "all", label: "All workspaces" },
      {
        id: "workspace:file:///long",
        label: "A very long workspace name for wrapping checks",
        description: "/repos/team/a-very-long-workspace",
      },
      {
        id: "workspace:file:///duplicate",
        label: "A very long workspace name for wrapping checks",
        description: "/repos/other/a-very-long-workspace",
      },
      { id: "unassigned", label: "Unassigned" },
    ];
  const state = reactive<SessionsSnapshot>({
    workspaceRoot: noWorkspace ? undefined : "workspace://fixture",
    workspaceId: noWorkspace ? undefined : "file:///fixture",
    workspaceLabel: noWorkspace ? undefined : "fixture",
    workspaceOwnershipSupported: !unsupportedScope,
    scope: noWorkspace || unsupportedScope ? "all" : "current",
    scopeOptions,
    status: "active",
    groupBy: grouping ? "workspace" : "time",
    groupBySetting: grouping ? "workspace" : "auto",
    autoGroupBy: "time",
    sortBy: "lastActivity",
    creationTimeAvailable: true,
    totalCount: sample || lineage ? 4 : search ? 3 : grouping ? 5 : 0,
    loading: false,
    error: undefined,
    groups: grouping
      ? [
        {
          key: "pinned",
          kind: "pinned",
          label: "Pinned",
          tooltip: "Pinned",
          current: false,
          defaultExpanded: true,
          items: [{
            id: "pin-item",
            title: "Pinned item",
            searchTitle: "Pinned item",
            subtitle: "1 turn(s)",
            tooltip: "pin-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            pinned: true,
            sortKey: "2026-09-08T00:00:00Z",
          }],
        },
        {
          key: "time:today",
          kind: "time",
          label: "Today",
          tooltip: "Today",
          current: false,
          defaultExpanded: true,
          items: [{
            id: "today-item",
            title: "Today item",
            searchTitle: "Today item",
            subtitle: "1 turn(s)",
            tooltip: "today-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            sortKey: "2026-09-08T00:00:00Z",
          }],
        },
        {
          key: "workspace:file:///team-a/app",
          kind: "workspace",
          label: "app",
          description: "/team-a/app",
          tooltip: "/team-a/app",
          current: true,
          defaultExpanded: true,
          items: [{
            id: "ws-a-item",
            title: "Team A item",
            searchTitle: "Team A item",
            subtitle: "1 turn(s)",
            tooltip: "ws-a-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            sortKey: "2026-09-07T00:00:00Z",
          }],
        },
        {
          key: "workspace:__unassigned__",
          kind: "unassigned",
          label: "Unassigned",
          tooltip: "Sessions without a recorded workspace association",
          current: false,
          defaultExpanded: true,
          items: [{
            id: "unassigned-item",
            title: "Legacy item",
            searchTitle: "Legacy item",
            subtitle: "1 turn(s)",
            tooltip: "unassigned-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            sortKey: "2026-09-06T00:00:00Z",
          }],
        },
        {
          key: "all",
          kind: "all",
          label: "",
          tooltip: "",
          current: false,
          defaultExpanded: true,
          items: [{
            id: "ungrouped-item",
            title: "Ungrouped item",
            searchTitle: "Ungrouped item",
            subtitle: "1 turn(s)",
            tooltip: "ungrouped-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            sortKey: "2026-09-05T00:00:00Z",
          }],
        },
      ]
      : sample
      ? [
        {
          key: "pinned",
          label: "Pinned",
          tooltip: "Pinned",
          current: false,
          defaultExpanded: true,
          items: [{
            id: "pinned-1",
            title: "Pinned needle",
            searchTitle: "Pinned needle",
            subtitle: "2 turn(s)",
            tooltip: "pinned-1",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            pinned: true,
            workspaceId: "file:///other",
            workspaceLabel: "Other",
            sortKey: "2026-09-08T00:00:00Z",
          }],
        },
        {
          key: "workspace:file:///fixture",
          label: "Alpha Workspace",
          tooltip: "file:///fixture",
          current: true,
          defaultExpanded: true,
          items: [
            {
              id: "alpha-title",
              title: "Alpha needle",
              searchTitle: "Alpha needle",
              subtitle: "3 turn(s)",
              tooltip: "alpha-title",
              active: false,
              busy: false,
              branch: false,
              stored: true,
              workspaceId: "file:///fixture",
              workspaceLabel: "Alpha Workspace",
              sortKey: "2026-09-07T00:00:00Z",
            },
            {
              id: "needle-id",
              title: "Unrelated title",
              searchTitle: "Unrelated title",
              subtitle: "4 turn(s)",
              tooltip: "needle-id",
              active: false,
              busy: false,
              branch: false,
              stored: true,
              workspaceId: "file:///fixture",
              workspaceLabel: "Alpha Workspace",
              sortKey: "2026-09-06T00:00:00Z",
            },
          ],
        },
        {
          key: "workspace:file:///other",
          label: "Needle Workspace",
          tooltip: "file:///other",
          current: false,
          defaultExpanded: false,
          items: [{
            id: "beta",
            title: "Beta task",
            searchTitle: "Beta task",
            subtitle: "1 turn(s)",
            tooltip: "beta",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///other",
            workspaceLabel: "Needle Workspace",
            sortKey: "2026-09-05T00:00:00Z",
          }],
        },
      ]
      : lineage
      ? [{
        key: "workspace:file:///fixture",
        label: "Alpha Workspace",
        tooltip: "file:///fixture",
        current: true,
        defaultExpanded: true,
        items: [
          {
            id: "root",
            title: "Root match",
            searchTitle: "Root match",
            subtitle: "1 turn(s)",
            tooltip: "root",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            sortKey: "2026-09-01T00:00:00Z",
          },
          {
            id: "middle",
            title: "Middle hidden",
            searchTitle: "Middle hidden",
            subtitle: "1 turn(s)",
            tooltip: "middle",
            active: false,
            busy: false,
            branch: true,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            parentSessionId: "root",
            sortKey: "2026-09-05T00:00:00Z",
          },
          {
            id: "leaf",
            title: "Leaf match",
            searchTitle: "Leaf match",
            subtitle: "1 turn(s)",
            tooltip: "leaf",
            active: false,
            busy: false,
            branch: true,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            parentSessionId: "middle",
            sortKey: "2026-09-03T00:00:00Z",
          },
          {
            id: "other",
            title: "Other match",
            searchTitle: "Other match",
            subtitle: "1 turn(s)",
            tooltip: "other",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            sortKey: "2026-09-04T00:00:00Z",
          },
        ],
      }]
      : search
      ? [{
        key: "workspace:file:///fixture",
        label: "Alpha Workspace",
        tooltip: "file:///fixture",
        current: true,
        defaultExpanded: true,
        items: [
          {
            id: "long-title",
            title: `${"x".repeat(60)}…`,
            searchTitle: `${"x".repeat(70)}NeedleTail`,
            subtitle: "1 turn(s)",
            tooltip: "long-title",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            sortKey: "2026-09-08T00:00:00Z",
          },
          {
            id: "preview-item",
            title: "Preview text only",
            searchTitle: "",
            subtitle: "1 turn(s)",
            tooltip: "preview-item",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            sortKey: "2026-09-07T00:00:00Z",
          },
          {
            id: "short-title",
            title: "Short title",
            searchTitle: "Short title",
            subtitle: "1 turn(s)",
            tooltip: "short-title",
            active: false,
            busy: false,
            branch: false,
            stored: true,
            workspaceId: "file:///fixture",
            workspaceLabel: "Alpha Workspace",
            sortKey: "2026-09-06T00:00:00Z",
          },
        ],
      }]
      : [],
  });
  const app = createApp({
    render: () =>
      h(SessionsApp, {
        state,
        filter: fixture.filter,
        collapsed: fixture.collapsed,
        onFilter: (value: string) => {
          fixture.filter = value;
        },
        onToggleGroup: (key: string, expanded: boolean) => {
          const next = new Set(fixture.collapsed);
          if (expanded) next.delete(key);
          else next.add(key);
          fixture.collapsed = next;
        },
        onNew: () => {},
        onSelect: () => {},
        onSetScope: (scope: string) => {
          state.scope = scope;
        },
        onSetStatus: (status: SessionsStatus) => {
          state.status = status;
        },
        onSetGroupBy: (groupBy: SessionsGroupBySetting) => {
          state.groupBySetting = groupBy;
          state.groupBy = groupBy === "auto"
            ? (state.scope === "all" ? "workspace" : "time")
            : groupBy;
        },
        onSetSortBy: (sortBy: SessionsSortBy) => {
          state.sortBy = sortBy;
        },
        onClearFilters: () => {
          fixture.clearCount++;
          fixture.filter = "";
          state.scope = "all";
          state.status = "active";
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
  (globalThis as unknown as { __maieuticsSidebarFixture: unknown }).__maieuticsSidebarFixture = {
    state,
    fixture,
  };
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

async function openSidebar(query: string, width: number, height = 600): Promise<SidebarFrame> {
  const iframe = document.createElement("iframe");
  iframe.style.cssText = `width:${width}px;height:${height}px;border:0;display:block`;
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
    const scope = requireFilter(doc, "Current workspace");
    const status = requireFilter(doc, "Active");
    await nextFrame(viewport);

    const lineHeight = parseFloat(viewport.getComputedStyle(scope.label).lineHeight);
    assert(lineHeight > 0, "Filter label has no line height");
    assert(box(scope.label).height <= lineHeight * 1.5, "Scope label wraps at wide width");
    assert(box(status.label).height <= lineHeight * 1.5, "Status label wraps at wide width");
    assertAligned(scope.button, status.button);
    assert(
      box(scope.button).height <= 25 && box(status.button).height <= 25,
      "Wide sidebar selectors are not compact",
    );
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    assert(
      scope.button.tabIndex === 0 && status.button.tabIndex === 0,
      "Selector buttons are not keyboard focusable",
    );
    assert(scope.button.getAttribute("aria-haspopup") === "menu", "Scope selector is not a menu");
    assert(
      status.button.getAttribute("aria-haspopup") === "menu",
      "Status selector is not a menu",
    );

    let narrowWidth: number | undefined;
    for (let width = 340; width >= 100; width -= 1) {
      setWidth(sidebar, width);
      const scopeHeight = box(scope.label).height;
      const statusHeight = box(status.label).height;
      if (
        scopeHeight > lineHeight * 1.5 && statusHeight <= lineHeight * 1.5 &&
        Math.abs(box(scope.button).top - box(status.button).top) <= 1
      ) {
        narrowWidth = width;
        break;
      }
    }
    assert(narrowWidth !== undefined, "No sidebar width wraps only Current workspace");
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assert(
      box(status.button).height > 25,
      "Status selector does not stretch to the taller scope selector",
    );
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    assertFocusRing(doc, status.button);

    const statusBox = box(status.button);
    const extraArea = doc.elementFromPoint(
      statusBox.left + statusBox.width / 2,
      statusBox.top + 2,
    );
    assert(
      extraArea && status.button.contains(extraArea),
      "Stretched status area is not hit-testable",
    );

    setWidth(sidebar, 360);
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assert(box(scope.label).height <= lineHeight * 1.5, "Scope label stays wrapped");
    assert(box(status.label).height <= lineHeight * 1.5, "Status label stays wrapped");
    assert(
      box(scope.button).height <= 25 && box(status.button).height <= 25,
      "Widening the sidebar does not restore compact selector heights",
    );
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);

    const originalScope = scope.label.textContent ?? "";
    const originalStatus = status.label.textContent ?? "";
    setWidth(sidebar, 240);
    scope.label.textContent = "Current workspace with a longer label";
    status.label.textContent = "Archived sessions with a longer label";
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    assert(
      box(scope.label).height > lineHeight * 1.5,
      "Long scope label is not wrapping",
    );
    assert(box(status.label).height > lineHeight * 1.5, "Long status label is not wrapping");
    status.label.textContent = originalStatus;
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assert(box(status.button).height > 25, "Status selector does not grow with a long sibling");
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    scope.label.textContent = originalScope;
    status.label.textContent = originalStatus;
    scope.label.style.fontSize = "18px";
    status.label.style.fontSize = "18px";
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    scope.label.style.fontSize = "";
    status.label.style.fontSize = "";
    scope.label.textContent = originalScope;
    status.label.textContent = originalStatus;
    setWidth(sidebar, 360);
    await nextFrame(viewport);
    assertAligned(scope.button, status.button);
    assertUnclipped(doc, scope.button, scope.label);
    assertUnclipped(doc, status.button, status.label);
    assertFocusRing(doc, scope.button);

    status.button.click();
    await nextFrame(viewport);
    let menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Status menu did not open");
    const archivedOption = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "Archived",
    );
    assert(archivedOption, "Status menu is missing Archived");
    assert(
      archivedOption.getAttribute("role") === "menuitemradio",
      "Status option is not a radio menu item",
    );
    archivedOption.click();
    await nextFrame(viewport);
    assert(!doc.querySelector(".vscode-selector-menu"), "Status menu stayed open");
    assert(
      status.label.textContent?.trim() === "Archived",
      "Pointer selection did not update the status label",
    );
    assert(
      status.button.getAttribute("aria-expanded") === "false",
      "Status selector remains expanded after selection",
    );
    status.button.click();
    await nextFrame(viewport);
    menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Status menu did not reopen");
    const activeOption = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "Active",
    );
    assert(activeOption, "Status menu is missing Active");
    activeOption.click();
    await nextFrame(viewport);
    assert(status.label.textContent?.trim() === "Active", "Status did not return to Active");

    scope.button.click();
    await nextFrame(viewport);
    menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Scope menu did not open");
    const scopeLabels = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")]
      .map((item) => item.textContent?.trim());
    assert(scopeLabels.includes("All workspaces"), "Scope menu is missing All workspaces");
    assert(scopeLabels.includes("Unassigned"), "Scope menu is missing Unassigned");
    const allOption = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "All workspaces",
    );
    assert(allOption, "Scope menu is missing its All workspaces option");
    allOption.click();
    await nextFrame(viewport);
    assert(
      scope.label.textContent?.trim() === "All workspaces",
      "Pointer selection did not update the scope label",
    );
    scope.button.focus();
    scope.button.dispatchEvent(
      new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true, cancelable: true }),
    );
    await nextFrame(viewport);
    menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "ArrowDown did not open the scope menu");
    assert(
      menu.contains(doc.activeElement),
      "Scope menu did not move focus to an option",
    );
    doc.dispatchEvent(
      new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }),
    );
    await nextFrame(viewport);
    assert(!doc.querySelector(".vscode-selector-menu"), "Escape did not close the scope menu");
    assert(doc.activeElement === scope.button, "Escape did not restore focus to the selector");

    return [
      "the sidebar selectors share the row height while labels shrink and wrap",
      "the stretched status hit area opens its menu and focus remains unclipped",
      "pointer and keyboard selector interactions update labels and restore focus",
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
    assert(filters.length === 1, "Hidden scope selector still occupies a slot");
    const toolbar = doc.querySelector(".vscode-sidebar-filters");
    assert(toolbar, "Missing sidebar filter row");
    const status = filters[0];
    const toolbarBox = box(toolbar);
    const buttonBox = box(status);
    assert(
      Math.abs(buttonBox.left - (toolbarBox.left + 8)) <= 1,
      "Lone selector does not start at the sidebar inset",
    );
    assert(
      buttonBox.right < toolbarBox.right - 8,
      "Lone selector reserves space for a hidden sibling",
    );
    return ["a lone status selector occupies no space for a hidden scope selector"];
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
    assert(
      filters[0].querySelector(".vscode-filter-label")?.textContent?.trim() === "Active",
      "Unsupported scope hid the status selector",
    );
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

export async function runSidebarResultsConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?sample=1", 360);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    const fixture = (viewport as unknown as {
      __maieuticsSidebarFixture: { fixture: { clearCount: number } };
    }).__maieuticsSidebarFixture.fixture;
    const input = doc.querySelector<HTMLInputElement>(".mui-session-search input");
    assert(input, "Missing session search input");
    const rowIds = () =>
      [...doc.querySelectorAll<HTMLElement>(".mui-session-row")].map((row) => {
        const context = JSON.parse(row.dataset.vscodeContext ?? "{}") as { sessionId?: string };
        return context.sessionId ?? "";
      });
    const groupNames = () =>
      [...doc.querySelectorAll<HTMLElement>(".mui-session-group-toggle")].map((button) => ({
        name: button.querySelector(".mui-session-group-name")?.textContent?.trim() ?? "",
        count: button.querySelector(".mui-session-group-count")?.textContent?.trim() ?? "",
      }));
    const setFilter = async (value: string) => {
      input.value = value;
      input.dispatchEvent(new Event("input", { bubbles: true }));
      await nextFrame(viewport);
      await nextFrame(viewport);
    };

    await nextFrame(viewport);
    assert(rowIds().length === 4, "Sample session fixture did not render every row");
    assert(
      rowIds().filter((id) => id === "pinned-1").length === 1,
      "Pinned session rendered more than once",
    );
    assert(groupNames()[0]?.name === "Pinned", "Pinned group is not first");

    await setFilter("Needle Workspace");
    assert(rowIds().length === 0, "A matching workspace name selected all its children");
    const empty = doc.querySelector<HTMLElement>(".mui-session-empty");
    assert(empty, "Missing sidebar empty state");
    assert(
      empty.textContent?.includes("No matching sessions"),
      "Empty search did not explain missing matches",
    );
    const clear = [...empty.querySelectorAll<HTMLButtonElement>("button")].find((button) =>
      button.textContent?.includes("Clear filters")
    );
    assert(clear, "Empty search did not offer Clear filters");
    clear.click();
    await nextFrame(viewport);
    await nextFrame(viewport);
    assert(fixture.clearCount === 1, "Clear filters did not reach the host");
    assert(rowIds().length === 4, "Clear filters did not restore rows");
    assert(input.value === "", "Clear filters did not clear the search field");

    await setFilter("needle");
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["pinned-1", "alpha-title", "needle-id"]),
      `Search did not narrow by title or ID in group order: ${JSON.stringify(rowIds())}`,
    );
    assert(
      rowIds().filter((id) => id === "pinned-1").length === 1,
      "Matching pinned session duplicated under search",
    );
    assert(
      JSON.stringify(groupNames()) === JSON.stringify([
        { name: "Pinned", count: "1" },
        { name: "Alpha Workspace", count: "2" },
      ]),
      `Matching counts or workspace-only groups are wrong: ${JSON.stringify(groupNames())}`,
    );
    const alphaToggle = () =>
      [...doc.querySelectorAll<HTMLButtonElement>(".mui-session-group-toggle")].find((button) =>
        button.querySelector(".mui-session-group-name")?.textContent?.trim() === "Alpha Workspace"
      );
    alphaToggle()?.click();
    await nextFrame(viewport);
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["pinned-1"]),
      "Collapsing a matching group left its rows visible",
    );
    await setFilter("needle-id");
    assert(
      JSON.stringify(groupNames()) === JSON.stringify([
        { name: "Alpha Workspace", count: "1" },
      ]),
      `Collapsed group did not survive a query change: ${JSON.stringify(groupNames())}`,
    );
    assert(rowIds().length === 0, "ID-only match leaked out of a collapsed group");
    alphaToggle()?.click();
    await nextFrame(viewport);
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["needle-id"]),
      "Search did not match the session ID",
    );
    await setFilter("ALPHA WORKSPACE");
    assert(rowIds().length === 0, "Workspace name still selected children implicitly");

    return [
      "search narrows by session title or ID without matching workspace names",
      "pinned matches stay at the top once with matching group counts",
      "collapsed group keys persist across query changes and empty results clear explicitly",
    ];
  } finally {
    sidebar.close();
  }
}

export async function runSidebarLineageConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?lineage=1", 360);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    await nextFrame(viewport);
    const input = doc.querySelector<HTMLInputElement>(".mui-session-search input");
    assert(input, "Missing lineage search input");
    const rowIds = () =>
      [...doc.querySelectorAll<HTMLElement>(".mui-session-row")].map((row) =>
        (JSON.parse(row.dataset.vscodeContext ?? "{}") as { sessionId?: string }).sessionId ?? ""
      );
    const rowPaddingLeft = (sessionId: string) => {
      const row = [...doc.querySelectorAll<HTMLElement>(".mui-session-row")].find((candidate) =>
        (JSON.parse(candidate.dataset.vscodeContext ?? "{}") as { sessionId?: string })
          .sessionId === sessionId
      );
      assert(row, `Missing lineage row ${sessionId}`);
      const item = row.querySelector<HTMLElement>(".mui-session-item");
      assert(item, `Missing lineage button ${sessionId}`);
      return parseFloat(viewport.getComputedStyle(item).paddingLeft);
    };
    assert(
      rowPaddingLeft("middle") > rowPaddingLeft("root") &&
        rowPaddingLeft("leaf") > rowPaddingLeft("middle"),
      "Nested branch rows do not indent deeper than their parent",
    );
    input.value = "match";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await nextFrame(viewport);
    await nextFrame(viewport);
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["other", "leaf", "root"]),
      `Filtered grandchild was not promoted as a root: ${JSON.stringify(rowIds())}`,
    );
    assert(
      Math.abs(rowPaddingLeft("leaf") - rowPaddingLeft("root")) <= 1,
      "Promoted branch row kept stale child indentation",
    );
    input.value = "leaf";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    await nextFrame(viewport);
    await nextFrame(viewport);
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["leaf"]),
      "A matching child was dropped when its parent was filtered out",
    );
    return ["filtered lineage promotes a child whose parent is hidden"];
  } finally {
    sidebar.close();
  }
}

export async function runSidebarFullSearchConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?search=1", 360);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    await nextFrame(viewport);
    const input = doc.querySelector<HTMLInputElement>(".mui-session-search input");
    assert(input, "Missing full-title search input");
    const rowIds = () =>
      [...doc.querySelectorAll<HTMLElement>(".mui-session-row")].map((row) =>
        (JSON.parse(row.dataset.vscodeContext ?? "{}") as { sessionId?: string }).sessionId ?? ""
      );
    const setFilter = async (value: string) => {
      input.value = value;
      input.dispatchEvent(new Event("input", { bubbles: true }));
      await nextFrame(viewport);
      await nextFrame(viewport);
    };
    await setFilter("NeedleTail");
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["long-title"]),
      `Search did not match past the truncated display title: ${JSON.stringify(rowIds())}`,
    );
    await setFilter("Preview text");
    assert(
      rowIds().length === 0,
      "Preview content matched search when the session has no title",
    );
    await setFilter("short title");
    assert(
      JSON.stringify(rowIds()) === JSON.stringify(["short-title"]),
      "Normal title search did not match",
    );
    return ["search uses the full title and ignores preview content"];
  } finally {
    sidebar.close();
  }
}

export async function runSidebarManyScopesConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?many-scopes=1", 360);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    await nextFrame(viewport);
    const scope = requireFilter(doc, "Current workspace");
    scope.button.click();
    await nextFrame(viewport);
    const menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Scope menu did not open");
    assert(
      menu.scrollHeight > menu.clientHeight,
      "Many workspace options do not overflow the menu viewport",
    );
    assert(
      menu.textContent?.includes("/repos/team/workspace-1") === true,
      "Workspace option description is missing",
    );
    menu.scrollTop = menu.scrollHeight;
    menu.dispatchEvent(new Event("scroll"));
    await nextFrame(viewport);
    assert(
      doc.querySelector(".vscode-selector-menu") === menu,
      "Scrolling the menu contents closed the selector",
    );
    assert(
      scope.button.getAttribute("aria-expanded") === "true",
      "Scrolling the menu contents collapsed its trigger",
    );
    const lastOption = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "Unassigned",
    );
    assert(lastOption, "Scrolled menu lost its final option");
    const firstOption = menu.querySelector<HTMLButtonElement>(".mui-menu-item");
    assert(firstOption, "Scrolled menu lost its first option");
    firstOption.focus();
    menu.scrollTop = 0;
    firstOption.dispatchEvent(
      new KeyboardEvent("keydown", { key: "End", bubbles: true, cancelable: true }),
    );
    await nextFrame(viewport);
    await nextFrame(viewport);
    assert(doc.activeElement === lastOption, "End key did not focus the last option");
    assert(
      menu.scrollTop > 0,
      "Keyboard focus on a lower option did not scroll the menu",
    );
    assert(
      doc.querySelector(".vscode-selector-menu") === menu,
      "Keyboard-triggered menu scrolling closed the selector",
    );
    const workspace24 = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.includes("Workspace 24"),
    );
    assert(workspace24, "Scrolled menu is missing Workspace 24");
    workspace24.click();
    await nextFrame(viewport);
    assert(
      scope.label.textContent?.trim() === "Workspace 24",
      "Selecting a scrolled workspace did not update the trigger",
    );
    assert(!doc.querySelector(".vscode-selector-menu"), "Selected menu stayed open");
    scope.button.click();
    await nextFrame(viewport);
    doc.dispatchEvent(new Event("scroll"));
    await nextFrame(viewport);
    assert(
      !doc.querySelector(".vscode-selector-menu"),
      "An external scroll did not dismiss the selector menu",
    );
    return [
      "scrolling a long workspace menu keeps it open for pointer and keyboard selection",
      "workspace option descriptions distinguish equal labels",
      "external viewport scrolling still dismisses the menu",
    ];
  } finally {
    sidebar.close();
  }
}

export async function runSidebarShortViewportConformance(): Promise<string[]> {
  const height = 300;
  const sidebar = await openSidebar("?many-scopes=1", 360, height);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    await nextFrame(viewport);
    const scope = requireFilter(doc, "Current workspace");
    scope.button.click();
    await nextFrame(viewport);
    let menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Scope menu did not open in a short viewport");
    let menuBox = box(menu);
    assert(
      menu.scrollHeight > menu.clientHeight,
      "Short viewport menu does not scroll its options",
    );
    assert(menuBox.top >= 7, "Short viewport menu extends above the viewport");
    assert(
      menuBox.bottom <= viewport.innerHeight - 7 + 1,
      `Short viewport menu bottom escapes the viewport: ${menuBox.bottom}`,
    );
    let items = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")];
    const firstOption = items[0];
    const lastOption = items.at(-1);
    assert(firstOption && lastOption, "Short viewport menu is missing options");
    firstOption.focus();
    menu.scrollTop = 0;
    firstOption.dispatchEvent(
      new KeyboardEvent("keydown", { key: "End", bubbles: true, cancelable: true }),
    );
    await nextFrame(viewport);
    await nextFrame(viewport);
    assert(
      doc.querySelector(".vscode-selector-menu") === menu,
      "Keyboard scrolling closed the short viewport menu",
    );
    const lastBox = box(lastOption);
    assert(
      lastBox.top >= menuBox.top - 1 && lastBox.bottom <= menuBox.bottom + 1,
      "Last option remains outside the short viewport menu",
    );
    const workspace24 = items.find((item) => item.textContent?.includes("Workspace 24"));
    assert(workspace24, "Short viewport menu is missing Workspace 24");
    workspace24.click();
    await nextFrame(viewport);
    assert(
      scope.label.textContent?.trim() === "Workspace 24",
      "Selecting an option in the short viewport failed",
    );

    const filters = doc.querySelector<HTMLElement>(".vscode-sidebar-filters");
    assert(filters, "Missing sidebar filter row");
    filters.style.marginTop = "180px";
    await nextFrame(viewport);
    scope.button.click();
    await nextFrame(viewport);
    menu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(menu, "Scope menu did not open above a low trigger");
    menuBox = box(menu);
    const buttonBox = box(scope.button);
    assert(
      buttonBox.top > height / 2,
      "Fixture did not move the scope trigger toward the bottom",
    );
    assert(
      menuBox.bottom <= buttonBox.top - 3,
      "Low trigger menu did not flip above its button",
    );
    assert(menuBox.top >= 7, "Flipped menu extends above the viewport");
    assert(
      menuBox.bottom <= viewport.innerHeight - 7 + 1,
      "Flipped menu extends below the viewport",
    );
    assert(
      menu.scrollHeight > menu.clientHeight,
      "Flipped short viewport menu is not scrollable",
    );
    items = [...menu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")];
    const flippedLast = items.at(-1);
    assert(flippedLast, "Flipped menu is missing its last option");
    flippedLast.focus();
    await nextFrame(viewport);
    const flippedLastBox = box(flippedLast);
    assert(
      flippedLastBox.top >= menuBox.top - 1 &&
        flippedLastBox.bottom <= menuBox.bottom + 1,
      "Flipped menu last option is not reachable",
    );
    return [
      "a short viewport constrains the menu height below its trigger",
      "a low trigger flips the constrained menu above the button",
    ];
  } finally {
    sidebar.close();
  }
}

export async function runSidebarGroupingConformance(): Promise<string[]> {
  const sidebar = await openSidebar("?grouping=1", 320);
  try {
    const doc = sidebar.document;
    const viewport = sidebar.viewport;
    await nextFrame(viewport);
    const groupButtons = [...doc.querySelectorAll<HTMLButtonElement>(".mui-session-group-toggle")];
    const groupByName = (name: string) =>
      groupButtons.find((button) =>
        button.querySelector(".mui-session-group-name")?.textContent?.trim() === name
      );
    const iconCount = (button: HTMLButtonElement | undefined) =>
      button?.querySelectorAll(".mui-icon").length ?? 0;

    // Only chevron (1 icon) for time and unassigned groups; chevron + semantic icon (2 icons) for pinned and workspace.
    assert(iconCount(groupByName("Pinned")) === 2, "Pinned group is missing its pin icon");
    assert(iconCount(groupByName("Today")) === 1, "Time group rendered an unexpected folder icon");
    assert(iconCount(groupByName("app")) === 2, "Workspace group is missing its folder icon");
    assert(
      iconCount(groupByName("Unassigned")) === 1,
      "Unassigned group rendered an unexpected folder icon",
    );
    assert(
      groupByName("app")?.querySelector(".mui-session-group-description")?.textContent?.trim() ===
        "/team-a/app",
      "Workspace group did not render its disambiguating description",
    );
    assert(
      doc.querySelector(".mui-session-group-separator") !== null,
      "Unlabeled group following a labeled group is missing a visual separator",
    );

    const paddingOf = (sessionId: string) => {
      const row = [...doc.querySelectorAll<HTMLElement>(".mui-session-row")].find((candidate) =>
        (JSON.parse(candidate.dataset.vscodeContext ?? "{}") as { sessionId?: string })
          .sessionId === sessionId
      );
      assert(row, `Missing row ${sessionId}`);
      const item = row.querySelector<HTMLElement>(".mui-session-item");
      assert(item, `Missing button for ${sessionId}`);
      return parseFloat(viewport.getComputedStyle(item).paddingLeft);
    };
    assert(
      paddingOf("pin-item") > paddingOf("ungrouped-item"),
      "Ungrouped rows kept group-child indentation",
    );

    const organizerButtons = [
      ...doc.querySelectorAll<HTMLButtonElement>(".vscode-organizer-trigger"),
    ];
    assert(organizerButtons.length === 2, "Sidebar organizer is missing group or sort triggers");
    const [groupTrigger, sortTrigger] = organizerButtons;
    assert(
      groupTrigger.textContent?.includes("Group: Workspace"),
      `Unexpected initial group trigger label: ${groupTrigger.textContent}`,
    );
    doc.documentElement.style.setProperty(
      "--vscode-list-inactiveSelectionBackground",
      "rgb(200, 200, 200)",
    );
    doc.documentElement.style.setProperty("--vscode-menu-background", "rgb(250, 250, 250)");
    doc.documentElement.style.setProperty("--vscode-menu-foreground", "rgb(24, 24, 24)");
    doc.documentElement.style.setProperty("--vscode-menu-border", "rgb(212, 212, 212)");
    groupTrigger.click();
    await nextFrame(viewport);
    const groupMenu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(groupMenu, "Group selector menu did not open");
    const menuStyle = viewport.getComputedStyle(groupMenu);
    assert(
      menuStyle.backgroundColor === "rgb(250, 250, 250)",
      `Menu used wrong background color: ${menuStyle.backgroundColor}`,
    );
    assert(
      menuStyle.color === "rgb(24, 24, 24)",
      `Menu used wrong foreground color: ${menuStyle.color}`,
    );
    assert(
      menuStyle.borderTopColor === "rgb(212, 212, 212)",
      `Menu used wrong border color: ${menuStyle.borderTopColor}`,
    );
    const noneOption = [...groupMenu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "None",
    );
    assert(noneOption, "Group menu is missing None");
    noneOption.click();
    await nextFrame(viewport);
    assert(
      groupTrigger.textContent?.includes("Group: None"),
      `Group trigger did not update after selection: ${groupTrigger.textContent}`,
    );

    groupTrigger.click();
    await nextFrame(viewport);
    const reopenedGroupMenu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(reopenedGroupMenu, "Group selector menu did not reopen");
    const autoOption = [
      ...reopenedGroupMenu.querySelectorAll<HTMLButtonElement>(".mui-menu-item"),
    ].find((item) => item.querySelector(".vscode-selector-label")?.textContent?.trim() === "Auto");
    assert(autoOption, "Group menu is missing Auto");
    assert(
      autoOption.querySelector(".vscode-selector-description")?.textContent?.trim() === "Time",
      `Auto option showed wrong description after choosing None: ${autoOption.textContent}`,
    );
    groupTrigger.click();
    await nextFrame(viewport);

    sortTrigger.click();
    await nextFrame(viewport);
    const sortMenu = doc.querySelector<HTMLElement>(".vscode-selector-menu");
    assert(sortMenu, "Sort selector menu did not open");
    const createdOption = [...sortMenu.querySelectorAll<HTMLButtonElement>(".mui-menu-item")].find(
      (item) => item.textContent?.trim() === "Creation time",
    );
    assert(createdOption, "Sort menu is missing Creation time");
    createdOption.click();
    await nextFrame(viewport);
    assert(
      sortTrigger.textContent?.includes("Sort: Creation time"),
      `Sort trigger did not update after selection: ${sortTrigger.textContent}`,
    );

    return [
      "group headers use semantic icons, disambiguating descriptions, and separators for ungrouped rows",
      "sidebar organizer exposes and updates grouping and sorting inline",
    ];
  } finally {
    sidebar.close();
  }
}
